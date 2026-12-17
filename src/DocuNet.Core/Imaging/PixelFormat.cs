namespace DocuNet.Core.Imaging;

/// <summary>
/// Supported in-memory pixel layouts for <see cref="RasterImage"/>.
/// All formats store rows top-to-bottom, left-to-right, packed tightly per row.
/// </summary>
public enum PixelFormat
{
    /// <summary>4 bytes per pixel: Red, Green, Blue, Alpha (straight/unpremultiplied, 8 bits each).</summary>
    Rgba32,

    /// <summary>3 bytes per pixel: Red, Green, Blue (8 bits each, fully opaque).</summary>
    Rgb24,

    /// <summary>1 byte per pixel: 8-bit grayscale (0 = black, 255 = white).</summary>
    Gray8,

    /// <summary>1 bit per pixel, MSB-first per byte (0 = black, 1 = white). Rows are padded to whole bytes.</summary>
    Mono1
}

/// <summary>Helpers describing the memory layout of a <see cref="PixelFormat"/>.</summary>
public static class PixelFormatExtensions
{
    /// <summary>Number of bits occupied by a single pixel.</summary>
    public static int GetBitsPerPixel(this PixelFormat format) => format switch
    {
        PixelFormat.Rgba32 => 32,
        PixelFormat.Rgb24 => 24,
        PixelFormat.Gray8 => 8,
        PixelFormat.Mono1 => 1,
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported pixel format.")
    };

    /// <summary>
    /// Computes the byte width (stride) of a single scanline for the given image width.
    /// For <see cref="PixelFormat.Mono1"/>, partial trailing bytes are rounded up.
    /// </summary>
    public static int CalculateStride(this PixelFormat format, int width)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);

        return format switch
        {
            PixelFormat.Rgba32 => checked(width * 4),
            PixelFormat.Rgb24 => checked(width * 3),
            PixelFormat.Gray8 => width,
            PixelFormat.Mono1 => ((width - 1) / 8) + 1, // ceil(width / 8) without overflowing near int.MaxValue
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported pixel format.")
        };
    }

    /// <summary>Computes the total byte length required to store an image of the given dimensions.</summary>
    public static int CalculateBufferSize(this PixelFormat format, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        return checked(format.CalculateStride(width) * height);
    }
}
