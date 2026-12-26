using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Numerics;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Ccitt;
using DocuNet.Imaging.Internal;

namespace DocuNet.Imaging.Tiff;

/// <summary>Writes every page of a document into one little-endian, strip-based, multi-page TIFF.</summary>
/// <remarks>
/// <para>
/// The file is written strictly forward, so the output need not be seekable (an HTTP response or a blob upload
/// stream works as well as a file): an 8-byte header whose first-IFD offset is 8, then for every page
/// <c>[IFD][out-of-line tag values][strip data]</c>. A page's strips are compressed into memory first, so the exact
/// size of the page, and therefore every <c>StripOffsets</c> value and the next-IFD pointer (the following page's
/// IFD, or 0 after the last page) are known before its IFD is written. A page that waits to be written holds its
/// compressed strips only, not its raster. How many pages are prepared ahead is limited by <see cref="PagesAhead{T}"/>.
/// </para>
/// <para>
/// Seekable and non-seekable outputs get the same bytes; offsets are relative to the position the TIFF starts at.
/// All IFDs and values start on word (even) boundaries and IFD entries are sorted by tag, as TIFF 6.0 requires, and
/// every offset is checked against the 4 GiB range of classic TIFF <em>before</em> anything is written.
/// </para>
/// </remarks>
internal sealed class TiffEncoder
{
    private const int TargetStripBytes = 64 * 1024;

    /// <summary>
    /// The fewest strips (half a megabyte) to compress on several threads. Smaller images are quick on one, and loading the
    /// threading code could slow down the first of them in a process.
    /// </summary>
    internal const int MinParallelStrips = 8;

    /// <summary>
    /// How much uncompressed data the threads may hold together. It limits the threads only when single rows are much
    /// longer than <see cref="TargetStripBytes"/>.
    /// </summary>
    private const int MaxParallelBytes = 16 * 1024 * 1024;

    /// <summary>Size of the header; the first IFD starts right after it.</summary>
    private const uint HeaderSize = 8;

    /// <summary>
    /// The largest file classic TIFF can address: stored offsets are 32-bit, so the last byte may sit at
    /// <see cref="uint.MaxValue"/> and the file may end (exclusively) at 2^32.
    /// </summary>
    internal const long MaxFileLength = 1L << 32;

    private readonly Stream _out;
    private readonly TiffCompression _compression;

    /// <summary>
    /// The bytes laid out but not yet written to <see cref="_out"/>, in order: small fields are gathered in
    /// <see cref="_small"/>, large values and strips are queued as they are (no copy). Drained after the header and after
    /// every page, synchronously by <see cref="Encode"/> or asynchronously by <see cref="EncodeAsync"/>.
    /// </summary>
    private readonly List<ReadOnlyMemory<byte>> _pending = [];
    private readonly MemoryStream _small = new();

    /// <summary>
    /// The LZW string tables and output buffers not in use, reused by later strips. There are as many as strips were compressed
    /// at once across parallel strips and pages (see <see cref="ParallelItems"/> and <see cref="PagesAhead{T}"/>).
    /// </summary>
    private readonly ConcurrentBag<TiffLzw.EncodeScratch> _lzwScratch = [];

    /// <summary>Bytes written so far: the current offset relative to the start of the TIFF file.</summary>
    private long _position;

    private TiffEncoder(Stream output, TiffCompression compression, long startPosition = 0)
    {
        _out = output;
        _compression = compression;
        _position = startPosition;
    }

    public static void Encode(Document document, Stream output, double dpi, TiffCompression compression)
    {
        ValidateArguments(document, output, compression);

        var encoder = new TiffEncoder(output, compression);
        encoder.WriteHeader();
        encoder.Drain();
        encoder.WritePages(document, dpi);
    }

    private void WritePages(Document document, double dpi)
    {
        int pageCount = document.PageCount;
        using PagesAhead<EncodedPage> pages = EncodeAhead(document, dpi, asynchronous: false, CancellationToken.None);
        for (int i = 0; i < pageCount; i++)
        {
            WritePage(pages.GetNext(), isLastPage: i == pageCount - 1);
            Drain();
        }
    }

    /// <summary>
    /// Asynchronous counterpart of <see cref="Encode"/> producing the same bytes: the header and then each page
    /// (<c>[IFD][out-of-line values][strips]</c>) are written with
    /// <see cref="Stream.WriteAsync(ReadOnlyMemory{byte}, CancellationToken)"/> only, followed by an asynchronous flush,
    /// so async-only outputs work. Cancellation is checked while each page is rendered and compressed. A cancelled or
    /// failed encode leaves a truncated TIFF on the output.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static async ValueTask EncodeAsync(Document document, Stream output, double dpi, TiffCompression compression, CancellationToken cancellationToken)
    {
        ValidateArguments(document, output, compression);

        cancellationToken.ThrowIfCancellationRequested();
        var encoder = new TiffEncoder(output, compression);
        encoder.WriteHeader();
        await encoder.DrainAsync(cancellationToken).ConfigureAwait(false);
        int pageCount = document.PageCount;
        PagesAhead<EncodedPage> pages = encoder.EncodeAhead(document, dpi, asynchronous: true, cancellationToken);
        await using (pages.ConfigureAwait(false))
        {
            for (int i = 0; i < pageCount; i++)
            {
                encoder.WritePage(await pages.GetNextAsync().ConfigureAwait(false), isLastPage: i == pageCount - 1);
                await encoder.DrainAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void ValidateArguments(Document document, Stream output, TiffCompression compression)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(output);
        if (document.PageCount == 0)
        {
            throw new ArgumentException("TIFF: the document has no pages to encode", nameof(document));
        }

        if (!Enum.IsDefined(compression))
        {
            throw new ArgumentOutOfRangeException(nameof(compression), compression, "Unsupported TIFF compression.");
        }
    }

    /// <summary>
    /// Test hook: writes the pages (no header) as if <paramref name="startPosition"/> bytes of the TIFF preceded them,
    /// so the 4 GiB checks can be exercised without writing gigabytes. Returns the position after the last page.
    /// </summary>
    internal static long EncodePagesAt(Document document, Stream output, double dpi, TiffCompression compression, long startPosition)
    {
        var encoder = new TiffEncoder(output, compression, startPosition);
        encoder.WritePages(document, dpi);
        return encoder._position;
    }

    private void WriteHeader()
    {
        Write("II*\0"u8);
        WriteUInt32(HeaderSize); // the first IFD follows the header directly
    }

    /// <summary>Writes the pending bytes to the output synchronously.</summary>
    private void Drain()
    {
        FlushSmall();
        foreach (ReadOnlyMemory<byte> segment in _pending)
        {
            _out.Write(segment.Span);
        }

        _pending.Clear();
    }

    /// <summary>Writes the pending bytes to the output asynchronously.</summary>
    private async ValueTask DrainAsync(CancellationToken cancellationToken)
    {
        FlushSmall();
        foreach (ReadOnlyMemory<byte> segment in _pending)
        {
            await _out.WriteAsync(segment, cancellationToken).ConfigureAwait(false);
        }

        _pending.Clear();
    }

    /// <summary>Moves the gathered small fields into the pending list, keeping the order of writes.</summary>
    private void FlushSmall()
    {
        if (_small.Length > 0)
        {
            _pending.Add(_small.ToArray());
            _small.SetLength(0);
        }
    }

    /// <summary>The pages of <paramref name="document"/>, compressed and ready for <see cref="WritePage"/>.</summary>
    private PagesAhead<EncodedPage> EncodeAhead(Document document, double dpi, bool asynchronous, CancellationToken cancellationToken)
    {
        int pageCount = document.PageCount;
        return new PagesAhead<EncodedPage>(
            document.Pages,
            dpi,
            (image, pageIndex, token) =>
            {
                var strips = new List<byte[]>();
                return new EncodedPage(BuildPage(image, pageIndex, pageCount, strips, token), strips);
            },
            page => page.Strips.Sum(strip => (long)strip.Length),
            asynchronous,
            cancellationToken);
    }

    /// <summary>
    /// Compresses <paramref name="image"/> into <paramref name="strips"/> and returns its IFD entries, sorted by tag,
    /// with <c>StripOffsets</c> still zero (filled in by <see cref="WritePage"/> once the layout is known).
    /// </summary>
    private List<IfdEntry> BuildPage(RasterImage image, int pageIndex, int pageCount, List<byte[]> strips, CancellationToken cancellationToken)
    {
        if (_compression is TiffCompression.CcittGroup4 or TiffCompression.CcittGroup3 or TiffCompression.CcittRle)
        {
            return BuildCcittPage(image, pageIndex, pageCount, strips, cancellationToken);
        }

        // BGR has no TIFF photometric interpretation: swap to RGB (lossless). The file is little-endian, as are the
        // 16-bit RasterImage formats, so their rows are stored as they are.
        image = image.Format switch
        {
            PixelFormat.Bgra32 => image.ConvertTo(PixelFormat.Rgba32),
            PixelFormat.Bgr24 => image.ConvertTo(PixelFormat.Rgb24),
            _ => image,
        };

        (ushort samples, ushort bits, ushort photometric) = image.Format switch
        {
            PixelFormat.Rgba32 => ((ushort)4, (ushort)8, (ushort)2),
            PixelFormat.Rgb24 => ((ushort)3, (ushort)8, (ushort)2),
            PixelFormat.Gray8 => ((ushort)1, (ushort)8, (ushort)1),
            PixelFormat.GrayAlpha16 => ((ushort)2, (ushort)8, (ushort)1),
            PixelFormat.Rgba64 => ((ushort)4, (ushort)16, (ushort)2),
            PixelFormat.Rgb48 => ((ushort)3, (ushort)16, (ushort)2),
            PixelFormat.Gray16 => ((ushort)1, (ushort)16, (ushort)1),
            _ => ((ushort)1, (ushort)1, (ushort)1), // Mono1: BlackIsZero, so 1 = white as in RasterImage
        };

        bool usePredictor = bits == 8 && _compression is TiffCompression.Lzw or TiffCompression.Deflate;
        int stride = image.Stride;
        int rowsPerStrip = Math.Clamp(TargetStripBytes / stride, 1, image.Height);
        int stripCount = (image.Height + rowsPerStrip - 1) / rowsPerStrip;
        uint[] stripByteCounts = new uint[stripCount];

        byte[][] packedStrips = new byte[stripCount][];
        ParallelItems.ForEach(stripCount, MaxWorkers(stripCount, rowsPerStrip * stride), s =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            int firstRow = s * rowsPerStrip;
            int rows = Math.Min(rowsPerStrip, image.Height - firstRow);
            ReadOnlySpan<byte> raw = image.ReadOnlyData.Slice(firstRow * stride, rows * stride);
            byte[] packed = usePredictor
                ? CompressDifferenced(raw, stride, samples, cancellationToken)
                : Compress(raw, stride, cancellationToken);
            stripByteCounts[s] = (uint)packed.Length;
            packedStrips[s] = packed;
        });
        strips.AddRange(packedStrips);

        List<IfdEntry> entries = CommonEntries(image, samples, bits, photometric, rowsPerStrip, new uint[stripCount], stripByteCounts, pageIndex, pageCount);
        if (usePredictor)
        {
            entries.Add(IfdEntry.Shorts(TiffTags.Predictor, 2));
        }

        if (image.Format.HasAlpha())
        {
            entries.Add(IfdEntry.Shorts(TiffTags.ExtraSamples, 2)); // unassociated (straight) alpha
        }

        AddIccProfile(entries, image, grayChannels: image.Format.IsGrayFamily());
        AddMetadata(entries, image);
        entries.Sort((a, b) => a.Tag.CompareTo(b.Tag));
        return entries;
    }

    /// <summary>
    /// Adds the <c>InterColorProfile</c> tag (34675) when the image's profile is valid and matches the stored channels
    /// (gray for one sample, including bilevel Group 4 pages; RGB otherwise). Callers sort the entries by tag afterwards.
    /// </summary>
    private static void AddIccProfile(List<IfdEntry> entries, RasterImage image, bool grayChannels)
    {
        if (ImageIO.ShouldWriteIccProfile(image, grayChannels))
        {
            entries.Add(IfdEntry.Undefined(TiffTags.InterColorProfile, image.IccProfile.ToArray()));
        }
    }

    /// <summary>
    /// Adds the <c>Orientation</c> tag (274) when the image's EXIF profile states a valid orientation (so a page that was
    /// auto-oriented or rotated is written with orientation 1), and the <c>XMP</c> tag (700, BYTE) when it carries an XMP
    /// packet. The rest of an EXIF profile is not written to TIFF. Callers sort the entries by tag afterwards.
    /// </summary>
    private static void AddMetadata(List<IfdEntry> entries, RasterImage image)
    {
        if (image.Orientation is { } orientation)
        {
            entries.Add(IfdEntry.Shorts(TiffTags.Orientation, (ushort)orientation));
        }

        if (image.HasXmpProfile)
        {
            entries.Add(IfdEntry.Bytes(TiffTags.Xmp, image.XmpProfile.ToArray()));
        }
    }

    /// <summary>
    /// Builds a page as one CCITT strip (the fax convention): Group 4 (with <c>T6Options</c> 0), Group 3 one-dimensional
    /// with EOL codes and RTC (with <c>T4Options</c> 0), or Modified Huffman RLE. Non-bilevel pages are thresholded to
    /// <c>Mono1</c> first, transparent ones after compositing them over white; pages are stored WhiteIsZero, so the code's white runs are white in every viewer.
    /// </summary>
    private List<IfdEntry> BuildCcittPage(RasterImage image, int pageIndex, int pageCount, List<byte[]> strips, CancellationToken cancellationToken)
    {
        RasterImage mono = CcittCoding.ToBilevel(image, cancellationToken);

        // Mono1 polarity: 1 bits are white = the code's white.
        byte[] strip = _compression switch
        {
            TiffCompression.CcittGroup4 => CcittGroup4.EncodeRows(
                mono.ReadOnlyData, mono.Width, mono.Height, CcittGroup4Options.Default, cancellationToken),
            TiffCompression.CcittGroup3 => CcittGroup3.EncodeRows(
                mono.ReadOnlyData, mono.Width, mono.Height, new CcittGroup3Options { Mode = CcittGroup3Mode.OneDimensional }, cancellationToken),
            _ => CcittGroup3.EncodeRows(
                mono.ReadOnlyData, mono.Width, mono.Height, new CcittGroup3Options { Mode = CcittGroup3Mode.ModifiedHuffman }, cancellationToken),
        };
        strips.Add(strip);

        List<IfdEntry> entries = CommonEntries(mono, 1, 1, 0, mono.Height, [0], [(uint)strip.Length], pageIndex, pageCount);
        switch (_compression)
        {
            case TiffCompression.CcittGroup4:
                entries.Add(IfdEntry.Long(TiffTags.T6Options, 0));
                break;
            case TiffCompression.CcittGroup3:
                entries.Add(IfdEntry.Long(TiffTags.T4Options, 0));
                break;
        }

        AddIccProfile(entries, mono, grayChannels: true);
        AddMetadata(entries, mono);
        entries.Sort((a, b) => a.Tag.CompareTo(b.Tag));
        return entries;
    }

    private List<IfdEntry> CommonEntries(
        RasterImage image, ushort samples, ushort bits, ushort photometric, int rowsPerStrip,
        uint[] stripOffsets, uint[] stripByteCounts, int pageIndex, int pageCount) =>
    [
        IfdEntry.Long(TiffTags.ImageWidth, (uint)image.Width),
        IfdEntry.Long(TiffTags.ImageLength, (uint)image.Height),
        IfdEntry.Shorts(TiffTags.BitsPerSample, Enumerable.Repeat(bits, samples).ToArray()),
        IfdEntry.Shorts(TiffTags.Compression, (ushort)_compression),
        IfdEntry.Shorts(TiffTags.PhotometricInterpretation, photometric),
        IfdEntry.Longs(TiffTags.StripOffsets, stripOffsets),
        IfdEntry.Shorts(TiffTags.SamplesPerPixel, samples),
        IfdEntry.Long(TiffTags.RowsPerStrip, (uint)rowsPerStrip),
        IfdEntry.Longs(TiffTags.StripByteCounts, stripByteCounts),
        IfdEntry.Rational(TiffTags.XResolution, image.DpiX),
        IfdEntry.Rational(TiffTags.YResolution, image.DpiY),
        IfdEntry.Shorts(TiffTags.PlanarConfiguration, 1),
        IfdEntry.Shorts(TiffTags.ResolutionUnit, 2), // inch
        IfdEntry.Shorts(TiffTags.PageNumber, (ushort)Math.Min(pageIndex, ushort.MaxValue), (ushort)Math.Min(pageCount, ushort.MaxValue)),
    ];

    /// <summary>
    /// Lays out and writes one page as <c>[IFD][out-of-line values][strips]</c>, each part word-aligned. The layout
    /// is computed first, so that <c>StripOffsets</c> and the next-IFD pointer are exact before the first byte of the
    /// page is written, and every offset is checked against the 4 GiB limit of classic TIFF.
    /// </summary>
    private void WritePage(EncodedPage page, bool isLastPage)
    {
        (List<IfdEntry> entries, List<byte[]> strips) = page;
        long position = AlignUp(_position);
        long ifdOffset = position;
        CheckedOffset(ifdOffset);
        position += 2 + (12L * entries.Count) + 4;

        // StripOffsets has as many values as there are strips, so its size (inline or not) is already final.
        int stripOffsetsIndex = entries.FindIndex(e => e.Tag == TiffTags.StripOffsets);
        uint[] valueOffsets = new uint[entries.Count];
        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i].Value.Length > 4)
            {
                position = AlignUp(position);
                valueOffsets[i] = CheckedOffset(position);
                position += entries[i].Value.Length;
            }
        }

        uint[] stripOffsets = new uint[strips.Count];
        for (int s = 0; s < strips.Count; s++)
        {
            position = AlignUp(position);
            stripOffsets[s] = CheckedOffset(position);
            position += strips[s].Length;
        }

        CheckedEnd(position); // the end of the page (exclusive: it may be exactly 4 GiB)
        entries[stripOffsetsIndex] = IfdEntry.Longs(TiffTags.StripOffsets, stripOffsets);

        // The next page's IFD starts at the first word boundary after this page.
        uint nextIfd = isLastPage ? 0 : CheckedOffset(AlignUp(position));

        Align();
        WriteIfdTable(entries, valueOffsets, nextIfd);
        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i].Value.Length > 4)
            {
                Align();
                WriteLarge(entries[i].Value);
            }
        }

        foreach (byte[] strip in strips)
        {
            Align();
            WriteLarge(strip);
        }
    }

    private void WriteIfdTable(List<IfdEntry> entries, uint[] valueOffsets, uint nextIfd)
    {
        WriteUInt16((ushort)entries.Count);
        Span<byte> inline = stackalloc byte[4];
        for (int i = 0; i < entries.Count; i++)
        {
            IfdEntry entry = entries[i];
            WriteUInt16(entry.Tag);
            WriteUInt16(entry.Type);
            WriteUInt32(entry.Count);
            if (entry.Value.Length > 4)
            {
                WriteUInt32(valueOffsets[i]);
            }
            else
            {
                inline.Clear();
                entry.Value.CopyTo(inline);
                Write(inline);
            }
        }

        WriteUInt32(nextIfd);
    }

    /// <summary>The most threads to compress strips on: only Deflate and LZW use more than one, as the others are fast.</summary>
    internal static int MaxWorkers(TiffCompression compression, int stripCount, int stripBytes)
    {
        if (compression is not (TiffCompression.Lzw or TiffCompression.Deflate) || stripCount < MinParallelStrips)
        {
            return 1;
        }

        // ArrayPool<byte>.Shared rounds rentals up to power-of-two buckets (min 16 bytes), so budget the actual rented size.
        long rentedBytes = BitOperations.RoundUpToPowerOf2((uint)Math.Max(16, stripBytes));
        return (int)Math.Max(1, MaxParallelBytes / rentedBytes);
    }

    private int MaxWorkers(int stripCount, int stripBytes) => MaxWorkers(_compression, stripCount, stripBytes);

    /// <summary>Applies the horizontal predictor to a pooled copy of <paramref name="raw"/> and compresses that.</summary>
    private byte[] CompressDifferenced(ReadOnlySpan<byte> raw, int stride, int samples, CancellationToken cancellationToken)
    {
        byte[] rented = ArrayPool<byte>.Shared.Rent(raw.Length);
        try
        {
            Span<byte> differenced = rented.AsSpan(0, raw.Length); // the rented array may be longer
            raw.CopyTo(differenced);
            ApplyHorizontalDifferencing(differenced, stride, samples);
            return Compress(differenced, stride, cancellationToken);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>Compresses one strip. The result is always a new array: it is queued until the page is written.</summary>
    private byte[] Compress(ReadOnlySpan<byte> raw, int stride, CancellationToken cancellationToken)
    {
        switch (_compression)
        {
            case TiffCompression.Lzw:
                TiffLzw.EncodeScratch scratch = _lzwScratch.TryTake(out TiffLzw.EncodeScratch? free) ? free : new TiffLzw.EncodeScratch();
                try
                {
                    return TiffLzw.Encode(raw, scratch);
                }
                finally
                {
                    _lzwScratch.Add(scratch);
                }
            case TiffCompression.Deflate:
                return ImageIO.ZlibCompress(raw, cancellationToken);
            case TiffCompression.PackBits:
                using (var packed = new MemoryStream())
                {
                    for (int offset = 0; offset < raw.Length; offset += stride)
                    {
                        TiffPackBits.EncodeRow(raw.Slice(offset, stride), packed);
                    }

                    return packed.ToArray();
                }

            default:
                return raw.ToArray();
        }
    }

    /// <summary>TIFF predictor 2: each sample stores the difference from the same sample of the previous pixel.</summary>
    private static void ApplyHorizontalDifferencing(Span<byte> data, int stride, int samples)
    {
        for (int rowStart = 0; rowStart < data.Length; rowStart += stride)
        {
            for (int i = rowStart + stride - 1; i >= rowStart + samples; i--)
            {
                data[i] -= data[i - samples];
            }
        }
    }

    private static long AlignUp(long offset) => offset + (offset & 1);

    private void Align()
    {
        if ((_position & 1) != 0)
        {
            Write([0]);
        }
    }

    /// <summary>An offset stored in the file: it must fit in 32 bits.</summary>
    /// <exception cref="InvalidOperationException">The offset is beyond <see cref="uint.MaxValue"/>.</exception>
    internal static uint CheckedOffset(long offset) => offset is >= 0 and <= uint.MaxValue
        ? (uint)offset
        : throw new InvalidOperationException("TIFF: the encoded file exceeds the 4 GiB limit of classic TIFF");

    /// <summary>The (exclusive) end of the data written so far: at most <see cref="MaxFileLength"/>.</summary>
    /// <exception cref="InvalidOperationException">The file would extend past 4 GiB.</exception>
    internal static long CheckedEnd(long end) => end is >= 0 and <= MaxFileLength
        ? end
        : throw new InvalidOperationException("TIFF: the encoded file exceeds the 4 GiB limit of classic TIFF");

    /// <summary>Writes <paramref name="data"/> after checking that the file stays within classic TIFF's 4 GiB range.</summary>
    private void Write(ReadOnlySpan<byte> data)
    {
        CheckedEnd(_position + data.Length);
        _small.Write(data);
        _position += data.Length;
    }

    /// <summary>Queues a large block (a strip or an out-of-line value) as it is, without copying it.</summary>
    private void WriteLarge(byte[] data)
    {
        CheckedEnd(_position + data.Length);
        FlushSmall();
        _pending.Add(data);
        _position += data.Length;
    }

    private void WriteUInt16(ushort value)
    {
        Span<byte> bytes = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, value);
        Write(bytes);
    }

    private void WriteUInt32(uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        Write(bytes);
    }

    /// <summary>A page that only lacks its place in the file (see <see cref="BuildPage"/>).</summary>
    private sealed record EncodedPage(List<IfdEntry> Entries, List<byte[]> Strips);

    /// <summary>An IFD entry with its value already serialized (little-endian).</summary>
    private sealed record IfdEntry(ushort Tag, ushort Type, uint Count, byte[] Value)
    {
        public static IfdEntry Shorts(ushort tag, params ushort[] values)
        {
            byte[] bytes = new byte[values.Length * 2];
            for (int i = 0; i < values.Length; i++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i * 2), values[i]);
            }

            return new IfdEntry(tag, TiffTags.TypeShort, (uint)values.Length, bytes);
        }

        public static IfdEntry Long(ushort tag, uint value) => Longs(tag, [value]);

        /// <summary>An UNDEFINED (opaque byte) field such as an embedded ICC profile.</summary>
        public static IfdEntry Undefined(ushort tag, byte[] bytes) => new(tag, TiffTags.TypeUndefined, (uint)bytes.Length, bytes);

        /// <summary>A BYTE field such as an XMP packet.</summary>
        public static IfdEntry Bytes(ushort tag, byte[] bytes) => new(tag, TiffTags.TypeByte, (uint)bytes.Length, bytes);

        public static IfdEntry Longs(ushort tag, uint[] values)
        {
            byte[] bytes = new byte[values.Length * 4];
            for (int i = 0; i < values.Length; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), values[i]);
            }

            return new IfdEntry(tag, TiffTags.TypeLong, (uint)values.Length, bytes);
        }

        /// <summary>A RATIONAL with denominator 100, so fractional DPIs such as 72.5 survive.</summary>
        public static IfdEntry Rational(ushort tag, double value)
        {
            byte[] bytes = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, (uint)Math.Clamp(Math.Round(value * 100), 1, uint.MaxValue));
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), 100);
            return new IfdEntry(tag, TiffTags.TypeRational, 1, bytes);
        }
    }
}
