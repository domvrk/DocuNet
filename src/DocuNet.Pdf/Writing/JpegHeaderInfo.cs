using System.Buffers.Binary;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Imaging.Jpeg;

namespace DocuNet.Pdf.Writing;

/// <summary>The header facts of a JPEG file needed to embed it in a PDF without decoding it.</summary>
/// <param name="Width">Image width in pixels.</param>
/// <param name="Height">Image height in pixels.</param>
/// <param name="Components">Number of color components: 1 (gray), 3 (YCbCr/RGB) or 4 (CMYK/YCCK).</param>
/// <param name="AdobeTransform">The transform byte of an Adobe <c>APP14</c> segment (0 = RGB or CMYK, 1 = YCbCr, 2 = YCCK), or null if absent. As in the decoder, the last one anywhere before <c>EOI</c> counts, also between scans.</param>
/// <param name="DpiX">Horizontal resolution from the JFIF header, if it specifies physical units, or else from the EXIF profile, if it does.</param>
/// <param name="DpiY">Vertical resolution, from the same place as <paramref name="DpiX"/>.</param>
/// <param name="Orientation">The orientation stated by the first EXIF <c>APP1</c> segment before the scan data; <see cref="ExifOrientation.TopLeft"/> when there is none.</param>
internal readonly record struct JpegHeaderInfo(
    int Width, int Height, int Components, int? AdobeTransform, double? DpiX, double? DpiY, ExifOrientation Orientation)
{
    /// <summary>
    /// Walks the JPEG marker segments from <c>SOI</c> to <c>EOI</c>, which must be there, without decoding the
    /// entropy-coded data; after the first <c>SOS</c> only Adobe segments are looked at. Only what <see cref="JpegCodec"/>
    /// can decode again on extraction is accepted: 8-bit baseline (<c>SOF0</c>), extended sequential (<c>SOF1</c>) or
    /// progressive (<c>SOF2</c>) frames with 1, 3 or 4 components.
    /// </summary>
    /// <exception cref="ImageCodecException">The data is not a JPEG, is truncated, uses an unsupported frame, or is too large to ever be decoded.</exception>
    public static JpegHeaderInfo Read(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8)
        {
            throw new ImageCodecException("JPEG: missing SOI marker (FF D8); the data is not a JPEG file");
        }

        int? adobe = null;
        double? dpiX = null;
        double? dpiY = null;
        ExifOrientation orientation = ExifOrientation.TopLeft;
        double? exifDpiX = null;
        double? exifDpiY = null;
        bool sawExif = false;
        Frame? frame = null;
        int pos = 2;

        while (true)
        {
            if (pos >= data.Length || data[pos] != 0xFF)
            {
                throw new ImageCodecException($"JPEG: expected a marker at offset {pos}");
            }

            while (pos < data.Length && data[pos] == 0xFF)
            {
                pos++; // fill bytes
            }

            if (pos >= data.Length)
            {
                throw new ImageCodecException("JPEG: truncated before the scan data");
            }

            byte marker = data[pos++];
            if (marker is 0x01 or (>= 0xD0 and <= 0xD7))
            {
                continue; // standalone markers carry no length
            }

            if (marker is 0xD8 or 0xD9)
            {
                throw new ImageCodecException($"JPEG: unexpected marker FF{marker:X2} before the scan data");
            }

            if (pos + 2 > data.Length)
            {
                throw new ImageCodecException("JPEG: truncated marker segment");
            }

            int length = BinaryPrimitives.ReadUInt16BigEndian(data[pos..]);
            if (length < 2 || pos + length > data.Length)
            {
                throw new ImageCodecException($"JPEG: marker segment 0x{marker:X2} has an invalid length {length}");
            }

            ReadOnlySpan<byte> segment = data.Slice(pos + 2, length - 2);
            pos += length;

            switch (marker)
            {
                case 0xE0 when segment.Length >= 12 && segment.StartsWith("JFIF\0"u8):
                    ReadJfifDensity(segment, ref dpiX, ref dpiY);
                    break;
                case 0xE1 when !sawExif && JpegDecoder.TryGetExifPayload(segment, int.MaxValue, out ReadOnlySpan<byte> exif):
                    sawExif = true;
                    if (ExifMetadata.TryGetOrientation(exif, out ExifOrientation stated))
                    {
                        orientation = stated;
                    }

                    if (ExifMetadata.TryGetResolution(exif, out double x, out double y))
                    {
                        exifDpiX = x;
                        exifDpiY = y;
                    }

                    break;
                case 0xEE when segment.StartsWith("Adobe"u8):
                    // "Adobe", version (2), flags0 (2), flags1 (2), transform (1): 12 bytes.
                    if (segment.Length < 12)
                    {
                        throw new ImageCodecException("JPEG: truncated Adobe APP14 segment");
                    }

                    adobe = segment[11];
                    break;
                case 0xC0 or 0xC1 or 0xC2:
                    if (frame is not null)
                    {
                        throw new ImageCodecException("JPEG: more than one frame header (SOFn)");
                    }

                    frame = ReadFrame(segment, progressive: marker == 0xC2);
                    break;
                case >= 0xC3 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC:
                    throw new ImageCodecException(
                        $"JPEG: unsupported coding process (SOF{marker - 0xC0}); only baseline, extended sequential and progressive Huffman JPEGs can be embedded");
                case 0xDA:
                    if (frame is not { } f)
                    {
                        throw new ImageCodecException("JPEG: no frame header (SOFn) before the scan data");
                    }

                    ValidateScanHeader(segment, f);
                    if (!TryReadToEoi(data, pos, ref adobe))
                    {
                        throw new ImageCodecException("JPEG: missing EOI marker (the file is truncated)");
                    }

                    return new JpegHeaderInfo(f.Width, f.Height, f.Components, adobe, dpiX ?? exifDpiX, dpiY ?? exifDpiY, orientation);
                default:
                    break; // DQT, DHT, DRI, other APPn and COM segments
            }
        }
    }

    private static Frame ReadFrame(ReadOnlySpan<byte> segment, bool progressive)
    {
        if (segment.Length < 6)
        {
            throw new ImageCodecException("JPEG: truncated frame header");
        }

        int precision = segment[0];
        int height = BinaryPrimitives.ReadUInt16BigEndian(segment[1..]);
        int width = BinaryPrimitives.ReadUInt16BigEndian(segment[3..]);
        int components = segment[5];

        if (precision != 8)
        {
            throw new ImageCodecException($"JPEG: {precision}-bit samples cannot be embedded with /DCTDecode (8-bit only)");
        }

        if (width == 0 || height == 0)
        {
            throw new ImageCodecException($"JPEG: invalid frame size {width}x{height}");
        }

        if (components is not (1 or 3 or 4))
        {
            throw new ImageCodecException($"JPEG: unsupported component count {components} (1, 3 or 4 supported)");
        }

        // Width, height and components are read from the file: a tiny one can claim 65535 x 65535 pixels. The default
        // decode limits are not applied, because large photos exceed them and can be read back with higher ones; what
        // does not fit an array cannot be decoded with any limits.
        long decodedBytes = (long)width * height * components;
        if (decodedBytes > Array.MaxLength)
        {
            throw ImageCodecException.PixelLimitExceeded(
                $"JPEG: a {width}x{height} image with {components} component(s) needs {decodedBytes} bytes, more than can be decoded");
        }

        if (segment.Length < 6 + (3 * components))
        {
            throw new ImageCodecException("JPEG: truncated frame header");
        }

        // The same per-component checks as the decoder, so nothing is embedded that cannot be extracted again.
        for (int i = 0; i < components; i++)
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

        return new Frame(width, height, components, progressive);
    }

    private static void ValidateScanHeader(ReadOnlySpan<byte> segment, Frame frame)
    {
        if (segment.Length < 4)
        {
            throw new ImageCodecException("JPEG: truncated SOS segment");
        }

        int scanComponents = segment[0];
        if (scanComponents < 1 || scanComponents > frame.Components || segment.Length != 4 + (scanComponents * 2))
        {
            throw new ImageCodecException("JPEG: invalid SOS component count or length");
        }

        // Sequential scans must have Ss=0, Se=63, Ah/Al=0; the first progressive one is a first DC scan (Ss=Se=0, Ah=0, Al<=13).
        bool valid = frame.Progressive
            ? segment[^3] == 0 && segment[^2] == 0 && segment[^1] <= 13
            : segment[^3] == 0 && segment[^2] == 63 && segment[^1] == 0;
        if (!valid)
        {
            throw new ImageCodecException("JPEG: invalid spectral selection or successive approximation in the first SOS");
        }
    }

    /// <summary>
    /// Walks entropy data and subsequent markers after SOS to verify a real EOI (FF D9) exists, and picks up the
    /// transform of any Adobe segment between the scans, which the decoder honors as well.
    /// </summary>
    private static bool TryReadToEoi(ReadOnlySpan<byte> data, int pos, ref int? adobe)
    {
        while (pos < data.Length)
        {
            int ff = data[pos..].IndexOf((byte)0xFF);
            if (ff < 0)
            {
                return false;
            }

            pos += ff;
            while (pos < data.Length && data[pos] == 0xFF)
            {
                pos++;
            }

            if (pos >= data.Length)
            {
                return false;
            }

            byte marker = data[pos++];
            if (marker == 0x00 || marker == 0x01 || (marker is >= 0xD0 and <= 0xD7))
            {
                continue; // byte-stuffed 0xFF, TEM, or RST0..RST7 inside entropy data
            }

            if (marker == 0xD9)
            {
                return true; // EOI
            }

            if (marker == 0xD8 || pos + 2 > data.Length)
            {
                return false; // stray SOI or truncated segment
            }

            int length = BinaryPrimitives.ReadUInt16BigEndian(data[pos..]);
            if (length < 2 || pos + length > data.Length)
            {
                return false;
            }

            ReadOnlySpan<byte> segment = data.Slice(pos + 2, length - 2);
            if (marker == 0xEE && segment.Length >= 12 && segment.StartsWith("Adobe"u8))
            {
                adobe = segment[11];
            }

            pos += length;
        }

        return false;
    }

    private static void ReadJfifDensity(ReadOnlySpan<byte> segment, ref double? dpiX, ref double? dpiY)
    {
        byte units = segment[7];
        int x = BinaryPrimitives.ReadUInt16BigEndian(segment[8..]);
        int y = BinaryPrimitives.ReadUInt16BigEndian(segment[10..]);
        if (x == 0 || y == 0)
        {
            return;
        }

        double scale = units switch
        {
            1 => 1.0,  // dots per inch
            2 => 2.54, // dots per centimetre
            _ => 0.0,  // aspect ratio only
        };

        if (scale > 0)
        {
            dpiX = x * scale;
            dpiY = y * scale;
        }
    }

    private readonly record struct Frame(int Width, int Height, int Components, bool Progressive);
}
