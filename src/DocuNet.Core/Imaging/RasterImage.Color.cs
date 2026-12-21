using DocuNet.Core.Internal;

namespace DocuNet.Core.Imaging;

/// <content>
/// Color and tone adjustments: color matrices (brightness, contrast, saturation, hue, lightness, grayscale, sepia,
/// inversion, opacity) and 256-entry lookup-table tone curves (gamma, levels, histogram equalization). Every method
/// returns a newly allocated image of the same size and <see cref="Format"/>, keeping <see cref="DpiX"/>,
/// <see cref="DpiY"/> and the ICC, EXIF and XMP profiles; for <see cref="PixelFormat.Mono1"/> the padding bits at the end
/// of each row are zero.
/// </content>
public sealed partial class RasterImage
{
    /// <summary>
    /// Returns this image with <paramref name="matrix"/> applied to every pixel, with channels scaled to <c>[0, 1]</c>
    /// and the results clamped to <c>[0, 1]</c> and rounded back to 8 bits.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="PixelFormat.Rgba32"/> pixels are transformed in straight (unpremultiplied) alpha, all four channels.
    /// <see cref="PixelFormat.Rgb24"/> pixels enter with alpha 1 and the output alpha is discarded.
    /// <see cref="PixelFormat.Gray8"/> pixels enter as <c>R = G = B = gray</c> with alpha 1, and the output color is reduced
    /// back to gray with the BT.601 weights of <see cref="RgbaColor.ToGray8"/>; <see cref="PixelFormat.Mono1"/> works the
    /// same with black = 0 and white = 1, and the output gray is white when it is at least 128.
    /// </para>
    /// <para>The result keeps <see cref="Format"/>, <see cref="DpiX"/>, <see cref="DpiY"/> and the ICC, EXIF and XMP profiles.</para>
    /// </remarks>
    /// <param name="matrix">The color matrix (every entry finite).</param>
    /// <returns>The transformed image.</returns>
    /// <exception cref="ArgumentException">An entry of <paramref name="matrix"/> is NaN or infinite.</exception>
    public RasterImage ApplyColorMatrix(ColorMatrix matrix)
    {
        if (!matrix.IsFinite)
        {
            throw new ArgumentException("Every entry of the color matrix must be a finite number.", nameof(matrix));
        }

        RasterImage result = CreateSameShape();
        if (Format is PixelFormat.Gray8 or PixelFormat.Mono1)
        {
            byte[] lut = new byte[256];
            for (int v = 0; v < 256; v++)
            {
                double c = v / 255.0;
                // Summed in the same order as the color path, so a gray level maps exactly as the equal RGB pixel does.
                byte r = ToUnitByte((c * matrix.M11) + (c * matrix.M21) + (c * matrix.M31) + matrix.M41 + matrix.M51);
                byte g = ToUnitByte((c * matrix.M12) + (c * matrix.M22) + (c * matrix.M32) + matrix.M42 + matrix.M52);
                byte b = ToUnitByte((c * matrix.M13) + (c * matrix.M23) + (c * matrix.M33) + matrix.M43 + matrix.M53);
                lut[v] = new RgbaColor(r, g, b).ToGray8();
            }

            ApplyLutTo(result, lut);
            return result;
        }

        bool hasAlpha = Format == PixelFormat.Rgba32;
        int bytesPerPixel = hasAlpha ? 4 : 3;
        for (int y = 0; y < Height; y++)
        {
            ReadOnlySpan<byte> src = GetReadOnlyRowSpan(y);
            Span<byte> dst = result.GetRowSpan(y);
            for (int i = 0; i < src.Length; i += bytesPerPixel)
            {
                double r = src[i] / 255.0;
                double g = src[i + 1] / 255.0;
                double b = src[i + 2] / 255.0;
                double a = hasAlpha ? src[i + 3] / 255.0 : 1.0;
                dst[i] = ToUnitByte((r * matrix.M11) + (g * matrix.M21) + (b * matrix.M31) + (a * matrix.M41) + matrix.M51);
                dst[i + 1] = ToUnitByte((r * matrix.M12) + (g * matrix.M22) + (b * matrix.M32) + (a * matrix.M42) + matrix.M52);
                dst[i + 2] = ToUnitByte((r * matrix.M13) + (g * matrix.M23) + (b * matrix.M33) + (a * matrix.M43) + matrix.M53);
                if (hasAlpha)
                {
                    dst[i + 3] = ToUnitByte((r * matrix.M14) + (g * matrix.M24) + (b * matrix.M34) + (a * matrix.M44) + matrix.M54);
                }
            }
        }

        return result;
    }

    /// <summary>Returns this image with R, G and B scaled by <paramref name="amount"/>; see <see cref="ColorMatrix.CreateBrightness"/> and <see cref="ApplyColorMatrix"/>.</summary>
    /// <param name="amount">The factor (finite, at least 0): 1 leaves the image unchanged, 0 makes it black.</param>
    /// <returns>The adjusted image.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="amount"/> is negative, NaN or infinite.</exception>
    public RasterImage Brightness(double amount) => ApplyColorMatrix(ColorMatrix.CreateBrightness(amount));

    /// <summary>Returns this image with its contrast around mid-gray scaled by <paramref name="amount"/>; see <see cref="ColorMatrix.CreateContrast"/> and <see cref="ApplyColorMatrix"/>.</summary>
    /// <param name="amount">The factor (finite, at least 0): 1 leaves the image unchanged, 0 makes it uniform mid-gray.</param>
    /// <returns>The adjusted image.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="amount"/> is negative, NaN or infinite.</exception>
    public RasterImage Contrast(double amount) => ApplyColorMatrix(ColorMatrix.CreateContrast(amount));

    /// <summary>Returns this image with its saturation scaled by <paramref name="amount"/>; see <see cref="ColorMatrix.CreateSaturation"/> and <see cref="ApplyColorMatrix"/>.</summary>
    /// <param name="amount">The factor (finite, at least 0): 1 leaves the image unchanged, 0 makes it gray.</param>
    /// <returns>The adjusted image.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="amount"/> is negative, NaN or infinite.</exception>
    public RasterImage Saturation(double amount) => ApplyColorMatrix(ColorMatrix.CreateSaturation(amount));

    /// <summary>Returns this image with its hue rotated by <paramref name="degrees"/>; see <see cref="ColorMatrix.CreateHue"/> and <see cref="ApplyColorMatrix"/>.</summary>
    /// <param name="degrees">The rotation in degrees (finite).</param>
    /// <returns>The adjusted image.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="degrees"/> is NaN or infinite.</exception>
    public RasterImage Hue(double degrees) => ApplyColorMatrix(ColorMatrix.CreateHue(degrees));

    /// <summary>Returns this image moved towards black or white; see <see cref="ColorMatrix.CreateLightness"/> and <see cref="ApplyColorMatrix"/>.</summary>
    /// <param name="amount">The lightness (finite, at least 0): 1 leaves the image unchanged, 0 makes it black, 2 white.</param>
    /// <returns>The adjusted image.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="amount"/> is negative, NaN or infinite.</exception>
    public RasterImage Lightness(double amount) => ApplyColorMatrix(ColorMatrix.CreateLightness(amount));

    /// <summary>
    /// Returns this image with its alpha scaled by <paramref name="amount"/>; see <see cref="ColorMatrix.CreateOpacity"/> and
    /// <see cref="ApplyColorMatrix"/>. Only <see cref="PixelFormat.Rgba32"/> has alpha: other formats are returned as an unchanged copy.
    /// </summary>
    /// <param name="amount">The opacity, from 0 to 1.</param>
    /// <returns>The adjusted image.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="amount"/> is not a finite number from 0 to 1.</exception>
    public RasterImage Opacity(double amount) => ApplyColorMatrix(ColorMatrix.CreateOpacity(amount));

    /// <summary>
    /// Returns this image with R, G and B inverted (<c>255 − value</c>, exactly), alpha unchanged; see <see cref="ColorMatrix.CreateInvert"/>.
    /// For <see cref="PixelFormat.Mono1"/> every pixel bit is flipped.
    /// </summary>
    /// <returns>The inverted image.</returns>
    public RasterImage Invert() => ApplyColorMatrix(ColorMatrix.CreateInvert());

    /// <summary>Returns this image blended with its sepia tone; see <see cref="ColorMatrix.CreateSepia"/> and <see cref="ApplyColorMatrix"/>.</summary>
    /// <param name="amount">The strength, from 0 (unchanged) to 1 (full sepia).</param>
    /// <returns>The adjusted image.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="amount"/> is not a finite number from 0 to 1.</exception>
    public RasterImage Sepia(double amount = 1.0) => ApplyColorMatrix(ColorMatrix.CreateSepia(amount));

    /// <summary>
    /// Returns this image with its colors replaced by their luma (in the same pixel format, so an RGB image stays RGB
    /// with <c>R = G = B</c>); see <see cref="ColorMatrix.CreateGrayscale"/> and <see cref="ApplyColorMatrix"/>. Use
    /// <see cref="ConvertTo(PixelFormat, byte)"/> to change the pixel format to <see cref="PixelFormat.Gray8"/> instead.
    /// </summary>
    /// <param name="mode">The luma weights.</param>
    /// <returns>The adjusted image.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode"/> is not a defined <see cref="GrayscaleMode"/>.</exception>
    public RasterImage Grayscale(GrayscaleMode mode = GrayscaleMode.Bt709) => ApplyColorMatrix(ColorMatrix.CreateGrayscale(mode));

    /// <summary>
    /// Returns this image with a gamma curve applied to R, G and B (or gray) through a 256-entry lookup table:
    /// <c>out = 255 × (in / 255)^(1 / gamma)</c>, rounded. Values above 1 brighten midtones, values below 1 darken them;
    /// black and white are unchanged. Alpha is unchanged.
    /// </summary>
    /// <remarks>
    /// The result keeps <see cref="Format"/>, <see cref="DpiX"/>, <see cref="DpiY"/> and the ICC, EXIF and XMP profiles; a
    /// <paramref name="gamma"/> of 1 returns an unchanged copy. A <see cref="PixelFormat.Mono1"/> image holds only black
    /// and white, so it is returned unchanged (with zeroed row padding bits).
    /// </remarks>
    /// <param name="gamma">The gamma (finite, greater than zero).</param>
    /// <returns>The adjusted image.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="gamma"/> is not a finite number greater than zero.</exception>
    public RasterImage Gamma(double gamma)
    {
        Guard.ThrowIfNotFinitePositive(gamma);
        if (gamma is 1.0)
        {
            return CopyImageWithZeroPadding();
        }

        byte[] lut = new byte[256];
        double exponent = 1.0 / gamma;
        for (int v = 0; v < 256; v++)
        {
            lut[v] = ToUnitByte(Math.Pow(v / 255.0, exponent));
        }

        return ApplyLut(lut);
    }

    /// <summary>
    /// Returns this image with a levels adjustment applied to R, G and B (or gray) through a 256-entry lookup table: input
    /// values are stretched so that <paramref name="inputBlack"/> maps to 0 and <paramref name="inputWhite"/> to 1
    /// (clamping outside that range), shaped by <c>t^(1 / gamma)</c>, and mapped to
    /// <c>outputBlack + t × (outputWhite − outputBlack)</c>, rounded. Alpha is unchanged.
    /// </summary>
    /// <remarks>
    /// <paramref name="outputBlack"/> may exceed <paramref name="outputWhite"/>, which inverts the tones. The result keeps
    /// <see cref="Format"/>, <see cref="DpiX"/>, <see cref="DpiY"/> and the ICC, EXIF and XMP profiles; for
    /// <see cref="PixelFormat.Mono1"/>, black and white are mapped through the table and thresholded at 128.
    /// </remarks>
    /// <param name="inputBlack">The input level that becomes <paramref name="outputBlack"/> (and everything below it).</param>
    /// <param name="inputWhite">The input level that becomes <paramref name="outputWhite"/> (and everything above it); greater than <paramref name="inputBlack"/>.</param>
    /// <param name="gamma">The midtone gamma (finite, greater than zero; 1 is linear).</param>
    /// <param name="outputBlack">The output level for <paramref name="inputBlack"/>.</param>
    /// <param name="outputWhite">The output level for <paramref name="inputWhite"/>.</param>
    /// <returns>The adjusted image.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="inputWhite"/> is not greater than <paramref name="inputBlack"/>, or <paramref name="gamma"/> is not
    /// a finite number greater than zero.
    /// </exception>
    public RasterImage Levels(byte inputBlack, byte inputWhite, double gamma = 1.0, byte outputBlack = 0, byte outputWhite = 255)
    {
        if (inputWhite <= inputBlack)
        {
            throw new ArgumentOutOfRangeException(nameof(inputWhite), inputWhite, "The input white level must be greater than the input black level.");
        }

        Guard.ThrowIfNotFinitePositive(gamma);

        byte[] lut = new byte[256];
        double exponent = 1.0 / gamma;
        double range = inputWhite - inputBlack;
        for (int v = 0; v < 256; v++)
        {
            double t = Math.Clamp((v - inputBlack) / range, 0.0, 1.0);
            if (exponent is not 1.0)
            {
                t = Math.Pow(t, exponent);
            }

            lut[v] = (byte)Math.Clamp(Math.Round(outputBlack + (t * (outputWhite - outputBlack)), MidpointRounding.AwayFromZero), 0, 255);
        }

        return ApplyLut(lut);
    }

    /// <summary>
    /// Returns this image with its tones spread by global histogram equalization: the cumulative histogram of the gray
    /// level (BT.601 luma of <see cref="RgbaColor.ToGray8"/> for color images) becomes a 256-entry lookup table,
    /// <c>lut[v] = round(255 × (cdf(v) − cdfMin) / (count − cdfMin))</c>, where <c>cdfMin</c> is the count of the darkest
    /// level present.
    /// </summary>
    /// <remarks>
    /// <para>
    /// For color images the same table is applied to R, G and B, which stretches the tones while keeping the
    /// channels in order (hues are approximately kept). For <see cref="PixelFormat.Rgba32"/>, only pixels with a nonzero
    /// alpha are counted, and alpha is unchanged.
    /// </para>
    /// <para>
    /// An image with a single gray level (or with no visible pixel) has nothing to spread and is returned as an unchanged
    /// copy. A <see cref="PixelFormat.Mono1"/> image is always unchanged (black stays 0, white stays 255). The result keeps
    /// <see cref="Format"/>, <see cref="DpiX"/>, <see cref="DpiY"/> and the ICC, EXIF and XMP profiles.
    /// </para>
    /// </remarks>
    /// <returns>The equalized image.</returns>
    public RasterImage HistogramEqualize()
    {
        long[] histogram = new long[256];
        byte[] gray = new byte[Math.Min(Width, LuminanceChunk)];
        for (int y = 0; y < Height; y++)
        {
            ReadOnlySpan<byte> row = GetReadOnlyRowSpan(y);
            for (int start = 0; start < Width; start += gray.Length)
            {
                int count = Math.Min(gray.Length, Width - start);
                Span<byte> chunk = gray.AsSpan(0, count);
                GrayChunk(row, start, chunk);
                for (int i = 0; i < count; i++)
                {
                    if (Format != PixelFormat.Rgba32 || row[((start + i) * 4) + 3] != 0)
                    {
                        histogram[chunk[i]]++;
                    }
                }

                if (start > Width - gray.Length)
                {
                    break; // the last chunk; also keeps start + gray.Length from overflowing
                }
            }
        }

        long total = 0;
        long cdfMin = 0;
        foreach (long count in histogram)
        {
            if (cdfMin == 0)
            {
                cdfMin = count;
            }

            total += count;
        }

        if (total == cdfMin)
        {
            return CopyImageWithZeroPadding(); // one gray level (or no visible pixel): nothing to spread
        }

        byte[] lut = new byte[256];
        long cdf = 0;
        long span = total - cdfMin;
        for (int v = 0; v < 256; v++)
        {
            cdf += histogram[v];

            // Exact integer rounding (half up) of (cdf − cdfMin) × 255 / span; in floating point a midpoint such as
            // 25 × 255 / 50 = 127.5 can land just below and round down. Int128 keeps the product exact for any count.
            Int128 numerator = (Int128)Math.Max(0, cdf - cdfMin) * 255;
            (Int128 quotient, Int128 remainder) = Int128.DivRem(numerator, span);
            if (remainder * 2 >= span)
            {
                quotient++;
            }

            lut[v] = (byte)Int128.Min(quotient, 255);
        }

        return ApplyLut(lut);
    }

    /// <summary>Writes the BT.601 gray level (alpha ignored, as in <see cref="ConvertTo(PixelFormat, byte)"/>) of <c>dst.Length</c> pixels from column <paramref name="start"/>.</summary>
    private void GrayChunk(ReadOnlySpan<byte> row, int start, Span<byte> dst)
    {
        switch (Format)
        {
            case PixelFormat.Rgba32:
                for (int x = 0, i = start * 4; x < dst.Length; x++, i += 4)
                {
                    dst[x] = (byte)(((77 * row[i]) + (150 * row[i + 1]) + (29 * row[i + 2]) + 128) >> 8);
                }

                break;
            case PixelFormat.Rgb24:
                for (int x = 0, i = start * 3; x < dst.Length; x++, i += 3)
                {
                    dst[x] = (byte)(((77 * row[i]) + (150 * row[i + 1]) + (29 * row[i + 2]) + 128) >> 8);
                }

                break;
            case PixelFormat.Gray8:
                row.Slice(start, dst.Length).CopyTo(dst);
                break;
            default:
                for (int x = 0; x < dst.Length; x++)
                {
                    int sx = start + x;
                    dst[x] = ((row[sx >> 3] >> (7 - (sx & 7))) & 1) != 0 ? (byte)255 : (byte)0;
                }

                break;
        }
    }

    /// <summary>A new image with this image's size, format, resolution and profiles, and a zeroed pixel buffer.</summary>
    private RasterImage CreateSameShape() =>
        new(Width, Height, Format, DpiX, DpiY) { IccProfileData = IccProfileData, ExifProfileData = ExifProfileData, XmpProfileData = XmpProfileData };

    /// <summary>Returns a copy of this image with <paramref name="lut"/> applied to every color channel (not alpha).</summary>
    private RasterImage ApplyLut(byte[] lut)
    {
        RasterImage result = CreateSameShape();
        ApplyLutTo(result, lut);
        return result;
    }

    /// <summary>
    /// Writes this image's pixels into <paramref name="result"/> (same shape, zeroed) with <paramref name="lut"/> applied to
    /// R, G and B (alpha copied) or to gray; <see cref="PixelFormat.Mono1"/> maps 0 and 255 and thresholds at 128.
    /// </summary>
    private void ApplyLutTo(RasterImage result, byte[] lut)
    {
        int length = Format.CalculateBufferSize(Width, Height);
        ReadOnlySpan<byte> src = _pixels.AsSpan(0, length);
        Span<byte> dst = result._pixels;
        switch (Format)
        {
            case PixelFormat.Rgba32:
                for (int i = 0; i < length; i += 4)
                {
                    dst[i] = lut[src[i]];
                    dst[i + 1] = lut[src[i + 1]];
                    dst[i + 2] = lut[src[i + 2]];
                    dst[i + 3] = src[i + 3];
                }

                break;
            case PixelFormat.Rgb24:
            case PixelFormat.Gray8:
                for (int i = 0; i < length; i++)
                {
                    dst[i] = lut[src[i]];
                }

                break;
            default:
            {
                // Each bit maps independently: white bits become lut[255] >= 128, black bits lut[0] >= 128.
                bool whiteStaysWhite = lut[255] >= 128;
                bool blackBecomesWhite = lut[0] >= 128;
                for (int i = 0; i < length; i++)
                {
                    int bits = src[i];
                    dst[i] = (byte)((whiteStaysWhite ? bits : 0) | (blackBecomesWhite ? ~bits : 0));
                }

                ZeroMono1Padding(result);
                break;
            }
        }
    }

    /// <summary>Clamps a channel value to <c>[0, 1]</c> and rounds it to 8 bits.</summary>
    private static byte ToUnitByte(double value) => (byte)((Math.Clamp(value, 0.0, 1.0) * 255.0) + 0.5);
}
