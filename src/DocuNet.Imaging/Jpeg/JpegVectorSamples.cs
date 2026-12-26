using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using DocuNet.Core.Imaging;

namespace DocuNet.Imaging.Jpeg;

/// <summary>The loops of <see cref="JpegSamples"/> with 128-bit vectors.</summary>
/// <remarks>
/// The results are bit-identical to those of the scalar loops: each lane does the scalar operations in the scalar order. Do
/// not introduce fused multiply-add or a reciprocal instead of a division here; the output would then depend on the CPU.
/// </remarks>
internal static class JpegVectorSamples
{
    /// <summary>The fewest pixels worth these loops: compiling them takes longer than they save on one small image.</summary>
    internal const int MinPixels = 100_000;

    public static bool IsSupported => Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian;

    /// <summary>The part of <see cref="JpegSamples.AddColorRow"/> that whole vectors cover; returns how many pixels that is.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static int AddColorRow(
        ReadOnlySpan<byte> row, PixelFormat format, int h, Span<byte> luma, Span<float> cbSums, Span<float> crSums)
    {
        bool hasAlpha = format is PixelFormat.Rgba32 or PixelFormat.Bgra32;

        // The byte orders that turn four pixels into R, G, B, A. Three-byte pixels have no alpha, so its byte is arbitrary.
        int pixelBytes = hasAlpha ? 4 : 3;
        Vector128<byte> order = format switch
        {
            PixelFormat.Rgba32 => Vector128.Create((byte)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15),
            PixelFormat.Bgra32 => Vector128.Create((byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15),
            PixelFormat.Bgr24 => Vector128.Create((byte)2, 1, 0, 0, 5, 4, 3, 0, 8, 7, 6, 0, 11, 10, 9, 0),
            _ => Vector128.Create((byte)0, 1, 2, 0, 3, 4, 5, 0, 6, 7, 8, 0, 9, 10, 11, 0),
        };

        // Eight pixels are two loads of 16 bytes, of which three-byte pixels leave the last four unused.
        int x = 0;
        int last = Math.Min(luma.Length - 8, ((row.Length - 16) / pixelBytes) - 4);
        for (; x <= last; x += 8)
        {
            Vector128<uint> pixels0 = Vector128.ShuffleNative(Vector128.Create(row.Slice(x * pixelBytes, 16)), order).AsUInt32();
            Vector128<uint> pixels1 = Vector128.ShuffleNative(Vector128.Create(row.Slice((x + 4) * pixelBytes, 16)), order).AsUInt32();
            ToYcc(pixels0, hasAlpha, out Vector128<int> y0, out Vector128<float> cb0, out Vector128<float> cr0);
            ToYcc(pixels1, hasAlpha, out Vector128<int> y1, out Vector128<float> cb1, out Vector128<float> cr1);
            StoreBytes(y0, y1, luma.Slice(x, 8));
            if (h == 1)
            {
                AddTo(cbSums.Slice(x, 8), cb0, cb1);
                AddTo(crSums.Slice(x, 8), cr0, cr1);
            }
            else
            {
                AddPairsTo(cbSums.Slice(x / 2, 4), cb0, cb1);
                AddPairsTo(crSums.Slice(x / 2, 4), cr0, cr1);
            }
        }

        return x;
    }

    /// <summary>Converts four R, G, B, A pixels.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ToYcc(Vector128<uint> pixels, bool hasAlpha, out Vector128<int> luma, out Vector128<float> cb, out Vector128<float> cr)
    {
        Vector128<uint> low = Vector128.Create(0xFFu);
        Vector128<float> r = Vector128.ConvertToSingle((pixels & low).AsInt32());
        Vector128<float> g = Vector128.ConvertToSingle(((pixels >>> 8) & low).AsInt32());
        Vector128<float> b = Vector128.ConvertToSingle(((pixels >>> 16) & low).AsInt32());
        Vector128<uint> alphas = pixels >>> 24;
        if (hasAlpha && alphas != low)
        {
            // An opaque pixel is unchanged by this: c * 1 + 255 * 0.
            Vector128<float> alpha = Vector128.ConvertToSingle(alphas.AsInt32()) / Vector128.Create(255f);
            Vector128<float> white = Vector128.Create(255f) * (Vector128<float>.One - alpha);
            r = (r * alpha) + white;
            g = (g * alpha) + white;
            b = (b * alpha) + white;
        }

        Vector128<float> offset = Vector128.Create(128f);
        Vector128<float> half = Vector128.Create(0.5f);
        luma = RoundToInt32((Vector128.Create(0.299f) * r) + (Vector128.Create(0.587f) * g) + (Vector128.Create(0.114f) * b));
        cb = (Vector128.Create(-0.168736f) * r) - (Vector128.Create(0.331264f) * g) + (half * b) + offset;
        cr = (half * r) - (Vector128.Create(0.418688f) * g) - (Vector128.Create(0.081312f) * b) + offset;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddTo(Span<float> sums, Vector128<float> first, Vector128<float> second)
    {
        (Vector128.Create(sums[..4]) + first).CopyTo(sums);
        (Vector128.Create(sums.Slice(4, 4)) + second).CopyTo(sums[4..]);
    }

    /// <summary>Adds the first of each pair of neighbors to its sum, then the second: the order of the scalar loop.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddPairsTo(Span<float> sums, Vector128<float> first, Vector128<float> second)
    {
        first = Vector128.Shuffle(first, Vector128.Create(0, 2, 1, 3));
        second = Vector128.Shuffle(second, Vector128.Create(0, 2, 1, 3));
        Vector128<float> even = Vector128.Create(first.GetLower(), second.GetLower());
        Vector128<float> odd = Vector128.Create(first.GetUpper(), second.GetUpper());
        (Vector128.Create(sums[..4]) + even + odd).CopyTo(sums);
    }

    /// <summary>The part of <see cref="JpegSamples.Average"/> that whole vectors cover; returns how many sums that is.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static int Average(ReadOnlySpan<float> sums, float count, Span<byte> samples)
    {
        Vector128<float> divisor = Vector128.Create(count);
        int i = 0;
        for (; i <= sums.Length - 8; i += 8)
        {
            StoreBytes(
                RoundToInt32(Vector128.Create(sums.Slice(i, 4)) / divisor),
                RoundToInt32(Vector128.Create(sums.Slice(i + 4, 4)) / divisor),
                samples.Slice(i, 8));
        }

        return i;
    }

    /// <summary>As <see cref="JpegSamples.LoadBlock"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void LoadBlock(ReadOnlySpan<byte> samples, int stride, Span<float> block)
    {
        Vector128<int> shift = Vector128.Create(128);
        for (int y = 0; y < 8; y++)
        {
            ulong bytes = MemoryMarshal.Read<ulong>(samples.Slice(y * stride, 8));
            (Vector128<uint> left, Vector128<uint> right) = Vector128.Widen(Vector128.WidenLower(Vector128.CreateScalarUnsafe(bytes).AsByte()));
            Span<float> row = block.Slice(y * 8, 8);
            Vector128.ConvertToSingle(left.AsInt32() - shift).CopyTo(row);
            Vector128.ConvertToSingle(right.AsInt32() - shift).CopyTo(row[4..]);
        }
    }

    /// <summary>As <see cref="JpegSamples.Quantize"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static ulong Quantize(ReadOnlySpan<float> coefficients, ReadOnlySpan<float> divisors, Span<short> zigzag)
    {
        Span<short> natural = stackalloc short[64];
        for (int i = 0; i < 64; i += 8)
        {
            Vector128<short> values = Vector128.NarrowWithSaturation(
                RoundToInt32(Vector128.Create(coefficients.Slice(i, 4)) / Vector128.Create(divisors.Slice(i, 4))),
                RoundToInt32(Vector128.Create(coefficients.Slice(i + 4, 4)) / Vector128.Create(divisors.Slice(i + 4, 4))));
            Vector128.Min(Vector128.Max(values, Vector128.Create((short)-JpegSamples.MaxAc)), Vector128.Create(JpegSamples.MaxAc)).CopyTo(natural[i..]);
        }

        natural[0] = (short)Math.Clamp(JpegSamples.RoundToInt32(coefficients[0] / divisors[0]), -JpegSamples.MaxDc, JpegSamples.MaxDc);
        ReadOnlySpan<byte> order = JpegTables.ZigzagToNatural;
        for (int k = 0; k < order.Length; k++)
        {
            zigzag[k] = natural[order[k]];
        }

        return AtLeast(zigzag, 1);
    }

    /// <summary>The positions among 64 coefficients of those with a magnitude of <paramref name="minimum"/> (at least 1) or more, as a bit mask.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static ulong AtLeast(ReadOnlySpan<short> coefficients, int minimum)
    {
        Vector128<short> threshold = Vector128.Create((short)(minimum - 1));
        ulong mask = 0;
        for (int i = 0; i < 64; i += 16)
        {
            Vector128<short> lower = Vector128.GreaterThan(Vector128.Abs(Vector128.Create(coefficients.Slice(i, 8))), threshold);
            Vector128<short> upper = Vector128.GreaterThan(Vector128.Abs(Vector128.Create(coefficients.Slice(i + 8, 8))), threshold);
            mask |= (ulong)Vector128.NarrowWithSaturation(lower, upper).ExtractMostSignificantBits() << i;
        }

        return mask;
    }

    private static Vector128<int> RoundToInt32(Vector128<float> value) =>
        (value + Vector128.Create(JpegSamples.RoundingBias)).AsInt32() - Vector128.Create(JpegSamples.RoundingBiasBits);

    /// <summary>Stores eight values from 0 up, clamped to 255.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreBytes(Vector128<int> first, Vector128<int> second, Span<byte> samples)
    {
        Vector128<ushort> words = Vector128.Min(Vector128.NarrowWithSaturation(first, second), Vector128.Create((short)255)).AsUInt16();
        Vector128.Narrow(words, words).GetLower().CopyTo(samples);
    }
}
