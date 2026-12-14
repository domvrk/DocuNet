using System.Buffers.Binary;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Ccitt;
using DocuNet.Imaging.Internal;

namespace DocuNet.Imaging.Tiff;

/// <summary>Decodes a (multi-page) baseline TIFF held in memory.</summary>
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
/// </remarks>
internal sealed class TiffDecoder
{
    private const string Fmt = "TIFF";
    private const int CcittGroup4Compression = 4;

    private readonly byte[] _data;
    private readonly bool _bigEndian;
    private readonly ImageDecodeLimits _limits;
    private TiffLzw.Scratch? _lzwScratch;
    private CcittGroup4.LineBuffers? _ccittScratch;

    /// <summary>
    /// The ICC profiles read so far, by the <c>(offset, count)</c> of their tag 34675 payload: pages referencing the same
    /// payload share one immutable array (null when it was rejected).
    /// </summary>
    private readonly Dictionary<(long Offset, uint Count), byte[]?> _iccProfiles = [];
    private long _iccBytes;

    private TiffDecoder(byte[] data, bool bigEndian, ImageDecodeLimits limits)
    {
        _data = data;
        _bigEndian = bigEndian;
        _limits = limits;
    }

    public static Document Decode(byte[] data, DecodeOptions options, ImageDecodeLimits limits)
    {
        if (data.Length < 8 || !(data.AsSpan().StartsWith("II"u8) || data.AsSpan().StartsWith("MM"u8)))
        {
            throw new ImageCodecException("TIFF: missing byte-order mark");
        }

        var decoder = new TiffDecoder(data, data[0] == (byte)'M', limits);
        ushort magic = decoder.ReadUInt16(2);
        if (magic == 43)
        {
            throw new ImageCodecException("TIFF: BigTIFF files are not supported");
        }

        if (magic != 42)
        {
            throw new ImageCodecException($"TIFF: invalid magic number {magic}");
        }

        List<long> ifdOffsets = decoder.ReadIfdChain(decoder.ReadUInt32(4));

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
        long totalBytes = 0;
        for (int i = start; i < start + count; i++)
        {
            Dictionary<ushort, Entry> ifd = decoder.ReadIfd(ifdOffsets[i]);
            if (ifd.ContainsKey(TiffTags.TileWidth))
            {
                throw new ImageCodecException("TIFF: tiled images are not supported");
            }

            PageLayout page = PageLayout.Read(decoder, ifd);

            // Charge the page's pixel buffer against the document budget before anything is allocated or decoded.
            int pixelBytes = ImageIO.CheckPixelBuffer(page.Width, page.Height, page.OutputFormat, limits, Fmt);
            totalBytes += pixelBytes;
            if (totalBytes > limits.MaxTotalPixelBytes)
            {
                throw ImageCodecException.LimitExceeded($"TIFF: decoded pages exceed the {limits.MaxTotalPixelBytes} byte document limit");
            }

            pages.Add(DocumentPage.FromRaster(decoder.DecodePage(ifd, page, pixelBytes)));
        }

        return new Document(pages, DocumentFormat.Tiff);
    }

    private List<long> ReadIfdChain(long offset)
    {
        var offsets = new List<long>();
        var seen = new HashSet<long>();
        while (offset != 0 && seen.Add(offset)) // a repeated offset is a loop: stop there
        {
            if (offsets.Count >= _limits.MaxPages)
            {
                throw ImageCodecException.LimitExceeded($"TIFF: more than {_limits.MaxPages} pages");
            }

            if (offset + 2 > _data.Length)
            {
                throw new ImageCodecException($"TIFF: IFD offset {offset} is outside the file");
            }

            int entries = ReadUInt16((int)offset);
            long nextPointer = offset + 2 + (entries * 12L);
            if (nextPointer + 4 > _data.Length)
            {
                throw new ImageCodecException($"TIFF: IFD at offset {offset} is truncated");
            }

            offsets.Add(offset);
            offset = ReadUInt32((int)nextPointer);
        }

        if (offsets.Count == 0)
        {
            throw new ImageCodecException("TIFF: the file contains no images");
        }

        return offsets;
    }

    private Dictionary<ushort, Entry> ReadIfd(long offset)
    {
        int pos = (int)offset;
        int count = ReadUInt16(pos);
        var entries = new Dictionary<ushort, Entry>(count);
        for (int i = 0; i < count; i++)
        {
            int e = pos + 2 + (i * 12);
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

    private RasterImage DecodePage(Dictionary<ushort, Entry> ifd, PageLayout page, int pixelBytes)
    {
        ushort[]? colorMap = page.Photometric == 3 ? ReadColorMap(ifd, page.BitsPerSample) : null;
        byte[][] planes = DecodePlanes(ifd, page);
        (double dpiX, double dpiY) = ReadResolution(ifd);
        var image = new RasterImage(page.Width, page.Height, page.OutputFormat, new byte[pixelBytes], dpiX, dpiY);
        new PixelConverter(page, planes, colorMap, image).Convert();
        return ImageIO.AttachIccProfile(image, ReadIccProfile(ifd), sourceGray: page.Photometric is 0 or 1);
    }

    private byte[][] DecodePlanes(Dictionary<ushort, Entry> ifd, PageLayout page)
    {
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
        if (page.Compression == CcittGroup4Compression)
        {
            ImageIO.CheckBuffer(CcittGroup4.ScratchBytes(page.Width), _limits, Fmt, "CCITT change-position buffers");
        }

        byte[][] planes = new byte[planeCount][];
        for (int p = 0; p < planeCount; p++)
        {
            planes[p] = new byte[page.RowBytes * page.Height];
            for (int s = 0; s < stripsPerPlane; s++)
            {
                int index = (int)((p * stripsPerPlane) + s);
                int firstRow = s * page.RowsPerStrip;
                int rows = Math.Min(page.RowsPerStrip, page.Height - firstRow);
                Span<byte> target = planes[p].AsSpan((int)(firstRow * page.RowBytes), (int)(rows * page.RowBytes));
                long stripLength = byteCounts is { } bc ? ReadValue(bc, index) : target.Length;
                long stripOffset = ReadValue(offsets, index);
                if (stripOffset > _data.Length || stripLength > _data.Length - stripOffset)
                {
                    throw new ImageCodecException($"TIFF: strip {index} lies outside the file");
                }

                ReadOnlyMemory<byte> source = _data.AsMemory((int)stripOffset, (int)stripLength);
                if (page.LsbFirst && page.Compression != CcittGroup4Compression)
                {
                    ImageIO.CheckBuffer(stripLength, _limits, "TIFF", "FillOrder 2 strip");
                    source = CcittGroup4.ReverseBits(source.Span); // the CCITT decoder does this itself
                }

                if (Decompress(page, source, target) < target.Length)
                {
                    throw new ImageCodecException($"TIFF: strip {index} is truncated");
                }

                PostProcess(target, page);
            }
        }

        return planes;
    }

    /// <summary>Decompresses one strip into exactly <paramref name="target"/>; returns the bytes produced.</summary>
    private int Decompress(PageLayout page, ReadOnlyMemory<byte> source, Span<byte> target)
    {
        switch (page.Compression)
        {
            case 1:
                int n = Math.Min(source.Length, target.Length);
                source.Span[..n].CopyTo(target);
                return n;
            case 5:
                _lzwScratch ??= new TiffLzw.Scratch();
                return TiffLzw.Decode(source.Span, target, _lzwScratch);
            case 8 or 32946:
                ImageIO.InflateExact(source, target, Fmt, "Deflate strip");
                return target.Length;
            case 32773:
                return TiffPackBits.Decode(source.Span, target, (int)page.RowBytes);
            case CcittGroup4Compression:
                return DecompressCcitt(page, source.Span, target);
            case 2 or 3:
                throw new ImageCodecException($"TIFF: CCITT Group 3 compression ({page.Compression}) is not supported");
            default:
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
    private int DecompressCcitt(PageLayout page, ReadOnlySpan<byte> source, Span<byte> target)
    {
        int rowBytes = (int)page.RowBytes;
        int stripRows = target.Length / rowBytes;
        var ccitt = new CcittGroup4Options { BlackIs1 = true, ReverseBitOrder = page.LsbFirst };
        _ccittScratch ??= new CcittGroup4.LineBuffers();
        CcittGroup4DecodeResult result;
        try
        {
            result = CcittGroup4.DecodeRows(source, target, page.Width, stripRows, ccitt, _ccittScratch);
        }
        catch (ImageCodecException ex)
        {
            throw new ImageCodecException($"TIFF: corrupt CCITT Group 4 strip ({ex.Message})", ex);
        }

        if (result.StopReason != CcittGroup4StopReason.EndOfBlock)
        {
            return result.Rows * rowBytes;
        }

        target[(result.Rows * rowBytes)..].Fill(page.Photometric == 1 ? (byte)0xFF : (byte)0);
        return target.Length;
    }

    /// <summary>Normalises 16-bit samples to big-endian and undoes horizontal differencing.</summary>
    private void PostProcess(Span<byte> strip, PageLayout page)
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
            || entry.Offset < 0 || entry.Offset + entry.ByteLength > _data.Length)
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
            ReadOnlySpan<byte> bytes = _data.AsSpan((int)entry.Offset, (int)entry.ByteLength);
            if (Color.IccProfile.IsStructurallyValid(bytes, out _))
            {
                profile = bytes.ToArray();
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
        int pos = (int)(entry.Offset + (index * TiffTags.TypeSize(entry.Type)));
        return entry.Type switch
        {
            TiffTags.TypeByte => _data[pos],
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
            uint numerator = ReadUInt32((int)entry.Offset);
            uint denominator = ReadUInt32((int)entry.Offset + 4);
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
        if (entry.Offset + entry.ByteLength > _data.Length)
        {
            throw new ImageCodecException($"TIFF: the value of tag {tag} lies outside the file");
        }
    }

    private ushort ReadUInt16(int pos) => _bigEndian
        ? BinaryPrimitives.ReadUInt16BigEndian(_data.AsSpan(pos))
        : BinaryPrimitives.ReadUInt16LittleEndian(_data.AsSpan(pos));

    private uint ReadUInt32(int pos) => _bigEndian
        ? BinaryPrimitives.ReadUInt32BigEndian(_data.AsSpan(pos))
        : BinaryPrimitives.ReadUInt32LittleEndian(_data.AsSpan(pos));

    /// <summary>One IFD entry: field type, value count and the absolute offset of the value bytes.</summary>
    internal readonly record struct Entry(ushort Type, uint Count, long Offset, long ByteLength);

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
            if (compression == CcittGroup4Compression)
            {
                CheckCcittLayout(decoder, ifd, samples, bitsPerSample, photometric);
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
        /// CCITT Group 4 codes bilevel images only: one 1-bit sample, WhiteIsZero or BlackIsZero, and no
        /// uncompressed mode (T6Options bit 1).
        /// </summary>
        private static void CheckCcittLayout(TiffDecoder decoder, Dictionary<ushort, Entry> ifd, uint samples, uint bitsPerSample, uint photometric)
        {
            if (samples != 1 || bitsPerSample != 1 || photometric > 1)
            {
                throw new ImageCodecException(
                    $"TIFF: CCITT Group 4 needs a 1-bit WhiteIsZero or BlackIsZero image, found {samples} sample(s) of {bitsPerSample} bit(s), photometric {photometric}");
            }

            if ((decoder.GetScalar(ifd, TiffTags.T6Options, 0) & 2) != 0)
            {
                throw new ImageCodecException("TIFF: CCITT Group 4 uncompressed mode (T6Options bit 1) is not supported");
            }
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

        public void Convert()
        {
            for (int y = 0; y < page.Height; y++)
            {
                Span<byte> output = image.GetRowSpan(y);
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
