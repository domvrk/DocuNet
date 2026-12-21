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
