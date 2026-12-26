using System.Buffers.Binary;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Core.Internal;
using DocuNet.Imaging.Ccitt;
using DocuNet.Imaging.Internal;

namespace DocuNet.Imaging.Tiff;

/// <summary>Decodes a (multi-page) baseline TIFF read through a <see cref="TiffByteSource"/>.</summary>
/// <remarks>
/// <para>File layout (TIFF 6.0 §2):</para>
/// <code>
/// header  "II" or "MM" (byte order), 42, offset of first IFD
/// IFD     entry count, 12-byte entries (tag, type, count, value-or-offset), offset of next IFD (0 = last)
/// </code>
/// <para>
/// Each IFD (image file directory) describes one page. Its pixels are stored in horizontal strips of
/// <c>RowsPerStrip</c> rows, each compressed separately and located by <c>StripOffsets</c>/<c>StripByteCounts</c>.
/// With <c>PlanarConfiguration</c> 2 every sample (R, G, B, ...) has its own set of strips.
/// </para>
/// <para>
/// Decoding is split in two. <see cref="Decode(Stream, DecodeOptions, ImageDecodeLimits)"/> eagerly reads and validates the header, the IFD chain and every
/// requested page's structure (layout, strip table and strip bounds, compression, color map, resolution, ICC profile)
/// and charges each page's pixel buffer against the budgets, so malformed or oversized files fail up front without
/// touching pixel data. Each page's strips are then read and decompressed only when the page is rendered, so a
/// conversion holds one page's pixels at a time. The decoder is the document's backing resource: rendering fails with
/// <see cref="ObjectDisposedException"/> once the document is disposed.
/// </para>
/// <para>
/// Pages may be rendered on several threads at the same time. Everything the decoder learns about the file (the page
/// structures, the validated strip tables, the ICC profiles and their budgets) is complete before the document exists and
/// only read afterwards; what a render changes lives in its own <see cref="RenderBuffers"/>. The renders share just the
/// input, which <see cref="TiffByteSource"/> reads one request at a time. <see cref="Dispose"/> waits for them.
/// </para>
/// </remarks>
internal sealed class TiffDecoder : ICoordinatedDisposable
{
    private const string Fmt = "TIFF";
    private const int CcittRleCompression = 2;
    private const int CcittGroup3Compression = 3;
    private const int CcittGroup4Compression = 4;

    /// <summary>The largest strip buffer kept by more than one set of idle <see cref="RenderBuffers"/> (1 MiB).</summary>
    private const int MaxSpareStripBytes = 1024 * 1024;

    private readonly TiffByteSource _source;
    private readonly bool _bigEndian;
    private readonly ImageDecodeLimits _limits;

    /// <summary>Guards the three fields below, and is pulsed when the last running render ends after <see cref="Dispose"/> was called.</summary>
    private readonly object _renderGate = new();
    private readonly Stack<RenderBuffers> _idleBuffers = new();
    private int _activeRenders;
    private bool _disposed;

    /// <summary>
    /// The ICC profiles read so far, by the <c>(offset, count)</c> of their tag 34675 payload: pages referencing the same
    /// payload share one immutable array (null when it was rejected).
    /// </summary>
    private readonly Dictionary<(long Offset, uint Count), byte[]?> _iccProfiles = [];
    private long _iccBytes;

    /// <summary>
    /// The strip tables already validated, with everything their validation depends on: a page whose tables and strip
    /// geometry match an earlier page's (as when many pages share one large <c>StripOffsets</c>/<c>StripByteCounts</c>
    /// table) is not re-validated strip by strip.
    /// </summary>
    private readonly HashSet<StripTableKey> _validatedStripTables = [];

    /// <summary>
    /// The strip entries validated so far across all distinct strip tables. Every table entry occupies at least one byte
    /// of the file, so distinct, non-overlapping tables can never exceed the file size; overlapping tables crafted to
    /// multiply the validation work are rejected once they exceed <see cref="StripValidationBudget"/>.
    /// </summary>
    private long _validatedStrips;

    private TiffDecoder(TiffByteSource source, bool bigEndian, ImageDecodeLimits limits)
    {
        _source = source;
        _bigEndian = bigEndian;
        _limits = limits;
        _idleBuffers.Push(new RenderBuffers(source.DefaultWindow)); // free for the first render: the structure has been read by then
    }

    /// <summary>
    /// Decodes <paramref name="input"/> into a document of lazily decoded pages that owns this decoder (and, for a
    /// non-seekable input, its spilled copy). A seekable input is read in place and must stay open until the document
    /// is disposed; it is never disposed here.
    /// </summary>
    public static Document Decode(Stream input, DecodeOptions options, ImageDecodeLimits limits) =>
        Decode(TiffByteSource.Open(input, limits), options, limits);

    /// <summary>
    /// Asynchronous counterpart of <see cref="Decode(Stream, DecodeOptions, ImageDecodeLimits)"/>: any input but a
    /// <see cref="MemoryStream"/> or <see cref="FileStream"/> is copied with asynchronous reads only (see
    /// <see cref="TiffByteSource.OpenAsync"/>); the structure is then read from that copy. A memory or file stream is
    /// read in place, synchronously.
    /// </summary>
    public static async ValueTask<Document> DecodeAsync(Stream input, DecodeOptions options, ImageDecodeLimits limits, CancellationToken cancellationToken)
    {
        TiffByteSource source = await TiffByteSource.OpenAsync(input, limits, cancellationToken).ConfigureAwait(false);
        if (cancellationToken.IsCancellationRequested)
        {
            source.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
        }

        return Decode(source, options, limits, cancellationToken);
    }

    /// <summary>Reads the structure of the TIFF in <paramref name="source"/>, which the returned document owns (or which is disposed on failure).</summary>
    private static Document Decode(
        TiffByteSource source, DecodeOptions options, ImageDecodeLimits limits, CancellationToken cancellationToken = default)
    {
        TiffDecoder decoder = Open(source, limits);
        try
        {
            List<DocumentPage> pages = decoder.ReadPages(options, cancellationToken);
            return new Document(pages, DocumentFormat.Tiff, decoder);
        }
        catch
        {
            decoder.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Reads the IFD chain and the first page's IFD of <paramref name="input"/>; no strip table or strip is read or
    /// validated. Streams are accessed as by <see cref="Decode(Stream, DecodeOptions, ImageDecodeLimits)"/>.
    /// </summary>
    public static DocumentInfo Identify(Stream input, ImageDecodeLimits limits, CancellationToken cancellationToken = default) =>
        Identify(TiffByteSource.Open(input, limits), limits, cancellationToken);

    /// <summary>Asynchronous counterpart of <see cref="Identify(Stream, ImageDecodeLimits, CancellationToken)"/>, accessing streams as <see cref="DecodeAsync"/> does.</summary>
    public static async ValueTask<DocumentInfo> IdentifyAsync(Stream input, ImageDecodeLimits limits, CancellationToken cancellationToken) =>
        Identify(await TiffByteSource.OpenAsync(input, limits, cancellationToken).ConfigureAwait(false), limits, cancellationToken);

    private static DocumentInfo Identify(TiffByteSource source, ImageDecodeLimits limits, CancellationToken cancellationToken)
    {
        using TiffDecoder decoder = Open(source, limits);
        List<long> ifdOffsets = decoder.ReadIfdChain(decoder.ReadFirstIfdOffset(), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        Dictionary<ushort, Entry> ifd = decoder.ReadPageIfd(ifdOffsets[0]);
        PageLayout layout = PageLayout.Read(decoder, ifd);
        CheckCompression(layout.Compression);
        (double dpiX, double dpiY) = decoder.ReadResolution(ifd);
        return new DocumentInfo(DocumentFormat.Tiff, layout.Width, layout.Height, dpiX, dpiY, ifdOffsets.Count, layout.OutputFormat)
        {
            Orientation = decoder.ReadOrientation(ifd),
        };
    }

    /// <summary>Checks the byte-order mark and creates a decoder owning <paramref name="source"/>, which is disposed on failure.</summary>
    private static TiffDecoder Open(TiffByteSource source, ImageDecodeLimits limits)
    {
        try
        {
            Span<byte> header = stackalloc byte[8];
            if (source.Length < 8)
            {
                throw new ImageCodecException("TIFF: missing byte-order mark");
            }

            source.Read(0, header);
            if (!(header.StartsWith("II"u8) || header.StartsWith("MM"u8)))
            {
                throw new ImageCodecException("TIFF: missing byte-order mark");
            }

            return new TiffDecoder(source, header[0] == (byte)'M', limits);
        }
        catch
        {
            source.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Marks the decoder disposed, so that no further render starts, waits for the running ones and releases the owned
    /// source. Called by the input stream itself while a render reads it, it does not wait, as that render could then
    /// never end: it stops all further reads of the input instead, so that the running renders fail once they need one,
    /// and the last of them to end releases the source.
    /// </summary>
    /// <remarks>
    /// Every other call waits, also after one that did not, so none returns while the input is still being read.
    /// </remarks>
    public void Dispose()
    {
        lock (_renderGate)
        {
            _disposed = true;
            if (_source.IsReadingOnCurrentThread)
            {
                _source.StopReading();
            }
            else
            {
                while (_activeRenders > 0)
                {
                    Monitor.Wait(_renderGate);
                }
            }

            ReleaseWhenIdle();
        }
    }

    /// <summary>Registers a render, which <see cref="Dispose"/> then waits for, and hands it buffers of its own.</summary>
    /// <exception cref="ObjectDisposedException">The document was disposed.</exception>
    private RenderBuffers BeginRender()
    {
        lock (_renderGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, typeof(Document));
            if (!_idleBuffers.TryPop(out RenderBuffers? buffers))
            {
                buffers = new RenderBuffers(new WindowedByteSource.Window());
            }

            _activeRenders++;
            return buffers;
        }
    }

    /// <summary>
    /// Ends a render, however it went. Its buffers are kept for the next one, but at most one set per processor, and only
    /// one with a large strip buffer: an open document then holds little more after many renders at once than after one.
    /// </summary>
    private void EndRender(RenderBuffers buffers)
    {
        lock (_renderGate)
        {
            _activeRenders--;
            if (!_disposed && _idleBuffers.Count < Environment.ProcessorCount)
            {
                if (_idleBuffers.Count > 0 && buffers.Strip?.Length > MaxSpareStripBytes)
                {
                    buffers.Strip = null;
                }

                _idleBuffers.Push(buffers);
            }

            ReleaseWhenIdle();
        }
    }

    /// <summary>Releases the source and wakes the waiting <see cref="Dispose"/> calls once disposed and idle; the caller holds <see cref="_renderGate"/>.</summary>
    private void ReleaseWhenIdle()
    {
        if (_disposed && _activeRenders == 0)
        {
            Monitor.PulseAll(_renderGate); // they go on when the lock is free, so after the release below
            _idleBuffers.Clear();
            _source.Dispose();
        }
    }

    /// <summary>What one render reads and decompresses with; used by one render at a time and reused by later ones.</summary>
    private sealed class RenderBuffers(WindowedByteSource.Window window)
    {
        /// <summary>The compressed bytes of the current strip, unless the file is in memory.</summary>
        public byte[]? Strip;

        public WindowedByteSource.Window Window { get; } = window;

        public TiffLzw.Scratch? Lzw { get; set; }

        public CcittCoding.LineBuffers? Ccitt { get; set; }
    }

    /// <summary>Checks the magic number and returns the offset of the first IFD.</summary>
    private long ReadFirstIfdOffset()
    {
        ushort magic = ReadUInt16(2);
        if (magic == 43)
        {
            throw new ImageCodecException("TIFF: BigTIFF files are not supported");
        }

        if (magic != 42)
        {
            throw new ImageCodecException($"TIFF: invalid magic number {magic}");
        }

        return ReadUInt32(4);
    }

    /// <summary>Reads a page's IFD, rejecting tiled images.</summary>
    private Dictionary<ushort, Entry> ReadPageIfd(long offset)
    {
        Dictionary<ushort, Entry> ifd = ReadIfd(offset);
        return ifd.ContainsKey(TiffTags.TileWidth) ? throw new ImageCodecException("TIFF: tiled images are not supported") : ifd;
    }

    private List<DocumentPage> ReadPages(DecodeOptions options, CancellationToken cancellationToken)
    {
        List<long> ifdOffsets = ReadIfdChain(ReadFirstIfdOffset(), cancellationToken);

        int start = options.StartPage ?? 0;
        if (start < 0 || options.PageCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "StartPage and PageCount must not be negative.");
        }

        if (start >= ifdOffsets.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(options), $"StartPage {start} is beyond the last page ({ifdOffsets.Count} pages).");
        }

        int count = Math.Min(options.PageCount ?? int.MaxValue, ifdOffsets.Count - start);

        var pages = new List<DocumentPage>(count);
        for (int i = start; i < start + count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Dictionary<ushort, Entry> ifd = ReadPageIfd(ifdOffsets[i]);
            PageLayout layout = PageLayout.Read(this, ifd);

            // Check each page's pixel buffer against the per-page limits before anything is allocated or decoded.
            // Pages are decoded (and released) lazily one at a time, matching PDF's per-page budgeting, so multi-page
            // scans are not capped by a cumulative document pixel sum.
            int pixelBytes = ImageIO.CheckPixelBuffer(layout.Width, layout.Height, layout.OutputFormat, _limits, Fmt);
            if (pixelBytes > _limits.MaxTotalPixelBytes)
            {
                throw ImageCodecException.PixelLimitExceeded($"TIFF: page pixel buffer of {pixelBytes} bytes exceeds the {_limits.MaxTotalPixelBytes} byte per-page pixel limit");
            }

            PageInfo info = ReadPageInfo(ifd, layout, pixelBytes);
            pages.Add(DocumentPage.FromOrientedVector(
                layout.Width * 72.0 / info.DpiX,
                layout.Height * 72.0 / info.DpiY,
                (_, token) => RenderPage(info, token),
                info.Orientation));
        }

        return pages;
    }

    /// <summary>
    /// Validates everything about a page except its compressed data: color map, strip tables, the bounds of every
    /// strip, the intermediate buffer budgets and the compression scheme; reads its resolution and ICC profile.
    /// </summary>
    private PageInfo ReadPageInfo(Dictionary<ushort, Entry> ifd, PageLayout page, int pixelBytes)
    {
        ushort[]? colorMap = page.Photometric == 3 ? ReadColorMap(ifd, page.BitsPerSample) : null;

        int planeCount = page.Planar ? page.SamplesPerPixel : 1;
        long stripsPerPlane = ((long)page.Height + page.RowsPerStrip - 1) / page.RowsPerStrip;
        long required = stripsPerPlane * planeCount;

        Entry offsets = GetArray(ifd, TiffTags.StripOffsets, required) ?? throw new ImageCodecException("TIFF: missing StripOffsets");
        Entry? byteCounts = GetArray(ifd, TiffTags.StripByteCounts, required);
        if (byteCounts is null && page.Compression != 1)
        {
            throw new ImageCodecException("TIFF: missing StripByteCounts for a compressed image");
        }

        ImageIO.CheckBuffer(page.RowBytes * page.Height * planeCount, _limits, Fmt, "decoded strip data");
        if (IsCcitt(page.Compression))
        {
            ImageIO.CheckBuffer(CcittCoding.ScratchBytes(page.Width), _limits, Fmt, "CCITT change-position buffers");
        }

        CheckCompression(page.Compression);

        // Strip validation depends only on the two tables and the strip geometry, so a table shared by several pages
        // with the same geometry is checked once rather than once per page.
        var tableKey = new StripTableKey(offsets, byteCounts, required, page.RowsPerStrip, page.Height, page.RowBytes, page.Compression == 1);
        if (!_validatedStripTables.Contains(tableKey))
        {
            _validatedStrips += required;
            if (_validatedStrips > StripValidationBudget)
            {
                throw new ImageCodecException(
                    $"TIFF: the pages' strip tables reference {_validatedStrips} strips, more than a {_source.Length} byte file can hold");
            }

            // The two tables are read in sequential batches (not one value at a time through the shared window), so a
            // many-strip page costs a handful of reads rather than ping-ponging between StripOffsets and StripByteCounts.
            long maxEncodedStrip = MaxEncodedStripBytes;
            var offsetTable = new StripTable(this, offsets);
            StripTable? countTable = byteCounts is { } bc ? new StripTable(this, bc) : null;
            for (long index = 0; index < required; index++)
            {
                int firstRow = (int)(index % stripsPerPlane) * page.RowsPerStrip;
                long expected = Math.Min(page.RowsPerStrip, page.Height - firstRow) * page.RowBytes;
                long stripLength = countTable is { } counts ? counts.Get(index) : expected;
                long stripOffset = offsetTable.Get(index);
                CheckStrip(page, index, stripOffset, stripLength, expected, maxEncodedStrip);
            }

            _validatedStripTables.Add(tableKey);
        }

        (double dpiX, double dpiY) = ReadResolution(ifd);
        return new PageInfo(page, offsets, byteCounts, colorMap, dpiX, dpiY, ReadIccProfile(ifd), pixelBytes)
        {
            Orientation = ReadOrientation(ifd),
            Xmp = FindXmp(ifd),
        };
    }

    /// <summary>
    /// The most strip entries validated across all distinct strip tables of a document: twice the file size (each
    /// entry takes at least one byte, so legitimate files stay well below it) plus slack for tiny files.
    /// </summary>
    private long StripValidationBudget => _source.Length > (long.MaxValue - 4096) / 2 ? long.MaxValue : (_source.Length * 2) + 4096;

    /// <summary>
    /// Identifies one strip-table validation: the <c>StripOffsets</c> and <c>StripByteCounts</c> fields plus the page
    /// geometry that determines each strip's expected size.
    /// </summary>
    private readonly record struct StripTableKey(
        Entry Offsets, Entry? ByteCounts, long Required, int RowsPerStrip, int Height, long RowBytes, bool Uncompressed);

    /// <summary>
    /// The largest compressed strip accepted: twice the pixel buffer limit plus 4 KiB to cover worst-case
    /// per-row codec expansion (PackBits is 2x for 1-byte rows), capped by the input limit and
    /// <see cref="Array.MaxLength"/>.
    /// </summary>
    private long MaxEncodedStripBytes
    {
        get
        {
            long limit = _limits.MaxPixelBufferBytes > (long.MaxValue - 4096) / 2
                ? long.MaxValue
                : (_limits.MaxPixelBufferBytes * 2) + 4096;
            return Math.Min(Math.Min(limit, _limits.MaxInputBytes), Array.MaxLength);
        }
    }

    /// <summary>
    /// Validates one strip's location and size: it must lie inside the file, an uncompressed strip must hold all its
    /// rows, and a compressed strip must fit the encoded-strip limit. Run eagerly by <see cref="Decode(Stream, DecodeOptions, ImageDecodeLimits)"/> and again
    /// when the strip is read.
    /// </summary>
    private void CheckStrip(PageLayout page, long index, long stripOffset, long stripLength, long expected, long maxEncodedStrip)
    {
        if (stripOffset > _source.Length || stripLength > _source.Length - stripOffset)
        {
            throw new ImageCodecException($"TIFF: strip {index} lies outside the file");
        }

        if (page.Compression == 1)
        {
            if (stripLength < expected)
            {
                throw new ImageCodecException($"TIFF: strip {index} is truncated");
            }
        }
        else if (stripLength > maxEncodedStrip)
        {
            throw ImageCodecException.LimitExceeded(
                $"{Fmt}: compressed strip of {stripLength} bytes exceeds the {maxEncodedStrip} byte limit");
        }
    }

    private static void CheckCompression(int compression)
    {
        switch (compression)
        {
            case 1 or 5 or 8 or 32946 or 32773 or CcittRleCompression or CcittGroup3Compression or CcittGroup4Compression:
                return;
            default:
                throw new ImageCodecException($"TIFF: unsupported compression {compression}");
        }
    }

    /// <summary>True for the bilevel CCITT fax schemes: Modified Huffman RLE (2), Group 3 (3) and Group 4 (4).</summary>
    private static bool IsCcitt(int compression) => compression is CcittRleCompression or CcittGroup3Compression or CcittGroup4Compression;

    /// <summary>Decodes one page's pixels; the only place strip data is read. <see cref="Dispose"/> waits for it.</summary>
    private RasterImage RenderPage(PageInfo info, CancellationToken cancellationToken)
    {
        RenderBuffers buffers = BeginRender();
        try
        {
            _source.EnsureReadable();
            return DecodePage(info, buffers, cancellationToken);
        }
        finally
        {
            EndRender(buffers);
        }
    }

    private List<long> ReadIfdChain(long offset, CancellationToken cancellationToken = default)
    {
        var offsets = new List<long>();
        var seen = new HashSet<long>();
        while (offset != 0 && seen.Add(offset)) // a repeated offset is a loop: stop there
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (offsets.Count >= _limits.MaxPages)
            {
                throw ImageCodecException.LimitExceeded($"TIFF: more than {_limits.MaxPages} pages");
            }

            if (offset + 2 > _source.Length)
            {
                throw new ImageCodecException($"TIFF: IFD offset {offset} is outside the file");
            }

            int entries = ReadUInt16(offset);
            long nextPointer = offset + 2 + (entries * 12L);
            if (nextPointer + 4 > _source.Length)
            {
                throw new ImageCodecException($"TIFF: IFD at offset {offset} is truncated");
            }

            offsets.Add(offset);
            offset = ReadUInt32(nextPointer);
        }

        if (offsets.Count == 0)
        {
            throw new ImageCodecException("TIFF: the file contains no images");
        }

        return offsets;
    }

    private Dictionary<ushort, Entry> ReadIfd(long offset)
    {
        int count = ReadUInt16(offset);
        var entries = new Dictionary<ushort, Entry>(count);
        for (int i = 0; i < count; i++)
        {
            long e = offset + 2 + (i * 12L);
            ushort tag = ReadUInt16(e);
            ushort type = ReadUInt16(e + 2);
            uint valueCount = ReadUInt32(e + 4);
            int size = TiffTags.TypeSize(type);
            if (size == 0)
            {
                continue; // unknown field type: the spec says to ignore the entry
            }

            long byteLength = (long)size * valueCount;
            long valueOffset = byteLength <= 4 ? e + 8 : ReadUInt32(e + 8);
            entries.TryAdd(tag, new Entry(type, valueCount, valueOffset, byteLength));
        }

        return entries;
    }

    private RasterImage DecodePage(PageInfo info, RenderBuffers buffers, CancellationToken cancellationToken)
    {
        PageLayout page = info.Layout;
        RasterImage image;
        if (IsDirectLayout(page))
        {
            // The stored samples already are the output pixels: decode the strips straight into the pixel buffer.
            byte[] pixels = new byte[info.PixelBytes];
            DecodePlane(info, 0, pixels, buffers, cancellationToken);
            image = new RasterImage(page.Width, page.Height, page.OutputFormat, pixels, info.DpiX, info.DpiY);
        }
        else
        {
            byte[][] planes = DecodePlanes(info, buffers, cancellationToken);
            image = new RasterImage(page.Width, page.Height, page.OutputFormat, new byte[info.PixelBytes], info.DpiX, info.DpiY);
            new PixelConverter(page, planes, info.ColorMap, image).Convert(cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();

        // The Orientation tag is exposed as a minimal EXIF profile (in the file's byte order), so that RasterImage.Orientation
        // and AutoOrient work as for JPEG and PNG; the XMP packet is read only now, so pages hold no metadata until rendered.
        return ImageIO.AttachIccProfile(image, info.IccProfile, sourceGray: page.Photometric is 0 or 1)
            .WithMetadataSharingBuffer(
                info.Orientation is { } orientation ? ExifMetadata.Create(orientation, _bigEndian) : null,
                ReadXmp(info.Xmp, buffers.Window));
    }

    /// <summary>
    /// Reads the <c>Orientation</c> tag (274) of a page, or null when it is absent, not a single integer, lies outside the
    /// file or holds a value other than 1 to 8: the tag is optional metadata, so a malformed one never fails the page.
    /// Also null when <see cref="ImageDecodeLimits.MaxExifProfileBytes"/> is below the size of the minimal EXIF profile
    /// the orientation is exposed as, so TIFF honors that budget as JPEG and PNG do.
    /// </summary>
    private ExifOrientation? ReadOrientation(Dictionary<ushort, Entry> ifd)
    {
        if (_limits.MaxExifProfileBytes < ExifMetadata.MinimalProfileLength
            || !ifd.TryGetValue(TiffTags.Orientation, out Entry entry)
            || entry.Type is not (TiffTags.TypeByte or TiffTags.TypeShort or TiffTags.TypeLong)
            || entry.Count != 1 || entry.Offset < 0 || entry.Offset + TiffTags.TypeSize(entry.Type) > _source.Length)
        {
            return null;
        }

        uint value = ReadValue(entry, 0);
        return value is >= 1 and <= 8 ? (ExifOrientation)value : null;
    }

    /// <summary>
    /// Finds the <c>XMP</c> tag (700, BYTE or UNDEFINED) of a page; null when absent, of another type, empty, outside the
    /// file or over <see cref="ImageDecodeLimits.MaxXmpProfileBytes"/> (nothing is allocated for it here).
    /// </summary>
    private Entry? FindXmp(Dictionary<ushort, Entry> ifd) =>
        ifd.TryGetValue(TiffTags.Xmp, out Entry entry)
        && entry.Type is TiffTags.TypeUndefined or TiffTags.TypeByte
        && entry.Count != 0 && entry.Count <= _limits.MaxXmpProfileBytes && entry.Count <= (uint)Array.MaxLength
        && entry.Offset >= 0 && entry.Offset + entry.ByteLength <= _source.Length
            ? entry
            : null;

    /// <summary>Reads an XMP packet located by <see cref="FindXmp"/>.</summary>
    private byte[]? ReadXmp(Entry? xmp, WindowedByteSource.Window window)
    {
        if (xmp is not { } entry)
        {
            return null;
        }

        byte[] bytes = new byte[(int)entry.ByteLength];
        _source.Read(entry.Offset, bytes, window);
        return bytes;
    }

    /// <summary>
    /// True when the decoded (and post-processed) chunky samples are byte-for-byte the output pixel rows: 8-bit RGB,
    /// 8-bit BlackIsZero gray, or 8-bit RGB with unassociated alpha as the fourth sample.
    /// </summary>
    private static bool IsDirectLayout(PageLayout page) =>
        !page.Planar && page.BitsPerSample == 8 && (page.Photometric, page.SamplesPerPixel, page.AlphaSample) switch
        {
            (2, 3, -1) => true,
            (1, 1, -1) => true,
            (2, 4, 3) => !page.PremultipliedAlpha,
            _ => false,
        };

    private byte[][] DecodePlanes(PageInfo info, RenderBuffers buffers, CancellationToken cancellationToken)
    {
        PageLayout page = info.Layout;
        int planeCount = page.Planar ? page.SamplesPerPixel : 1;
        byte[][] planes = new byte[planeCount][];
        for (int p = 0; p < planeCount; p++)
        {
            planes[p] = new byte[page.RowBytes * page.Height];
            DecodePlane(info, p, planes[p], buffers, cancellationToken);
        }

        return planes;
    }

    /// <summary>Reads and decompresses the strips of plane <paramref name="plane"/> into <paramref name="buffer"/>.</summary>
    private void DecodePlane(PageInfo info, int plane, byte[] buffer, RenderBuffers buffers, CancellationToken cancellationToken)
    {
        PageLayout page = info.Layout;
        long stripsPerPlane = ((long)page.Height + page.RowsPerStrip - 1) / page.RowsPerStrip;
        long maxEncodedStrip = MaxEncodedStripBytes;

        // Strip locations are read in batches that bypass the render's window, which is left to the strip data.
        var offsetTable = new StripTable(this, info.Offsets);
        StripTable? countTable = info.ByteCounts is { } bc ? new StripTable(this, bc) : null;
        for (int s = 0; s < stripsPerPlane; s++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long index = (plane * stripsPerPlane) + s;
            int firstRow = s * page.RowsPerStrip;
            int rows = Math.Min(page.RowsPerStrip, page.Height - firstRow);
            Span<byte> target = buffer.AsSpan((int)(firstRow * page.RowBytes), (int)(rows * page.RowBytes));
            long stripLength = countTable is { } counts ? counts.Get(index) : target.Length;
            long stripOffset = offsetTable.Get(index);
            CheckStrip(page, index, stripOffset, stripLength, target.Length, maxEncodedStrip);

            int produced;
            if (page.Compression == 1 && !page.LsbFirst)
            {
                // Uncompressed: read straight into the target rows, no intermediate copy.
                produced = (int)Math.Min(stripLength, target.Length);
                _source.Read(stripOffset, target[..produced], buffers.Window);
            }
            else
            {
                if (page.Compression == 1)
                {
                    stripLength = Math.Min(stripLength, target.Length); // bytes past the rows are never used
                }

                int length = (int)stripLength; // bounded by CheckStrip (compressed) or by the target (uncompressed)
                ReadOnlyMemory<byte> source = _source.GetBytes(stripOffset, length, ref buffers.Strip, buffers.Window);
                if (page.LsbFirst && !IsCcitt(page.Compression))
                {
                    source = CcittCoding.ReverseBits(source.Span); // the CCITT decoders do this themselves
                }

                produced = Decompress(page, source, target, buffers, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested(); // uncompressed strips have no loop that checks it
            if (produced < target.Length)
            {
                throw new ImageCodecException($"TIFF: strip {index} is truncated");
            }

            PostProcess(target, page, cancellationToken);
        }
    }

    /// <summary>Decompresses one strip into exactly <paramref name="target"/>; returns the bytes produced.</summary>
    private int Decompress(PageLayout page, ReadOnlyMemory<byte> source, Span<byte> target, RenderBuffers buffers, CancellationToken cancellationToken)
    {
        switch (page.Compression)
        {
            case 1:
                int n = Math.Min(source.Length, target.Length);
                source.Span[..n].CopyTo(target);
                return n;
            case 5:
                buffers.Lzw ??= new TiffLzw.Scratch();
                return TiffLzw.Decode(source.Span, target, buffers.Lzw, cancellationToken);
            case 8 or 32946:
                ImageIO.InflateExact(source, target, Fmt, "Deflate strip", cancellationToken);
                return target.Length;
            case 32773:
                return TiffPackBits.Decode(source.Span, target, (int)page.RowBytes, cancellationToken);
            case CcittGroup4Compression:
                return DecompressCcittGroup4(page, source.Span, target, buffers, cancellationToken);
            case CcittRleCompression or CcittGroup3Compression:
                return DecompressCcittGroup3(page, source.Span, target, buffers, cancellationToken);
            default:
                CheckCompression(page.Compression);
                throw new ImageCodecException($"TIFF: unsupported compression {page.Compression}");
        }
    }

    /// <summary>
    /// Decodes one CCITT Group 4 strip. Each strip is an independent T.6 stream. The code's white is always sample 0
    /// in TIFF (the photometric interpretation then says whether sample 0 displays white or black), hence BlackIs1;
    /// FillOrder 2 is undone bit by bit inside the decoder.
    /// </summary>
    /// <remarks>
    /// A strip that ends with a clean EOFB before all its rows is valid (TIFF 6.0 §11): the missing rows are filled
    /// with white as displayed (0 bits for WhiteIsZero, 1 bits for BlackIsZero). A strip whose data simply runs out
    /// without EOFB is reported short, so the caller rejects it as truncated.
    /// </remarks>
    private int DecompressCcittGroup4(
        PageLayout page, ReadOnlySpan<byte> source, Span<byte> target, RenderBuffers buffers, CancellationToken cancellationToken)
    {
        int rowBytes = (int)page.RowBytes;
        int stripRows = target.Length / rowBytes;
        var ccitt = new CcittGroup4Options { BlackIs1 = true, ReverseBitOrder = page.LsbFirst };
        buffers.Ccitt ??= new CcittCoding.LineBuffers();
        CcittGroup4DecodeResult result;
        try
        {
            result = CcittGroup4.DecodeRows(source, target, page.Width, stripRows, ccitt, buffers.Ccitt, cancellationToken);
        }
        catch (ImageCodecException ex)
        {
            throw new ImageCodecException($"TIFF: corrupt CCITT Group 4 strip ({ex.Message})", ex);
        }

        return FinishCcittStrip(page, target, result.Rows, result.StopReason == CcittGroup4StopReason.EndOfBlock);
    }

    /// <summary>
    /// Decodes one CCITT Group 3 strip: Modified Huffman RLE (Compression 2, byte-aligned rows without EOL codes) or
    /// T.4 (Compression 3, one- or two-dimensional per <c>T4Options</c> bit 0). Each strip is an independent stream;
    /// polarity and FillOrder are handled as for Group 4. Compression 3 requires an EOL code before every row (fill bits
    /// are accepted before it), and its two-dimensional first row must be one-dimensionally coded; Compression 2 rejects
    /// EOL codes.
    /// </summary>
    /// <remarks>
    /// A strip that ends with a clean RTC (six EOL codes) before all its rows is valid: the missing rows are filled with white as
    /// displayed. A strip whose data simply runs out is reported short, so the caller rejects it as truncated.
    /// </remarks>
    private int DecompressCcittGroup3(
        PageLayout page, ReadOnlySpan<byte> source, Span<byte> target, RenderBuffers buffers, CancellationToken cancellationToken)
    {
        int rowBytes = (int)page.RowBytes;
        int stripRows = target.Length / rowBytes;
        CcittGroup3Mode mode = page.Group3TwoDimensional ? CcittGroup3Mode.TwoDimensional : CcittGroup3Mode.OneDimensional;
        var ccitt = new CcittGroup3Options
        {
            Mode = page.Compression == CcittRleCompression ? CcittGroup3Mode.ModifiedHuffman : mode,
            BlackIs1 = true,
            ReverseBitOrder = page.LsbFirst,
            // TIFF 6.0 §11: Compression 3 rows each begin with an EOL code; Compression 2 (§10) has none.
            EndOfLine = page.Compression != CcittRleCompression,
        };

        buffers.Ccitt ??= new CcittCoding.LineBuffers();
        CcittGroup3DecodeResult result;
        try
        {
            result = CcittGroup3.DecodeRows(source, target, page.Width, stripRows, ccitt, buffers.Ccitt, cancellationToken);
        }
        catch (ImageCodecException ex) when (!ex.IsLimitExceeded)
        {
            string scheme = page.Compression == CcittRleCompression ? "CCITT Modified Huffman RLE" : "CCITT Group 3";
            throw new ImageCodecException($"TIFF: corrupt {scheme} strip ({ex.Message})", ex);
        }

        return FinishCcittStrip(page, target, result.Rows, result.StopReason == CcittGroup3StopReason.EndOfBlock);
    }

    /// <summary>
    /// After a CCITT strip decoded <paramref name="rows"/> rows: when an end-of-block marker ended it early, fills the
    /// remaining rows with white as displayed (0 bits for WhiteIsZero, 1 bits for BlackIsZero) and reports the strip
    /// complete; otherwise reports the bytes actually decoded.
    /// </summary>
    private static int FinishCcittStrip(PageLayout page, Span<byte> target, int rows, bool endOfBlock)
    {
        int rowBytes = (int)page.RowBytes;
        if (!endOfBlock)
        {
            return rows * rowBytes;
        }

        target[(rows * rowBytes)..].Fill(page.Photometric == 1 ? (byte)0xFF : (byte)0);
        return target.Length;
    }

    /// <summary>Normalises 16-bit samples to big-endian and undoes horizontal differencing.</summary>
    private void PostProcess(Span<byte> strip, PageLayout page, CancellationToken cancellationToken)
    {
        if (page.BitsPerSample == 16 && !_bigEndian)
        {
            for (int i = 0; i + 1 < strip.Length; i += 2)
            {
                (strip[i], strip[i + 1]) = (strip[i + 1], strip[i]);
            }
        }

        if (page.Predictor != 2)
        {
            return;
        }

        int stride = page.SamplesPerPlanePixel;
        int rowBytes = (int)page.RowBytes;
        for (int rowStart = 0; rowStart < strip.Length; rowStart += rowBytes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Span<byte> row = strip.Slice(rowStart, rowBytes);
            if (page.BitsPerSample == 8)
            {
                for (int i = stride; i < row.Length; i++)
                {
                    row[i] += row[i - stride];
                }
            }
            else
            {
                for (int i = stride * 2; i + 1 < row.Length; i += 2)
                {
                    int value = BinaryPrimitives.ReadUInt16BigEndian(row[i..]) + BinaryPrimitives.ReadUInt16BigEndian(row[(i - (stride * 2))..]);
                    BinaryPrimitives.WriteUInt16BigEndian(row[i..], (ushort)value);
                }
            }
        }
    }

    private (double X, double Y) ReadResolution(Dictionary<ushort, Entry> ifd)
    {
        double? x = GetRational(ifd, TiffTags.XResolution);
        double? y = GetRational(ifd, TiffTags.YResolution);
        uint unit = GetScalar(ifd, TiffTags.ResolutionUnit, 2);
        x ??= y;
        y ??= x;
        if (x is not { } rx || y is not { } ry || unit is not (2 or 3))
        {
            return (72.0, 72.0);
        }

        double scale = unit == 3 ? 2.54 : 1.0; // 3 = centimetres
        return (ImageIO.SanitizeDpi(rx * scale), ImageIO.SanitizeDpi(ry * scale));
    }

    /// <summary>
    /// Reads the <c>InterColorProfile</c> tag (34675, UNDEFINED or BYTE). The profile is optional metadata: a tag of
    /// another type, one lying outside the file, one over <see cref="ImageDecodeLimits.MaxIccProfileBytes"/>, or one
    /// that would take the distinct profiles of the document over <see cref="ImageDecodeLimits.MaxTotalIccProfileBytes"/>
    /// is ignored (nothing is allocated for it). Pages pointing at the same payload share one copy, charged once.
    /// </summary>
    private byte[]? ReadIccProfile(Dictionary<ushort, Entry> ifd)
    {
        if (!ifd.TryGetValue(TiffTags.InterColorProfile, out Entry entry)
            || entry.Type is not (TiffTags.TypeUndefined or TiffTags.TypeByte)
            || entry.Count == 0 || entry.Count > _limits.MaxIccProfileBytes
            || entry.Offset < 0 || entry.Offset + entry.ByteLength > _source.Length)
        {
            return null;
        }

        (long, uint) key = (entry.Offset, entry.Count);
        if (_iccProfiles.TryGetValue(key, out byte[]? cached))
        {
            return cached;
        }

        byte[]? profile = null;
        if (_iccBytes + entry.ByteLength <= _limits.MaxTotalIccProfileBytes)
        {
            byte[] bytes = new byte[(int)entry.ByteLength];
            _source.Read(entry.Offset, bytes);
            if (Color.IccProfile.IsStructurallyValid(bytes, out _))
            {
                profile = bytes;
                _iccBytes += profile.Length;
            }
        }

        _iccProfiles[key] = profile;
        return profile;
    }

    private ushort[] ReadColorMap(Dictionary<ushort, Entry> ifd, int bitsPerSample)
    {
        int count = 3 << bitsPerSample;
        Entry entry = GetArray(ifd, TiffTags.ColorMap, count) ?? throw new ImageCodecException("TIFF: palette image without a ColorMap");
        ushort[] map = new ushort[count];
        for (int i = 0; i < count; i++)
        {
            map[i] = (ushort)ReadValue(entry, i);
        }

        return map;
    }

    /// <summary>Reads a single-valued integer field (BYTE, SHORT or LONG), or <paramref name="defaultValue"/> when absent.</summary>
    /// <exception cref="ImageCodecException">The field has a non-integer type, does not hold exactly one value, or lies outside the file.</exception>
    internal uint GetScalar(Dictionary<ushort, Entry> ifd, ushort tag, uint defaultValue)
    {
        if (!ifd.TryGetValue(tag, out Entry entry))
        {
            return defaultValue;
        }

        CheckIntegerEntry(tag, entry);
        if (entry.Count != 1)
        {
            throw new ImageCodecException($"TIFF: tag {tag} must hold exactly one value but holds {entry.Count}");
        }

        return ReadValue(entry, 0);
    }

    /// <summary>
    /// Returns an integer array field after checking that it holds exactly <paramref name="expectedCount"/> values
    /// and lies inside the file (nothing is allocated); null when absent. Values are read with <see cref="ReadValue"/>.
    /// </summary>
    internal Entry? GetArray(Dictionary<ushort, Entry> ifd, ushort tag, long expectedCount)
    {
        if (!ifd.TryGetValue(tag, out Entry entry))
        {
            return null;
        }

        CheckIntegerEntry(tag, entry);
        if (entry.Count != expectedCount)
        {
            throw new ImageCodecException($"TIFF: tag {tag} must hold {expectedCount} values but holds {entry.Count}");
        }

        return entry;
    }

    /// <summary>Reads value <paramref name="index"/> of an integer field already checked by <see cref="CheckIntegerEntry"/>.</summary>
    internal uint ReadValue(Entry entry, long index)
    {
        long pos = entry.Offset + (index * TiffTags.TypeSize(entry.Type));
        return entry.Type switch
        {
            TiffTags.TypeByte => ReadByte(pos),
            TiffTags.TypeShort => ReadUInt16(pos),
            _ => ReadUInt32(pos),
        };
    }

    private void CheckIntegerEntry(ushort tag, Entry entry)
    {
        if (entry.Type is not (TiffTags.TypeByte or TiffTags.TypeShort or TiffTags.TypeLong))
        {
            throw new ImageCodecException($"TIFF: tag {tag} has unexpected field type {entry.Type}");
        }

        CheckEntryBounds(tag, entry);
    }

    private double? GetRational(Dictionary<ushort, Entry> ifd, ushort tag)
    {
        if (!ifd.TryGetValue(tag, out Entry entry) || entry.Count == 0)
        {
            return null;
        }

        double value;
        if (entry.Type == TiffTags.TypeRational)
        {
            CheckEntryBounds(tag, entry);
            uint numerator = ReadUInt32(entry.Offset);
            uint denominator = ReadUInt32(entry.Offset + 4);
            if (denominator == 0)
            {
                return null;
            }

            value = (double)numerator / denominator;
        }
        else
        {
            CheckIntegerEntry(tag, entry);
            value = ReadValue(entry, 0);
        }

        // Ignore nonsensical resolutions rather than failing the whole page.
        return value is > 0 and < 1_000_000 ? value : null;
    }

    private void CheckEntryBounds(ushort tag, Entry entry)
    {
        if (entry.Offset + entry.ByteLength > _source.Length)
        {
            throw new ImageCodecException($"TIFF: the value of tag {tag} lies outside the file");
        }
    }

    private byte ReadByte(long pos)
    {
        Span<byte> buffer = stackalloc byte[1];
        _source.Read(pos, buffer);
        return buffer[0];
    }

    private ushort ReadUInt16(long pos)
    {
        Span<byte> buffer = stackalloc byte[2];
        _source.Read(pos, buffer);
        return _bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(buffer) : BinaryPrimitives.ReadUInt16LittleEndian(buffer);
    }

    private uint ReadUInt32(long pos)
    {
        Span<byte> buffer = stackalloc byte[4];
        _source.Read(pos, buffer);
        return _bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(buffer) : BinaryPrimitives.ReadUInt32LittleEndian(buffer);
    }

    /// <summary>
    /// Sequential access to a strip table (<c>StripOffsets</c> or <c>StripByteCounts</c>): values are read in batches
    /// of up to <see cref="BatchValues"/> with <see cref="TiffByteSource.ReadUncached"/>, so walking the table costs one
    /// read per batch and never evicts a window (which the strip data or the other table is using).
    /// </summary>
    private sealed class StripTable(TiffDecoder decoder, Entry entry)
    {
        internal const int BatchValues = 1024;

        private readonly int _valueSize = TiffTags.TypeSize(entry.Type);
        private byte[]? _bytes;
        private long _start;
        private int _count;

        public uint Get(long index)
        {
            if (_bytes is null || index < _start || index >= _start + _count)
            {
                Fill(index);
            }

            ReadOnlySpan<byte> value = _bytes.AsSpan((int)(index - _start) * _valueSize, _valueSize);
            return _valueSize switch
            {
                1 => value[0],
                2 => decoder._bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(value) : BinaryPrimitives.ReadUInt16LittleEndian(value),
                _ => decoder._bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(value) : BinaryPrimitives.ReadUInt32LittleEndian(value),
            };
        }

        [System.Diagnostics.CodeAnalysis.MemberNotNull(nameof(_bytes))]
        private void Fill(long index)
        {
            if (index < 0 || index >= entry.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }

            _bytes ??= new byte[BatchValues * 4];
            int count = (int)Math.Min(BatchValues, entry.Count - index);
            _count = 0; // invalid until the read succeeds
            decoder._source.ReadUncached(entry.Offset + (index * _valueSize), _bytes.AsSpan(0, count * _valueSize));
            _start = index;
            _count = count;
        }
    }

    /// <summary>One IFD entry: field type, value count and the absolute offset of the value bytes.</summary>
    internal readonly record struct Entry(ushort Type, uint Count, long Offset, long ByteLength);

    /// <summary>A validated page, ready to be decoded on demand.</summary>
    /// <param name="Layout">The page's image structure.</param>
    /// <param name="Offsets">The <c>StripOffsets</c> field (bounds already checked for every strip).</param>
    /// <param name="ByteCounts">The <c>StripByteCounts</c> field, or null for an uncompressed image without one.</param>
    /// <param name="ColorMap">The palette of a palette image, or null.</param>
    /// <param name="DpiX">Horizontal resolution.</param>
    /// <param name="DpiY">Vertical resolution.</param>
    /// <param name="IccProfile">The embedded ICC profile, or null.</param>
    /// <param name="PixelBytes">The size of the output pixel buffer (already charged against the budgets).</param>
    private sealed record PageInfo(
        PageLayout Layout, Entry Offsets, Entry? ByteCounts, ushort[]? ColorMap, double DpiX, double DpiY, byte[]? IccProfile, int PixelBytes)
    {
        /// <summary>The <c>Orientation</c> tag, or null when absent or invalid.</summary>
        public ExifOrientation? Orientation { get; init; }

        /// <summary>The location of the XMP packet (read when the page is rendered), or null.</summary>
        public Entry? Xmp { get; init; }
    }

    /// <summary>The image structure described by one IFD.</summary>
    private sealed class PageLayout
    {
        public int Width { get; private init; }
        public int Height { get; private init; }
        public int SamplesPerPixel { get; private init; }
        public int BitsPerSample { get; private init; }
        public int Compression { get; private init; }
        public int Photometric { get; private init; }
        public bool Planar { get; private init; }

        /// <summary>Compression 3 with <c>T4Options</c> bit 0 set: rows are coded one- or two-dimensionally (T.4 2D).</summary>
        public bool Group3TwoDimensional { get; private init; }

        /// <summary>FillOrder 2: the bits of every stored byte are in reverse (LSB-first) order.</summary>
        public bool LsbFirst { get; private init; }
        public int Predictor { get; private init; }
        public int RowsPerStrip { get; private init; }

        /// <summary>Index of the alpha sample within a pixel, or -1 when there is none.</summary>
        public int AlphaSample { get; private init; } = -1;
        public bool PremultipliedAlpha { get; private init; }
        public bool HasAlpha => AlphaSample >= 0;

        /// <summary>Samples per pixel within one plane: all of them when chunky, one when planar.</summary>
        public int SamplesPerPlanePixel => Planar ? 1 : SamplesPerPixel;

        public long RowBytes => (((long)Width * SamplesPerPlanePixel * BitsPerSample) + 7) / 8;

        public PixelFormat OutputFormat => (Photometric, HasAlpha, BitsPerSample) switch
        {
            (3, _, _) => PixelFormat.Rgb24,
            (_, true, _) => PixelFormat.Rgba32,
            (2, false, _) => PixelFormat.Rgb24,
            (_, false, 1) => PixelFormat.Mono1,
            _ => PixelFormat.Gray8,
        };

        public static PageLayout Read(TiffDecoder decoder, Dictionary<ushort, Entry> ifd)
        {
            uint width = decoder.GetScalar(ifd, TiffTags.ImageWidth, 0);
            uint height = decoder.GetScalar(ifd, TiffTags.ImageLength, 0);
            ImageIO.CheckDimensions(width, height, decoder._limits, Fmt);

            uint samples = decoder.GetScalar(ifd, TiffTags.SamplesPerPixel, 1);
            if (samples is 0 or > 16)
            {
                throw new ImageCodecException($"TIFF: unsupported SamplesPerPixel {samples}");
            }

            uint bitsPerSample = ReadBitsPerSample(decoder, ifd, samples);

            uint photometric = decoder.GetScalar(ifd, TiffTags.PhotometricInterpretation, samples >= 3 ? 2u : 1u);
            if (photometric > 3)
            {
                throw new ImageCodecException($"TIFF: unsupported PhotometricInterpretation {photometric}");
            }

            int colorSamples = photometric == 2 ? 3 : 1;
            if (samples < colorSamples || (photometric == 3 && bitsPerSample > 8))
            {
                throw new ImageCodecException("TIFF: SamplesPerPixel or BitsPerSample does not fit the photometric interpretation");
            }

            uint predictor = decoder.GetScalar(ifd, TiffTags.Predictor, 1);
            if (predictor is not (1 or 2) || (predictor == 2 && bitsPerSample < 8))
            {
                throw new ImageCodecException($"TIFF: unsupported Predictor {predictor} for {bitsPerSample}-bit samples");
            }

            uint fillOrder = decoder.GetScalar(ifd, TiffTags.FillOrder, 1);
            if (fillOrder is not (1 or 2))
            {
                throw new ImageCodecException($"TIFF: invalid FillOrder {fillOrder}");
            }

            uint compression = decoder.GetScalar(ifd, TiffTags.Compression, 1);
            bool group3TwoDimensional = false;
            if (compression <= int.MaxValue && IsCcitt((int)compression))
            {
                group3TwoDimensional = CheckCcittLayout(decoder, ifd, (int)compression, samples, bitsPerSample, photometric);
            }

            uint planar = decoder.GetScalar(ifd, TiffTags.PlanarConfiguration, 1);
            if (planar is not (1 or 2))
            {
                throw new ImageCodecException($"TIFF: invalid PlanarConfiguration {planar}");
            }

            uint rowsPerStrip = decoder.GetScalar(ifd, TiffTags.RowsPerStrip, uint.MaxValue);
            if (rowsPerStrip == 0)
            {
                throw new ImageCodecException("TIFF: RowsPerStrip must not be 0");
            }

            (int alphaSample, bool premultiplied) = FindAlpha(decoder, ifd, samples, colorSamples, photometric);

            return new PageLayout
            {
                Width = (int)width,
                Height = (int)height,
                SamplesPerPixel = (int)samples,
                BitsPerSample = (int)bitsPerSample,
                Compression = (int)compression,
                Group3TwoDimensional = group3TwoDimensional,
                Photometric = (int)photometric,
                LsbFirst = fillOrder == 2,
                Planar = planar == 2 && samples > 1,
                Predictor = (int)predictor,
                RowsPerStrip = rowsPerStrip > height ? (int)height : (int)rowsPerStrip,
                AlphaSample = alphaSample,
                PremultipliedAlpha = premultiplied,
            };
        }

        /// <summary>
        /// The CCITT schemes code bilevel images only: one 1-bit sample, WhiteIsZero or BlackIsZero, and no
        /// uncompressed mode (bit 1 of <c>T4Options</c> for Group 3, of <c>T6Options</c> for Group 4). Returns
        /// <c>T4Options</c> bit 0 for Group 3 (two-dimensional coding); bit 2 (fill bits before EOL) needs no setting,
        /// as the decoder always accepts fill bits.
        /// </summary>
        private static bool CheckCcittLayout(
            TiffDecoder decoder, Dictionary<ushort, Entry> ifd, int compression, uint samples, uint bitsPerSample, uint photometric)
        {
            string scheme = compression switch
            {
                CcittRleCompression => "CCITT Modified Huffman RLE",
                CcittGroup3Compression => "CCITT Group 3",
                _ => "CCITT Group 4",
            };

            if (samples != 1 || bitsPerSample != 1 || photometric > 1)
            {
                throw new ImageCodecException(
                    $"TIFF: {scheme} needs a 1-bit WhiteIsZero or BlackIsZero image, found {samples} sample(s) of {bitsPerSample} bit(s), photometric {photometric}");
            }

            if (compression == CcittGroup3Compression)
            {
                uint t4Options = decoder.GetScalar(ifd, TiffTags.T4Options, 0);
                if ((t4Options & 2) != 0)
                {
                    throw new ImageCodecException("TIFF: CCITT Group 3 uncompressed mode (T4Options bit 1) is not supported");
                }

                return (t4Options & 1) != 0;
            }

            if (compression == CcittGroup4Compression && (decoder.GetScalar(ifd, TiffTags.T6Options, 0) & 2) != 0)
            {
                throw new ImageCodecException("TIFF: CCITT Group 4 uncompressed mode (T6Options bit 1) is not supported");
            }

            return false;
        }

        /// <summary>BitsPerSample holds one value per sample; all must be equal and 1, 2, 4, 8 or 16.</summary>
        private static uint ReadBitsPerSample(TiffDecoder decoder, Dictionary<ushort, Entry> ifd, uint samples)
        {
            if (decoder.GetArray(ifd, TiffTags.BitsPerSample, samples) is not { } bits)
            {
                return 1;
            }

            uint bitsPerSample = decoder.ReadValue(bits, 0);
            for (int i = 1; i < samples; i++)
            {
                if (decoder.ReadValue(bits, i) != bitsPerSample)
                {
                    bitsPerSample = 0;
                    break;
                }
            }

            if (bitsPerSample is not (1 or 2 or 4 or 8 or 16))
            {
                throw new ImageCodecException("TIFF: BitsPerSample must be 1, 2, 4, 8 or 16 and equal for all samples");
            }

            return bitsPerSample;
        }

        /// <summary>
        /// Finds the first associated (1) or unassociated (2) alpha sample among the extra samples, skipping any
        /// unspecified (0) ones before it; returns its index within the pixel, or -1.
        /// </summary>
        private static (int Index, bool Premultiplied) FindAlpha(
            TiffDecoder decoder, Dictionary<ushort, Entry> ifd, uint samples, int colorSamples, uint photometric)
        {
            long extraCount = samples - colorSamples;
            if (decoder.GetArray(ifd, TiffTags.ExtraSamples, extraCount) is not { } extra || photometric == 3)
            {
                return (-1, false);
            }

            for (int i = 0; i < extraCount; i++)
            {
                uint kind = decoder.ReadValue(extra, i);
                if (kind is 1 or 2)
                {
                    return (colorSamples + i, kind == 1);
                }
            }

            return (-1, false);
        }
    }

    /// <summary>Converts decoded sample planes into the output pixel format.</summary>
    private sealed class PixelConverter(PageLayout page, byte[][] planes, ushort[]? colorMap, RasterImage image)
    {
        private readonly int _bits = page.BitsPerSample;
        private readonly int _max = (1 << page.BitsPerSample) - 1;

        /// <summary>Converts row <c>y</c> of the planes into <paramref name="output"/>, which starts out zeroed.</summary>
        private delegate void RowConverter(int y, Span<byte> output);

        public void Convert(CancellationToken cancellationToken)
        {
            RowConverter convertRow = SelectRowConverter();
            for (int y = 0; y < page.Height; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                convertRow(y, image.GetRowSpan(y));
            }
        }

        /// <summary>
        /// Picks a whole-row conversion for the layouts scanners and image tools write; anything else (extra samples
        /// next to gray, alpha on gray, premultiplied alpha, packed palette or RGB samples) is converted pixel by pixel.
        /// </summary>
        private RowConverter SelectRowConverter()
        {
            if (page.SamplesPerPixel == 1)
            {
                return (page.Photometric, _bits) switch
                {
                    (0 or 1, 1) => ConvertBilevelRow,
                    (0, 8) => ConvertWhiteIsZeroGray8Row, // BlackIsZero is a direct layout: it needs no conversion
                    (0 or 1, 2 or 4) => ConvertPackedGrayRow,
                    (0 or 1, 16) => ConvertGray16Row,
                    (3, 8) => ConvertPalette8Row,
                    _ => ConvertRowByPixel,
                };
            }

            return page.Photometric == 2 && _bits is 8 or 16 && !page.PremultipliedAlpha ? ConvertRgbRow : ConvertRowByPixel;
        }

        private void ConvertBilevelRow(int y, Span<byte> output)
        {
            ReadOnlySpan<byte> row = PlaneRow(0, y);
            if (page.Photometric == 0)
            {
                RasterSimd.InvertAllBytes(row, output);
            }
            else
            {
                row.CopyTo(output);
            }

            // The padding bits after the last pixel may hold anything in the file; in the output they are 0.
            int usedBits = page.Width & 7;
            if (usedBits != 0)
            {
                output[^1] &= (byte)(0xFF00 >> usedBits);
            }
        }

        private void ConvertWhiteIsZeroGray8Row(int y, Span<byte> output) => RasterSimd.InvertAllBytes(PlaneRow(0, y), output);

        private void ConvertPackedGrayRow(int y, Span<byte> output)
        {
            ReadOnlySpan<byte> row = PlaneRow(0, y);
            int scale = 255 / _max; // exact for 2 and 4 bits
            int invert = page.Photometric == 0 ? 0xFF : 0;
            for (int x = 0; x < output.Length; x++)
            {
                output[x] = (byte)((SampleReader.Read(row, x, _bits) * scale) ^ invert);
            }
        }

        /// <summary>Keeps the high byte of each sample, which comes first (<see cref="PostProcess"/> made them big-endian).</summary>
        private void ConvertGray16Row(int y, Span<byte> output)
        {
            ReadOnlySpan<byte> row = PlaneRow(0, y);
            int invert = page.Photometric == 0 ? 0xFF : 0;
            for (int x = 0; x < output.Length; x++)
            {
                output[x] = (byte)(row[x * 2] ^ invert);
            }
        }

        private void ConvertPalette8Row(int y, Span<byte> output)
        {
            ReadOnlySpan<byte> row = PlaneRow(0, y);
            ReadOnlySpan<ushort> red = colorMap.AsSpan(0, 256);
            ReadOnlySpan<ushort> green = colorMap.AsSpan(256, 256);
            ReadOnlySpan<ushort> blue = colorMap.AsSpan(512, 256);
            for (int x = 0; x < row.Length; x++)
            {
                int index = row[x];
                int d = x * 3;
                output[d] = (byte)(red[index] >> 8);
                output[d + 1] = (byte)(green[index] >> 8);
                output[d + 2] = (byte)(blue[index] >> 8);
            }
        }

        /// <summary>
        /// Copies 8-bit samples, or the high bytes of big-endian 16-bit samples, one output channel at a time; chunky
        /// and planar rows differ only in where a channel starts and how far apart its samples are.
        /// </summary>
        private void ConvertRgbRow(int y, Span<byte> output)
        {
            int channels = page.HasAlpha ? 4 : 3;
            int sampleBytes = _bits / 8;
            int step = page.SamplesPerPlanePixel * sampleBytes;
            for (int channel = 0; channel < channels; channel++)
            {
                int sample = channel == 3 ? page.AlphaSample : channel;
                ReadOnlySpan<byte> source = page.Planar ? PlaneRow(sample, y) : PlaneRow(0, y)[(sample * sampleBytes)..];
                int from = 0;
                for (int to = channel; to < output.Length; to += channels)
                {
                    output[to] = source[from];
                    from += step;
                }
            }
        }

        private ReadOnlySpan<byte> PlaneRow(int plane, int y)
        {
            int rowBytes = (int)page.RowBytes;
            return planes[plane].AsSpan(y * rowBytes, rowBytes);
        }

        private void ConvertRowByPixel(int y, Span<byte> output)
        {
            for (int x = 0; x < page.Width; x++)
            {
                switch (image.Format)
                {
                    case PixelFormat.Mono1:
                        bool white = (Sample(y, x, 0) != 0) == (page.Photometric == 1);
                        if (white)
                        {
                            output[x >> 3] |= (byte)(0x80 >> (x & 7));
                        }

                        break;
                    case PixelFormat.Gray8:
                        output[x] = SampleReader.To8Bit(GraySample(y, x), _bits);
                        break;
                    default:
                        WriteColor(y, x, output);
                        break;
                }
            }
        }

        private int Sample(int y, int x, int s)
        {
            long rowStart = y * page.RowBytes;
            if (page.Planar)
            {
                return SampleReader.Read(planes[s].AsSpan((int)rowStart), x, _bits);
            }

            return SampleReader.Read(planes[0].AsSpan((int)rowStart), (x * page.SamplesPerPixel) + s, _bits);
        }

        /// <summary>The gray sample at native precision, inverted for WhiteIsZero.</summary>
        private int GraySample(int y, int x)
        {
            int value = Sample(y, x, 0);
            return page.Photometric == 0 ? _max - value : value;
        }

        private void WriteColor(int y, int x, Span<byte> output)
        {
            if (colorMap is not null)
            {
                int index = Sample(y, x, 0);
                int entries = 1 << _bits;
                output[x * 3] = (byte)(colorMap[index] >> 8);
                output[(x * 3) + 1] = (byte)(colorMap[entries + index] >> 8);
                output[(x * 3) + 2] = (byte)(colorMap[(2 * entries) + index] >> 8);
                return;
            }

            // Samples stay at native precision (up to 16 bits) until the very end, so un-premultiplying keeps
            // its accuracy for 16-bit images.
            int r;
            int g;
            int b;
            if (page.Photometric == 2)
            {
                r = Sample(y, x, 0);
                g = Sample(y, x, 1);
                b = Sample(y, x, 2);
            }
            else
            {
                r = g = b = GraySample(y, x);
            }

            if (image.Format == PixelFormat.Rgb24)
            {
                output[x * 3] = SampleReader.To8Bit(r, _bits);
                output[(x * 3) + 1] = SampleReader.To8Bit(g, _bits);
                output[(x * 3) + 2] = SampleReader.To8Bit(b, _bits);
                return;
            }

            int a = Sample(y, x, page.AlphaSample);
            if (page.PremultipliedAlpha && a > 0 && a < _max)
            {
                r = Unpremultiply(r, a);
                g = Unpremultiply(g, a);
                b = Unpremultiply(b, a);
            }

            int d = x * 4;
            output[d] = SampleReader.To8Bit(r, _bits);
            output[d + 1] = SampleReader.To8Bit(g, _bits);
            output[d + 2] = SampleReader.To8Bit(b, _bits);
            output[d + 3] = SampleReader.To8Bit(a, _bits);
        }

        private int Unpremultiply(int color, int alpha) =>
            (int)Math.Min(_max, (((long)color * _max) + (alpha / 2)) / alpha);
    }
}
