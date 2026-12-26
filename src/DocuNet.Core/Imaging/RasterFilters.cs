using System.Buffers;
using System.Runtime.Intrinsics;

namespace DocuNet.Core.Imaging;

/// <summary>
/// Receives one filtered row of interleaved channels (laid out as by <see cref="RasterFilters.DecodeRow"/>), kept in
/// double precision so that large intermediate values do not overflow before <see cref="RasterFilters.EncodeRow"/>.
/// <see cref="RasterFilters.Separable(RasterImage, double[], FilteredRowHandler)"/> calls it concurrently for different rows; <see cref="RasterFilters.Correlate"/>
/// calls it in row order.
/// </summary>
internal delegate void FilteredRowHandler(int y, ReadOnlySpan<double> row);

/// <summary>
/// Neighborhood filters on rows of float channels in storage order, with clamp-to-edge borders: the formats with alpha
/// as premultiplied colors (<c>C·A/255</c>) followed by <c>A</c>, the RGB/BGR formats as their three channels, and the
/// gray formats as one gray channel (<see cref="PixelFormat.Mono1"/> as 0 or 255). Every channel is on the 8-bit scale
/// <c>[0, 255]</c>: 16-bit channels enter as <c>v / 257</c> (keeping the fraction) and leave as <c>round(v × 257)</c>, so the
/// same formulas and thresholds serve every format and 16-bit precision is kept. Memory is bounded by the rows a kernel
/// spans (plus the budget of <see cref="SeparablePlan"/> for a parallel batch of rows), not by the image.
/// </summary>
internal static class RasterFilters
{
    /// <summary>Samples per column tile of the vertical pass: 2 KB of each ring row, so a kernel's window stays in cache.</summary>
    private const int VerticalTile = 512;

    /// <summary>The readable samples <see cref="ConvolveEdge"/> needs after a row, since it always loads four channels.</summary>
    internal const int EdgePadding = 3;

    /// <summary>Decodes row <paramref name="y"/> of <paramref name="source"/> to float channels (premultiplied for <see cref="PixelFormat.Rgba32"/>).</summary>
    public static void DecodeRow(RasterImage source, int y, Span<float> dst)
    {
        ReadOnlySpan<byte> row = source.GetReadOnlyRowSpan(y);
        int width = source.Width;
        switch (source.Format)
        {
            case PixelFormat.Rgba32:
            case PixelFormat.Bgra32:
                for (int i = 0; i < width * 4; i += 4)
                {
                    float alpha = row[i + 3];
                    dst[i] = row[i] * alpha / 255f;
                    dst[i + 1] = row[i + 1] * alpha / 255f;
                    dst[i + 2] = row[i + 2] * alpha / 255f;
                    dst[i + 3] = alpha;
                }

                break;
            case PixelFormat.Rgb24:
            case PixelFormat.Bgr24:
            case PixelFormat.Gray8:
                for (int i = 0; i < dst.Length; i++)
                {
                    dst[i] = row[i];
                }

                break;
            case PixelFormat.GrayAlpha16:
                for (int i = 0; i < width * 2; i += 2)
                {
                    float alpha = row[i + 1];
                    dst[i] = row[i] * alpha / 255f;
                    dst[i + 1] = alpha;
                }

                break;
            case PixelFormat.Rgb48:
            case PixelFormat.Gray16:
                for (int i = 0; i < dst.Length; i++)
                {
                    dst[i] = (float)(PixelAccess.ReadU16(row, i * 2) / 257.0);
                }

                break;
            case PixelFormat.Rgba64:
                for (int i = 0; i < width * 4; i += 4)
                {
                    double alpha = PixelAccess.ReadU16(row, (i + 3) * 2) / 257.0;
                    double scale = alpha / 255.0 / 257.0;
                    dst[i] = (float)(PixelAccess.ReadU16(row, i * 2) * scale);
                    dst[i + 1] = (float)(PixelAccess.ReadU16(row, (i + 1) * 2) * scale);
                    dst[i + 2] = (float)(PixelAccess.ReadU16(row, (i + 2) * 2) * scale);
                    dst[i + 3] = (float)alpha;
                }

                break;
            default:
                for (int x = 0; x < width; x++)
                {
                    dst[x] = ((row[x >> 3] >> (7 - (x & 7))) & 1) != 0 ? 255f : 0f;
                }

                break;
        }
    }

    /// <summary>
    /// Decodes row <paramref name="y"/> of <paramref name="source"/> to straight (not premultiplied) channels in storage
    /// order on the 8-bit scale, alpha last for the formats that have it (<see cref="PixelFormat.Mono1"/> as 0 or 255).
    /// </summary>
    public static void DecodeStraightRow(RasterImage source, int y, Span<double> dst)
    {
        ReadOnlySpan<byte> row = source.GetReadOnlyRowSpan(y);
        int width = source.Width;
        switch (source.Format)
        {
            case PixelFormat.Mono1:
                for (int x = 0; x < width; x++)
                {
                    dst[x] = ((row[x >> 3] >> (7 - (x & 7))) & 1) != 0 ? 255.0 : 0.0;
                }

                break;
            case PixelFormat.Rgb48:
            case PixelFormat.Rgba64:
            case PixelFormat.Gray16:
                for (int i = 0; i < width * source.Format.GetChannelCount(); i++)
                {
                    dst[i] = PixelAccess.ReadU16(row, i * 2) / 257.0;
                }

                break;
            default:
                for (int i = 0; i < width * source.Format.GetChannelCount(); i++)
                {
                    dst[i] = row[i];
                }

                break;
        }
    }

    /// <summary>
    /// Encodes straight channels (laid out as by <see cref="DecodeStraightRow"/>) into a zeroed destination row, clamped
    /// and rounded to the format's precision; a pixel whose alpha rounds to 0 stays transparent black, and
    /// <see cref="PixelFormat.Mono1"/> is white at a rounded gray level of at least 128.
    /// </summary>
    public static void EncodeStraightRow(ReadOnlySpan<double> src, PixelFormat format, Span<byte> dstRow, int width)
    {
        if (!format.HasAlpha())
        {
            EncodeRow(src, format, dstRow, width);
            return;
        }

        int channels = format.GetChannelCount();
        bool wide = format.Is16Bit();
        for (int i = 0; i < width * channels; i += channels)
        {
            double alpha = src[i + channels - 1];
            if (wide ? PixelAccess.ScaledToU16(alpha) == 0 : PixelAccess.ScaledToU8(alpha) == 0)
            {
                continue; // transparent black
            }

            for (int c = 0; c < channels; c++)
            {
                if (wide)
                {
                    PixelAccess.WriteU16(dstRow, (i + c) * 2, PixelAccess.ScaledToU16(src[i + c]));
                }
                else
                {
                    dstRow[i + c] = PixelAccess.ScaledToU8(src[i + c]);
                }
            }
        }
    }

    /// <summary>
    /// Encodes float channels into a zeroed destination row: values are clamped and rounded (16-bit channels from the
    /// 8-bit scale as <c>round(v × 257)</c>); the formats with alpha are un-premultiplied (a pixel whose alpha rounds to
    /// 0 stays transparent black), and <see cref="PixelFormat.Mono1"/> is white when the rounded gray level is at least
    /// 128 (the padding bits stay zero).
    /// </summary>
    public static void EncodeRow(ReadOnlySpan<double> src, PixelFormat format, Span<byte> dstRow, int width)
    {
        switch (format)
        {
            case PixelFormat.Rgba32:
            case PixelFormat.Bgra32:
                for (int i = 0; i < width * 4; i += 4)
                {
                    double alpha = src[i + 3];
                    byte alphaByte = PixelAccess.ScaledToU8(alpha);
                    if (alphaByte == 0)
                    {
                        continue;
                    }

                    double scale = 255.0 / alpha;
                    dstRow[i] = PixelAccess.ScaledToU8(src[i] * scale);
                    dstRow[i + 1] = PixelAccess.ScaledToU8(src[i + 1] * scale);
                    dstRow[i + 2] = PixelAccess.ScaledToU8(src[i + 2] * scale);
                    dstRow[i + 3] = alphaByte;
                }

                break;
            case PixelFormat.Rgb24:
            case PixelFormat.Bgr24:
            case PixelFormat.Gray8:
                src = src[..(width * format.GetChannelCount())];
                dstRow = dstRow[..src.Length];
                for (int i = 0; i < src.Length; i++)
                {
                    dstRow[i] = PixelAccess.ScaledToU8(src[i]);
                }

                break;
            case PixelFormat.GrayAlpha16:
                for (int i = 0; i < width * 2; i += 2)
                {
                    double alpha = src[i + 1];
                    byte alphaByte = PixelAccess.ScaledToU8(alpha);
                    if (alphaByte == 0)
                    {
                        continue;
                    }

                    dstRow[i] = PixelAccess.ScaledToU8(src[i] * 255.0 / alpha);
                    dstRow[i + 1] = alphaByte;
                }

                break;
            case PixelFormat.Rgb48:
            case PixelFormat.Gray16:
                for (int i = 0; i < width * format.GetChannelCount(); i++)
                {
                    PixelAccess.WriteU16(dstRow, i * 2, PixelAccess.ScaledToU16(src[i]));
                }

                break;
            case PixelFormat.Rgba64:
                for (int i = 0; i < width * 4; i += 4)
                {
                    double alpha = src[i + 3];
                    ushort alpha16 = PixelAccess.ScaledToU16(alpha);
                    if (alpha16 == 0)
                    {
                        continue;
                    }

                    double scale = 255.0 / alpha;
                    PixelAccess.WriteU16(dstRow, i * 2, PixelAccess.ScaledToU16(src[i] * scale));
                    PixelAccess.WriteU16(dstRow, (i + 1) * 2, PixelAccess.ScaledToU16(src[i + 1] * scale));
                    PixelAccess.WriteU16(dstRow, (i + 2) * 2, PixelAccess.ScaledToU16(src[i + 2] * scale));
                    PixelAccess.WriteU16(dstRow, (i + 3) * 2, alpha16);
                }

                break;
            default:
                for (int x = 0; x < width; x++)
                {
                    if (PixelAccess.ScaledToU8(src[x]) >= 128)
                    {
                        dstRow[x >> 3] |= (byte)(0x80 >> (x & 7));
                    }
                }

                break;
        }
    }

    /// <summary>
    /// The sigma at and below which a Gaussian is the identity: the nearest tap's weight <c>exp(−1 / 2σ²)</c> is below
    /// <c>exp(−5 × 10¹¹)</c>, which is 0 in double precision.
    /// </summary>
    public const double IdentityGaussianSigma = 1e-6;

    /// <summary>
    /// The normalized 1-D Gaussian of <paramref name="sigma"/> over <c>[−radius, radius]</c>, <c>radius = ceil(3σ)</c>;
    /// the identity kernel <c>[1]</c> for a sigma of at most <see cref="IdentityGaussianSigma"/>.
    /// </summary>
    public static double[] GaussianKernel(double sigma)
    {
        if (sigma <= IdentityGaussianSigma)
        {
            return [1.0];
        }

        int radius = (int)Math.Ceiling(3 * sigma);
        double[] kernel = new double[(2 * radius) + 1];
        double sum = 0;
        for (int i = 0; i < kernel.Length; i++)
        {
            double ratio = (i - radius) / sigma; // d / σ, not d² / 2σ², which underflows to 0 / 0 for a tiny σ
            kernel[i] = Math.Exp(-0.5 * ratio * ratio);
            sum += kernel[i];
        }

        for (int i = 0; i < kernel.Length; i++)
        {
            kernel[i] /= sum;
        }

        return kernel;
    }

    /// <summary>
    /// Runs the separable convolution with the symmetric, odd-length <paramref name="kernel"/> on both axes (horizontal
    /// pass first, kept in a ring of rows, then the vertical pass) and hands each output row to <paramref name="handler"/>
    /// exactly once. Borders clamp to the edge: the weights of taps outside the image fold onto the edge pixel.
    /// </summary>
    /// <remarks>
    /// Rows are processed in batches; within a batch each pass runs over row bands in parallel, with the batch size and
    /// the number of workers bounded by the scratch-memory budget of <see cref="SeparablePlan"/>, so <paramref name="handler"/> is called concurrently for different rows and must not
    /// share scratch buffers between calls. Every sample is accumulated in tap order whatever the band layout or vector
    /// width, so the output does not depend on either.
    /// </remarks>
    public static void Separable(RasterImage source, double[] kernel, FilteredRowHandler handler) =>
        Separable(
            source,
            kernel,
            SeparablePlan.Create(source.Width, source.Height, source.Format.GetChannelCount(), kernel.Length / 2, Environment.ProcessorCount),
            handler);

    /// <summary>Runs <see cref="Separable(RasterImage, double[], FilteredRowHandler)"/> with an explicit <paramref name="plan"/>.</summary>
    internal static void Separable(RasterImage source, double[] kernel, SeparablePlan plan, FilteredRowHandler handler)
    {
        int width = source.Width;
        int height = source.Height;
        int rowLength = width * source.Format.GetChannelCount();
        int radius = kernel.Length / 2;
        int batches = plan.Batches;

        double[] prefix = new double[kernel.Length + 1];
        for (int i = 0; i < kernel.Length; i++)
        {
            prefix[i + 1] = prefix[i] + kernel[i];
        }

        float[][] ring = new float[plan.RingRows][];
        int rentedRingRows = 0;
        try
        {
            for (int i = 0; i < ring.Length; i++)
            {
                ring[i] = ArrayPool<float>.Shared.Rent(rowLength);
                rentedRingRows++;
            }

            int loaded = 0;
            for (int batch = 0; batch < batches; batch++)
            {
                int top = (int)((long)batch * height / batches);
                int bottom = (int)((long)(batch + 1) * height / batches);
                int firstNew = loaded;
                loaded = (int)Math.Min(height, (long)bottom + radius);
                ParallelRows.ForRange(width, loaded - firstNew, plan.Workers, (start, end) =>
                    HorizontalBand(source, firstNew + start, firstNew + end, ring, kernel, prefix));
                ParallelRows.ForRange(width, bottom - top, plan.Workers, (start, end) =>
                    VerticalBand(top + start, top + end, height, rowLength, plan.SweepRows, ring, kernel, prefix, handler));
            }
        }
        finally
        {
            for (int i = 0; i < rentedRingRows; i++)
            {
                ArrayPool<float>.Shared.Return(ring[i]);
            }
        }
    }

    /// <summary>Decodes and horizontally convolves the source rows <c>[startY, endY)</c> into their ring slots.</summary>
    private static void HorizontalBand(RasterImage source, int startY, int endY, float[][] ring, double[] kernel, double[] prefix)
    {
        int width = source.Width;
        int channels = source.Format.GetChannelCount();
        int rowLength = width * channels;
        float[] decoded = ArrayPool<float>.Shared.Rent(rowLength);
        double[]? widened = null;
        try
        {
            widened = ArrayPool<double>.Shared.Rent(rowLength + EdgePadding);
            Span<float> decodedSpan = decoded.AsSpan(0, rowLength);
            Span<double> widenedSpan = widened.AsSpan(0, rowLength + EdgePadding);
            widenedSpan[rowLength..].Clear();
            for (int y = startY; y < endY; y++)
            {
                DecodeRow(source, y, decodedSpan);
                RasterSimd.Widen(decodedSpan, widenedSpan);
                ConvolveLine(widenedSpan, ring[y % ring.Length].AsSpan(0, rowLength), width, channels, kernel, prefix);
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(decoded);
            if (widened is not null)
            {
                ArrayPool<double>.Shared.Return(widened);
            }
        }
    }

    /// <summary>
    /// Vertically convolves the ring into the output rows <c>[startY, endY)</c>. A few rows are swept together, one column
    /// tile at a time, because their windows overlap almost entirely and so are read from cache.
    /// </summary>
    private static void VerticalBand(int startY, int endY, int height, int rowLength, int sweepRows, float[][] ring, double[] kernel, double[] prefix, FilteredRowHandler handler)
    {
        sweepRows = Math.Min(sweepRows, endY - startY);
        double[] accumulator = ArrayPool<double>.Shared.Rent(sweepRows * rowLength);
        try
        {
            for (int top = startY; top < endY; top += sweepRows)
            {
                int rows = Math.Min(sweepRows, endY - top);
                for (int x = 0; x < rowLength; x += VerticalTile)
                {
                    int length = Math.Min(VerticalTile, rowLength - x);
                    for (int r = 0; r < rows; r++)
                    {
                        AccumulateTile(accumulator.AsSpan((r * rowLength) + x, length), x, top + r, height, ring, kernel, prefix);
                    }
                }

                for (int r = 0; r < rows; r++)
                {
                    handler(top + r, accumulator.AsSpan(r * rowLength, rowLength));
                }
            }
        }
        finally
        {
            ArrayPool<double>.Shared.Return(accumulator);
        }
    }

    /// <summary>Writes the vertical convolution of output row <paramref name="y"/> for the samples starting at <paramref name="x"/>.</summary>
    private static void AccumulateTile(Span<double> sums, int x, int y, int height, float[][] ring, double[] kernel, double[] prefix)
    {
        int radius = kernel.Length / 2;
        int first = (int)Math.Max(0L, (long)y - radius);
        int last = (int)Math.Min(height - 1L, (long)y + radius);
        int length = sums.Length;
        sums.Clear();
        int j = first;
        for (; j <= last - 3; j += 4)
        {
            RasterSimd.AddScaled4(
                sums,
                ring[j % ring.Length].AsSpan(x, length),
                ring[(j + 1) % ring.Length].AsSpan(x, length),
                ring[(j + 2) % ring.Length].AsSpan(x, length),
                ring[(j + 3) % ring.Length].AsSpan(x, length),
                (FoldedWeight(j, y, height, kernel, prefix),
                    FoldedWeight(j + 1, y, height, kernel, prefix),
                    FoldedWeight(j + 2, y, height, kernel, prefix),
                    FoldedWeight(j + 3, y, height, kernel, prefix)));
        }

        for (; j <= last; j++)
        {
            RasterSimd.AddScaled(sums, ring[j % ring.Length].AsSpan(x, length), FoldedWeight(j, y, height, kernel, prefix));
        }
    }

    /// <summary>
    /// The weight of input <paramref name="j"/> for output <paramref name="position"/> on an axis of
    /// <paramref name="size"/> samples, including the taps outside the axis that clamp onto its first or last sample.
    /// </summary>
    private static double FoldedWeight(int j, int position, int size, double[] kernel, double[] prefix)
    {
        int radius = kernel.Length / 2;
        double weight = kernel[j - position + radius];
        if (j == 0 && position < radius)
        {
            weight += prefix[radius - position]; // taps before the first sample
        }

        if (j == size - 1 && (long)position + radius > size - 1)
        {
            weight += prefix[kernel.Length] - prefix[size - position + radius]; // taps after the last sample
        }

        return weight;
    }

    /// <summary>
    /// Convolves one row of interleaved channels (followed by <see cref="EdgePadding"/> samples) with a symmetric 1-D
    /// kernel. Only the pixels within a radius of a border need clamping; the interior runs without any per-tap check.
    /// </summary>
    private static void ConvolveLine(ReadOnlySpan<double> src, Span<float> dst, int width, int channels, double[] kernel, double[] prefix)
    {
        int radius = kernel.Length / 2;
        if (width <= 2L * radius)
        {
            ConvolveEdge(src, dst, 0, width, width, channels, kernel, prefix);
            return;
        }

        ConvolveEdge(src, dst, 0, radius, width, channels, kernel, prefix);
        RasterSimd.ConvolveInterior(
            src[..(width * channels)],
            dst.Slice(radius * channels, (width - (2 * radius)) * channels),
            kernel,
            channels);
        ConvolveEdge(src, dst, width - radius, width, width, channels, kernel, prefix);
    }

    /// <summary>
    /// Convolves the pixels <c>[startX, endX)</c> near a border, folding out-of-range taps onto the edge pixels: only the
    /// first and last tap can carry folded weight, so the taps between them are free of checks.
    /// </summary>
    private static void ConvolveEdge(ReadOnlySpan<double> src, Span<float> dst, int startX, int endX, int width, int channels, double[] kernel, double[] prefix)
    {
        int radius = kernel.Length / 2;
        Span<double> sum = stackalloc double[4];
        for (int x = startX; x < endX; x++)
        {
            int first = (int)Math.Max(0L, (long)x - radius);
            int last = (int)Math.Min(width - 1L, (long)x + radius);
            ReadOnlySpan<double> pixel = src.Slice(first * channels, 4);
            double weight = FoldedWeight(first, x, width, kernel, prefix);
            Vector128<double> low = Vector128<double>.Zero + (Vector128.Create(pixel) * weight);
            Vector128<double> high = Vector128<double>.Zero + (Vector128.Create(pixel[2..]) * weight);
            if (last > first)
            {
                int s = (first + 1) * channels;
                foreach (double tap in kernel.AsSpan(first + 1 - x + radius, last - first - 1))
                {
                    pixel = src.Slice(s, 4);
                    low += Vector128.Create(pixel) * tap;
                    high += Vector128.Create(pixel[2..]) * tap;
                    s += channels;
                }

                pixel = src.Slice(last * channels, 4);
                weight = FoldedWeight(last, x, width, kernel, prefix);
                low += Vector128.Create(pixel) * weight;
                high += Vector128.Create(pixel[2..]) * weight;
            }

            low.CopyTo(sum);
            high.CopyTo(sum[2..]);
            int d = x * channels;
            for (int c = 0; c < channels; c++)
            {
                dst[d + c] = (float)sum[c];
            }
        }
    }

    /// <summary>
    /// Runs a 2-D kernel (correlation: <c>out(x, y) = Σ kernel[j, i] · in(x + i − kw/2, y + j − kh/2)</c>, not flipped)
    /// with clamp-to-edge borders and hands each output row to <paramref name="handler"/> in order.
    /// Every sample adds its taps in kernel order, whatever the vector width.
    /// </summary>
    public static void Correlate(RasterImage source, ReadOnlySpan<double> kernel, int kernelWidth, int kernelHeight, FilteredRowHandler handler)
    {
        int channels = source.Format.GetChannelCount();

        // With its edge pixels repeated on both sides, a row needs no clamping. A tap further away than the image is wide
        // reads the same edge pixel for every output pixel, so the padding never has to exceed the width.
        int padding = Math.Min(kernelWidth / 2, source.Width - 1);
        int paddedLength = checked((source.Width + (2 * padding)) * channels);
        KernelTaps taps = KernelTaps.Create(kernel, kernelWidth, padding, channels);
        int height = source.Height;
        int rowLength = source.Width * channels;
        float[]?[] ring = new float[]?[Math.Min(kernelHeight, height)]; // the padded source rows the kernel spans
        int[] ringRows = new int[ring.Length];
        float[][] window = new float[taps.Rows.Length][];
        double[]? sums = null;
        try
        {
            sums = ArrayPool<double>.Shared.Rent(rowLength);
            for (int y = 0; y < height; y++)
            {
                for (int k = 0; k < window.Length; k++)
                {
                    int sourceY = (int)Math.Clamp((long)y + taps.Rows[k] - (kernelHeight / 2), 0, height - 1);
                    int slot = sourceY % ring.Length;
                    float[]? row = ring[slot];
                    if (row is null || ringRows[slot] != sourceY)
                    {
                        row ??= ArrayPool<float>.Shared.Rent(paddedLength);
                        ring[slot] = row;
                        DecodePaddedRow(source, sourceY, row.AsSpan(0, paddedLength), padding);
                        ringRows[slot] = sourceY;
                    }

                    window[k] = row;
                }

                Span<double> output = sums.AsSpan(0, rowLength);
                RasterConvolutionKernels.SumTaps(taps, window, output);
                handler(y, output); // kept in double: a huge kernel must not overflow a float before un-premultiplying
            }
        }
        finally
        {
            if (sums is not null)
            {
                ArrayPool<double>.Shared.Return(sums);
            }

            foreach (float[]? row in ring)
            {
                if (row is not null)
                {
                    ArrayPool<float>.Shared.Return(row);
                }
            }
        }
    }

    /// <summary>Decodes row <paramref name="y"/> as <see cref="DecodeRow"/> does, with <paramref name="padding"/> copies of its edge pixels on each side.</summary>
    private static void DecodePaddedRow(RasterImage source, int y, Span<float> dst, int padding)
    {
        int channels = source.Format.GetChannelCount();
        int margin = padding * channels;
        Span<float> row = dst[margin..^margin];
        RasterConvolutionKernels.DecodeRow(source, y, row);
        for (int i = 0; i < margin; i += channels)
        {
            row[..channels].CopyTo(dst[i..]);
            row[^channels..].CopyTo(dst[(margin + row.Length + i)..]);
        }
    }
}
