using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace DocuNet.Core.Imaging;

/// <summary>
/// Portable managed SIMD kernels (with scalar tails) for hot pixel-conversion, inversion, and accumulation loops.
/// Every method is bit-identical to its scalar reference for all finite inputs and Native AOT compatible without
/// <c>unsafe</c> code.
/// </summary>
internal static class RasterSimd
{
    private static readonly Vector128<byte> SwapRb32Indices = Vector128.Create(
        (byte)2, 1, 0, 3,
        6, 5, 4, 7,
        10, 9, 8, 11,
        14, 13, 12, 15);

    private static readonly Vector128<byte> Rgb24ToRgba32Indices = Vector128.Create(
        (byte)0, 1, 2, 0xFF,
        3, 4, 5, 0xFF,
        6, 7, 8, 0xFF,
        9, 10, 11, 0xFF);

    private static readonly Vector128<byte> Rgba32OpaqueAlphaMask = Vector128.Create(
        (byte)0, 0, 0, 255,
        0, 0, 0, 255,
        0, 0, 0, 255,
        0, 0, 0, 255);

    private static readonly Vector128<byte> Rgba32ToRgb24Indices = Vector128.Create(
        (byte)0, 1, 2,
        4, 5, 6,
        8, 9, 10,
        12, 13, 14,
        0, 0, 0, 0);

    private static readonly Vector128<byte> GrayToRgba0 = Vector128.Create(
        (byte)0, 0, 0, 0xFF, 1, 1, 1, 0xFF, 2, 2, 2, 0xFF, 3, 3, 3, 0xFF);

    private static readonly Vector128<byte> GrayToRgba1 = Vector128.Create(
        (byte)4, 4, 4, 0xFF, 5, 5, 5, 0xFF, 6, 6, 6, 0xFF, 7, 7, 7, 0xFF);

    private static readonly Vector128<byte> GrayToRgba2 = Vector128.Create(
        (byte)8, 8, 8, 0xFF, 9, 9, 9, 0xFF, 10, 10, 10, 0xFF, 11, 11, 11, 0xFF);

    private static readonly Vector128<byte> GrayToRgba3 = Vector128.Create(
        (byte)12, 12, 12, 0xFF, 13, 13, 13, 0xFF, 14, 14, 14, 0xFF, 15, 15, 15, 0xFF);

    private static readonly Vector128<byte> WidenLoIndices = Vector128.Create(
        (byte)0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7);

    private static readonly Vector128<byte> WidenHiIndices = Vector128.Create(
        (byte)8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13, 14, 14, 15, 15);

    internal static readonly Vector128<byte> InvertRgba32Mask = Vector128.Create(
        (byte)0xFF, 0xFF, 0xFF, 0x00,
        0xFF, 0xFF, 0xFF, 0x00,
        0xFF, 0xFF, 0xFF, 0x00,
        0xFF, 0xFF, 0xFF, 0x00);

    internal static readonly Vector128<byte> InvertGrayAlpha16Mask = Vector128.Create(
        (byte)0xFF, 0x00, 0xFF, 0x00, 0xFF, 0x00, 0xFF, 0x00,
        0xFF, 0x00, 0xFF, 0x00, 0xFF, 0x00, 0xFF, 0x00);

    internal static readonly Vector128<byte> InvertRgba64Mask = Vector128.Create(
        (byte)0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00, 0x00,
        0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00, 0x00);

    /// <summary>Computes <c>accumulator[i] += weight * line[i]</c>, bit-identical to the scalar loop.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AddScaled(Span<double> accumulator, ReadOnlySpan<double> line, double weight)
    {
        int i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            int step = Vector<double>.Count;
            int limit = accumulator.Length - step;
            var vWeight = new Vector<double>(weight);
            for (; i <= limit; i += step)
            {
                var acc = new Vector<double>(accumulator.Slice(i));
                var src = new Vector<double>(line.Slice(i));
                (acc + (vWeight * src)).CopyTo(accumulator.Slice(i));
            }
        }

        for (; i < accumulator.Length; i++)
        {
            accumulator[i] += weight * line[i];
        }
    }

    /// <summary>Computes <c>accumulator[i] += weight * row[i]</c> with <c>float</c> widened to <c>double</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AddScaled(Span<double> accumulator, ReadOnlySpan<float> row, double weight)
    {
        int i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            int floatStep = Vector<float>.Count;
            int doubleStep = Vector<double>.Count;
            int limit = accumulator.Length - floatStep;
            var vWeight = new Vector<double>(weight);
            for (; i <= limit; i += floatStep)
            {
                Vector.Widen(new Vector<float>(row.Slice(i)), out Vector<double> lo, out Vector<double> hi);
                var accLo = new Vector<double>(accumulator.Slice(i));
                var accHi = new Vector<double>(accumulator.Slice(i + doubleStep));
                (accLo + (vWeight * lo)).CopyTo(accumulator.Slice(i));
                (accHi + (vWeight * hi)).CopyTo(accumulator.Slice(i + doubleStep));
            }
        }

        for (; i < accumulator.Length; i++)
        {
            accumulator[i] += weight * row[i];
        }
    }

    /// <summary>
    /// Adds four scaled rows to <paramref name="accumulator"/> in order (<c>row0</c> first), bit-identical to four calls of
    /// <see cref="AddScaled(Span{double}, ReadOnlySpan{float}, double)"/> with one load and store of each sum instead of four.
    /// </summary>
    public static void AddScaled4(
        Span<double> accumulator,
        ReadOnlySpan<float> row0,
        ReadOnlySpan<float> row1,
        ReadOnlySpan<float> row2,
        ReadOnlySpan<float> row3,
        (double W0, double W1, double W2, double W3) weights)
    {
        int length = accumulator.Length;
        row0 = row0[..length];
        row1 = row1[..length];
        row2 = row2[..length];
        row3 = row3[..length];
        int i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            int step = Vector<float>.Count;
            var w0 = new Vector<double>(weights.W0);
            var w1 = new Vector<double>(weights.W1);
            var w2 = new Vector<double>(weights.W2);
            var w3 = new Vector<double>(weights.W3);
            for (; i <= length - step; i += step)
            {
                Span<double> sums = accumulator.Slice(i, step);
                var lo = new Vector<double>(sums);
                var hi = new Vector<double>(sums[Vector<double>.Count..]);
                Vector.Widen(new Vector<float>(row0.Slice(i, step)), out Vector<double> a, out Vector<double> b);
                lo += w0 * a;
                hi += w0 * b;
                Vector.Widen(new Vector<float>(row1.Slice(i, step)), out a, out b);
                lo += w1 * a;
                hi += w1 * b;
                Vector.Widen(new Vector<float>(row2.Slice(i, step)), out a, out b);
                lo += w2 * a;
                hi += w2 * b;
                Vector.Widen(new Vector<float>(row3.Slice(i, step)), out a, out b);
                lo += w3 * a;
                hi += w3 * b;
                lo.CopyTo(sums);
                hi.CopyTo(sums[Vector<double>.Count..]);
            }
        }

        for (; i < length; i++)
        {
            double sum = accumulator[i];
            sum += weights.W0 * row0[i];
            sum += weights.W1 * row1[i];
            sum += weights.W2 * row2[i];
            sum += weights.W3 * row3[i];
            accumulator[i] = sum;
        }
    }

    /// <summary>Widens every <c>float</c> of <paramref name="src"/> to <c>double</c> (exact).</summary>
    public static void Widen(ReadOnlySpan<float> src, Span<double> dst)
    {
        dst = dst[..src.Length];
        int i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            for (; i <= src.Length - Vector<float>.Count; i += Vector<float>.Count)
            {
                Vector.Widen(new Vector<float>(src.Slice(i)), out Vector<double> lo, out Vector<double> hi);
                lo.CopyTo(dst.Slice(i));
                hi.CopyTo(dst.Slice(i + Vector<double>.Count));
            }
        }

        for (; i < src.Length; i++)
        {
            dst[i] = src[i];
        }
    }

    /// <summary>
    /// Computes <c>dst[i] = (float)Σ kernel[k] · src[i + k · channels]</c> for interleaved channels, summing in tap order in
    /// double precision, bit-identical to the scalar loop. The caller guarantees that every tap is inside
    /// <paramref name="src"/>: <c>src.Length ≥ dst.Length + (kernel.Length − 1) · channels</c>.
    /// </summary>
    /// <remarks>
    /// Each vector holds neighboring samples, not the channels of one pixel, so one loop serves every channel count
    /// (three-channel rows need no shuffling), and a block's sums stay in registers over all its taps.
    /// </remarks>
    public static void ConvolveInterior(ReadOnlySpan<double> src, Span<float> dst, ReadOnlySpan<double> kernel, int channels)
    {
        int i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            int n = Vector<double>.Count;
            int block = 8 * n;
            for (; i <= dst.Length - block; i += block)
            {
                Vector<double> s0 = Vector<double>.Zero, s1 = s0, s2 = s0, s3 = s0, s4 = s0, s5 = s0, s6 = s0, s7 = s0;
                int offset = i;
                foreach (double tap in kernel)
                {
                    var weight = new Vector<double>(tap);
                    ref double p = ref MemoryMarshal.GetReference(src.Slice(offset, block)); // the block's only bounds check
                    s0 += weight * Vector.LoadUnsafe(ref p);
                    s1 += weight * Vector.LoadUnsafe(ref p, (nuint)n);
                    s2 += weight * Vector.LoadUnsafe(ref p, (nuint)(2 * n));
                    s3 += weight * Vector.LoadUnsafe(ref p, (nuint)(3 * n));
                    s4 += weight * Vector.LoadUnsafe(ref p, (nuint)(4 * n));
                    s5 += weight * Vector.LoadUnsafe(ref p, (nuint)(5 * n));
                    s6 += weight * Vector.LoadUnsafe(ref p, (nuint)(6 * n));
                    s7 += weight * Vector.LoadUnsafe(ref p, (nuint)(7 * n));
                    offset += channels;
                }

                Vector.Narrow(s0, s1).CopyTo(dst.Slice(i));
                Vector.Narrow(s2, s3).CopyTo(dst.Slice(i + (2 * n)));
                Vector.Narrow(s4, s5).CopyTo(dst.Slice(i + (4 * n)));
                Vector.Narrow(s6, s7).CopyTo(dst.Slice(i + (6 * n)));
            }

            for (; i <= dst.Length - (2 * n); i += 2 * n)
            {
                Vector<double> s0 = Vector<double>.Zero, s1 = s0;
                int offset = i;
                foreach (double tap in kernel)
                {
                    var weight = new Vector<double>(tap);
                    s0 += weight * new Vector<double>(src.Slice(offset));
                    s1 += weight * new Vector<double>(src.Slice(offset + n));
                    offset += channels;
                }

                Vector.Narrow(s0, s1).CopyTo(dst.Slice(i));
            }
        }

        for (; i < dst.Length; i++)
        {
            double sum = 0;
            int offset = i;
            foreach (double tap in kernel)
            {
                sum += tap * src[offset];
                offset += channels;
            }

            dst[i] = (float)sum;
        }
    }

    /// <summary>Computes <c>accumulator[i] += values[i] * times</c> in exact 64-bit integer arithmetic.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AddTimes(Span<long> accumulator, ReadOnlySpan<long> values, long times)
    {
        int i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            int step = Vector<long>.Count;
            int limit = accumulator.Length - step;
            if (times == 1)
            {
                for (; i <= limit; i += step)
                {
                    (new Vector<long>(accumulator.Slice(i)) + new Vector<long>(values.Slice(i))).CopyTo(accumulator.Slice(i));
                }
            }
            else if (times == -1)
            {
                for (; i <= limit; i += step)
                {
                    (new Vector<long>(accumulator.Slice(i)) - new Vector<long>(values.Slice(i))).CopyTo(accumulator.Slice(i));
                }
            }
            else
            {
                var vTimes = new Vector<long>(times);
                for (; i <= limit; i += step)
                {
                    (new Vector<long>(accumulator.Slice(i)) + (new Vector<long>(values.Slice(i)) * vTimes)).CopyTo(accumulator.Slice(i));
                }
            }
        }

        for (; i < accumulator.Length; i++)
        {
            accumulator[i] += values[i] * times;
        }
    }

    /// <summary>Bitwise-inverts every byte of <paramref name="src"/> into <paramref name="dst"/> (may be identical or disjoint, not partially overlapping).</summary>
    public static void InvertAllBytes(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        int i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            int step = Vector<byte>.Count;
            int limit = src.Length - step;
            Vector<byte> ones = Vector<byte>.AllBitsSet;
            for (; i <= limit; i += step)
            {
                (new Vector<byte>(src.Slice(i)) ^ ones).CopyTo(dst.Slice(i));
            }
        }

        for (; i < src.Length; i++)
        {
            dst[i] = (byte)(src[i] ^ 0xFF);
        }
    }

    /// <summary>XORs <paramref name="src"/> with a repeating 16-byte <paramref name="mask"/> into <paramref name="dst"/> (may be identical or disjoint, not partially overlapping).</summary>
    public static void XorRepeating16(ReadOnlySpan<byte> src, Span<byte> dst, Vector128<byte> mask)
    {
        int i = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            int limit = src.Length - 16;
            for (; i <= limit; i += 16)
            {
                (Vector128.Create(src.Slice(i, 16)) ^ mask).CopyTo(dst.Slice(i, 16));
            }
        }

        for (; i < src.Length; i++)
        {
            dst[i] = (byte)(src[i] ^ mask.GetElement(i & 15));
        }
    }

    /// <summary>Swaps R and B in 4-byte pixels (<c>Rgba32</c> ↔ <c>Bgra32</c>).</summary>
    public static void SwapRedBlue32(ReadOnlySpan<byte> src, Span<byte> dst, int pixelCount)
    {
        int totalBytes = pixelCount * 4;
        int i = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            int limit = totalBytes - 16;
            Vector128<byte> indices = SwapRb32Indices;
            for (; i <= limit; i += 16)
            {
                Vector128.Shuffle(Vector128.Create(src.Slice(i, 16)), indices).CopyTo(dst.Slice(i, 16));
            }
        }

        for (; i < totalBytes; i += 4)
        {
            byte r = src[i];
            byte g = src[i + 1];
            byte b = src[i + 2];
            byte a = src[i + 3];
            dst[i] = b;
            dst[i + 1] = g;
            dst[i + 2] = r;
            dst[i + 3] = a;
        }
    }

    /// <summary>Expands <c>Rgb24</c> pixels to <c>Rgba32</c> with opaque alpha (255).</summary>
    public static void Rgb24ToRgba32(ReadOnlySpan<byte> src, Span<byte> dst, int pixelCount)
    {
        int x = 0;
        if (Vector128.IsHardwareAccelerated && pixelCount >= 6)
        {
            // Loading 16 bytes from src at pixel x needs x*3 + 16 <= pixelCount*3, i.e. x <= pixelCount - 6.
            int limit = pixelCount - 6;
            Vector128<byte> shuffle = Rgb24ToRgba32Indices;
            Vector128<byte> alpha = Rgba32OpaqueAlphaMask;
            for (; x <= limit; x += 4)
            {
                Vector128<byte> v = Vector128.Create(src.Slice(x * 3, 16));
                (Vector128.Shuffle(v, shuffle) | alpha).CopyTo(dst.Slice(x * 4, 16));
            }
        }

        for (; x < pixelCount; x++)
        {
            int s = x * 3;
            int d = x * 4;
            dst[d] = src[s];
            dst[d + 1] = src[s + 1];
            dst[d + 2] = src[s + 2];
            dst[d + 3] = 255;
        }
    }

    /// <summary>Strips alpha from <c>Rgba32</c> pixels into <c>Rgb24</c>.</summary>
    public static void Rgba32ToRgb24(ReadOnlySpan<byte> src, Span<byte> dst, int pixelCount)
    {
        int x = 0;
        if (Vector128.IsHardwareAccelerated && pixelCount >= 6)
        {
            // Storing 16 bytes into dst at pixel x needs x*3 + 16 <= pixelCount*3, i.e. x <= pixelCount - 6.
            int limit = pixelCount - 6;
            Vector128<byte> shuffle = Rgba32ToRgb24Indices;
            for (; x <= limit; x += 4)
            {
                Vector128<byte> v = Vector128.Create(src.Slice(x * 4, 16));
                Vector128.Shuffle(v, shuffle).CopyTo(dst.Slice(x * 3, 16));
            }
        }

        for (; x < pixelCount; x++)
        {
            int s = x * 4;
            int d = x * 3;
            dst[d] = src[s];
            dst[d + 1] = src[s + 1];
            dst[d + 2] = src[s + 2];
        }
    }

    /// <summary>Expands <c>Gray8</c> pixels to <c>Rgba32</c> with opaque alpha (255).</summary>
    public static void Gray8ToRgba32(ReadOnlySpan<byte> src, Span<byte> dst, int pixelCount)
    {
        int x = 0;
        if (Vector128.IsHardwareAccelerated && pixelCount >= 16)
        {
            int limit = pixelCount - 16;
            Vector128<byte> alpha = Rgba32OpaqueAlphaMask;
            for (; x <= limit; x += 16)
            {
                Vector128<byte> g = Vector128.Create(src.Slice(x, 16));
                int d = x * 4;
                (Vector128.Shuffle(g, GrayToRgba0) | alpha).CopyTo(dst.Slice(d, 16));
                (Vector128.Shuffle(g, GrayToRgba1) | alpha).CopyTo(dst.Slice(d + 16, 16));
                (Vector128.Shuffle(g, GrayToRgba2) | alpha).CopyTo(dst.Slice(d + 32, 16));
                (Vector128.Shuffle(g, GrayToRgba3) | alpha).CopyTo(dst.Slice(d + 48, 16));
            }
        }

        for (; x < pixelCount; x++)
        {
            byte g = src[x];
            int d = x * 4;
            dst[d] = g;
            dst[d + 1] = g;
            dst[d + 2] = g;
            dst[d + 3] = 255;
        }
    }

    /// <summary>Widens 8-bit channels to little-endian 16-bit channels (<c>v × 257</c>, i.e. duplicating each byte).</summary>
    public static void Widen8To16(ReadOnlySpan<byte> src, Span<byte> dst, int sampleCount)
    {
        int i = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            int limit = sampleCount - 16;
            Vector128<byte> lo = WidenLoIndices;
            Vector128<byte> hi = WidenHiIndices;
            for (; i <= limit; i += 16)
            {
                Vector128<byte> v = Vector128.Create(src.Slice(i, 16));
                Vector128.Shuffle(v, lo).CopyTo(dst.Slice(i * 2, 16));
                Vector128.Shuffle(v, hi).CopyTo(dst.Slice((i * 2) + 16, 16));
            }
        }

        for (; i < sampleCount; i++)
        {
            byte b = src[i];
            dst[i * 2] = b;
            dst[(i * 2) + 1] = b;
        }
    }

    /// <summary>
    /// Narrows little-endian 16-bit channels to 8-bit channels (<c>(v + 128) / 257</c>, exact for every <c>ushort</c>).
    /// </summary>
    public static void Narrow16To8(ReadOnlySpan<byte> src, Span<byte> dst, int sampleCount)
    {
        int i = 0;
        if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && sampleCount >= 16)
        {
            ReadOnlySpan<ushort> src16 = MemoryMarshal.Cast<byte, ushort>(src);
            int limit = sampleCount - 16;
            Vector128<uint> mul = Vector128.Create(255u);
            Vector128<uint> add = Vector128.Create(32895u);
            for (; i <= limit; i += 16)
            {
                // Exact identity for every ushort v in [0, 65535]: ((v * 255u) + 32895u) >> 16 == (v + 128) / 257.
                Vector128<ushort> a = Vector128.Create(src16.Slice(i, 8));
                Vector128<ushort> b = Vector128.Create(src16.Slice(i + 8, 8));
                (Vector128<uint> aLo, Vector128<uint> aHi) = Vector128.Widen(a);
                (Vector128<uint> bLo, Vector128<uint> bHi) = Vector128.Widen(b);
                aLo = ((aLo * mul) + add) >>> 16;
                aHi = ((aHi * mul) + add) >>> 16;
                bLo = ((bLo * mul) + add) >>> 16;
                bHi = ((bHi * mul) + add) >>> 16;
                Vector128<ushort> nA = Vector128.Narrow(aLo, aHi);
                Vector128<ushort> nB = Vector128.Narrow(bLo, bHi);
                Vector128.Narrow(nA, nB).CopyTo(dst.Slice(i, 16));
            }
        }

        for (; i < sampleCount; i++)
        {
            dst[i] = Rgba64Color.To8(PixelAccess.ReadU16(src, i * 2));
        }
    }
}
