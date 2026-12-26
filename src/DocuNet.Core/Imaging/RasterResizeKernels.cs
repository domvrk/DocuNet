using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace DocuNet.Core.Imaging;

/// <summary>
/// The row loops of <see cref="RasterResizer"/>: decode, horizontal taps, vertical accumulation and encode. Each has a
/// scalar form and, where it pays off, a SIMD form with bit-identical results: the same operations in the same order, and
/// no fused multiply-add, which rounds differently.
/// </summary>
/// <remarks>
/// The loops are marked <see cref="MethodImplOptions.AggressiveOptimization"/> because a process that resizes a few images
/// would otherwise spend most of its time in their unoptimized first-tier versions.
/// </remarks>
internal static class RasterResizeKernels
{
    /// <summary>The spare elements each row buffer needs at its end, so a three-channel pixel can be read and written as four lanes.</summary>
    public const int Padding = 1;

    /// <summary>Adds <paramref name="line"/> times <paramref name="weight"/> to <paramref name="sum"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void AddScaled(Span<double> sum, ReadOnlySpan<double> line, double weight) => RasterSimd.AddScaled(sum, line, weight);

    /// <summary>
    /// Unpacks <paramref name="columns"/> pixels of a source row from pixel <paramref name="firstColumn"/>, each as
    /// <see cref="RasterResizer.DecodePixel"/> does.
    /// </summary>
    public static void DecodeRow(ReadOnlySpan<byte> row, PixelFormat format, int firstColumn, int columns, Span<double> dst)
    {
        switch (format)
        {
            case PixelFormat.Gray8:
                DecodeBytes(row.Slice(firstColumn, columns), dst);
                break;
            case PixelFormat.Rgb24:
            case PixelFormat.Bgr24:
                DecodeBytes(row.Slice(firstColumn * 3, columns * 3), dst);
                break;
            case PixelFormat.Mono1:
                DecodeBits(row, firstColumn, dst[..columns]);
                break;
            case PixelFormat.Rgba32 when Avx2.IsSupported:
            case PixelFormat.Bgra32 when Avx2.IsSupported:
                DecodePremultiplied(row.Slice(firstColumn * 4, columns * 4), format, dst);
                break;
            default:
                DecodePixels(row, format, firstColumn, columns, dst);
                break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void DecodeBytes(ReadOnlySpan<byte> src, Span<double> dst)
    {
        dst = dst[..src.Length];
        int i = 0;
        if (Avx2.IsSupported)
        {
            for (; i <= src.Length - 8; i += 8)
            {
                StoreAsDoubles(Widen8Bytes(src.Slice(i, 8)), dst.Slice(i, 8));
            }
        }

        for (; i < src.Length; i++)
        {
            dst[i] = src[i];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void DecodeBits(ReadOnlySpan<byte> row, int firstColumn, Span<double> dst)
    {
        for (int i = 0; i < dst.Length; i++)
        {
            int x = firstColumn + i;
            dst[i] = ((row[x >> 3] >> (7 - (x & 7))) & 1) * 255;
        }
    }

    /// <summary>Decodes pixels with alpha in the last of four bytes; needs AVX2.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void DecodePremultiplied(ReadOnlySpan<byte> src, PixelFormat format, Span<double> dst)
    {
        int i = 0;
        for (; i <= src.Length - 8; i += 8)
        {
            StoreAsDoubles(Premultiply(Widen8Bytes(src.Slice(i, 8))), dst.Slice(i, 8));
        }

        for (; i < src.Length; i += 4)
        {
            RasterResizer.DecodePixel(src, format, i / 4, dst.Slice(i, 4));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void DecodePixels(ReadOnlySpan<byte> row, PixelFormat format, int firstColumn, int columns, Span<double> dst)
    {
        int channels = format.GetChannelCount();
        for (int x = 0; x < columns; x++)
        {
            RasterResizer.DecodePixel(row, format, firstColumn + x, dst.Slice(x * channels, channels));
        }
    }

    /// <summary>
    /// Applies a 1-D kernel to one row of interleaved channels whose first pixel is source index
    /// <paramref name="srcOffset"/>: one destination pixel for each of <paramref name="starts"/>, with
    /// <paramref name="maxTaps"/> slots of <paramref name="weights"/> each.
    /// </summary>
    public static void ResampleRow(
        ReadOnlySpan<double> src, Span<double> dst, ReadOnlySpan<int> starts, ReadOnlySpan<int> counts, ReadOnlySpan<double> weights, int maxTaps, int channels, int srcOffset)
    {
        if (channels >= 3 && Vector256.IsHardwareAccelerated)
        {
            ResampleFourLanes(src, dst, starts, counts, weights, maxTaps, channels, srcOffset);
        }
        else if (channels == 2 && Vector128.IsHardwareAccelerated)
        {
            ResampleTwoLanes(src, dst, starts, counts, weights, maxTaps, srcOffset);
        }
        else
        {
            ResampleScalar(src, dst, starts, counts, weights, maxTaps, channels, srcOffset);
        }
    }

    /// <summary>
    /// Three or four channels at once. With three, the fourth lane holds a value of the next pixel: it is overwritten by
    /// the next destination pixel, or lands in the padding.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ResampleFourLanes(
        ReadOnlySpan<double> src, Span<double> dst, ReadOnlySpan<int> starts, ReadOnlySpan<int> counts, ReadOnlySpan<double> weights, int maxTaps, int channels, int srcOffset)
    {
        for (int d = 0; d < starts.Length; d++)
        {
            Vector256<double> sum = Vector256<double>.Zero;
            int s = (starts[d] - srcOffset) * channels;
            foreach (double weight in weights.Slice(d * maxTaps, counts[d]))
            {
                sum += Vector256.Create(weight) * Vector256.Create(src.Slice(s, 4));
                s += channels;
            }

            sum.CopyTo(dst.Slice(d * channels, 4));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ResampleTwoLanes(
        ReadOnlySpan<double> src, Span<double> dst, ReadOnlySpan<int> starts, ReadOnlySpan<int> counts, ReadOnlySpan<double> weights, int maxTaps, int srcOffset)
    {
        for (int d = 0; d < starts.Length; d++)
        {
            Vector128<double> sum = Vector128<double>.Zero;
            int s = (starts[d] - srcOffset) * 2;
            foreach (double weight in weights.Slice(d * maxTaps, counts[d]))
            {
                sum += Vector128.Create(weight) * Vector128.Create(src.Slice(s, 2));
                s += 2;
            }

            sum.CopyTo(dst.Slice(d * 2, 2));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ResampleScalar(
        ReadOnlySpan<double> src, Span<double> dst, ReadOnlySpan<int> starts, ReadOnlySpan<int> counts, ReadOnlySpan<double> weights, int maxTaps, int channels, int srcOffset)
    {
        for (int d = 0; d < starts.Length; d++)
        {
            ReadOnlySpan<double> taps = weights.Slice(d * maxTaps, counts[d]);
            for (int c = 0; c < channels; c++)
            {
                double sum = 0;
                int s = ((starts[d] - srcOffset) * channels) + c;
                foreach (double weight in taps)
                {
                    sum += weight * src[s];
                    s += channels;
                }

                dst[(d * channels) + c] = sum;
            }
        }
    }

    /// <summary>
    /// Packs <paramref name="width"/> resampled pixels into a zeroed destination row, each as
    /// <see cref="RasterResizer.EncodePixel"/> does.
    /// </summary>
    public static void EncodeRow(ReadOnlySpan<double> src, PixelFormat format, int width, Span<byte> dst, double norm)
    {
        switch (format)
        {
            case PixelFormat.Gray8:
                EncodeBytes(src[..width], dst, norm);
                break;
            case PixelFormat.Rgb24:
            case PixelFormat.Bgr24:
                EncodeBytes(src[..(width * 3)], dst, norm);
                break;
            case PixelFormat.Rgba32 when Avx.IsSupported:
            case PixelFormat.Bgra32 when Avx.IsSupported:
                EncodePremultiplied(src[..(width * 4)], dst, norm);
                break;
            default:
                EncodePixels(src, format, width, dst, norm);
                break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void EncodeBytes(ReadOnlySpan<double> src, Span<byte> dst, double norm)
    {
        dst = dst[..src.Length];
        int i = 0;
        if (Avx.IsSupported)
        {
            Vector256<double> divisor = Vector256.Create(norm);
            for (; i <= src.Length - 8; i += 8)
            {
                Vector128<int> lower = RoundToBytes(Vector256.Create(src.Slice(i, 4)) / divisor);
                Vector128<int> upper = RoundToBytes(Vector256.Create(src.Slice(i + 4, 4)) / divisor);
                Vector128<short> both = Vector128.Narrow(lower, upper);
                BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(i, 8), Vector128.Narrow(both, both).AsUInt64().ToScalar());
            }
        }

        for (; i < src.Length; i++)
        {
            dst[i] = PixelAccess.ScaledToU8(src[i] / norm);
        }
    }

    /// <summary>
    /// Encodes pixels with alpha in the last of four channels; needs AVX. As in <see cref="RasterResizer.EncodePixel"/>,
    /// colors are divided by the raw alpha sum, and transparent pixels stay zero.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void EncodePremultiplied(ReadOnlySpan<double> src, Span<byte> dst, double norm)
    {
        for (int i = 0; i < src.Length; i += 4)
        {
            Vector256<double> pixel = Vector256.Create(src.Slice(i, 4));
            double rawAlpha = pixel.GetElement(3);
            byte alpha = PixelAccess.ScaledToU8(rawAlpha / norm);
            if (alpha != 0 && rawAlpha > 0)
            {
                Vector128<short> color = Vector128.Narrow(RoundToBytes(pixel / Vector256.Create(rawAlpha)), Vector128<int>.Zero);
                uint packed = Vector128.Narrow(color, color).AsUInt32().ToScalar();
                BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(i, 4), (packed & 0x00FFFFFF) | ((uint)alpha << 24));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void EncodePixels(ReadOnlySpan<double> src, PixelFormat format, int width, Span<byte> dst, double norm)
    {
        int channels = format.GetChannelCount();
        for (int x = 0; x < width; x++)
        {
            RasterResizer.EncodePixel(src.Slice(x * channels, channels), format, x, dst, norm);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Widen8Bytes(ReadOnlySpan<byte> bytes) =>
        Avx2.ConvertToVector256Int32(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(bytes)).AsByte());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreAsDoubles(Vector256<int> values, Span<double> dst)
    {
        Avx.ConvertToVector256Double(values.GetLower()).CopyTo(dst);
        Avx.ConvertToVector256Double(values.GetUpper()).CopyTo(dst[4..]);
    }

    /// <summary>Multiplies the three colors of two pixels by their alpha.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Premultiply(Vector256<int> pixels)
    {
        Vector256<int> alpha = Avx2.Shuffle(pixels, 0b11_11_11_11);
        return Avx2.MultiplyLow(pixels, Avx2.Blend(alpha, Vector256<int>.One, 0b1000_1000));
    }

    /// <summary><see cref="PixelAccess.ScaledToU8"/> of each lane.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> RoundToBytes(Vector256<double> values)
    {
        Vector256<double> clamped = Avx.Min(Avx.Max(values, Vector256<double>.Zero), Vector256.Create(255.0));
        return Avx.ConvertToVector128Int32WithTruncation(clamped + Vector256.Create(0.5));
    }
}
