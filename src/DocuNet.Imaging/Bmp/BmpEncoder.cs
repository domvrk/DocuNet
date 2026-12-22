using System.Buffers.Binary;
using DocuNet.Core.Imaging;

namespace DocuNet.Imaging.Bmp;

/// <summary>
/// Writes one raster as a bottom-up Windows bitmap: a 40-byte <c>BITMAPINFOHEADER</c> for opaque formats, and for
/// <c>Rgba32</c>/<c>Bgra32</c> a 108-byte <c>BITMAPV4HEADER</c> with <c>BI_BITFIELDS</c> BGRA masks and the sRGB color
/// space, so that standard readers keep the alpha channel, fully transparent pixels included.
/// </summary>
/// <remarks>
/// <c>Bgra32</c> and <c>Bgr24</c> rows are already in the bitmap's byte order and are copied as they are. BMP has no
/// 16-bit-per-channel or gray + alpha layout, so <c>Rgba64</c> and <c>GrayAlpha16</c> are written as 32-bit BGRA,
/// <c>Rgb48</c> as 24-bit BGR and <c>Gray16</c> as 8-bit gray, each 16-bit channel rounded to 8 bits. Nor can it store
/// an EXIF orientation, so the pixels of an image with one are turned upright (see <see cref="RasterImage.AutoOrient"/>).
/// </remarks>
internal static class BmpEncoder
{
    private const int FileHeaderSize = 14;
    private const int InfoHeaderSize = 40;
    private const int V4HeaderSize = 108;
    private const uint BiBitFields = 3;
    private const uint LcsSrgb = 0x73524742; // 'sRGB'
    private const double MetresPerInch = 0.0254;

    /// <exception cref="InvalidOperationException">The bitmap would exceed the 4 GiB size limit of the format.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static void Encode(RasterImage image, Stream output, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(output);
        cancellationToken.ThrowIfCancellationRequested();

        if (image.Orientation is { } orientation && orientation != ExifOrientation.TopLeft)
        {
            image = image.AutoOrient();
        }

        image = image.Format switch
        {
            PixelFormat.Rgba64 or PixelFormat.GrayAlpha16 => image.ConvertTo(PixelFormat.Bgra32),
            PixelFormat.Rgb48 => image.ConvertTo(PixelFormat.Bgr24),
            PixelFormat.Gray16 => image.ConvertTo(PixelFormat.Gray8),
            _ => image,
        };

        (int bitsPerPixel, int paletteEntries) = image.Format switch
        {
            PixelFormat.Rgba32 or PixelFormat.Bgra32 => (32, 0),
            PixelFormat.Rgb24 or PixelFormat.Bgr24 => (24, 0),
            PixelFormat.Gray8 => (8, 256),
            _ => (1, 2), // Mono1: index 0 = black, 1 = white, exactly the Mono1 bits
        };

        int headerSize = image.Format is PixelFormat.Rgba32 or PixelFormat.Bgra32 ? V4HeaderSize : InfoHeaderSize;
        // In long: Width × 32 overflows int for widths above 67,108,863 pixels.
        long stride = ((((long)image.Width * bitsPerPixel) + 31) / 32) * 4;
        long imageSize = stride * image.Height;
        long pixelOffset = FileHeaderSize + headerSize + (paletteEntries * 4L);
        long fileSize = pixelOffset + imageSize;
        if (fileSize > uint.MaxValue)
        {
            throw new InvalidOperationException($"BMP: a {image.Width}x{image.Height} bitmap exceeds the 4 GiB limit of the format");
        }

        Span<byte> header = stackalloc byte[FileHeaderSize + V4HeaderSize];
        header = header[..(FileHeaderSize + headerSize)];
        header.Clear();
        "BM"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[2..], (uint)fileSize);
        BinaryPrimitives.WriteUInt32LittleEndian(header[10..], (uint)pixelOffset);

        Span<byte> info = header[FileHeaderSize..];
        BinaryPrimitives.WriteInt32LittleEndian(info, headerSize);
        BinaryPrimitives.WriteInt32LittleEndian(info[4..], image.Width);
        BinaryPrimitives.WriteInt32LittleEndian(info[8..], image.Height); // positive: bottom-up
        BinaryPrimitives.WriteUInt16LittleEndian(info[12..], 1); // planes
        BinaryPrimitives.WriteUInt16LittleEndian(info[14..], (ushort)bitsPerPixel);
        // info[16..20] compression = BI_RGB (0), unless BI_BITFIELDS below
        BinaryPrimitives.WriteUInt32LittleEndian(info[20..], (uint)imageSize);
        BinaryPrimitives.WriteInt32LittleEndian(info[24..], PixelsPerMetre(image.DpiX));
        BinaryPrimitives.WriteInt32LittleEndian(info[28..], PixelsPerMetre(image.DpiY));
        BinaryPrimitives.WriteUInt32LittleEndian(info[32..], (uint)paletteEntries);
        if (headerSize == V4HeaderSize)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(info[16..], BiBitFields);
            BinaryPrimitives.WriteUInt32LittleEndian(info[40..], 0x00FF0000); // red
            BinaryPrimitives.WriteUInt32LittleEndian(info[44..], 0x0000FF00); // green
            BinaryPrimitives.WriteUInt32LittleEndian(info[48..], 0x000000FF); // blue
            BinaryPrimitives.WriteUInt32LittleEndian(info[52..], 0xFF000000); // alpha
            BinaryPrimitives.WriteUInt32LittleEndian(info[56..], LcsSrgb); // endpoints and gamma (info[60..108]) unused
        }

        output.Write(header);

        WritePalette(output, paletteEntries);

        byte[] row = new byte[stride];
        for (int y = image.Height - 1; y >= 0; y--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Array.Clear(row);
            FillRow(image, image.GetReadOnlyRowSpan(y), row);
            output.Write(row);
        }
    }

    private static void WritePalette(Stream output, int entries)
    {
        if (entries == 0)
        {
            return;
        }

        // Gray8 gets a 256-step gray ramp; Mono1 gets black and white (BGRX quads).
        int step = entries == 2 ? 255 : 1;
        byte[] palette = new byte[entries * 4];
        for (int i = 0; i < entries; i++)
        {
            byte level = (byte)(i * step);
            palette[i * 4] = level;
            palette[(i * 4) + 1] = level;
            palette[(i * 4) + 2] = level;
        }

        output.Write(palette);
    }

    private static void FillRow(RasterImage image, ReadOnlySpan<byte> source, byte[] row)
    {
        int width = image.Width;
        switch (image.Format)
        {
            case PixelFormat.Rgba32:
                for (int x = 0; x < width; x++)
                {
                    int i = x * 4;
                    row[i] = source[i + 2];
                    row[i + 1] = source[i + 1];
                    row[i + 2] = source[i];
                    row[i + 3] = source[i + 3];
                }

                break;
            case PixelFormat.Rgb24:
                for (int x = 0; x < width; x++)
                {
                    int i = x * 3;
                    row[i] = source[i + 2];
                    row[i + 1] = source[i + 1];
                    row[i + 2] = source[i];
                }

                break;
            case PixelFormat.Bgra32:
                source[..(width * 4)].CopyTo(row);
                break;
            case PixelFormat.Bgr24:
                source[..(width * 3)].CopyTo(row);
                break;
            case PixelFormat.Gray8:
                source[..width].CopyTo(row);
                break;
            default:
                int bytes = (width + 7) / 8;
                source[..bytes].CopyTo(row);
                if ((width & 7) != 0)
                {
                    row[bytes - 1] &= (byte)(0xFF << (8 - (width & 7))); // clear the padding bits
                }

                break;
        }
    }

    private static int PixelsPerMetre(double dpi) => (int)Math.Clamp(Math.Round(dpi / MetresPerInch), 1, int.MaxValue);
}
