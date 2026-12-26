using System.Numerics;
using System.Runtime.CompilerServices;
using DocuNet.Core.Imaging;

namespace DocuNet.Imaging.Jpeg;

/// <summary>
/// The per-sample loops of the JPEG encoder: color conversion, chroma averaging, block loading and quantization.
/// <see cref="JpegVectorSamples"/> has the same loops for larger images.
/// </summary>
/// <remarks>
/// The loops over pixels are marked <see cref="MethodImplOptions.AggressiveOptimization"/> because many processes encode only
/// one or two images: they would otherwise spend most of that time in unoptimized code. Methods that run once per row are
/// not, as compiling them that way would take longer than a small image.
/// </remarks>
internal static class JpegSamples
{
    /// <summary>
    /// 1.5 x 2^23. Adding it to a value within +/-2^22 leaves the value rounded to the nearest integer, ties to even as
    /// <see cref="MathF.Round(float)"/> does, in the low bits of the sum.
    /// </summary>
    internal const float RoundingBias = 12_582_912f;
    internal const int RoundingBiasBits = 0x4B40_0000;

    /// <summary>The largest coefficient magnitudes of 8-bit samples: 11 bits for DC and 10 for AC.</summary>
    internal const short MaxDc = 2047;
    internal const short MaxAc = 1023;

    /// <summary>
    /// Converts a row of pixels to YCbCr, with alpha composited over white: luma is stored, and the chroma of every
    /// <paramref name="h"/> (1 or 2) neighbors is added to one element of <paramref name="cbSums"/> and <paramref name="crSums"/>.
    /// The pixels before <paramref name="from"/> are left out.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void AddColorRow(
        ReadOnlySpan<byte> row, PixelFormat format, int h, Span<byte> luma, Span<float> cbSums, Span<float> crSums, int from)
    {
        bool hasAlpha = format is PixelFormat.Rgba32 or PixelFormat.Bgra32;
        bool blueFirst = format is PixelFormat.Bgr24 or PixelFormat.Bgra32;
        int pixelBytes = hasAlpha ? 4 : 3;
        int red = blueFirst ? 2 : 0;
        for (int x = from; x < luma.Length; x++)
        {
            ReadOnlySpan<byte> pixel = row.Slice(x * pixelBytes, pixelBytes);
            float r = pixel[red];
            float g = pixel[1];
            float b = pixel[2 - red];
            if (hasAlpha && pixel[3] != 255)
            {
                float alpha = pixel[3] / 255f;
                float white = 255f * (1 - alpha);
                r = (r * alpha) + white;
                g = (g * alpha) + white;
                b = (b * alpha) + white;
            }

            luma[x] = RoundToByte((0.299f * r) + (0.587f * g) + (0.114f * b));
            int cx = x >> (h - 1);
            cbSums[cx] += (-0.168736f * r) - (0.331264f * g) + (0.5f * b) + 128f;
            crSums[cx] += (0.5f * r) - (0.418688f * g) - (0.081312f * b) + 128f;
        }
    }

    /// <summary>Stores each sum from <paramref name="from"/> on divided by <paramref name="count"/>, rounded.</summary>
    public static void Average(ReadOnlySpan<float> sums, float count, Span<byte> samples, int from)
    {
        for (int i = from; i < sums.Length; i++)
        {
            samples[i] = RoundToByte(sums[i] / count);
        }
    }

    /// <summary>Copies a row of gray samples, or composites one of gray and alpha pairs over white as <see cref="AddColorRow"/> does.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void CopyGrayRow(ReadOnlySpan<byte> row, PixelFormat format, Span<byte> luma)
    {
        if (format == PixelFormat.Gray8)
        {
            row[..luma.Length].CopyTo(luma);
            return;
        }

        for (int x = 0; x < luma.Length; x++)
        {
            float alpha = row[(x * 2) + 1] / 255f;
            luma[x] = RoundToByte((row[x * 2] * alpha) + (255f * (1 - alpha)));
        }
    }

    /// <summary>Loads 8x8 samples whose rows are <paramref name="stride"/> bytes apart, level-shifted by -128.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void LoadBlock(ReadOnlySpan<byte> samples, int stride, Span<float> block)
    {
        for (int y = 0; y < 8; y++)
        {
            ReadOnlySpan<byte> source = samples.Slice(y * stride, 8);
            Span<float> row = block.Slice(y * 8, 8);
            for (int x = 0; x < row.Length; x++)
            {
                row[x] = source[x] - 128f;
            }
        }
    }

    /// <summary>
    /// Divides natural-order coefficients by <paramref name="divisors"/> and stores them rounded, in zigzag order and
    /// clamped to what 8-bit samples can produce. Returns the positions of the nonzero ones as a bit mask.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static ulong Quantize(ReadOnlySpan<float> coefficients, ReadOnlySpan<float> divisors, Span<short> zigzag)
    {
        ReadOnlySpan<byte> order = JpegTables.ZigzagToNatural;
        ulong nonzero = 0;
        int limit = MaxDc;
        for (int k = 0; k < order.Length; k++)
        {
            int natural = order[k];
            int value = Math.Clamp(RoundToInt32(coefficients[natural] / divisors[natural]), -limit, limit);
            zigzag[k] = (short)value;
            nonzero |= (value != 0 ? 1UL : 0UL) << k;
            limit = MaxAc;
        }

        return nonzero;
    }

    /// <summary>The positions among <paramref name="nonzero"/> of coefficients with a magnitude of <paramref name="minimum"/> or more, as a bit mask.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static ulong AtLeast(ReadOnlySpan<short> coefficients, ulong nonzero, int minimum)
    {
        ulong mask = 0;
        for (ulong left = nonzero; left != 0; left &= left - 1)
        {
            int k = BitOperations.TrailingZeroCount(left);
            mask |= (Math.Abs((int)coefficients[k]) >= minimum ? 1UL : 0UL) << k;
        }

        return mask;
    }

    /// <summary>The number of bits of a magnitude: the size category of T.81 F.1.2.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int BitSize(int value) => 32 - BitOperations.LeadingZeroCount((uint)Math.Abs(value));

    private static byte RoundToByte(float value) => (byte)Math.Clamp(RoundToInt32(value), 0, 255);

    internal static int RoundToInt32(float value) => BitConverter.SingleToInt32Bits(value + RoundingBias) - RoundingBiasBits;
}
