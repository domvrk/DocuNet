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
    /// The formats with alpha (<see cref="PixelFormat.Rgba32"/>, <see cref="PixelFormat.Bgra32"/>,
    /// <see cref="PixelFormat.GrayAlpha16"/>, <see cref="PixelFormat.Rgba64"/>) are transformed in straight
    /// (unpremultiplied) alpha, all four channels. The opaque formats enter with alpha 1 and the output alpha is discarded.
    /// Gray pixels enter as <c>R = G = B = gray</c>, and the output color is reduced back to gray with the BT.601 weights of
    /// <see cref="RgbaColor.ToGray8"/> (<see cref="Rgba64Color.ToGray16"/> for <see cref="PixelFormat.Gray16"/>);
    /// <see cref="PixelFormat.Mono1"/> works the same with black = 0 and white = 1, and the output gray is white when it is
    /// at least 128. 16-bit formats are computed and rounded at 16-bit precision.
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
        ApplyColorMatrixTo(result, matrix);
        return result;
    }

    /// <summary>Applies <paramref name="matrix"/> into <paramref name="result"/> (same shape; may alias <c>this</c>).</summary>
    internal void ApplyColorMatrixTo(RasterImage result, ColorMatrix matrix)
    {
        if (Format.IsExtended())
        {
            ApplyColorMatrixPerPixel(result, matrix);
            return;
        }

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
            return;
        }

        bool hasAlpha = Format == PixelFormat.Rgba32;
        int bytesPerPixel = hasAlpha ? 4 : 3;
        ParallelRows.ForRange(Width, Height, (startY, endY) =>
        {
            for (int y = startY; y < endY; y++)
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
        });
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
    /// <see cref="ApplyColorMatrix"/>. Only the formats with alpha (see <see cref="PixelFormatExtensions.HasAlpha"/>) change: other formats are returned as an unchanged copy.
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
    public RasterImage Invert()
    {
        RasterImage result = CreateSameShape();
        InvertTo(result);
        return result;
    }

    /// <summary>Bitwise-inverts color channels into <paramref name="result"/> (same shape; may alias <c>this</c>), preserving alpha.</summary>
    internal void InvertTo(RasterImage result)
    {
        int length = Format.CalculateBufferSize(Width, Height);
        ReadOnlySpan<byte> src = _pixels.AsSpan(0, length);
        Span<byte> dst = result._pixels.AsSpan(0, length);

        switch (Format)
        {
            case PixelFormat.Rgb24:
            case PixelFormat.Bgr24:
            case PixelFormat.Gray8:
            case PixelFormat.Rgb48:
            case PixelFormat.Gray16:
                RasterSimd.InvertAllBytes(src, dst);
                break;
            case PixelFormat.Rgba32:
            case PixelFormat.Bgra32:
                RasterSimd.XorRepeating16(src, dst, RasterSimd.InvertRgba32Mask);
                break;
            case PixelFormat.GrayAlpha16:
                RasterSimd.XorRepeating16(src, dst, RasterSimd.InvertGrayAlpha16Mask);
                break;
            case PixelFormat.Rgba64:
                RasterSimd.XorRepeating16(src, dst, RasterSimd.InvertRgba64Mask);
                break;
            case PixelFormat.Mono1:
                RasterSimd.InvertAllBytes(src, dst);
                ZeroMono1Padding(result);
                break;
            default:
                ApplyColorMatrixTo(result, ColorMatrix.CreateInvert());
                break;
        }
    }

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

        RasterImage result = CreateSameShape();
        ApplyGammaTo(result, gamma);
        return result;
    }

    internal void ApplyGammaTo(RasterImage result, double gamma)
    {
        if (gamma is 1.0)
        {
            if (!ReferenceEquals(this, result))
            {
                _pixels.AsSpan(0, Format.CalculateBufferSize(Width, Height)).CopyTo(result._pixels);
            }

            ZeroMono1Padding(result);
            return;
        }

        double exponent = 1.0 / gamma;
        if (Format.Is16Bit())
        {
            ushort[] lut16 = new ushort[65536];
            for (int v = 0; v < lut16.Length; v++)
            {
                lut16[v] = PixelAccess.ToU16(Math.Pow(v / 65535.0, exponent));
            }

            ApplyLut16To(result, lut16);
            return;
        }

        byte[] lut = new byte[256];
        for (int v = 0; v < 256; v++)
        {
            lut[v] = ToUnitByte(Math.Pow(v / 255.0, exponent));
        }

        ApplyLutTo(result, lut);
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

        RasterImage result = CreateSameShape();
        ApplyLevelsTo(result, inputBlack, inputWhite, gamma, outputBlack, outputWhite);
        return result;
    }

    internal void ApplyLevelsTo(RasterImage result, byte inputBlack, byte inputWhite, double gamma, byte outputBlack, byte outputWhite)
    {
        double exponent = 1.0 / gamma;
        double range = inputWhite - inputBlack;
        if (Format.Is16Bit())
        {
            // The levels are on the 8-bit scale; 16-bit values are placed on it as v / 257 and mapped back × 257.
            ushort[] lut16 = new ushort[65536];
            for (int v = 0; v < lut16.Length; v++)
            {
                double t = Math.Clamp(((v / 257.0) - inputBlack) / range, 0.0, 1.0);
                if (exponent is not 1.0)
                {
                    t = Math.Pow(t, exponent);
                }

                lut16[v] = (ushort)Math.Clamp(Math.Round((outputBlack + (t * (outputWhite - outputBlack))) * 257.0, MidpointRounding.AwayFromZero), 0, 65535);
            }

            ApplyLut16To(result, lut16);
            return;
        }

        byte[] lut = new byte[256];
        for (int v = 0; v < 256; v++)
        {
            double t = Math.Clamp((v - inputBlack) / range, 0.0, 1.0);
            if (exponent is not 1.0)
            {
                t = Math.Pow(t, exponent);
            }

            lut[v] = (byte)Math.Clamp(Math.Round(outputBlack + (t * (outputWhite - outputBlack)), MidpointRounding.AwayFromZero), 0, 255);
        }

        ApplyLutTo(result, lut);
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
        if (Format.Is16Bit())
        {
            return HistogramEqualize16();
        }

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
                    if (IsVisible(row, start + i))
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

        if (!TryEqualizationLut(histogram, 255, out long[] table))
        {
            return CopyImageWithZeroPadding(); // one gray level (or no visible pixel): nothing to spread
        }

        byte[] lut = new byte[256];
        for (int v = 0; v < 256; v++)
        {
            lut[v] = (byte)table[v];
        }

        return ApplyLut(lut);
    }

    /// <summary>
    /// <see cref="HistogramEqualize"/> for the 16-bit formats: the histogram has 65536 levels of the 16-bit luma
    /// (<see cref="Rgba64Color.ToGray16"/>; pixels with zero alpha are not counted) and the table maps to 16-bit values.
    /// </summary>
    private RasterImage HistogramEqualize16()
    {
        long[] histogram = new long[65536];
        for (int y = 0; y < Height; y++)
        {
            ReadOnlySpan<byte> row = GetReadOnlyRowSpan(y);
            for (int x = 0; x < Width; x++)
            {
                Rgba64Color color = PixelAccess.Read64(row, Format, x);
                if (color.A != 0)
                {
                    histogram[color.ToGray16()]++;
                }
            }
        }

        if (!TryEqualizationLut(histogram, 65535, out long[] table))
        {
            return CopyImageWithZeroPadding();
        }

        ushort[] lut = new ushort[65536];
        for (int v = 0; v < lut.Length; v++)
        {
            lut[v] = (ushort)table[v];
        }

        return ApplyLut16(lut);
    }

    /// <summary>
    /// The equalization table of <paramref name="histogram"/>: <c>round(max × (cdf(v) − cdfMin) / (count − cdfMin))</c>,
    /// rounded half up in exact integer arithmetic. False when there is nothing to spread (one level, or no pixel).
    /// </summary>
    private static bool TryEqualizationLut(long[] histogram, int max, out long[] table)
    {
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

        table = [];
        if (total == cdfMin)
        {
            return false;
        }

        table = new long[histogram.Length];
        long cdf = 0;
        long span = total - cdfMin;
        for (int v = 0; v < histogram.Length; v++)
        {
            cdf += histogram[v];

            // Exact integer rounding (half up) of (cdf − cdfMin) × max / span; in floating point a midpoint such as
            // 25 × 255 / 50 = 127.5 can land just below and round down. Int128 keeps the product exact for any count.
            Int128 numerator = (Int128)Math.Max(0, cdf - cdfMin) * max;
            (Int128 quotient, Int128 remainder) = Int128.DivRem(numerator, span);
            if (remainder * 2 >= span)
            {
                quotient++;
            }

            table[v] = (long)Int128.Min(quotient, max);
        }

        return true;
    }

    /// <summary>False only for a pixel of a format with alpha whose alpha is 0.</summary>
    private bool IsVisible(ReadOnlySpan<byte> row, int x) => Format switch
    {
        PixelFormat.Rgba32 or PixelFormat.Bgra32 => row[(x * 4) + 3] != 0,
        PixelFormat.GrayAlpha16 => row[(x * 2) + 1] != 0,
        PixelFormat.Rgba64 => PixelAccess.ReadU16(row, (x * 8) + 6) != 0,
        _ => true,
    };

    /// <summary>
    /// <see cref="ApplyColorMatrix"/> for the formats added after <see cref="PixelFormat.Mono1"/>, one pixel at a time in
    /// normalized straight-alpha channels at the format's own precision.
    /// </summary>
    private void ApplyColorMatrixPerPixel(RasterImage result, ColorMatrix m)
    {
        bool hasAlpha = Format.HasAlpha();
        ParallelRows.ForRange(Width, Height, (startY, endY) =>
        {
            for (int y = startY; y < endY; y++)
            {
                ReadOnlySpan<byte> src = GetReadOnlyRowSpan(y);
                Span<byte> dst = result.GetRowSpan(y);
                for (int x = 0; x < Width; x++)
                {
                    PixelAccess.ReadUnit(src, Format, x, out double r, out double g, out double b, out double a);
                    PixelAccess.WriteUnit(
                        dst,
                        Format,
                        x,
                        (r * m.M11) + (g * m.M21) + (b * m.M31) + (a * m.M41) + m.M51,
                        (r * m.M12) + (g * m.M22) + (b * m.M32) + (a * m.M42) + m.M52,
                        (r * m.M13) + (g * m.M23) + (b * m.M33) + (a * m.M43) + m.M53,
                        hasAlpha ? (r * m.M14) + (g * m.M24) + (b * m.M34) + (a * m.M44) + m.M54 : 1.0);
                }
            }
        });
    }

    /// <summary>Returns a copy of this 16-bit image with <paramref name="lut"/> applied to every color channel (not alpha).</summary>
    private RasterImage ApplyLut16(ushort[] lut)
    {
        RasterImage result = CreateSameShape();
        ApplyLut16To(result, lut);
        return result;
    }

    /// <summary>Writes this 16-bit image's pixels into <paramref name="result"/> (same shape; may alias <c>this</c>) with <paramref name="lut"/> applied to every color channel (not alpha).</summary>
    internal void ApplyLut16To(RasterImage result, ushort[] lut)
    {
        bool alpha = Format == PixelFormat.Rgba64;
        int channels = Format.GetChannelCount();
        int rowBytes = Width * channels * 2;
        ParallelRows.ForRange(Width, Height, (startY, endY) =>
        {
            for (int y = startY; y < endY; y++)
            {
                ReadOnlySpan<byte> src = GetReadOnlyRowSpan(y);
                Span<byte> dst = result.GetRowSpan(y);
                for (int i = 0, channel = 0; i < rowBytes; i += 2, channel++)
                {
                    ushort value = PixelAccess.ReadU16(src, i);
                    PixelAccess.WriteU16(dst, i, alpha && (channel & 3) == 3 ? value : lut[value]);
                }
            }
        });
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
            case PixelFormat.Mono1:
                for (int x = 0; x < dst.Length; x++)
                {
                    int sx = start + x;
                    dst[x] = ((row[sx >> 3] >> (7 - (sx & 7))) & 1) != 0 ? (byte)255 : (byte)0;
                }

                break;
            default:
                for (int x = 0; x < dst.Length; x++)
                {
                    dst[x] = PixelAccess.Gray8(row, Format, start + x);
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
    internal void ApplyLutTo(RasterImage result, byte[] lut)
    {
        switch (Format)
        {
            case PixelFormat.Rgba32:
            case PixelFormat.Bgra32:
                ParallelRows.ForRange(Width, Height, (startY, endY) =>
                {
                    int rowBytes = Width * 4;
                    for (int y = startY; y < endY; y++)
                    {
                        ReadOnlySpan<byte> src = GetReadOnlyRowSpan(y);
                        Span<byte> dst = result.GetRowSpan(y);
                        for (int i = 0; i < rowBytes; i += 4)
                        {
                            dst[i] = lut[src[i]];
                            dst[i + 1] = lut[src[i + 1]];
                            dst[i + 2] = lut[src[i + 2]];
                            dst[i + 3] = src[i + 3];
                        }
                    }
                });

                break;
            case PixelFormat.GrayAlpha16:
                ParallelRows.ForRange(Width, Height, (startY, endY) =>
                {
                    int rowBytes = Width * 2;
                    for (int y = startY; y < endY; y++)
                    {
                        ReadOnlySpan<byte> src = GetReadOnlyRowSpan(y);
                        Span<byte> dst = result.GetRowSpan(y);
                        for (int i = 0; i < rowBytes; i += 2)
                        {
                            dst[i] = lut[src[i]];
                            dst[i + 1] = src[i + 1];
                        }
                    }
                });

                break;
            case PixelFormat.Rgb24:
            case PixelFormat.Bgr24:
            case PixelFormat.Gray8:
                ParallelRows.ForRange(Width, Height, (startY, endY) =>
                {
                    int rowBytes = Stride;
                    for (int y = startY; y < endY; y++)
                    {
                        ReadOnlySpan<byte> src = GetReadOnlyRowSpan(y);
                        Span<byte> dst = result.GetRowSpan(y);
                        for (int i = 0; i < rowBytes; i++)
                        {
                            dst[i] = lut[src[i]];
                        }
                    }
                });

                break;
            case PixelFormat.Mono1:
            {
                // Each bit maps independently: white bits become lut[255] >= 128, black bits lut[0] >= 128.
                int length = Format.CalculateBufferSize(Width, Height);
                ReadOnlySpan<byte> src = _pixels.AsSpan(0, length);
                Span<byte> dst = result._pixels;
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
            default:
                throw new InvalidOperationException($"An 8-bit lookup table does not apply to {Format}.");
        }
    }

    /// <summary>Clamps a channel value to <c>[0, 1]</c> and rounds it to 8 bits.</summary>
    private static byte ToUnitByte(double value) => (byte)((Math.Clamp(value, 0.0, 1.0) * 255.0) + 0.5);
}
