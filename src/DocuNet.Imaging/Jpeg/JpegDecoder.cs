using System.Buffers.Binary;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Color;
using DocuNet.Imaging.Internal;

namespace DocuNet.Imaging.Jpeg;

/// <summary>Decodes baseline (SOF0), extended sequential (SOF1) and progressive (SOF2) 8-bit Huffman JPEGs.</summary>
/// <remarks>
/// <para>A JPEG file is a sequence of marker segments (<c>FF xx</c>, mostly followed by a 2-byte length):</para>
/// <code>
/// SOI  FFD8                 start of image
/// APP0 FFE0 "JFIF"          density (DPI; the EXIF resolution stands in when absent); APP14 "Adobe" tells RGB from YCbCr, and CMYK from YCCK
/// APP1 FFE1 "Exif\0\0"       EXIF profile (a TIFF structure, with the Orientation tag); or "http://ns.adobe.com/xap/1.0/\0": XMP
/// APP2 FFE2 "ICC_PROFILE"   embedded ICC profile, split over numbered chunks
/// DQT  FFDB                 quantization tables (zigzag order, 8 or 16 bit)
/// SOF0 FFC0 / SOF1 FFC1     frame: size, components with sampling factors and table ids (SOF2 FFC2: progressive)
/// DHT  FFC4                 Huffman tables
/// DRI  FFDD                 restart interval (MCUs between RSTn markers)
/// SOS  FFDA                 scan header, followed directly by entropy-coded data
/// EOI  FFD9                 end of image
/// </code>
/// <para>
/// The image is cut into MCUs (minimum coded units). With sampling factors H x V per component, an MCU covers
/// 8*Hmax x 8*Vmax pixels and holds H x V 8x8 blocks of each component, so subsampled chroma (H=V=1 next to a
/// 2x2 luma) covers twice the area per sample. Each block is Huffman-decoded (DC as a difference from the
/// previous block), dequantized, inverse-DCT'd and stored in a per-component sample plane; planes are then
/// upsampled and converted to RGB.
/// </para>
/// <para>
/// A progressive (SOF2) frame codes every block's coefficients over many scans; those scans accumulate into
/// per-component coefficient buffers, which are dequantized and inverse-DCT'd once the last scan has been read (see
/// <see cref="ProgressiveScanDecoder"/>).
/// </para>
/// <para>
/// Four-component files are CMYK, or YCCK (CMY stored as YCbCr of its complement, K as is) when an Adobe <c>APP14</c>
/// marker with a non-zero transform says so. Adobe applications store the inks of such files inverted (0 = full ink),
/// so <see cref="Decode(byte[], ImageDecodeLimits, CancellationToken)"/> takes the samples as inverted when there is an <c>APP14</c>
/// marker and as plain ink amounts when there is none, and converts to <c>Rgb24</c>. The PDF library instead takes the
/// samples as stored (<see cref="DecodeForPdf"/>), because a PDF states the inversion in its <c>/Decode</c> array.
/// </para>
/// </remarks>
internal sealed partial class JpegDecoder
{
    private const string Fmt = "JPEG";

    /// <summary>The identifier that starts an APP2 segment carrying an ICC profile chunk.</summary>
    internal static ReadOnlySpan<byte> IccChunkHeader => "ICC_PROFILE\0"u8;

    /// <summary>The identifier that starts an APP1 segment carrying an XMP packet (the standard, non-extended one).</summary>
    internal static ReadOnlySpan<byte> XmpHeader => "http://ns.adobe.com/xap/1.0/\0"u8;

    private readonly byte[] _data;
    private readonly ImageDecodeLimits _limits;
    private readonly ushort[]?[] _quantTables = new ushort[]?[4]; // zigzag order
    private readonly bool[] _quantIs16Bit = new bool[4];
    private readonly JpegHuffmanTable?[] _dcTables = new JpegHuffmanTable?[4];
    private readonly JpegHuffmanTable?[] _acTables = new JpegHuffmanTable?[4];
    private Frame? _frame;
    private int _restartInterval;
    private int _adobeTransform = -1;
    private double _dpiX = 72.0;
    private double _dpiY = 72.0;
    private bool _hasDensity;
    private bool _decodedScan;
    private readonly int? _colorTransform;
    private readonly bool _lenient;
    private readonly JpegIccChunks _icc;
    private string? _recovery;
    private bool _keepCmyk;
    private byte[]? _cmykSamples;

    /// <summary>The first APP1 EXIF profile (without its identifier) within the limits, or null.</summary>
    private byte[]? _exif;

    /// <summary>The first APP1 XMP packet within the limits, or null.</summary>
    private byte[]? _xmp;

    /// <summary>Checked every few MCUs of a scan and every row of the conversion to pixels.</summary>
    private readonly CancellationToken _cancellationToken;

    private JpegDecoder(byte[] data, ImageDecodeLimits limits, int? colorTransform, bool lenient, CancellationToken cancellationToken)
    {
        _cancellationToken = cancellationToken;
        _icc = new JpegIccChunks(limits.MaxIccProfileBytes);
        _data = data;
        _limits = limits;
        _colorTransform = colorTransform;
        _lenient = lenient;
    }

    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static RasterImage Decode(byte[] data, ImageDecodeLimits limits, CancellationToken cancellationToken = default) =>
        new JpegDecoder(data, limits, colorTransform: null, lenient: false, cancellationToken).Run();

    /// <summary>
    /// Decodes with an external color-transform hint for 3- and 4-component images (PDF <c>/DCTDecode /ColorTransform</c>):
    /// 0 keeps the samples as RGB (or CMYK), any other value converts YCbCr to RGB (or YCCK to CMYK). An Adobe
    /// <c>APP14</c> marker in the data takes precedence over the hint; without either, the component ids decide for three
    /// components (as in <see cref="Decode(byte[], ImageDecodeLimits, CancellationToken)"/>) and four components are CMYK.
    /// </summary>
    internal static RasterImage Decode(byte[] data, ImageDecodeLimits limits, int? colorTransform) =>
        new JpegDecoder(data, limits, colorTransform, lenient: false, CancellationToken.None).Run();

    /// <summary>
    /// Decodes a PDF <c>/DCTDecode</c> image like <see cref="Decode(byte[], ImageDecodeLimits, int?)"/>, with two
    /// differences. A four-component file yields its interleaved CMYK samples instead of an RGB image. And with
    /// <paramref name="lenient"/> set, damaged entropy-coded data (a truncated scan, a missing or out-of-sequence restart
    /// marker, a missing <c>EOI</c>, an invalid Huffman code) no longer fails the image: every MCU decoded before the
    /// damage is kept, the remaining blocks stay neutral gray or, in a progressive file, at the precision of the scans
    /// before it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The CMYK samples are what the <c>DCTDecode</c> filter outputs: YCCK is converted to CMYK, but no Adobe ink inversion
    /// is undone, since PDF expresses that with the image's <c>/Decode</c> array.
    /// </para>
    /// <para>
    /// Leniency covers only the entropy-coded data and a file that ends between two scans. The headers (SOF, DQT, DHT, SOS)
    /// are validated as strictly as ever, and every <see cref="ImageDecodeLimits"/> budget is enforced before anything is
    /// allocated.
    /// </para>
    /// </remarks>
    /// <param name="data">The complete JPEG file.</param>
    /// <param name="limits">Decode budgets.</param>
    /// <param name="colorTransform">The PDF <c>/ColorTransform</c>, used when the file has no Adobe marker, or null.</param>
    /// <param name="lenient">True to keep what was decoded before damaged entropy-coded data.</param>
    /// <param name="recovery">Describes what was recovered from, or null when the data was intact.</param>
    /// <param name="cancellationToken">Cancels the decoding, also in lenient mode.</param>
    internal static JpegPdfImage DecodeForPdf(
        byte[] data, ImageDecodeLimits limits, int? colorTransform, bool lenient, out string? recovery, CancellationToken cancellationToken = default)
    {
        var decoder = new JpegDecoder(data, limits, colorTransform, lenient, cancellationToken) { _keepCmyk = true };
        RasterImage? image = decoder.DecodeFile();
        recovery = decoder._recovery;
        return new JpegPdfImage(decoder._frame!.Width, decoder._frame.Height, image, decoder._cmykSamples);
    }

    private RasterImage Run() => DecodeFile()!;

    /// <summary>Decodes the file; null only when CMYK samples were asked for and kept (<see cref="_cmykSamples"/>).</summary>
    private RasterImage? DecodeFile()
    {
        ReadSegments();
        Frame frame = _frame!;
        if (!_hasDensity && _exif is not null)
        {
            ReadExifResolution(_exif, ref _dpiX, ref _dpiY);
        }

        if (frame.Progressive)
        {
            ReconstructPlanes(frame, _cancellationToken);
        }

        if (frame.Components.Length == 4)
        {
            if (_keepCmyk)
            {
                _cmykSamples = BuildCmykSamples(frame);
                return null;
            }

            // An embedded profile describes the CMYK samples, so it is never attached to the converted RGB pixels.
            return AttachMetadata(IccColorConverter.AttachSourceProfile(BuildRgbFromCmyk(frame), _icc.Assemble(), IccColorSpace.Cmyk));
        }

        return AttachMetadata(ImageIO.AttachIccProfile(BuildImage(frame), _icc.Assemble()));
    }

    /// <summary>
    /// Reads every marker segment and decodes the scans. Returns false, without reading on, only when checking a file for
    /// embedding (<see cref="TryGetEmbeddable"/>) that turns out not to qualify.
    /// </summary>
    private bool ReadSegments()
    {
        if (_data.Length < 4 || _data[0] != 0xFF || _data[1] != 0xD8)
        {
            throw new ImageCodecException("JPEG: missing SOI marker");
        }

        int pos = 2;
        bool sawEoi = false;
        while (TryFindMarker(ref pos, out byte marker))
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (marker == 0xD9)
            {
                sawEoi = true;
                break;
            }

            if (marker == 0x01)
            {
                continue; // TEM: standalone marker without a length
            }

            if (IsMisplacedStandalone(marker))
            {
                throw new ImageCodecException($"JPEG: unexpected marker FF{marker:X2} outside its allowed position");
            }

            if (!TryReadSegmentLength(pos, marker, out int length))
            {
                break; // lenient: cut off between two scans; those read so far stand
            }

            int start = pos - 2; // at the marker
            ReadOnlySpan<byte> segment = _data.AsSpan(pos + 2, length - 2);
            pos += length;
            if (ValidateOnly && !AllowsEmbedding(marker, segment))
            {
                return false;
            }

            pos = HandleSegment(marker, segment, pos);
            if (ValidateOnly)
            {
                KeepForEmbedding(marker, start..pos);
            }
        }

        if (_frame is null || !_decodedScan)
        {
            throw new ImageCodecException("JPEG: no frame or scan data found");
        }

        if (!sawEoi)
        {
            Recover("JPEG: missing EOI marker (the file is truncated)");
        }

        foreach (Component c in _frame.Components)
        {
            if (!c.Decoded)
            {
                Recover($"JPEG: component {c.Id} is declared in the frame but never decoded by a scan");
            }
        }

        return true;
    }

    /// <summary>
    /// Reads and checks the 2-byte length of the marker segment at <paramref name="pos"/>. A segment running past the end
    /// of the file is an error, except in lenient mode after a decoded scan, where it returns false.
    /// </summary>
    private bool TryReadSegmentLength(int pos, byte marker, out int length)
    {
        length = pos + 2 > _data.Length ? -1 : BinaryPrimitives.ReadUInt16BigEndian(_data.AsSpan(pos));
        if (length >= 2 && pos + length <= _data.Length)
        {
            return true;
        }

        string message = length < 0
            ? "JPEG: truncated marker segment"
            : $"JPEG: marker FF{marker:X2} has invalid length {length}";
        if (!_decodedScan || length is 0 or 1)
        {
            throw new ImageCodecException(message);
        }

        Recover(message);
        return false;
    }

    /// <summary>Strict mode: throws <paramref name="message"/>. Lenient mode: records it (the first one) and carries on.</summary>
    private void Recover(string message)
    {
        if (!_lenient)
        {
            throw new ImageCodecException(message);
        }

        _recovery ??= message;
    }

    /// <summary>Advances to the next marker (skipping fill bytes and any junk) and returns its code.</summary>
    private bool TryFindMarker(ref int pos, out byte marker)
    {
        while (pos + 1 < _data.Length)
        {
            if (_data[pos] == 0xFF && _data[pos + 1] is not (0x00 or 0xFF))
            {
                marker = _data[pos + 1];
                pos += 2;
                return true;
            }

            pos++;
        }

        marker = 0;
        return false;
    }

    /// <summary>True for SOI and RSTn, which may not appear between marker segments.</summary>
    private static bool IsMisplacedStandalone(byte marker) => marker is 0xD8 or (>= 0xD0 and <= 0xD7);

    private int HandleSegment(byte marker, ReadOnlySpan<byte> segment, int pos)
    {
        switch (marker)
        {
            case 0xC0 or 0xC1 or 0xC2:
                ReadFrame(marker, segment);
                break;
            case 0xC4:
                ReadHuffmanTables(segment);
                break;
            case 0xDB:
                ReadQuantTables(segment);
                break;
            case 0xDD:
                if (segment.Length < 2)
                {
                    throw new ImageCodecException("JPEG: DRI segment is too short");
                }

                _restartInterval = BinaryPrimitives.ReadUInt16BigEndian(segment);
                break;
            case 0xDA:
                return ReadScan(segment, pos);
            case 0xE2:
                _icc.Add(segment);
                break;
            case 0xE1:
                ReadApp1(segment);
                break;
            case 0xE0:
                _hasDensity |= ReadJfif(segment, ref _dpiX, ref _dpiY);
                break;
            case 0xEE:
                if (segment.Length >= 12 && segment.StartsWith("Adobe"u8))
                {
                    _adobeTransform = segment[11];
                }

                break;
            case >= 0xC3 and <= 0xCF when marker is not (0xC4 or 0xC8 or 0xCC):
                throw UnsupportedProcess(marker);
            default:
                break; // APPn, COM and other segments carry nothing we need
        }

        return pos;
    }

    /// <summary>Attaches the EXIF and XMP metadata read from the file to the freshly decoded (so owned) image.</summary>
    private RasterImage AttachMetadata(RasterImage image) => image.WithMetadataSharingBuffer(_exif, _xmp);

    /// <summary>
    /// Keeps the first EXIF profile and the first XMP packet carried by <c>APP1</c> segments, each when within its
    /// <see cref="ImageDecodeLimits"/> budget; other <c>APP1</c> segments (such as extended XMP) are ignored.
    /// </summary>
    private void ReadApp1(ReadOnlySpan<byte> segment)
    {
        if (TryGetExifPayload(segment, _limits.MaxExifProfileBytes, out ReadOnlySpan<byte> exif))
        {
            _exif ??= exif.ToArray();
        }
        else if (segment.StartsWith(XmpHeader))
        {
            ReadOnlySpan<byte> xmp = segment[XmpHeader.Length..];
            if (_xmp is null && !xmp.IsEmpty && xmp.Length <= _limits.MaxXmpProfileBytes)
            {
                _xmp = xmp.ToArray();
            }
        }
    }

    /// <summary>
    /// True when an <c>APP1</c> segment is an EXIF one (<c>"Exif\0\0"</c> followed by a non-empty payload of at most
    /// <paramref name="maxBytes"/> bytes); <paramref name="payload"/> is then the raw TIFF structure.
    /// </summary>
    internal static bool TryGetExifPayload(ReadOnlySpan<byte> segment, int maxBytes, out ReadOnlySpan<byte> payload)
    {
        payload = default;
        if (!segment.StartsWith(ExifMetadata.JpegIdentifier) || segment.Length == ExifMetadata.JpegIdentifier.Length
            || segment.Length - ExifMetadata.JpegIdentifier.Length > maxBytes)
        {
            return false;
        }

        payload = segment[ExifMetadata.JpegIdentifier.Length..];
        return true;
    }

    /// <summary>
    /// Reads just the embedded ICC profile of a JPEG file (its <c>APP2 "ICC_PROFILE"</c> chunks before the first scan),
    /// without decoding any image data and without changing <paramref name="jpeg"/>; null when there is none, or when it
    /// is incomplete, inconsistent or over <paramref name="maxBytes"/>.
    /// </summary>
    internal static byte[]? ReadIccProfile(ReadOnlySpan<byte> jpeg, int maxBytes)
    {
        if (jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8)
        {
            return null;
        }

        var chunks = new JpegIccChunks(maxBytes);
        int pos = 2;
        while (pos + 1 < jpeg.Length)
        {
            if (jpeg[pos] != 0xFF)
            {
                return null; // not a marker: malformed header
            }

            byte marker = jpeg[pos + 1];
            pos += 2;
            if (marker == 0xFF)
            {
                pos--; // fill byte
                continue;
            }

            if (marker is 0x01 or (>= 0xD0 and <= 0xD7))
            {
                continue; // standalone markers carry no length
            }

            if (marker is 0xDA or 0xD9 || pos + 2 > jpeg.Length)
            {
                break; // the first scan (or the end) ends the header segments
            }

            int length = (jpeg[pos] << 8) | jpeg[pos + 1];
            if (length < 2 || pos + length > jpeg.Length)
            {
                return null;
            }

            if (marker == 0xE2)
            {
                chunks.Add(jpeg.Slice(pos + 2, length - 2));
            }

            pos += length;
        }

        return chunks.Assemble();
    }

    /// <summary>
    /// The resolution of an EXIF profile, for files whose JFIF segment is missing or states no physical density (cameras
    /// write EXIF only); leaves the resolution alone when the profile has none.
    /// </summary>
    private static void ReadExifResolution(ReadOnlySpan<byte> exif, ref double dpiX, ref double dpiY)
    {
        if (ExifMetadata.TryGetResolution(exif, out double x, out double y))
        {
            dpiX = ImageIO.SanitizeDpi(x);
            dpiY = ImageIO.SanitizeDpi(y);
        }
    }

    /// <summary>
    /// Reads the density of a JFIF <c>APP0</c> segment; returns false, leaving the resolution alone, when it has none in
    /// physical units.
    /// </summary>
    internal static bool ReadJfif(ReadOnlySpan<byte> segment, ref double dpiX, ref double dpiY)
    {
        // "JFIF\0", version (2), units (1), Xdensity (2), Ydensity (2), thumbnail size (2) ...
        if (segment.Length < 12 || !segment.StartsWith("JFIF\0"u8))
        {
            return false;
        }

        byte units = segment[7];
        int densityX = BinaryPrimitives.ReadUInt16BigEndian(segment[8..]);
        int densityY = BinaryPrimitives.ReadUInt16BigEndian(segment[10..]);
        if (densityX == 0 || densityY == 0)
        {
            return false;
        }

        if (units == 1)
        {
            dpiX = densityX;
            dpiY = densityY;
            return true;
        }

        if (units == 2)
        {
            dpiX = ImageIO.SanitizeDpi(densityX * 2.54);
            dpiY = ImageIO.SanitizeDpi(densityY * 2.54);
            return true;
        }

        return false; // an aspect ratio only
    }

    private void ReadQuantTables(ReadOnlySpan<byte> segment)
    {
        while (!segment.IsEmpty)
        {
            int precision = segment[0] >> 4;
            int id = segment[0] & 15;
            int size = precision == 0 ? 64 : 128;
            if (precision > 1 || id > 3 || segment.Length < 1 + size)
            {
                throw new ImageCodecException("JPEG: invalid DQT segment");
            }

            ushort[] table = new ushort[64];
            for (int i = 0; i < 64; i++)
            {
                table[i] = precision == 0 ? segment[1 + i] : BinaryPrimitives.ReadUInt16BigEndian(segment[(1 + (i * 2))..]);
                if (table[i] == 0)
                {
                    throw new ImageCodecException("JPEG: quantization table contains a zero entry");
                }
            }

            _quantTables[id] = table;
            _quantIs16Bit[id] = precision == 1;
            segment = segment[(1 + size)..];
        }
    }

    private void ReadHuffmanTables(ReadOnlySpan<byte> segment)
    {
        while (!segment.IsEmpty)
        {
            if (segment.Length < 17)
            {
                throw new ImageCodecException("JPEG: truncated DHT segment");
            }

            int tableClass = segment[0] >> 4;
            int id = segment[0] & 15;
            ReadOnlySpan<byte> counts = segment.Slice(1, 16);
            int total = 0;
            foreach (byte count in counts)
            {
                total += count;
            }

            if (tableClass > 1 || id > 3 || total > 256 || segment.Length < 17 + total)
            {
                throw new ImageCodecException("JPEG: invalid DHT segment");
            }

            var table = new JpegHuffmanTable(counts, segment.Slice(17, total));
            if (tableClass == 0)
            {
                _dcTables[id] = table;
            }
            else
            {
                _acTables[id] = table;
            }

            segment = segment[(17 + total)..];
        }
    }

    private static ImageCodecException UnsupportedProcess(byte marker) => new(
        $"JPEG: unsupported coding process (SOF{marker - 0xC0}); only baseline, extended sequential and progressive Huffman JPEGs are supported");

    private void ReadFrame(byte marker, ReadOnlySpan<byte> segment)
    {
        if (_frame is not null)
        {
            throw new ImageCodecException("JPEG: more than one frame header");
        }

        (int width, int height, Component[] components) = ParseFrameHeader(segment, _limits);
        if (marker == 0xC2)
        {
            int outputSamples = components.Length == 4 && !_keepCmyk ? 3 : components.Length; // bytes per output pixel
            _frame = new Frame(width, height, components, baseline: false, outputSamples, _limits, neutralFill: _lenient);
            return;
        }

        _frame = new Frame(width, height, components, baseline: marker == 0xC0, progressiveOutputSamples: null, _limits, neutralFill: _lenient, allocatePlanes: !ValidateOnly);
    }

    /// <summary>
    /// Validates a SOF0, SOF1 or SOF2 segment and returns the image size and component count. Applies no
    /// <see cref="ImageDecodeLimits"/>: the size may be anything the file claims, up to 65535 x 65535.
    /// </summary>
    internal static (int Width, int Height, int Components) ValidateFrameHeader(ReadOnlySpan<byte> segment)
    {
        if (segment.Length < 6)
        {
            throw new ImageCodecException("JPEG: truncated SOF segment");
        }

        if (segment[0] != 8)
        {
            throw new ImageCodecException($"JPEG: unsupported sample precision {segment[0]} (only 8-bit is supported)");
        }

        int height = BinaryPrimitives.ReadUInt16BigEndian(segment[1..]);
        int width = BinaryPrimitives.ReadUInt16BigEndian(segment[3..]);
        int count = segment[5];
        if (height == 0)
        {
            throw new ImageCodecException("JPEG: images whose height is set by a DNL marker are not supported");
        }

        if (width == 0)
        {
            throw new ImageCodecException($"JPEG: invalid image size {width}x{height}");
        }

        if (count is not (1 or 3 or 4))
        {
            throw new ImageCodecException($"JPEG: unsupported component count {count} (expected 1, 3 or 4)");
        }

        if (segment.Length < 6 + (count * 3))
        {
            throw new ImageCodecException("JPEG: truncated SOF segment");
        }

        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> c = segment.Slice(6 + (i * 3), 3);
            int h = c[1] >> 4;
            int v = c[1] & 15;
            if (h is < 1 or > 4 || v is < 1 or > 4 || c[2] > 3)
            {
                throw new ImageCodecException("JPEG: invalid component sampling factors or quantization table id");
            }

            for (int j = 0; j < i; j++)
            {
                if (segment[6 + (j * 3)] == c[0])
                {
                    throw new ImageCodecException("JPEG: duplicate component id");
                }
            }
        }

        return (width, height, count);
    }

    /// <summary>Parses and validates a SOF0, SOF1 or SOF2 segment; allocates nothing that depends on the image size.</summary>
    private static (int Width, int Height, Component[] Components) ParseFrameHeader(ReadOnlySpan<byte> segment, ImageDecodeLimits limits)
    {
        (int width, int height, int count) = ValidateFrameHeader(segment);
        ImageIO.CheckDimensions(width, height, limits, Fmt);
        var components = new Component[count];
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> c = segment.Slice(6 + (i * 3), 3);
            components[i] = new Component(c[0], c[1] >> 4, c[1] & 15, c[2]);
        }

        return (width, height, components);
    }

    private int ReadScan(ReadOnlySpan<byte> segment, int pos)
    {
        Frame frame = _frame ?? throw new ImageCodecException("JPEG: SOS before SOF");
        int count = segment.IsEmpty ? 0 : segment[0];
        if (count is < 1 or > 4 || segment.Length < 4 + (count * 2))
        {
            throw new ImageCodecException("JPEG: invalid SOS segment");
        }

        if (frame.Progressive)
        {
            return ReadProgressiveScan(frame, segment, count, pos);
        }

        Component[] scan = ReadScanComponents(frame, segment, count, (component, _, _, dcId, acId) =>
        {
            if (component.Decoded)
            {
                throw new ImageCodecException($"JPEG: component {component.Id} is coded by more than one scan");
            }

            component.Decoded = true;
            if (dcId > 3 || acId > 3)
            {
                throw new ImageCodecException("JPEG: invalid Huffman table id in SOS");
            }

            component.Dc = _dcTables[dcId] ?? throw new ImageCodecException("JPEG: scan uses an undefined DC Huffman table");
            component.Ac = _acTables[acId] ?? throw new ImageCodecException("JPEG: scan uses an undefined AC Huffman table");
            component.AcLookup = frame.IsLarge ? component.Ac.Coefficients : null;
            component.Quant = QuantTableFor(component);
            if (frame.Baseline && _quantIs16Bit[component.QuantId])
            {
                throw new ImageCodecException("JPEG: baseline (SOF0) frames may not use 16-bit quantization tables");
            }
        }, checkMcuLimit: false);

        int spectralStart = segment[1 + (count * 2)];
        int spectralEnd = segment[2 + (count * 2)];
        if (spectralStart != 0 || spectralEnd != 63 || segment[3 + (count * 2)] != 0)
        {
            throw new ImageCodecException("JPEG: invalid spectral selection for a sequential scan");
        }

        if (count > 1 && Frame.BlocksPerMcu(scan) > 10)
        {
            throw new ImageCodecException("JPEG: an MCU may hold at most 10 blocks");
        }

        return DecodeEntropyData(frame, () => !ValidateOnly && ParallelRows.ShouldParallelize(frame.Width, frame.Height)
            ? new ParallelScanDecoder(frame, scan, _restartInterval, _data, pos, _lenient, _cancellationToken).Run()
            : new ScanDecoder(frame, scan, _restartInterval, _data, pos, ValidateOnly, _cancellationToken).Run());
    }

    /// <summary>Resolves the scan's components from the SOS segment, configures each via <paramref name="configure"/>, and optionally checks the MCU block limit.</summary>
    private static Component[] ReadScanComponents(
        Frame frame, ReadOnlySpan<byte> segment, int count, Action<Component, Component[], int, int, int> configure, bool checkMcuLimit = true)
    {
        var scan = new Component[count];
        for (int i = 0; i < count; i++)
        {
            byte id = segment[1 + (i * 2)];
            byte tables = segment[2 + (i * 2)];
            Component component = Array.Find(frame.Components, c => c.Id == id)
                ?? throw new ImageCodecException($"JPEG: scan references unknown component {id}");
            configure(component, scan, i, tables >> 4, tables & 15);
            scan[i] = component;
        }

        if (checkMcuLimit && count > 1 && Frame.BlocksPerMcu(scan) > 10)
        {
            throw new ImageCodecException("JPEG: an MCU may hold at most 10 blocks");
        }

        return scan;
    }

    /// <summary>Called before each MCU: checks for cancellation and expects a restart marker where one is due.</summary>
    private static void HandleScanRestart(
        ref JpegBitReader reader, Component[] scan, int restartInterval, int mcu, CancellationToken cancellationToken, int endOfBandRun = 0)
    {
        if (mcu % McusPerCancellationCheck == 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        if (restartInterval > 0 && mcu > 0 && mcu % restartInterval == 0)
        {
            if (endOfBandRun > 0)
            {
                throw new ImageCodecException("JPEG: an end-of-band run continues past the end of its restart interval or scan");
            }

            reader.Restart(((mcu / restartInterval) - 1) % 8);
            foreach (Component c in scan)
            {
                c.DcPredictor = 0;
            }
        }
    }

    private ushort[] QuantTableFor(Component component) =>
        _quantTables[component.QuantId] ?? throw new ImageCodecException("JPEG: component uses an undefined quantization table");

    /// <summary>
    /// Runs the entropy decoder of one scan and returns the position after it; in lenient mode, damage keeps what was
    /// decoded so far and ends the file.
    /// </summary>
    private int DecodeEntropyData(Frame frame, Func<int> decodeScan)
    {
        int end;
        try
        {
            end = decodeScan();
        }
        catch (ImageCodecException ex) when (_lenient && !ex.IsLimitExceeded)
        {
            // Not a single complete MCU: there is nothing to recover, and painting a uniform gray box over the page
            // would be worse than skipping the image.
            if (frame.CompletedMcus == 0)
            {
                throw new ImageCodecException($"{ex.Message}; no complete MCU could be decoded", ex);
            }

            // Damaged entropy data: keep the MCUs (and, in a progressive file, the earlier scans) decoded so far and
            // stop reading the file, since the position of any later marker is unknown.
            Recover($"{ex.Message}; the image was decoded up to the damage");
            end = _data.Length;
        }

        _decodedScan = true;
        return end;
    }

    private RasterImage BuildImage(Frame frame)
    {
        int width = frame.Width;
        int height = frame.Height;
        Component[] comps = frame.Components;

        if (comps.Length == 1)
        {
            byte[] gray = new byte[ImageIO.CheckPixelBuffer(width, height, PixelFormat.Gray8, _limits, Fmt)];
            Component c = comps[0];
            for (int y = 0; y < height; y++)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                c.Plane.AsSpan(y * c.PlaneWidth, width).CopyTo(gray.AsSpan(y * width));
            }

            return new RasterImage(width, height, PixelFormat.Gray8, gray, _dpiX, _dpiY);
        }

        byte[] rgb = new byte[ImageIO.CheckPixelBuffer(width, height, PixelFormat.Rgb24, _limits, Fmt)];
        bool isRgb;
        if (_adobeTransform >= 0)
        {
            isRgb = _adobeTransform == 0;
        }
        else if (_colorTransform is not null)
        {
            isRgb = _colorTransform == 0;
        }
        else
        {
            isRgb = comps[0].Id == 'R' && comps[1].Id == 'G' && comps[2].Id == 'B';
        }

        int[][] columns = SampleColumns(frame);

        ForEachRow(width, height, (startY, endY) => ConvertRows(frame, columns, isRgb, startY, endY, rgb));

        return new RasterImage(width, height, PixelFormat.Rgb24, rgb, _dpiX, _dpiY);
    }

    /// <summary>Nearest-sample upsampling: pixel x maps to component sample x * H / Hmax, per component.</summary>
    private static int[][] SampleColumns(Frame frame)
    {
        int[][] columns = new int[frame.Components.Length][];
        for (int i = 0; i < columns.Length; i++)
        {
            columns[i] = new int[frame.Width];
            for (int x = 0; x < frame.Width; x++)
            {
                columns[i][x] = x * frame.Components[i].H / frame.MaxH;
            }
        }

        return columns;
    }

    /// <summary>The interleaved CMYK samples of a four-component frame, as stored (an Adobe inversion is kept).</summary>
    private byte[] BuildCmykSamples(Frame frame)
    {
        long rowBytes = frame.Width * 4L;
        byte[] samples = new byte[ImageIO.CheckBuffer(rowBytes * frame.Height, _limits, Fmt, "CMYK samples")];
        int[][] columns = SampleColumns(frame);
        ForEachRow(frame.Width, frame.Height, (startY, endY) =>
        {
            for (int y = startY; y < endY; y++)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                ReadCmykRow(frame, columns, y, samples.AsSpan((int)(y * rowBytes), (int)rowBytes));
            }
        });

        return samples;
    }

    /// <summary>
    /// Converts a four-component frame to RGB with the same device-independent formula as the PDF library,
    /// <c>R = (255 - C)(255 - K) / 255</c>, after undoing the ink inversion of files with an Adobe marker.
    /// </summary>
    private RasterImage BuildRgbFromCmyk(Frame frame)
    {
        int width = frame.Width;
        byte[] rgb = new byte[ImageIO.CheckPixelBuffer(width, frame.Height, PixelFormat.Rgb24, _limits, Fmt)];
        int[][] columns = SampleColumns(frame);

        // 255 - ink is the stored sample itself when the inks are inverted, and its complement otherwise.
        int complement = _adobeTransform >= 0 ? 0 : 0xFF;
        ForEachRow(width, frame.Height, (startY, endY) =>
        {
            byte[] cmyk = new byte[width * 4];
            for (int y = startY; y < endY; y++)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                ReadCmykRow(frame, columns, y, cmyk);
                Span<byte> output = rgb.AsSpan(y * width * 3, width * 3);
                for (int x = 0; x < width; x++)
                {
                    int k = cmyk[(x * 4) + 3] ^ complement;
                    for (int c = 0; c < 3; c++)
                    {
                        output[(x * 3) + c] = (byte)((((cmyk[(x * 4) + c] ^ complement) * k) + 127) / 255);
                    }
                }
            }
        });

        return new RasterImage(width, frame.Height, PixelFormat.Rgb24, rgb, _dpiX, _dpiY);
    }

    /// <summary>Upsamples one row of a four-component frame, converting YCCK to CMYK (<c>C = 255 - R</c> and so on; K as is).</summary>
    private void ReadCmykRow(Frame frame, int[][] columns, int y, Span<byte> output)
    {
        for (int i = 0; i < 4; i++)
        {
            Component component = frame.Components[i];
            ReadOnlySpan<byte> row = component.PlaneRow(y * component.V / frame.MaxV);
            int[] column = columns[i];
            for (int x = 0; x < column.Length; x++)
            {
                output[(x * 4) + i] = row[column[x]];
            }
        }

        // An Adobe marker states the transform (0 = CMYK, 2 = YCCK) and wins over the caller's hint; the default is CMYK.
        bool ycck = _adobeTransform >= 0 ? _adobeTransform != 0 : _colorTransform is not (null or 0);
        if (!ycck)
        {
            return;
        }

        for (int x = 0; x < frame.Width; x++)
        {
            Span<byte> pixel = output.Slice(x * 4, 3);
            YCbCrToRgb(pixel[0], pixel[1], pixel[2], pixel);
            pixel[0] = (byte)(255 - pixel[0]);
            pixel[1] = (byte)(255 - pixel[1]);
            pixel[2] = (byte)(255 - pixel[2]);
        }
    }

    /// <summary>JFIF YCbCr to RGB (ITU-R BT.601, full range), in 16.16 fixed point.</summary>
    private static void YCbCrToRgb(int y, int cb, int cr, Span<byte> rgb)
    {
        cb -= 128;
        cr -= 128;
        int r = y + ((91881 * cr + 32768) >> 16);                // 1.402 Cr
        int g = y + ((-22554 * cb - 46802 * cr + 32768) >> 16);  // -(0.344136 Cb + 0.714136 Cr), rounded
        int b = y + ((116130 * cb + 32768) >> 16);               // 1.772 Cb
        rgb[0] = (byte)Math.Clamp(r, 0, 255);
        rgb[1] = (byte)Math.Clamp(g, 0, 255);
        rgb[2] = (byte)Math.Clamp(b, 0, 255);
    }

    /// <summary>The SOF header: image size, components and MCU geometry.</summary>
    private sealed class Frame
    {
        /// <summary>Lays out the frame and allocates its sample planes or, for a progressive frame, its coefficient buffers.</summary>
        /// <param name="width">Image width in pixels.</param>
        /// <param name="height">Image height in pixels.</param>
        /// <param name="components">The components of the frame header.</param>
        /// <param name="baseline">True for SOF0.</param>
        /// <param name="progressiveOutputSamples">For SOF2, the bytes per pixel of the final output buffer; null otherwise.</param>
        /// <param name="limits">Decode budgets, checked before anything is allocated.</param>
        /// <param name="neutralFill">Fills the sample planes with mid-gray.</param>
        /// <param name="allocatePlanes">False to check the size of the sample planes of a sequential frame but not allocate them.</param>
        public Frame(
            int width, int height, Component[] components, bool baseline, int? progressiveOutputSamples, ImageDecodeLimits limits,
            bool neutralFill, bool allocatePlanes = true)
        {
            Baseline = baseline;
            Progressive = progressiveOutputSamples is not null;
            Width = width;
            Height = height;
            Components = components;
            foreach (Component c in components)
            {
                MaxH = Math.Max(MaxH, c.H);
                MaxV = Math.Max(MaxV, c.V);
            }

            McusX = (width + (8 * MaxH) - 1) / (8 * MaxH);
            McusY = (height + (8 * MaxV) - 1) / (8 * MaxV);

            long total = 0;
            foreach (Component c in components)
            {
                c.BlocksX = McusX * c.H;
                c.BlocksY = McusY * c.V;
                c.PlaneWidth = c.BlocksX * 8;
                total += (long)c.PlaneWidth * c.BlocksY * 8;
                ImageIO.CheckBuffer(total, limits, Fmt, "component sample planes");
            }

            PageReservation.Require(Math.Max(total, (long)width * height * components.Length));
            if (progressiveOutputSamples is { } outputSamples)
            {
                // The sample planes follow once every scan has been read (see ReconstructPlanes).
                AllocateCoefficients(components, (long)width * height * outputSamples, limits);
                return;
            }

            if (!allocatePlanes)
            {
                return;
            }

            foreach (Component c in components)
            {
                c.Plane = new byte[c.PlaneWidth * c.BlocksY * 8];
                if (neutralFill)
                {
                    // Blocks a damaged scan never reaches stay mid-gray (Y = Cb = Cr = 128) instead of black/green.
                    Array.Fill(c.Plane, (byte)128);
                }
            }
        }

        /// <summary>
        /// Allocates the coefficient buffers of a progressive frame: 64 16-bit coefficients per block of every component.
        /// Each buffer must fit <see cref="ImageDecodeLimits.MaxPixelBufferBytes"/>, and the most that is ever alive at
        /// once until the image is built must fit <see cref="ImageDecodeLimits.MaxTotalPixelBytes"/>; both are checked
        /// before anything is allocated.
        /// </summary>
        private static void AllocateCoefficients(Component[] components, long outputBytes, ImageDecodeLimits limits)
        {
            foreach (Component c in components)
            {
                ImageIO.CheckBuffer(CoefficientBytes(c), limits, Fmt, "progressive coefficient buffer");
            }

            long peak = PeakProgressiveBytes(components, outputBytes);
            if (peak > limits.MaxTotalPixelBytes)
            {
                throw ImageCodecException.PixelLimitExceeded(
                    $"JPEG: the progressive coefficient buffers, sample planes and output of {peak} bytes exceed the {limits.MaxTotalPixelBytes} byte total limit");
            }

            foreach (Component c in components)
            {
                c.Coefficients = new short[c.BlocksX * c.BlocksY * 64];
                c.CoefficientBits = new sbyte[64];
                Array.Fill(c.CoefficientBits, (sbyte)-1);
            }
        }

        private static long PlaneBytes(Component c) => (long)c.BlocksX * c.BlocksY * 64;

        private static long CoefficientBytes(Component c) => PlaneBytes(c) * sizeof(short);

        /// <summary>
        /// The most buffer bytes alive at once while a progressive frame is decoded. <see cref="ReconstructPlanes"/>
        /// allocates each component's plane next to the coefficients not yet released, and the output is then built next
        /// to all the planes.
        /// </summary>
        private static long PeakProgressiveBytes(Component[] components, long outputBytes)
        {
            long live = 0;
            foreach (Component c in components)
            {
                live += CoefficientBytes(c);
            }

            long peak = live;
            foreach (Component c in components)
            {
                live += PlaneBytes(c);
                peak = Math.Max(peak, live);
                live -= CoefficientBytes(c);
            }

            return Math.Max(peak, live + outputBytes);
        }

        /// <summary>True for SOF0 (baseline), false for SOF1 (extended sequential) and SOF2 (progressive).</summary>
        public bool Baseline { get; }

        /// <summary>True for SOF2 (progressive DCT).</summary>
        public bool Progressive { get; }

        /// <summary>MCUs (or, in a non-interleaved scan, blocks) fully decoded and committed, over all scans.</summary>
        public long CompletedMcus { get; set; }

        /// <summary>Set when a sequential scan that is only validated holds a coefficient beyond <see cref="MaxEmbeddedCoefficient"/>.</summary>
        public bool HasOversizedCoefficients { get; set; }
        public int Width { get; }
        public int Height { get; }

        /// <summary>
        /// True when the image has enough pixels for the lookup tables and vector loops that decode it faster: on a smaller
        /// one, building and compiling them takes longer than they save.
        /// </summary>
        public bool IsLarge => (long)Width * Height >= 100_000;
        public Component[] Components { get; }
        public int MaxH { get; }
        public int MaxV { get; }
        public int McusX { get; }
        public int McusY { get; }

        public static int BlocksPerMcu(Component[] scan)
        {
            int blocks = 0;
            foreach (Component c in scan)
            {
                blocks += c.H * c.V;
            }

            return blocks;
        }
    }

    /// <summary>One image component (Y, Cb, Cr or gray) and its decoded sample plane.</summary>
    private sealed class Component(byte id, int h, int v, int quantId)
    {
        public byte Id { get; } = id;
        public int H { get; } = h;
        public int V { get; } = v;
        public int QuantId { get; } = quantId;
        public int BlocksX { get; set; }
        public int BlocksY { get; set; }
        public int PlaneWidth { get; set; }
        public byte[] Plane { get; set; } = [];
        public JpegHuffmanTable? Dc { get; set; }
        public JpegHuffmanTable? Ac { get; set; }

        /// <summary><see cref="JpegHuffmanTable.Coefficients"/> of <see cref="Ac"/>, or null in a frame that is not large.</summary>
        public int[]? AcLookup { get; set; }
        public ushort[]? Quant { get; set; }
        public int DcPredictor { get; set; }
        public bool Decoded { get; set; }

        /// <summary>A copy with a DC predictor of its own, for another thread; the sample plane and the tables are shared.</summary>
        public Component ForThread() => (Component)MemberwiseClone();

        /// <summary>Progressive frames: the quantized coefficients, 64 per block in zigzag order, blocks in raster order.</summary>
        public short[] Coefficients { get; set; } = [];

        /// <summary>Progressive frames: the bit position each coefficient was last coded down to, or -1 before its first scan.</summary>
        public sbyte[] CoefficientBits { get; set; } = [];

        /// <summary>The blocks a non-interleaved scan of this component codes: its own area, without the MCU padding.</summary>
        public (int X, int Y) UnpaddedBlocks(Frame frame) => (
            ((((frame.Width * H) + frame.MaxH - 1) / frame.MaxH) + 7) / 8,
            ((((frame.Height * V) + frame.MaxV - 1) / frame.MaxV) + 7) / 8);

        public ReadOnlySpan<byte> PlaneRow(int y) => Plane.AsSpan(y * PlaneWidth, PlaneWidth);
    }

    /// <summary>How many MCUs are coded between two checks of the cancellation token (a power of two).</summary>
    private const int McusPerCancellationCheck = 64;

    /// <summary>Decodes the entropy-coded segment of one scan into the component planes.</summary>
    private readonly ref struct ScanDecoder
    {
        private readonly Frame _frame;
        private readonly Component[] _scan;
        private readonly int _restartInterval;
        private readonly ReadOnlySpan<byte> _data;
        private readonly int _start;
        private readonly bool _validateOnly;
        private readonly CancellationToken _cancellationToken;

        /// <param name="frame">The frame header.</param>
        /// <param name="scan">The components the scan codes.</param>
        /// <param name="restartInterval">MCUs between restart markers, or 0.</param>
        /// <param name="data">The complete file.</param>
        /// <param name="start">Where the entropy-coded data starts.</param>
        /// <param name="validateOnly">True to decode the coefficients and look at their range, but compute no samples.</param>
        /// <param name="cancellationToken">Checked every few MCUs.</param>
        public ScanDecoder(
            Frame frame, Component[] scan, int restartInterval, ReadOnlySpan<byte> data, int start, bool validateOnly, CancellationToken cancellationToken)
        {
            _validateOnly = validateOnly;
            _cancellationToken = cancellationToken;
            _frame = frame;
            _scan = scan;
            _restartInterval = restartInterval;
            _data = data;
            _start = start;
        }

        /// <summary>Decodes the scan and returns the position just past its entropy-coded data.</summary>
        public int Run()
        {
            var reader = new JpegBitReader(_data, _start);
            foreach (Component c in _scan)
            {
                c.DcPredictor = 0;
            }

            int[] block = new int[64];
            if (_scan.Length == 1)
            {
                // Non-interleaved: one block per MCU, covering only the component's own (unpadded) area.
                Component c = _scan[0];
                (int blocksX, int blocksY) = c.UnpaddedBlocks(_frame);
                int total = blocksX * blocksY;
                for (int n = 0; n < total; n++)
                {
                    HandleRestart(ref reader, n);
                    DecodeBlock(ref reader, c, block, _validateOnly ? default : c.Plane.AsSpan(BlockOffset(c, n % blocksX, n / blocksX)), c.PlaneWidth);
                    _frame.CompletedMcus++;
                }
            }
            else
            {
                // The blocks of an MCU are decoded into a scratch buffer and committed together, so damage in the
                // middle of an MCU never leaves a half-decoded (mixed-color) MCU behind.
                byte[] mcu = new byte[Frame.BlocksPerMcu(_scan) * 64];
                int total = _frame.McusX * _frame.McusY;
                for (int n = 0; n < total; n++)
                {
                    HandleRestart(ref reader, n);
                    int index = 0;
                    foreach (Component c in _scan)
                    {
                        for (int b = 0; b < c.H * c.V; b++)
                        {
                            DecodeBlock(ref reader, c, block, mcu.AsSpan(index * 64, 64), 8);
                            index++;
                        }
                    }

                    if (!_validateOnly)
                    {
                        CommitMcu(mcu, n % _frame.McusX, n / _frame.McusX);
                    }

                    _frame.CompletedMcus++;
                }
            }

            reader.FinishScan();
            return reader.Position;
        }

        /// <summary>Copies the scratch blocks of one fully decoded MCU into the component planes.</summary>
        private void CommitMcu(byte[] mcu, int mcuX, int mcuY)
        {
            int index = 0;
            foreach (Component c in _scan)
            {
                for (int v = 0; v < c.V; v++)
                {
                    for (int h = 0; h < c.H; h++)
                    {
                        int offset = BlockOffset(c, (mcuX * c.H) + h, (mcuY * c.V) + v);
                        for (int row = 0; row < 8; row++)
                        {
                            mcu.AsSpan((index * 64) + (row * 8), 8).CopyTo(c.Plane.AsSpan(offset + (row * c.PlaneWidth), 8));
                        }

                        index++;
                    }
                }
            }
        }

        private static int BlockOffset(Component c, int blockX, int blockY) => (blockY * 8 * c.PlaneWidth) + (blockX * 8);

        /// <summary>Called before each MCU: expects a restart marker where one is due (and checks for cancellation).</summary>
        private void HandleRestart(ref JpegBitReader reader, int mcu) =>
            HandleScanRestart(ref reader, _scan, _restartInterval, mcu, _cancellationToken);

        private void DecodeBlock(ref JpegBitReader reader, Component c, Span<int> block, Span<byte> output, int stride)
        {
            ReadBlock(ref reader, c, block);
            if (_validateOnly)
            {
                _frame.HasOversizedCoefficients |= block.ContainsAnyExceptInRange(-MaxEmbeddedCoefficient, MaxEmbeddedCoefficient);
                return;
            }

            JpegDct.Inverse(block, output, stride);
        }

        /// <summary>Entropy-decodes one block into dequantized coefficients in natural order.</summary>
        public static void ReadBlock(ref JpegBitReader reader, Component c, Span<int> block)
        {
            block.Clear();
            ushort[] quant = c.Quant!;
            ReadOnlySpan<byte> zigzag = JpegTables.ZigzagToNatural;

            int dcSize = c.Dc!.Decode(ref reader);
            if (dcSize > 11)
            {
                throw new ImageCodecException("JPEG: invalid DC coefficient size");
            }

            long predictor = (long)c.DcPredictor + reader.ReceiveExtend(dcSize);
            if (predictor is < short.MinValue or > short.MaxValue)
            {
                throw new ImageCodecException("JPEG: DC coefficient out of range");
            }

            c.DcPredictor = (int)predictor;
            block[0] = Dequantize(predictor, quant[0]);

            int k = 1;
            while (k < 64)
            {
                if (c.AcLookup is { } lookup)
                {
                    k = reader.ReadCoefficients(lookup, k, 63, new SequentialBlock(block, quant, zigzag));
                    if (k > 63)
                    {
                        break;
                    }
                }

                int symbol = c.Ac!.Decode(ref reader);
                int run = symbol >> 4;
                int size = symbol & 15;
                if (size == 0)
                {
                    if (run == 0)
                    {
                        break; // EOB: the rest of the block is zero
                    }

                    if (run != 15)
                    {
                        throw new ImageCodecException($"JPEG: reserved AC symbol 0x{symbol:X2}");
                    }

                    k += 16; // ZRL: sixteen zeros
                    if (k > 64)
                    {
                        throw new ImageCodecException("JPEG: ZRL run past the end of the block");
                    }

                    continue;
                }

                if (size > 10)
                {
                    throw new ImageCodecException("JPEG: invalid AC coefficient size");
                }

                k += run;
                if (k > 63)
                {
                    throw new ImageCodecException("JPEG: AC coefficient run past the end of the block");
                }

                block[zigzag[k]] = Dequantize(reader.ReceiveExtend(size), quant[k]);
                k++;
            }
        }
    }

    /// <summary>A block of dequantized coefficients in natural order.</summary>
    private readonly ref struct SequentialBlock(Span<int> block, ReadOnlySpan<ushort> quant, ReadOnlySpan<byte> zigzag) : ICoefficientBlock
    {
        private readonly Span<int> _block = block;
        private readonly ReadOnlySpan<ushort> _quant = quant;
        private readonly ReadOnlySpan<byte> _zigzag = zigzag;

        public void Set(int position, int value) => _block[_zigzag[position]] = Dequantize(value, _quant[position]);
    }

    /// <summary>Multiplies in 64-bit and clamps to well past any valid 8-bit coefficient, so nothing overflows.</summary>
    private static int Dequantize(long coefficient, ushort quant) =>
        (int)Math.Clamp(coefficient * quant, -65536L, 65536L);
}

/// <summary>A JPEG decoded for a PDF image: a gray or RGB image, or the raw CMYK samples of a four-component file.</summary>
/// <param name="Width">Width in pixels.</param>
/// <param name="Height">Height in pixels.</param>
/// <param name="Image">The decoded image of a one- or three-component file; null for four components.</param>
/// <param name="CmykSamples">The interleaved CMYK samples of a four-component file, as stored; null otherwise.</param>
internal readonly record struct JpegPdfImage(int Width, int Height, RasterImage? Image, byte[]? CmykSamples);

/// <summary>
/// Reassembles an ICC profile from <c>APP2</c> chunks: <c>"ICC_PROFILE\0"</c>, a 1-based sequence number, the chunk
/// count, then profile bytes (ICC.1 Annex B.4).
/// </summary>
/// <remarks>
/// The profile is optional metadata, so an inconsistent set (a zero or out-of-range sequence number, a duplicate, a
/// changing chunk count), an incomplete one, or one over the byte budget yields no profile instead of an error. Bytes
/// are copied only while within the budget.
/// </remarks>
internal sealed class JpegIccChunks(int maxBytes)
{
    private byte[]?[]? _chunks;
    private long _bytes;
    private bool _invalid;

    /// <summary>Collects one <c>APP2</c> segment payload; segments that are not ICC chunks are ignored.</summary>
    public void Add(ReadOnlySpan<byte> segment)
    {
        ReadOnlySpan<byte> header = JpegDecoder.IccChunkHeader;
        if (_invalid || segment.Length < header.Length + 2 || !segment.StartsWith(header))
        {
            return;
        }

        int sequence = segment[header.Length];
        int total = segment[header.Length + 1];
        ReadOnlySpan<byte> payload = segment[(header.Length + 2)..];
        _bytes += payload.Length;
        if (sequence < 1 || sequence > total || (_chunks is not null && _chunks.Length != total)
            || (_chunks?[sequence - 1] is not null) || _bytes > maxBytes)
        {
            _invalid = true;
            _chunks = null;
            return;
        }

        _chunks ??= new byte[total][];
        _chunks[sequence - 1] = payload.ToArray();
    }

    /// <summary>The reassembled ICC profile, or null when absent, incomplete (a missing chunk) or invalid.</summary>
    public byte[]? Assemble()
    {
        if (_invalid || _chunks is null || _bytes == 0 || Array.Exists(_chunks, chunk => chunk is null))
        {
            return null;
        }

        byte[] profile = new byte[_bytes];
        int offset = 0;
        foreach (byte[]? chunk in _chunks)
        {
            chunk!.CopyTo(profile, offset);
            offset += chunk.Length;
        }

        return profile;
    }
}
