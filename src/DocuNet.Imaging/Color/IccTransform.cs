using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using DocuNet.Core.Imaging;

namespace DocuNet.Imaging.Color;

/// <summary>
/// A precomputed conversion from a Matrix/TRC RGB or gray TRC profile to sRGB:
/// device value → tone curve (linear light) → colorant matrix (PCS XYZ, D50) → Bradford adaptation to D65 →
/// linear sRGB → sRGB transfer function.
/// </summary>
/// <remarks>
/// <para>
/// The three linear stages are folded into one 3×3 matrix; the curves become 256-entry tables for 8-bit pixels, and
/// the sRGB encoding a 16K-entry table, so a pixel costs three lookups, nine multiplies and three more lookups.
/// For larger images the products come from tables too, and are added with SIMD (<see cref="ConvertLargeRgb"/>).
/// </para>
/// <para>
/// The profile's own curves (whose <c>curv</c> tables may hold up to millions of entries) are not retained: each
/// channel keeps only its 256-entry table and a <see cref="SampleCount"/>-point resampling (interpolated linearly) for
/// full-precision single colors, so a transform has a small fixed size whatever the profile it came from.
/// </para>
/// </remarks>
internal sealed class IccTransform
{
    private const int EncodeLutSize = 16384;

    /// <summary>
    /// The pixels from which <see cref="ConvertLargeRgb"/> is used: about where even the first conversion of a process
    /// gains more from it than its compilation takes (some 3 ms).
    /// </summary>
    private const int LargeImagePixels = 100_000;

    /// <summary>Points of the resampled curve kept per channel for <see cref="ToSrgb"/>.</summary>
    internal const int SampleCount = 1024;

    /// <summary>The approximate number of bytes a transform retains (tables of up to three channels).</summary>
    internal const int RetainedBytes = 3 * (SampleCount + 256) * sizeof(float);

    /// <summary>Linear light (0..1, in 1/16383 steps) → 8-bit sRGB.</summary>
    private static readonly byte[] EncodeLut = BuildEncodeLut();

    /// <summary>CIE XYZ (D65) → linear sRGB (IEC 61966-2-1, row-major).</summary>
    private static readonly double[] XyzToLinearSrgb =
    [
        3.2404542, -1.5371385, -0.4985314,
        -0.9692660, 1.8760108, 0.0415560,
        0.0556434, -0.2040259, 1.0572252,
    ];

    private readonly float[][] _samples; // per channel: the curve at SampleCount evenly spaced points
    private readonly float[][] _luts; // per channel: the curve at the 256 values of an 8-bit sample
    private readonly double[] _matrix; // device linear RGB → linear sRGB (RGB profiles only)
    private readonly bool _labPcs; // gray profiles with a Lab PCS: the curve gives L*/100, not Y

    private IccTransform(IccCurve[] curves, double[] matrix, bool labPcs)
    {
        _samples = Array.ConvertAll(curves, Resample);
        _luts = Array.ConvertAll(curves, c => c.BuildLut256());
        _matrix = matrix;
        _labPcs = labPcs;
    }

    /// <summary>True for a single-channel (gray TRC) transform.</summary>
    public bool IsGray => _luts.Length == 1;

    /// <summary>The number of input components (1 or 3).</summary>
    public int Components => _luts.Length;

    /// <summary>Builds the transform of a Matrix/TRC RGB or gray TRC profile; null for any other profile.</summary>
    public static IccTransform? TryCreate(IccProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.RgbCurves is { } curves)
        {
            double[] deviceToPcs =
            [
                profile.RedColorant!.Value.X, profile.GreenColorant!.Value.X, profile.BlueColorant!.Value.X,
                profile.RedColorant.Value.Y, profile.GreenColorant.Value.Y, profile.BlueColorant.Value.Y,
                profile.RedColorant.Value.Z, profile.GreenColorant.Value.Z, profile.BlueColorant.Value.Z,
            ];

            double[] adapt = Matrix3.Bradford(PcsWhite(profile), IccXyz.D65);
            double[] matrix = Matrix3.Multiply(XyzToLinearSrgb, Matrix3.Multiply(adapt, deviceToPcs));
            return Matrix3.IsFinite(matrix) ? new IccTransform(curves, matrix, labPcs: false) : null;
        }

        if (profile.GrayCurve is { } gray)
        {
            return new IccTransform([gray], [], profile.ProfileConnectionSpace == IccPcs.Lab);
        }

        return null;
    }

    /// <summary>
    /// The PCS white the colorants are relative to: the header illuminant when it is a plausible white (it is D50 in
    /// every conforming profile), D50 otherwise.
    /// </summary>
    private static IccXyz PcsWhite(IccProfile profile)
    {
        IccXyz w = profile.Illuminant;
        return w.X is > 0.5 and < 1.5 && Math.Abs(w.Y - 1.0) < 0.01 && w.Z is > 0.3 and < 1.5 ? w : IccXyz.D50;
    }

    /// <summary>Converts unit-range device components to unit-range (gamma-encoded) sRGB, at full precision.</summary>
    public (double R, double G, double B) ToSrgb(ReadOnlySpan<double> components)
    {
        if (IsGray)
        {
            double v = Encode(GrayToLuminance(Evaluate(_samples[0], At(components, 0))));
            return (v, v, v);
        }

        double r = Evaluate(_samples[0], At(components, 0));
        double g = Evaluate(_samples[1], At(components, 1));
        double b = Evaluate(_samples[2], At(components, 2));
        double[] m = _matrix;
        return (
            Encode((m[0] * r) + (m[1] * g) + (m[2] * b)),
            Encode((m[3] * r) + (m[4] * g) + (m[5] * b)),
            Encode((m[6] * r) + (m[7] * g) + (m[8] * b)));
    }

    /// <summary>
    /// Returns a new image with the pixels converted to sRGB and no ICC profile; the EXIF and XMP profiles, which do not
    /// depend on the color space, are kept. Supports <c>Rgb24</c> and
    /// <c>Rgba32</c> (alpha copied unchanged) for RGB transforms, <c>Gray8</c> and <c>GrayAlpha16</c> for gray ones; the
    /// other formats of the same family keep their format but are converted at 8-bit precision (BGR through RGB, 16-bit
    /// channels rounded to 8 bits and widened back).
    /// </summary>
    public RasterImage Apply(RasterImage source)
    {
        if (source.Format == PixelFormat.GrayAlpha16 && IsGray)
        {
            return ApplyGrayAlpha(source);
        }

        if (source.Format.IsExtended())
        {
            // The transform works on 8-bit samples: BGR is swapped through RGB (lossless), and 16-bit channels are
            // rounded to 8 bits, converted, and widened back (× 257) so the result keeps the source's format.
            PixelFormat working = source.Format switch
            {
                PixelFormat.Bgra32 or PixelFormat.Rgba64 => PixelFormat.Rgba32,
                PixelFormat.Gray16 => PixelFormat.Gray8,
                _ => PixelFormat.Rgb24,
            };
            RasterImage converted = Apply(source.ConvertTo(working)).ConvertTo(source.Format);
            if (source.Format == PixelFormat.Rgba64)
            {
                CopyAlpha64(source, converted);
            }

            return converted;
        }

        var result = new RasterImage(source.Width, source.Height, source.Format, source.DpiX, source.DpiY);
        if (IsGray)
        {
            byte[] table = GrayTable();
            for (int y = 0; y < source.Height; y++)
            {
                ReadOnlySpan<byte> src = source.GetReadOnlyRowSpan(y);
                Span<byte> dst = result.GetRowSpan(y);
                for (int x = 0; x < source.Width; x++)
                {
                    dst[x] = table[src[x]];
                }
            }

            return KeepMetadata(source, result);
        }

        if ((long)source.Width * source.Height >= LargeImagePixels)
        {
            ConvertLargeRgb(source, result, Vector256.IsHardwareAccelerated);
        }
        else
        {
            ConvertRgbRows(source, result, 0, source.Height);
        }

        return KeepMetadata(source, result);
    }

    /// <summary>The freshly converted <paramref name="result"/> with the EXIF and XMP profiles (not the ICC one) of <paramref name="source"/>.</summary>
    private static RasterImage KeepMetadata(RasterImage source, RasterImage result) =>
        result.WithMetadataSharingBuffer(source.GetExifProfileBytes(), source.GetXmpProfileBytes());

    /// <summary>Converts the gray samples of a <c>GrayAlpha16</c> image through this gray transform; alpha is copied.</summary>
    private RasterImage ApplyGrayAlpha(RasterImage source)
    {
        var result = new RasterImage(source.Width, source.Height, source.Format, source.DpiX, source.DpiY);
        byte[] table = GrayTable();
        for (int y = 0; y < source.Height; y++)
        {
            ReadOnlySpan<byte> src = source.GetReadOnlyRowSpan(y);
            Span<byte> dst = result.GetRowSpan(y);
            for (int i = 0; i < source.Width * 2; i += 2)
            {
                dst[i] = table[src[i]];
                dst[i + 1] = src[i + 1];
            }
        }

        return KeepMetadata(source, result);
    }

    /// <summary>
    /// Converts, in place, an <c>Rgb24</c> or <c>Rgba32</c> image (or, at 16 bits, <c>Rgb48</c>/<c>Rgba64</c>) whose color
    /// channels all hold the same gray value (gray samples expanded to RGB, e.g. for an alpha channel) through this gray
    /// transform; alpha is untouched. For callers that own a freshly decoded image.
    /// </summary>
    public void ApplyGrayToExpandedRgbInPlace(RasterImage image, IccCurve? exactGrayCurve = null)
    {
        if (!IsGray || image.Format is not (PixelFormat.Rgb24 or PixelFormat.Rgba32 or PixelFormat.Rgb48 or PixelFormat.Rgba64))
        {
            throw new InvalidOperationException("Only a gray transform applies to gray samples expanded to RGB.");
        }

        if (image.Format.Is16Bit())
        {
            ApplyGrayToExpandedRgb16InPlace(image, exactGrayCurve);
            return;
        }

        byte[] table = GrayTable();
        int bpp = image.Format == PixelFormat.Rgba32 ? 4 : 3;
        for (int y = 0; y < image.Height; y++)
        {
            Span<byte> row = image.GetRowSpan(y);
            for (int x = 0, i = 0; x < image.Width; x++, i += bpp)
            {
                row[i] = table[row[i]];
                row[i + 1] = table[row[i + 1]];
                row[i + 2] = table[row[i + 2]];
            }
        }
    }

    /// <summary>
    /// The 16-bit variant of <see cref="ApplyGrayToExpandedRgbInPlace"/> for <c>Rgb48</c>/<c>Rgba64</c>: each gray sample
    /// goes directly through the profile's gray curve (when provided) and the sRGB encoding at full precision; 16-bit
    /// alpha is untouched.
    /// </summary>
    private void ApplyGrayToExpandedRgb16InPlace(RasterImage image, IccCurve? exactGrayCurve)
    {
        int bpp = image.Format.GetBytesPerPixel();
        ushort[] table = new ushort[65536];
        for (int v = 0; v < table.Length; v++)
        {
            table[v] = Gray16ToSrgb16((ushort)v, exactGrayCurve);
        }

        for (int y = 0; y < image.Height; y++)
        {
            Span<byte> row = image.GetRowSpan(y);
            for (int x = 0, i = 0; x < image.Width; x++, i += bpp)
            {
                for (int c = i; c < i + 6; c += 2)
                {
                    Span<byte> sample = row.Slice(c, 2);
                    BinaryPrimitives.WriteUInt16LittleEndian(sample, table[BinaryPrimitives.ReadUInt16LittleEndian(sample)]);
                }
            }
        }
    }

    /// <summary>One 16-bit gray sample through this gray transform to a 16-bit sRGB value, at full precision.</summary>
    private ushort Gray16ToSrgb16(ushort value, IccCurve? exactGrayCurve)
    {
        double input = value / 65535.0;
        double raw = exactGrayCurve is not null ? exactGrayCurve.Evaluate(input) : Evaluate(_samples[0], input);
        double v = Encode(GrayToLuminance(raw));
        return (ushort)((v * 65535.0) + 0.5);
    }

    /// <summary>Copies the 16-bit alpha samples of an <c>Rgba64</c> image into another of the same size, bit-exactly.</summary>
    private static void CopyAlpha64(RasterImage source, RasterImage destination)
    {
        for (int y = 0; y < source.Height; y++)
        {
            ReadOnlySpan<byte> src = source.GetReadOnlyRowSpan(y);
            Span<byte> dst = destination.GetRowSpan(y);
            for (int i = 6; i < source.Width * 8; i += 8)
            {
                dst[i] = src[i];
                dst[i + 1] = src[i + 1];
            }
        }
    }

    /// <summary>The 8-bit gray → 8-bit sRGB table of a gray transform.</summary>
    private byte[] GrayTable()
    {
        byte[] table = new byte[256];
        for (int i = 0; i < table.Length; i++)
        {
            table[i] = EncodeByte(GrayToLuminance(_luts[0][i]));
        }

        return table;
    }

    /// <summary>A curve sampled at <see cref="SampleCount"/> evenly spaced points over 0..1.</summary>
    private static float[] Resample(IccCurve curve)
    {
        float[] samples = new float[SampleCount];
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = (float)curve.Evaluate(i / (double)(SampleCount - 1));
        }

        return samples;
    }

    /// <summary>A resampled curve at <paramref name="x"/> (0..1), interpolated linearly.</summary>
    private static double Evaluate(float[] samples, double x)
    {
        double position = Math.Clamp(x, 0, 1) * (samples.Length - 1);
        int i = Math.Min((int)position, samples.Length - 2);
        double fraction = position - i;
        return (samples[i] * (1 - fraction)) + (samples[i + 1] * fraction);
    }

    /// <summary>
    /// Converts an <c>Rgb24</c> or <c>Rgba32</c> image into <paramref name="result"/> with bands of rows in parallel, by
    /// <see cref="ConvertRgbRowsSimd"/> when <paramref name="simd"/> and by <see cref="ConvertRgbRows"/> otherwise. Both
    /// give the same bytes.
    /// </summary>
    internal void ConvertLargeRgb(RasterImage source, RasterImage result, bool simd)
    {
        Vector256<double>[]? products = simd ? BuildProducts() : null;
        ParallelRows.ForRange(source.Width, source.Height, (startY, endY) =>
        {
            if (products is not null)
            {
                ConvertRgbRowsSimd(source, result, startY, endY, products, EncodeLut);
            }
            else
            {
                ConvertRgbRows(source, result, startY, endY);
            }
        });
    }

    private void ConvertRgbRows(RasterImage source, RasterImage result, int startY, int endY)
    {
        int bpp = source.Format == PixelFormat.Rgba32 ? 4 : 3;
        for (int y = startY; y < endY; y++)
        {
            ConvertRgbRow(source.GetReadOnlyRowSpan(y), result.GetRowSpan(y), source.Width, bpp);
        }
    }

    private void ConvertRgbRow(ReadOnlySpan<byte> src, Span<byte> dst, int width, int bpp)
    {
        float[] lr = _luts[0], lg = _luts[1], lb = _luts[2];
        double[] m = _matrix;
        for (int x = 0, i = 0; x < width; x++, i += bpp)
        {
            double r = lr[src[i]];
            double g = lg[src[i + 1]];
            double b = lb[src[i + 2]];
            dst[i] = EncodeByte((m[0] * r) + (m[1] * g) + (m[2] * b));
            dst[i + 1] = EncodeByte((m[3] * r) + (m[4] * g) + (m[5] * b));
            dst[i + 2] = EncodeByte((m[6] * r) + (m[7] * g) + (m[8] * b));
            if (bpp == 4)
            {
                dst[i + 3] = src[i + 3];
            }
        }
    }

    /// <summary>
    /// What each sample value of each channel adds to a pixel's linear sRGB (R, G, B, 0): its curve value times its
    /// column of the matrix. The 256 vectors of red come first, then those of green and blue.
    /// </summary>
    private Vector256<double>[] BuildProducts()
    {
        var products = new Vector256<double>[3 * 256];
        for (int channel = 0; channel < 3; channel++)
        {
            Vector256<double> column = Vector256.Create(_matrix[channel], _matrix[channel + 3], _matrix[channel + 6], 0);
            float[] lut = _luts[channel];
            for (int value = 0; value < lut.Length; value++)
            {
                products[(channel * 256) + value] = column * Vector256.Create((double)lut[value]);
            }
        }

        return products;
    }

    /// <summary>
    /// <see cref="ConvertRgbRows"/> with the three channels of a pixel computed together: the same products, added in the
    /// same order, so the result is identical. Compiled fully optimized from the first call, because a process may
    /// convert just one large photo.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ConvertRgbRowsSimd(
        RasterImage source, RasterImage result, int startY, int endY, Vector256<double>[] products, byte[] encodeLut)
    {
        int bpp = source.Format == PixelFormat.Rgba32 ? 4 : 3;
        ReadOnlySpan<Vector256<double>> red = products.AsSpan(0, 256);
        ReadOnlySpan<Vector256<double>> green = products.AsSpan(256, 256);
        ReadOnlySpan<Vector256<double>> blue = products.AsSpan(512, 256);
        Vector256<double> scale = Vector256.Create((double)(EncodeLutSize - 1));
        Vector256<double> half = Vector256.Create(0.5);

        // 2^52: added to a smaller non-negative integer, it leaves that integer in the low bits of the double.
        Vector256<double> toInteger = Vector256.Create(4503599627370496.0);
        for (int y = startY; y < endY; y++)
        {
            ReadOnlySpan<byte> src = source.GetReadOnlyRowSpan(y);
            Span<byte> dst = result.GetRowSpan(y);
            for (int i = 0; i + bpp <= src.Length; i += bpp)
            {
                Vector256<double> linear = red[src[i]] + green[src[i + 1]] + blue[src[i + 2]];
                linear &= Vector256.GreaterThan(linear, Vector256<double>.Zero); // negative and NaN → 0
                linear = Vector256.Min(linear, Vector256<double>.One);
                Vector256<ulong> index = (Vector256.Floor((linear * scale) + half) + toInteger).AsUInt64();
                dst[i] = encodeLut[(ushort)index.GetElement(0)];
                dst[i + 1] = encodeLut[(ushort)index.GetElement(1)];
                dst[i + 2] = encodeLut[(ushort)index.GetElement(2)];
                if (bpp == 4)
                {
                    dst[i + 3] = src[i + 3];
                }
            }
        }
    }

    /// <summary>Gray curve output → relative luminance Y (CIE L* → Y for a Lab PCS).</summary>
    private double GrayToLuminance(double value)
    {
        if (!_labPcs)
        {
            return value;
        }

        double fy = ((value * 100) + 16) / 116;
        return fy > 6.0 / 29 ? fy * fy * fy : 3 * (6.0 / 29) * (6.0 / 29) * (fy - (4.0 / 29));
    }

    private static double At(ReadOnlySpan<double> c, int i) => i < c.Length && double.IsFinite(c[i]) ? c[i] : 0;

    private static byte EncodeByte(double linear)
    {
        if (double.IsNaN(linear) || linear <= 0)
        {
            return 0; // also NaN
        }

        return linear >= 1 ? (byte)255 : EncodeLut[(int)((linear * (EncodeLutSize - 1)) + 0.5)];
    }

    /// <summary>The sRGB transfer function (IEC 61966-2-1), clamped to 0..1.</summary>
    internal static double Encode(double linear)
    {
        if (double.IsNaN(linear) || linear <= 0)
        {
            return 0;
        }

        if (linear >= 1)
        {
            return 1;
        }

        return linear <= 0.0031308 ? 12.92 * linear : (1.055 * Math.Pow(linear, 1 / 2.4)) - 0.055;
    }

    private static byte[] BuildEncodeLut()
    {
        byte[] lut = new byte[EncodeLutSize];
        for (int i = 0; i < lut.Length; i++)
        {
            lut[i] = (byte)Math.Round(Encode(i / (double)(EncodeLutSize - 1)) * 255);
        }

        return lut;
    }
}

/// <summary>Row-major 3×3 matrix helpers.</summary>
internal static class Matrix3
{
    /// <summary>The Bradford cone response matrix (XYZ → sharpened LMS).</summary>
    private static readonly double[] BradfordCone =
    [
        0.8951, 0.2664, -0.1614,
        -0.7502, 1.7135, 0.0367,
        0.0389, -0.0685, 1.0296,
    ];

    private static readonly double[] BradfordConeInverse = Invert(BradfordCone)!;

    /// <summary>The Bradford chromatic adaptation matrix mapping XYZ under <paramref name="source"/> white to <paramref name="target"/> white.</summary>
    public static double[] Bradford(IccXyz source, IccXyz target)
    {
        double[] s = Apply(BradfordCone, source.X, source.Y, source.Z);
        double[] t = Apply(BradfordCone, target.X, target.Y, target.Z);
        double[] scale = [t[0] / s[0], 0, 0, 0, t[1] / s[1], 0, 0, 0, t[2] / s[2]];
        return Multiply(BradfordConeInverse, Multiply(scale, BradfordCone));
    }

    public static double[] Multiply(double[] a, double[] b)
    {
        double[] r = new double[9];
        for (int row = 0; row < 3; row++)
        {
            for (int col = 0; col < 3; col++)
            {
                r[(row * 3) + col] = (a[row * 3] * b[col]) + (a[(row * 3) + 1] * b[3 + col]) + (a[(row * 3) + 2] * b[6 + col]);
            }
        }

        return r;
    }

    public static double[] Apply(double[] m, double x, double y, double z) =>
    [
        (m[0] * x) + (m[1] * y) + (m[2] * z),
        (m[3] * x) + (m[4] * y) + (m[5] * z),
        (m[6] * x) + (m[7] * y) + (m[8] * z),
    ];

    /// <summary>The inverse matrix, or null when the matrix is singular.</summary>
    public static double[]? Invert(double[] m)
    {
        double c00 = (m[4] * m[8]) - (m[5] * m[7]);
        double c01 = (m[5] * m[6]) - (m[3] * m[8]);
        double c02 = (m[3] * m[7]) - (m[4] * m[6]);
        double det = (m[0] * c00) + (m[1] * c01) + (m[2] * c02);
        if (Math.Abs(det) < 1e-12 || !double.IsFinite(det))
        {
            return null;
        }

        double inv = 1 / det;
        return
        [
            c00 * inv, ((m[2] * m[7]) - (m[1] * m[8])) * inv, ((m[1] * m[5]) - (m[2] * m[4])) * inv,
            c01 * inv, ((m[0] * m[8]) - (m[2] * m[6])) * inv, ((m[2] * m[3]) - (m[0] * m[5])) * inv,
            c02 * inv, ((m[1] * m[6]) - (m[0] * m[7])) * inv, ((m[0] * m[4]) - (m[1] * m[3])) * inv,
        ];
    }

    public static bool IsFinite(double[] m) => Array.TrueForAll(m, double.IsFinite);
}
