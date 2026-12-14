using System.Buffers.Binary;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Ccitt;
using DocuNet.Imaging.Internal;

namespace DocuNet.Imaging.Tiff;

/// <summary>Writes every page of a document into one little-endian, strip-based, multi-page TIFF.</summary>
/// <remarks>
/// Pages are written one after another as <c>[strip data][out-of-line tag values][IFD]</c>; each IFD's
/// next-IFD pointer is patched to the following page's IFD and the last one is 0. All IFDs and values start
/// on word (even) boundaries and IFD entries are sorted by tag, as TIFF 6.0 requires.
/// <para>
/// A seekable output is written directly (offsets are relative to its starting position, and IFD pointers are
/// patched in place); only a non-seekable output is staged in memory. Either way every write is checked
/// against the 4 GiB offset range of classic TIFF <em>before</em> it happens.
/// </para>
/// </remarks>
internal sealed class TiffEncoder
{
    private const int TargetStripBytes = 64 * 1024;

    private readonly Stream _out;
    private readonly long _origin;
    private readonly TiffCompression _compression;

    private TiffEncoder(Stream output, long origin, TiffCompression compression)
    {
        _out = output;
        _origin = origin;
        _compression = compression;
    }

    /// <summary>Current offset relative to the start of the TIFF file.</summary>
    private long Position => _out.Position - _origin;

    public static void Encode(Document document, Stream output, double dpi, TiffCompression compression)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.PageCount == 0)
        {
            throw new ArgumentException("TIFF: the document has no pages to encode", nameof(document));
        }

        if (!Enum.IsDefined(compression))
        {
            throw new ArgumentOutOfRangeException(nameof(compression), compression, "Unsupported TIFF compression.");
        }

        if (output.CanSeek)
        {
            new TiffEncoder(output, output.Position, compression).WriteFile(document, dpi);
            return;
        }

        using var buffer = new MemoryStream();
        new TiffEncoder(buffer, 0, compression).WriteFile(document, dpi);
        buffer.Position = 0;
        buffer.CopyTo(output);
    }

    private void WriteFile(Document document, double dpi)
    {
        Write("II*\0"u8);
        WriteUInt32(0); // first IFD offset, patched below
        long nextPointer = 4;

        for (int i = 0; i < document.PageCount; i++)
        {
            RasterImage image = document.Pages[i].RenderToRaster(dpi);
            long ifdOffset = WritePage(image, i, document.PageCount);
            Patch(nextPointer, ifdOffset);
            nextPointer = Position - 4;
        }
    }

    /// <summary>Writes one page and returns the offset of its IFD; the buffer ends just after the IFD.</summary>
    private long WritePage(RasterImage image, int pageIndex, int pageCount)
    {
        if (_compression == TiffCompression.CcittGroup4)
        {
            return WriteCcittPage(image, pageIndex, pageCount);
        }

        (ushort samples, ushort bits, ushort photometric) = image.Format switch
        {
            PixelFormat.Rgba32 => ((ushort)4, (ushort)8, (ushort)2),
            PixelFormat.Rgb24 => ((ushort)3, (ushort)8, (ushort)2),
            PixelFormat.Gray8 => ((ushort)1, (ushort)8, (ushort)1),
            _ => ((ushort)1, (ushort)1, (ushort)1), // Mono1: BlackIsZero, so 1 = white as in RasterImage
        };

        bool usePredictor = bits == 8 && _compression is TiffCompression.Lzw or TiffCompression.Deflate;
        int stride = image.Stride;
        int rowsPerStrip = Math.Clamp(TargetStripBytes / stride, 1, image.Height);
        int stripCount = (image.Height + rowsPerStrip - 1) / rowsPerStrip;
        uint[] stripOffsets = new uint[stripCount];
        uint[] stripByteCounts = new uint[stripCount];

        for (int s = 0; s < stripCount; s++)
        {
            int firstRow = s * rowsPerStrip;
            int rows = Math.Min(rowsPerStrip, image.Height - firstRow);
            byte[] raw = image.ReadOnlyData.Slice(firstRow * stride, rows * stride).ToArray();
            if (usePredictor)
            {
                ApplyHorizontalDifferencing(raw, stride, samples);
            }

            byte[] packed = Compress(raw, stride);
            Align();
            stripOffsets[s] = CheckedOffset(Position);
            stripByteCounts[s] = (uint)packed.Length;
            Write(packed);
        }

        List<IfdEntry> entries = CommonEntries(image, samples, bits, photometric, rowsPerStrip, stripOffsets, stripByteCounts, pageIndex, pageCount);
        if (usePredictor)
        {
            entries.Add(IfdEntry.Shorts(TiffTags.Predictor, 2));
        }

        if (samples == 4)
        {
            entries.Add(IfdEntry.Shorts(TiffTags.ExtraSamples, 2)); // unassociated (straight) alpha
        }

        AddIccProfile(entries, image, grayChannels: samples == 1);
        entries.Sort((a, b) => a.Tag.CompareTo(b.Tag));
        return WriteIfd(entries);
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
    /// Writes a page as one CCITT Group 4 strip (the fax convention). Non-bilevel pages are thresholded to
    /// <c>Mono1</c> first; pages are stored WhiteIsZero, so the code's white runs are white in every viewer.
    /// </summary>
    private long WriteCcittPage(RasterImage image, int pageIndex, int pageCount)
    {
        RasterImage mono = image.Format == PixelFormat.Mono1 ? image : image.ConvertTo(PixelFormat.Mono1);
        byte[] strip = CcittGroup4.Encode(mono); // Mono1 polarity: 1 bits are white = the code's white
        Align();
        uint offset = CheckedOffset(Position);
        Write(strip);

        List<IfdEntry> entries = CommonEntries(mono, 1, 1, 0, mono.Height, [offset], [(uint)strip.Length], pageIndex, pageCount);
        entries.Add(IfdEntry.Long(TiffTags.T6Options, 0));
        AddIccProfile(entries, mono, grayChannels: true);
        entries.Sort((a, b) => a.Tag.CompareTo(b.Tag));
        return WriteIfd(entries);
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

    private long WriteIfd(List<IfdEntry> entries)
    {
        // Values over 4 bytes live outside the IFD; write them first and remember where.
        uint[] valueOffsets = new uint[entries.Count];
        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i].Value.Length > 4)
            {
                Align();
                valueOffsets[i] = CheckedOffset(Position);
                Write(entries[i].Value);
            }
        }

        Align();
        long ifdOffset = Position;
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

        WriteUInt32(0); // next IFD: patched if another page follows
        return ifdOffset;
    }

    private byte[] Compress(byte[] raw, int stride)
    {
        switch (_compression)
        {
            case TiffCompression.Lzw:
                return TiffLzw.Encode(raw);
            case TiffCompression.Deflate:
                return ImageIO.ZlibCompress(raw);
            case TiffCompression.PackBits:
                using (var packed = new MemoryStream())
                {
                    for (int offset = 0; offset < raw.Length; offset += stride)
                    {
                        TiffPackBits.EncodeRow(raw.AsSpan(offset, stride), packed);
                    }

                    return packed.ToArray();
                }

            default:
                return raw;
        }
    }

    /// <summary>TIFF predictor 2: each sample stores the difference from the same sample of the previous pixel.</summary>
    private static void ApplyHorizontalDifferencing(byte[] data, int stride, int samples)
    {
        for (int rowStart = 0; rowStart < data.Length; rowStart += stride)
        {
            for (int i = rowStart + stride - 1; i >= rowStart + samples; i--)
            {
                data[i] -= data[i - samples];
            }
        }
    }

    private void Align()
    {
        if ((Position & 1) != 0)
        {
            Write([0]);
        }
    }

    private static uint CheckedOffset(long offset) => offset <= uint.MaxValue
        ? (uint)offset
        : throw new InvalidOperationException("TIFF: the encoded file exceeds the 4 GiB limit of classic TIFF");

    /// <summary>Writes <paramref name="data"/> after checking that the file stays within classic TIFF's 32-bit offsets.</summary>
    private void Write(ReadOnlySpan<byte> data)
    {
        CheckedOffset(Position + data.Length);
        _out.Write(data);
    }

    private void Patch(long position, long value)
    {
        long end = _out.Position;
        _out.Position = _origin + position;
        WriteUInt32(CheckedOffset(value));
        _out.Position = end;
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
