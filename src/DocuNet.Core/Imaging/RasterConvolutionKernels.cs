using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace DocuNet.Core.Imaging;

/// <summary>
/// The nonzero taps of a 2-D kernel, grouped by kernel row: the taps of <c>Rows[k]</c> are <c>Weights</c> and
/// <c>Offsets</c> from <c>RowStarts[k]</c> to <c>RowStarts[k + 1]</c>.
/// </summary>
/// <param name="Rows">The kernel rows with a nonzero weight, from top to bottom.</param>
/// <param name="RowStarts">The first tap of each row, then the number of taps.</param>
/// <param name="Weights">The nonzero weights in row-major order.</param>
/// <param name="Offsets">The sample each tap reads for the first output sample, as an index into a padded row.</param>
internal readonly record struct KernelTaps(int[] Rows, int[] RowStarts, double[] Weights, int[] Offsets)
{
    /// <summary>
    /// Collects the taps for rows of <paramref name="channels"/> interleaved channels, with <paramref name="padding"/>
    /// pixels before the first one. Offsets are limited to the padding.
    /// </summary>
    public static KernelTaps Create(ReadOnlySpan<double> kernel, int kernelWidth, int padding, int channels)
    {
        int count = kernel.Length - kernel.Count(0.0); // -0.0 counts as zero too
        double[] weights = new double[count];
        int[] offsets = new int[count];
        var rows = new List<int>();
        var rowStarts = new List<int>();
        int tap = 0;
        for (int k = 0; k < kernel.Length; k++)
        {
            if (kernel[k] is 0.0)
            {
                continue;
            }

            int row = k / kernelWidth;
            if (rows.Count == 0 || rows[^1] != row)
            {
                rows.Add(row);
                rowStarts.Add(tap);
            }

            weights[tap] = kernel[k];
            offsets[tap] = (Math.Clamp((k % kernelWidth) - (kernelWidth / 2), -padding, padding) + padding) * channels;
            tap++;
        }

        rowStarts.Add(tap);
        return new KernelTaps([.. rows], [.. rowStarts], weights, offsets);
    }
}

/// <summary>The row loops of <see cref="RasterFilters.Correlate"/>.</summary>
/// <remarks>
/// They are marked <see cref="MethodImplOptions.AggressiveOptimization"/> because a process that filters a few images would
/// otherwise spend most of its time in their unoptimized first-tier versions.
/// </remarks>
internal static class RasterConvolutionKernels
{
    /// <summary>The vectors <see cref="SumTapsByBlock"/> sums together: as many as fit in registers, with the weight and the loaded samples.</summary>
    private const int BlockVectors = 8;

    /// <summary>The samples <see cref="SumTapsByRow"/> sums together: few enough for them to stay in the first-level cache.</summary>
    private const int Tile = 512;

    /// <summary>
    /// Computes <c>dst[i] = Σ weight · row[i + offset]</c> over all taps in order, in double precision. Every vector lane
    /// does the same additions as the scalar loop (no fused multiply-add, which rounds differently), so the result does not
    /// depend on the vector width.
    /// </summary>
    /// <param name="taps">The taps.</param>
    /// <param name="rows">The padded source row for each entry of <see cref="KernelTaps.Rows"/>.</param>
    /// <param name="dst">The output samples.</param>
    public static void SumTaps(in KernelTaps taps, ReadOnlySpan<float[]> rows, Span<double> dst)
    {
        if (Vector.IsHardwareAccelerated && dst.Length >= BlockVectors * Vector<double>.Count)
        {
            SumTapsByBlock(taps, rows, dst);
        }
        else
        {
            SumTapsByRow(taps, rows, dst);
        }
    }

    /// <summary><see cref="SumTaps"/> in blocks of vectors whose sums stay in registers over all their taps.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void SumTapsByBlock(in KernelTaps taps, ReadOnlySpan<float[]> rows, Span<double> dst)
    {
        int n = Vector<double>.Count;
        int block = BlockVectors * n;
        ReadOnlySpan<int> rowStarts = taps.RowStarts;
        ReadOnlySpan<int> offsets = taps.Offsets;
        ReadOnlySpan<double> weights = taps.Weights;
        for (int i = 0; i < dst.Length; i += block)
        {
            int start = Math.Min(i, dst.Length - block); // the last block may overlap the one before it
            Vector<double> s0 = Vector<double>.Zero, s1 = s0, s2 = s0, s3 = s0, s4 = s0, s5 = s0, s6 = s0, s7 = s0;
            for (int r = 0; r < rows.Length; r++)
            {
                ReadOnlySpan<float> row = rows[r].AsSpan(start);
                for (int t = rowStarts[r]; t < rowStarts[r + 1]; t++)
                {
                    ReadOnlySpan<float> samples = row.Slice(offsets[t], block);
                    var weight = new Vector<double>(weights[t]);
                    Vector.Widen(new Vector<float>(samples), out Vector<double> lo, out Vector<double> hi);
                    s0 += weight * lo;
                    s1 += weight * hi;
                    Vector.Widen(new Vector<float>(samples[(2 * n)..]), out lo, out hi);
                    s2 += weight * lo;
                    s3 += weight * hi;
                    Vector.Widen(new Vector<float>(samples[(4 * n)..]), out lo, out hi);
                    s4 += weight * lo;
                    s5 += weight * hi;
                    Vector.Widen(new Vector<float>(samples[(6 * n)..]), out lo, out hi);
                    s6 += weight * lo;
                    s7 += weight * hi;
                }
            }

            Span<double> sums = dst.Slice(start, block);
            s0.CopyTo(sums);
            s1.CopyTo(sums[n..]);
            s2.CopyTo(sums[(2 * n)..]);
            s3.CopyTo(sums[(3 * n)..]);
            s4.CopyTo(sums[(4 * n)..]);
            s5.CopyTo(sums[(5 * n)..]);
            s6.CopyTo(sums[(6 * n)..]);
            s7.CopyTo(sums[(7 * n)..]);
        }
    }

    /// <summary><see cref="SumTaps"/> for rows shorter than a block and machines without vectors: adds one tap at a time to a tile.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void SumTapsByRow(in KernelTaps taps, ReadOnlySpan<float[]> rows, Span<double> dst)
    {
        for (int i = 0; i < dst.Length; i += Tile)
        {
            Span<double> sums = dst.Slice(i, Math.Min(Tile, dst.Length - i));
            sums.Clear();
            for (int r = 0; r < rows.Length; r++)
            {
                ReadOnlySpan<float> row = rows[r].AsSpan(i);
                for (int t = taps.RowStarts[r]; t < taps.RowStarts[r + 1]; t++)
                {
                    RasterSimd.AddScaled(sums, row.Slice(taps.Offsets[t], sums.Length), taps.Weights[t]);
                }
            }
        }
    }

    /// <summary>Decodes a row exactly as <see cref="RasterFilters.DecodeRow"/> does.</summary>
    public static void DecodeRow(RasterImage source, int y, Span<float> dst)
    {
        ReadOnlySpan<byte> row = source.GetReadOnlyRowSpan(y);
        switch (source.Format)
        {
            case PixelFormat.Rgb24 when Avx2.IsSupported:
            case PixelFormat.Bgr24 when Avx2.IsSupported:
            case PixelFormat.Gray8 when Avx2.IsSupported:
                DecodeBytes(row, dst);
                break;
            case PixelFormat.Rgba32 when Avx2.IsSupported:
            case PixelFormat.Bgra32 when Avx2.IsSupported:
                DecodePremultiplied(row, dst);
                break;
            default:
                RasterFilters.DecodeRow(source, y, dst);
                break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void DecodeBytes(ReadOnlySpan<byte> src, Span<float> dst)
    {
        src = src[..dst.Length];
        int i = 0;
        for (; i <= src.Length - 8; i += 8)
        {
            Vector256.ConvertToSingle(Widen8Bytes(src.Slice(i, 8))).CopyTo(dst.Slice(i, 8));
        }

        for (; i < src.Length; i++)
        {
            dst[i] = src[i];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void DecodePremultiplied(ReadOnlySpan<byte> src, Span<float> dst)
    {
        src = src[..dst.Length];
        int i = 0;
        for (; i <= src.Length - 8; i += 8)
        {
            // Alpha is multiplied by 255 instead of by itself, so that the division returns it unchanged.
            Vector256<int> pixels = Widen8Bytes(src.Slice(i, 8));
            Vector256<int> factors = Avx2.Blend(Avx2.Shuffle(pixels, 0b11_11_11_11), Vector256.Create(255), 0b1000_1000);
            (Vector256.ConvertToSingle(Avx2.MultiplyLow(pixels, factors)) / Vector256.Create(255f)).CopyTo(dst.Slice(i, 8));
        }

        for (; i < src.Length; i += 4)
        {
            float alpha = src[i + 3];
            dst[i] = src[i] * alpha / 255f;
            dst[i + 1] = src[i + 1] * alpha / 255f;
            dst[i + 2] = src[i + 2] * alpha / 255f;
            dst[i + 3] = alpha;
        }
    }

    /// <summary>Encodes a row exactly as <see cref="RasterFilters.EncodeRow"/> does.</summary>
    public static void EncodeRow(ReadOnlySpan<double> src, PixelFormat format, Span<byte> dstRow, int width)
    {
        switch (format)
        {
            case PixelFormat.Rgb24 when Avx.IsSupported:
            case PixelFormat.Bgr24 when Avx.IsSupported:
            case PixelFormat.Gray8 when Avx.IsSupported:
                EncodeBytes(src, dstRow);
                break;
            case PixelFormat.Rgba32 when Avx.IsSupported:
            case PixelFormat.Bgra32 when Avx.IsSupported:
                EncodePremultiplied(src, dstRow);
                break;
            default:
                RasterFilters.EncodeRow(src, format, dstRow, width);
                break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void EncodeBytes(ReadOnlySpan<double> src, Span<byte> dst)
    {
        dst = dst[..src.Length];
        int i = 0;
        for (; i <= src.Length - 8; i += 8)
        {
            Vector128<short> values = Vector128.Narrow(RoundToBytes(Vector256.Create(src.Slice(i, 4))), RoundToBytes(Vector256.Create(src.Slice(i + 4, 4))));
            BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(i, 8), Vector128.Narrow(values, values).AsUInt64().ToScalar());
        }

        for (; i < src.Length; i++)
        {
            dst[i] = PixelAccess.ScaledToU8(src[i]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void EncodePremultiplied(ReadOnlySpan<double> src, Span<byte> dst)
    {
        for (int i = 0; i < src.Length; i += 4)
        {
            Vector256<double> pixel = Vector256.Create(src.Slice(i, 4));
            double alpha = pixel.GetElement(3);
            byte alphaByte = PixelAccess.ScaledToU8(alpha);
            if (alphaByte != 0)
            {
                Vector128<short> color = Vector128.Narrow(RoundToBytes(pixel * (255.0 / alpha)), Vector128<int>.Zero);
                uint packed = Vector128.Narrow(color, color).AsUInt32().ToScalar();
                BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(i, 4), (packed & 0x00FFFFFF) | ((uint)alphaByte << 24));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Widen8Bytes(ReadOnlySpan<byte> bytes) =>
        Avx2.ConvertToVector256Int32(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(bytes)).AsByte());

    /// <summary><see cref="PixelAccess.ScaledToU8"/> of each lane; the maximum turns NaN into 0, as it returns its second operand for one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> RoundToBytes(Vector256<double> values)
    {
        Vector256<double> clamped = Avx.Min(Avx.Max(values, Vector256<double>.Zero), Vector256.Create(255.0));
        return Avx.ConvertToVector128Int32WithTruncation(clamped + Vector256.Create(0.5));
    }
}
