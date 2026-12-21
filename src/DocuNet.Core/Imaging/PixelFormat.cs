namespace DocuNet.Core.Imaging;

/// <summary>
/// Supported in-memory pixel layouts for <see cref="RasterImage"/>.
/// All formats store rows top-to-bottom, left-to-right, packed tightly per row.
/// </summary>
/// <remarks>
/// <para>
/// The 8-bit formats store one byte per channel. The 16-bit formats (<see cref="Rgb48"/>, <see cref="Rgba64"/>,
/// <see cref="Gray16"/>) store each channel as an unsigned 16-bit value in <b>little-endian</b> byte order (low byte
/// first), the native order of every platform .NET runs on; 0 is black (or transparent) and 65535 is full intensity.
/// </para>
/// <para>
/// Alpha is always straight (unpremultiplied). Formats without an alpha channel are fully opaque.
/// </para>
/// <para>
/// The values <see cref="Rgba32"/> = 0 through <see cref="Mono1"/> = 3 are stable; the later formats are appended.
/// </para>
/// </remarks>
public enum PixelFormat
{
    /// <summary>4 bytes per pixel: Red, Green, Blue, Alpha (straight/unpremultiplied, 8 bits each).</summary>
    Rgba32,

    /// <summary>3 bytes per pixel: Red, Green, Blue (8 bits each, fully opaque).</summary>
    Rgb24,

    /// <summary>1 byte per pixel: 8-bit grayscale (0 = black, 255 = white).</summary>
    Gray8,

    /// <summary>1 bit per pixel, MSB-first per byte (0 = black, 1 = white). Rows are padded to whole bytes.</summary>
    Mono1,

    /// <summary>4 bytes per pixel: Blue, Green, Red, Alpha (straight/unpremultiplied, 8 bits each).</summary>
    Bgra32,

    /// <summary>3 bytes per pixel: Blue, Green, Red (8 bits each, fully opaque).</summary>
    Bgr24,

    /// <summary>2 bytes per pixel: Gray, Alpha (straight/unpremultiplied, 8 bits each).</summary>
    GrayAlpha16,

    /// <summary>6 bytes per pixel: Red, Green, Blue (16 bits each, little-endian, fully opaque).</summary>
    Rgb48,

    /// <summary>8 bytes per pixel: Red, Green, Blue, Alpha (16 bits each, little-endian, straight/unpremultiplied alpha).</summary>
    Rgba64,

    /// <summary>2 bytes per pixel: 16-bit grayscale (little-endian; 0 = black, 65535 = white).</summary>
    Gray16,
}

/// <summary>Helpers describing the memory layout of a <see cref="PixelFormat"/>.</summary>
public static class PixelFormatExtensions
{
    /// <summary>Number of bits occupied by a single pixel.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="format"/> is not a defined <see cref="PixelFormat"/>.</exception>
    public static int GetBitsPerPixel(this PixelFormat format) => format switch
    {
        PixelFormat.Rgba32 => 32,
        PixelFormat.Rgb24 => 24,
        PixelFormat.Gray8 => 8,
        PixelFormat.Mono1 => 1,
        PixelFormat.Bgra32 => 32,
        PixelFormat.Bgr24 => 24,
        PixelFormat.GrayAlpha16 => 16,
        PixelFormat.Rgb48 => 48,
        PixelFormat.Rgba64 => 64,
        PixelFormat.Gray16 => 16,
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported pixel format.")
    };

    /// <summary>
    /// The number of whole bytes per pixel, or 0 for <see cref="PixelFormat.Mono1"/> (8 pixels share a byte).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="format"/> is not a defined <see cref="PixelFormat"/>.</exception>
    public static int GetBytesPerPixel(this PixelFormat format) => format.GetBitsPerPixel() / 8;

    /// <summary>
    /// The number of channels per pixel: 4 for RGBA/BGRA, 3 for RGB/BGR, 2 for gray + alpha, 1 for gray and
    /// <see cref="PixelFormat.Mono1"/>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="format"/> is not a defined <see cref="PixelFormat"/>.</exception>
    public static int GetChannelCount(this PixelFormat format) => format switch
    {
        PixelFormat.Rgba32 or PixelFormat.Bgra32 or PixelFormat.Rgba64 => 4,
        PixelFormat.Rgb24 or PixelFormat.Bgr24 or PixelFormat.Rgb48 => 3,
        PixelFormat.GrayAlpha16 => 2,
        PixelFormat.Gray8 or PixelFormat.Mono1 or PixelFormat.Gray16 => 1,
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported pixel format.")
    };

    /// <summary>
    /// True for the formats with 16-bit channels: <see cref="PixelFormat.Rgb48"/>, <see cref="PixelFormat.Rgba64"/> and
    /// <see cref="PixelFormat.Gray16"/>. (<see cref="PixelFormat.GrayAlpha16"/> is 16 bits per <i>pixel</i>, with 8-bit channels.)
    /// </summary>
    public static bool Is16Bit(this PixelFormat format) => format is PixelFormat.Rgb48 or PixelFormat.Rgba64 or PixelFormat.Gray16;

    /// <summary>
    /// True for the formats with an alpha channel: <see cref="PixelFormat.Rgba32"/>, <see cref="PixelFormat.Bgra32"/>,
    /// <see cref="PixelFormat.GrayAlpha16"/> and <see cref="PixelFormat.Rgba64"/>.
    /// </summary>
    public static bool HasAlpha(this PixelFormat format) =>
        format is PixelFormat.Rgba32 or PixelFormat.Bgra32 or PixelFormat.GrayAlpha16 or PixelFormat.Rgba64;

    /// <summary>
    /// True for the gray color family (<see cref="PixelFormat.Gray8"/>, <see cref="PixelFormat.Mono1"/>,
    /// <see cref="PixelFormat.GrayAlpha16"/>, <see cref="PixelFormat.Gray16"/>), whose pixels a gray ICC profile describes;
    /// false for the RGB family (<see cref="PixelFormat.Rgba32"/>, <see cref="PixelFormat.Rgb24"/>,
    /// <see cref="PixelFormat.Bgra32"/>, <see cref="PixelFormat.Bgr24"/>, <see cref="PixelFormat.Rgb48"/>,
    /// <see cref="PixelFormat.Rgba64"/>).
    /// </summary>
    public static bool IsGrayFamily(this PixelFormat format) =>
        format is PixelFormat.Gray8 or PixelFormat.Mono1 or PixelFormat.GrayAlpha16 or PixelFormat.Gray16;

    /// <summary>True for the formats that store color channels in blue, green, red order: <see cref="PixelFormat.Bgra32"/> and <see cref="PixelFormat.Bgr24"/>.</summary>
    internal static bool IsBgr(this PixelFormat format) => format is PixelFormat.Bgra32 or PixelFormat.Bgr24;

    /// <summary>True for the six formats added after <see cref="PixelFormat.Mono1"/>.</summary>
    internal static bool IsExtended(this PixelFormat format) => format > PixelFormat.Mono1;

    /// <summary>
    /// Computes the byte width (stride) of a single scanline for the given image width.
    /// For <see cref="PixelFormat.Mono1"/>, partial trailing bytes are rounded up.
    /// </summary>
    public static int CalculateStride(this PixelFormat format, int width)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);

        return format switch
        {
            PixelFormat.Rgba32 or PixelFormat.Bgra32 => checked(width * 4),
            PixelFormat.Rgb24 or PixelFormat.Bgr24 => checked(width * 3),
            PixelFormat.Gray8 => width,
            PixelFormat.Mono1 => ((width - 1) / 8) + 1, // ceil(width / 8) without overflowing near int.MaxValue
            PixelFormat.GrayAlpha16 or PixelFormat.Gray16 => checked(width * 2),
            PixelFormat.Rgb48 => checked(width * 6),
            PixelFormat.Rgba64 => checked(width * 8),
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
