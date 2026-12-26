using System.Buffers;
using System.Numerics;

namespace DocuNet.Core.Imaging;

/// <summary>
/// Resampling behind <see cref="RasterImage.Resize(int, int, ResizeFilter)"/>: point sampling for
/// <see cref="ResizeFilter.NearestNeighbor"/>, and a separable two-pass convolution for every other filter.
/// </summary>
/// <remarks>
/// <para>
/// Filtered resampling works on 64-bit float channels in storage order. The formats with alpha
/// (<see cref="PixelFormat.Rgba32"/>, <see cref="PixelFormat.Bgra32"/>, <see cref="PixelFormat.GrayAlpha16"/>,
/// <see cref="PixelFormat.Rgba64"/>) are resampled in premultiplied alpha (and un-premultiplied on output) so fully
/// transparent pixels contribute no color; <see cref="PixelFormat.Mono1"/> is resampled as gray intensity (0 or 255) and
/// thresholded at 128 on output. 16-bit channels are carried on the 8-bit scale as <c>v / 257</c> with their fraction,
/// and written back as <c>round(v × 257)</c>, so 16-bit precision is kept.
/// </para>
/// <para>
/// <see cref="ResizeFilter.Box"/> weights are the exact integer overlaps of source and destination pixel footprints
/// (scaled by the destination size); the overlap sums are normalized once, when a pixel is written, so area averages
/// of 8-bit values are computed without rounding drift.
/// </para>
/// <para>
/// Large images are split into bands of destination rows that run in parallel. Each band reads the source rows it needs
/// from top to bottom and keeps only a ring of a few rows (<see cref="RowPlan"/>), so the working memory is bounded by
/// the row length and the number of bands, not by the image height. The pass order (horizontal first or vertical first)
/// decides the order of the floating-point additions, which never depends on the bands or on the hardware, so neither
/// does the result.
/// </para>
/// </remarks>
internal static class RasterResizer
{
    /// <summary>The value at and above which a resampled gray intensity becomes a white <see cref="PixelFormat.Mono1"/> bit.</summary>
    private const double MonoThreshold = 128.0;

    /// <summary>
    /// Resamples <paramref name="source"/> to <paramref name="dstWidth"/> x <paramref name="dstHeight"/> pixels of the
    /// same format and returns the new pixel buffer (zero padding bits for <see cref="PixelFormat.Mono1"/>).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The resampling would need a working buffer larger than an array can hold.</exception>
    public static byte[] Resize(RasterImage source, int dstWidth, int dstHeight, ResizeFilter filter) =>
        Resize(source, dstWidth, dstHeight, filter, 0, 0, dstWidth, dstHeight);

    /// <summary>
    /// Resamples <paramref name="source"/> as if to <paramref name="scaledWidth"/> x <paramref name="scaledHeight"/>
    /// pixels, but computes and returns only the <paramref name="windowWidth"/> x <paramref name="windowHeight"/> window
    /// at (<paramref name="windowX"/>, <paramref name="windowY"/>) of that result (identical to resizing fully and then
    /// cropping, since every destination pixel's weights depend only on its own position). The memory used is bounded
    /// by the window, not by the scaled size.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The resampling would need a working buffer larger than an array can hold.</exception>
    public static byte[] Resize(
        RasterImage source, int scaledWidth, int scaledHeight, ResizeFilter filter, int windowX, int windowY, int windowWidth, int windowHeight)
    {
        int dstWidth = windowWidth;
        int dstHeight = windowHeight;

        // Every working buffer is sized and checked before the destination is allocated, so an oversized resize fails
        // fast with ArgumentOutOfRangeException instead of allocating first.
        if (filter == ResizeFilter.NearestNeighbor)
        {
            CheckedArrayLength(dstWidth);
            CheckedArrayLength(dstHeight);
            int[]? xMap = null;
            int[]? yMap = null;
            try
            {
                xMap = ArrayPool<int>.Shared.Rent(dstWidth);
                yMap = ArrayPool<int>.Shared.Rent(dstHeight);
                FillNearestMap(source.Width, scaledWidth, windowX, dstWidth, xMap);
                FillNearestMap(source.Height, scaledHeight, windowY, dstHeight, yMap);
                byte[] destination = new byte[source.Format.CalculateBufferSize(dstWidth, dstHeight)];
                ResizeNearest(source, destination, xMap, dstWidth, yMap, dstHeight);
                return destination;
            }
            finally
            {
                if (xMap is not null)
                {
                    ArrayPool<int>.Shared.Return(xMap);
                }

                if (yMap is not null)
                {
                    ArrayPool<int>.Shared.Return(yMap);
                }
            }
        }

        int channels = source.Format.GetChannelCount();
        int xMaxTaps = Kernel.ComputeMaxTaps(source.Width, scaledWidth, filter);
        int yMaxTaps = Kernel.ComputeMaxTaps(source.Height, scaledHeight, filter);
        CheckedArrayLength((long)dstWidth * xMaxTaps);
        CheckedArrayLength((long)dstHeight * yMaxTaps);

        // The pass order is chosen from the full scaled size, exactly as a full resize chooses it, so a window sums
        // its taps in the same order and is byte-identical to resizing fully and then cropping.
        bool byRows = (long)Math.Min(yMaxTaps, source.Height) * scaledWidth <= (long)Math.Min(xMaxTaps, source.Width) * scaledHeight;

        using Kernel xKernel = Kernel.Build(source.Width, scaledWidth, filter, windowX, dstWidth);
        using Kernel yKernel = Kernel.Build(source.Height, scaledHeight, filter, windowY, dstHeight);

        // The size limit: one filter window of the second pass, as whole lines of the first pass's output (rows when going
        // horizontal first, columns when going vertical first), must fit in an array. The bands' own buffers are checked too.
        int windowLines = byRows ? Math.Min(yMaxTaps, yKernel.SpanLength) : Math.Min(xMaxTaps, xKernel.SpanLength);
        CheckedArrayLength((long)windowLines * (byRows ? dstWidth : dstHeight) * channels);
        RowPlan plan = RowPlan.Create(xKernel, yKernel, channels, byRows);

        byte[] result = new byte[source.Format.CalculateBufferSize(dstWidth, dstHeight)];

        // Reading a large source dominates a downscale and writing a large destination an upscale, so the larger area
        // decides whether threads pay off.
        long work = Math.Max((long)xKernel.SpanLength * yKernel.SpanLength, (long)dstWidth * dstHeight);
        ParallelRows.ForRange((int)Math.Min(int.MaxValue, work / dstHeight), dstHeight, plan.MaxBands, (startY, endY) =>
            ResizeBand(source, result, xKernel, yKernel, plan, startY, endY));
        return result;
    }

    private static void ResizeNearest(RasterImage source, byte[] destination, int[] xMap, int dstWidth, int[] yMap, int dstHeight)
    {
        PixelFormat format = source.Format;
        int dstStride = format.CalculateStride(dstWidth);
        int bytesPerPixel = format == PixelFormat.Mono1 ? 0 : format.GetBitsPerPixel() / 8;

        ParallelRows.ForRange(dstWidth, dstHeight, (startY, endY) =>
        {
            for (int dy = startY; dy < endY; dy++)
            {
                ReadOnlySpan<byte> srcRow = source.GetReadOnlyRowSpan(yMap[dy]);
                Span<byte> dstRow = destination.AsSpan(dy * dstStride, dstStride);
                if (format == PixelFormat.Mono1)
                {
                    // The destination buffer is zeroed, so only white bits are set and the row padding stays zero.
                    for (int dx = 0; dx < dstWidth; dx++)
                    {
                        int sx = xMap[dx];
                        if (((srcRow[sx >> 3] >> (7 - (sx & 7))) & 1) != 0)
                        {
                            dstRow[dx >> 3] |= (byte)(0x80 >> (dx & 7));
                        }
                    }

                    continue;
                }

                for (int dx = 0; dx < dstWidth; dx++)
                {
                    srcRow.Slice(xMap[dx] * bytesPerPixel, bytesPerPixel).CopyTo(dstRow.Slice(dx * bytesPerPixel, bytesPerPixel));
                }
            }
        });
    }

    /// <summary>
    /// For each of the <paramref name="count"/> destination indices from <paramref name="first"/>, the source index
    /// whose pixel contains the destination pixel's center.
    /// </summary>
    private static void FillNearestMap(int srcSize, int dstSize, int first, int count, int[] map)
    {
        for (int k = 0; k < count; k++)
        {
            // floor((i + 0.5) * srcSize / dstSize), in exact integer arithmetic.
            long i = (long)first + k;
            long index = (((2L * i) + 1) * srcSize) / (2L * dstSize);
            map[k] = (int)Math.Min(srcSize - 1, index);
        }
    }

    /// <summary>Resamples destination rows <paramref name="startY"/> up to <paramref name="endY"/>, using working buffers of its own.</summary>
    private static void ResizeBand(RasterImage source, byte[] destination, Kernel xKernel, Kernel yKernel, RowPlan plan, int startY, int endY)
    {
        double[]? ring = null;
        double[]? decoded = null;
        double[]? resampled = null;
        try
        {
            ring = ArrayPool<double>.Shared.Rent(plan.RingLines * plan.LineStride);
            decoded = ArrayPool<double>.Shared.Rent(plan.DecodedStride);
            resampled = ArrayPool<double>.Shared.Rent(plan.OutputStride);
            var band = new Band(source, destination, xKernel, yKernel, plan, ring, decoded, resampled);
            if (plan.RingHoldsSums)
            {
                AddSourceRowsToSums(band, startY, endY);
            }
            else
            {
                SumRingOfSourceRows(band, startY, endY);
            }
        }
        finally
        {
            if (ring is not null)
            {
                ArrayPool<double>.Shared.Return(ring);
            }

            if (decoded is not null)
            {
                ArrayPool<double>.Shared.Return(decoded);
            }

            if (resampled is not null)
            {
                ArrayPool<double>.Shared.Return(resampled);
            }
        }
    }

    /// <summary>
    /// Reads each source row once and adds it to the running sum of every destination row whose vertical window covers
    /// it. Windows start and end in order, so those rows are always the run <c>[first, next)</c>.
    /// </summary>
    private static void AddSourceRowsToSums(in Band band, int startY, int endY)
    {
        Kernel yKernel = band.YKernel;
        int first = startY;
        int next = startY;
        int sy = yKernel.Starts[startY];
        while (first < endY)
        {
            while (next < endY && yKernel.Starts[next] <= sy)
            {
                band.RingLine(next).Clear();
                next++;
            }

            ReadOnlySpan<double> line = band.ReadSourceLine(sy);
            for (int dy = first; dy < next; dy++)
            {
                RasterResizeKernels.AddScaled(band.RingLine(dy), line, yKernel.Weights[(dy * yKernel.MaxTaps) + sy - yKernel.Starts[dy]]);
            }

            while (first < next && yKernel.Starts[first] + yKernel.Counts[first] - 1 <= sy)
            {
                band.WriteRow(first, band.PaddedRingLine(first));
                first++;
            }

            sy++;
        }
    }

    /// <summary>
    /// Keeps the source rows of the current vertical window and sums them for each destination row: needs fewer rows than
    /// <see cref="AddSourceRowsToSums"/> when upscaling, where many destination rows share a window.
    /// </summary>
    private static void SumRingOfSourceRows(in Band band, int startY, int endY)
    {
        // Windows start and end in order and span at most RingLines rows, so a new row only replaces one that no later
        // window needs.
        Kernel yKernel = band.YKernel;
        double[] sum = ArrayPool<double>.Shared.Rent(band.Plan.LineStride);
        try
        {
            Span<double> sumSpan = sum.AsSpan(0, band.Plan.LineLength);
            int nextSource = yKernel.Starts[startY];
            for (int dy = startY; dy < endY; dy++)
            {
                int start = yKernel.Starts[dy];
                int count = yKernel.Counts[dy];
                for (nextSource = Math.Max(nextSource, start); nextSource < start + count; nextSource++)
                {
                    band.ReadSourceLine(nextSource).CopyTo(band.RingLine(nextSource));
                }

                sumSpan.Clear();
                for (int k = 0; k < count; k++)
                {
                    RasterResizeKernels.AddScaled(sumSpan, band.RingLine(start + k), yKernel.Weights[(dy * yKernel.MaxTaps) + k]);
                }

                band.WriteRow(dy, sum);
            }
        }
        finally
        {
            ArrayPool<double>.Shared.Return(sum);
        }
    }

    /// <summary>
    /// Unpacks pixel <paramref name="x"/> of a source row to float channels: RGBA as premultiplied <c>(R·A, G·A, B·A, A)</c>
    /// (integers, so Box sums stay exact), RGB, or gray intensity.
    /// </summary>
    internal static void DecodePixel(ReadOnlySpan<byte> row, PixelFormat format, int x, Span<double> dst)
    {
        switch (format)
        {
            case PixelFormat.Rgba32:
            case PixelFormat.Bgra32:
            {
                int i = x * 4;
                int alpha = row[i + 3];
                dst[0] = row[i] * alpha;
                dst[1] = row[i + 1] * alpha;
                dst[2] = row[i + 2] * alpha;
                dst[3] = alpha;
                break;
            }
            case PixelFormat.Rgb24:
            case PixelFormat.Bgr24:
            {
                int i = x * 3;
                dst[0] = row[i];
                dst[1] = row[i + 1];
                dst[2] = row[i + 2];
                break;
            }
            case PixelFormat.Gray8:
                dst[0] = row[x];
                break;
            case PixelFormat.GrayAlpha16:
            {
                int i = x * 2;
                int alpha = row[i + 1];
                dst[0] = row[i] * alpha;
                dst[1] = alpha;
                break;
            }
            case PixelFormat.Rgb48:
            {
                int i = x * 6;
                dst[0] = PixelAccess.ReadU16(row, i) / 257.0;
                dst[1] = PixelAccess.ReadU16(row, i + 2) / 257.0;
                dst[2] = PixelAccess.ReadU16(row, i + 4) / 257.0;
                break;
            }
            case PixelFormat.Rgba64:
            {
                int i = x * 8;
                double alpha = PixelAccess.ReadU16(row, i + 6) / 257.0;
                dst[0] = PixelAccess.ReadU16(row, i) / 257.0 * alpha;
                dst[1] = PixelAccess.ReadU16(row, i + 2) / 257.0 * alpha;
                dst[2] = PixelAccess.ReadU16(row, i + 4) / 257.0 * alpha;
                dst[3] = alpha;
                break;
            }
            case PixelFormat.Gray16:
                dst[0] = PixelAccess.ReadU16(row, x * 2) / 257.0;
                break;
            default:
                dst[0] = ((row[x >> 3] >> (7 - (x & 7))) & 1) != 0 ? 255.0 : 0.0;
                break;
        }
    }

    /// <summary>
    /// Packs one resampled pixel (channel sums still to be divided by <paramref name="norm"/>) into pixel
    /// <paramref name="x"/> of a zeroed destination row.
    /// </summary>
    internal static void EncodePixel(ReadOnlySpan<double> src, PixelFormat format, int x, Span<byte> dstRow, double norm)
    {
        switch (format)
        {
            case PixelFormat.Rgba32:
            case PixelFormat.Bgra32:
            {
                // Keep the raw (unclamped) alpha sum: un-premultiplying by it recovers the weighted average color even
                // where Bicubic/Lanczos ringing overshoots alpha past 255, instead of brightening the color.
                double rawAlpha = src[3];
                byte alphaByte = PixelAccess.ScaledToU8(rawAlpha / norm);
                if (alphaByte == 0 || rawAlpha <= 0)
                {
                    // Fully transparent: no meaningful color survives, so leave transparent black.
                    return;
                }

                int i = x * 4;
                dstRow[i] = PixelAccess.ScaledToU8(src[0] / rawAlpha);
                dstRow[i + 1] = PixelAccess.ScaledToU8(src[1] / rawAlpha);
                dstRow[i + 2] = PixelAccess.ScaledToU8(src[2] / rawAlpha);
                dstRow[i + 3] = alphaByte;
                break;
            }
            case PixelFormat.Rgb24:
            case PixelFormat.Bgr24:
            {
                int i = x * 3;
                dstRow[i] = PixelAccess.ScaledToU8(src[0] / norm);
                dstRow[i + 1] = PixelAccess.ScaledToU8(src[1] / norm);
                dstRow[i + 2] = PixelAccess.ScaledToU8(src[2] / norm);
                break;
            }
            case PixelFormat.Gray8:
                dstRow[x] = PixelAccess.ScaledToU8(src[0] / norm);
                break;
            case PixelFormat.GrayAlpha16:
            {
                double rawAlpha = src[1];
                byte alphaByte = PixelAccess.ScaledToU8(rawAlpha / norm);
                if (alphaByte == 0 || rawAlpha <= 0)
                {
                    return;
                }

                int i = x * 2;
                dstRow[i] = PixelAccess.ScaledToU8(src[0] / rawAlpha);
                dstRow[i + 1] = alphaByte;
                break;
            }
            case PixelFormat.Rgb48:
            {
                int i = x * 6;
                PixelAccess.WriteU16(dstRow, i, PixelAccess.ScaledToU16(src[0] / norm));
                PixelAccess.WriteU16(dstRow, i + 2, PixelAccess.ScaledToU16(src[1] / norm));
                PixelAccess.WriteU16(dstRow, i + 4, PixelAccess.ScaledToU16(src[2] / norm));
                break;
            }
            case PixelFormat.Rgba64:
            {
                double rawAlpha = src[3];
                ushort alpha = PixelAccess.ScaledToU16(rawAlpha / norm);
                if (alpha == 0 || rawAlpha <= 0)
                {
                    return;
                }

                int i = x * 8;
                PixelAccess.WriteU16(dstRow, i, PixelAccess.ScaledToU16(src[0] / rawAlpha));
                PixelAccess.WriteU16(dstRow, i + 2, PixelAccess.ScaledToU16(src[1] / rawAlpha));
                PixelAccess.WriteU16(dstRow, i + 4, PixelAccess.ScaledToU16(src[2] / rawAlpha));
                PixelAccess.WriteU16(dstRow, i + 6, alpha);
                break;
            }
            case PixelFormat.Gray16:
                PixelAccess.WriteU16(dstRow, x * 2, PixelAccess.ScaledToU16(src[0] / norm));
                break;
            default:
                // The destination is zeroed, so only white bits are set and the row padding stays zero.
                // Round to the nearest 8-bit gray level before thresholding so exact boundary values (such as 128
                // computed as 127.99999999999999 in floating point) match Gray8 -> Mono1 consistently.
                if (PixelAccess.ScaledToU8(src[0] / norm) >= MonoThreshold)
                {
                    dstRow[x >> 3] |= (byte)(0x80 >> (x & 7));
                }

                break;
        }
    }

    /// <summary>The support radius (in source pixels, unscaled) of a filter other than <see cref="ResizeFilter.Box"/> or <see cref="ResizeFilter.NearestNeighbor"/>.</summary>
    internal static double FilterSupport(ResizeFilter filter) => Kernel.Support(filter);

    /// <summary>The (unnormalized) weight of a filter other than <see cref="ResizeFilter.Box"/> or <see cref="ResizeFilter.NearestNeighbor"/> at distance <paramref name="x"/>.</summary>
    internal static double FilterWeight(ResizeFilter filter, double x) => Kernel.Evaluate(filter, x);

    private static int CheckedArrayLength(long length) =>
        length <= Array.MaxLength
            ? (int)length
            : throw new ArgumentOutOfRangeException(nameof(length), length, "The resize needs a working buffer larger than an array can hold.");

    /// <summary>
    /// The length of the array <see cref="ArrayPool{T}.Shared"/> rents for a request of <paramref name="length"/> elements:
    /// the next power of two, at least 16. Requests above the pool's largest array get exactly what they ask for.
    /// </summary>
    internal static long RentedLength(int length)
    {
        const int SmallestPooled = 16;
        const int LargestPooled = 1 << 30;
        return length > LargestPooled ? length : BitOperations.RoundUpToPowerOf2((uint)Math.Max(length, SmallestPooled));
    }

    /// <summary>How the bands of a resize lay out their working rows, and how many bands may run at once.</summary>
    internal readonly struct RowPlan
    {
        /// <summary>
        /// The most working memory the row buffers of all bands may use together, in doubles (64 MiB), counted as the
        /// arrays the pool really rents. A single band may need more; it then runs alone.
        /// </summary>
        internal const long MaxWorkingDoubles = 8L * 1024 * 1024;

        /// <summary>
        /// Neighboring bands both read the source rows their windows share. At most one such row is allowed for this many
        /// source and destination rows, so splitting adds little work when every core is already busy.
        /// </summary>
        private const int RowsPerSharedRow = 4;

        public required int Channels { get; init; }

        /// <summary>True to resample rows horizontally before they are summed vertically, false for the reverse.</summary>
        public required bool HorizontalFirst { get; init; }

        /// <summary>True when the ring holds sums of destination rows, false when it holds source rows.</summary>
        public required bool RingHoldsSums { get; init; }

        public required int RingLines { get; init; }

        /// <summary>The values in a row that is summed vertically.</summary>
        public required int LineLength { get; init; }

        /// <summary>The length of a <see cref="LineLength"/> buffer, with <see cref="RasterResizeKernels.Padding"/>.</summary>
        public required int LineStride { get; init; }

        /// <summary>The length of a buffer for a decoded source row, with <see cref="RasterResizeKernels.Padding"/>.</summary>
        public required int DecodedStride { get; init; }

        /// <summary>The length of a buffer for a row of destination pixels, with <see cref="RasterResizeKernels.Padding"/>.</summary>
        public required int OutputStride { get; init; }

        public required int MaxBands { get; init; }

        /// <exception cref="ArgumentOutOfRangeException">A band would need a working buffer larger than an array can hold.</exception>
        public static RowPlan Create(Kernel xKernel, Kernel yKernel, int channels, bool horizontalFirst)
        {
            int decodedStride = CheckedArrayLength(((long)xKernel.SpanLength * channels) + RasterResizeKernels.Padding);
            int outputStride = CheckedArrayLength(((long)xKernel.Length * channels) + RasterResizeKernels.Padding);
            int lineStride = horizontalFirst ? outputStride : decodedStride;
            int openWindows = yKernel.MaxOpenWindows();
            int windowRows = Math.Min(yKernel.MaxTaps, yKernel.SpanLength);
            int ringLines = Math.Min(openWindows, windowRows);
            int ringLength = CheckedArrayLength((long)ringLines * lineStride);

            bool ringHoldsSums = openWindows <= windowRows;

            // Every buffer a band rents: see ResizeBand, and SumRingOfSourceRows for the separate row of sums.
            long bandDoubles = RentedLength(ringLength) + RentedLength(decodedStride) + RentedLength(outputStride)
                + (ringHoldsSums ? 0 : RentedLength(lineStride));
            long byMemory = MaxWorkingDoubles / bandDoubles;
            long bySharedRows = ((long)yKernel.SpanLength + yKernel.Length) / ((long)RowsPerSharedRow * windowRows);
            return new RowPlan
            {
                Channels = channels,
                HorizontalFirst = horizontalFirst,
                RingHoldsSums = ringHoldsSums,
                RingLines = ringLines,
                LineLength = lineStride - RasterResizeKernels.Padding,
                LineStride = lineStride,
                DecodedStride = decodedStride,
                OutputStride = outputStride,
                MaxBands = (int)Math.Clamp(Math.Min(byMemory, bySharedRows), 1, int.MaxValue),
            };
        }
    }

    /// <summary>The inputs and working buffers of one band.</summary>
    private readonly ref struct Band(
        RasterImage source, byte[] destination, Kernel xKernel, Kernel yKernel, RowPlan plan, double[] ring, double[] decoded, double[] resampled)
    {
        private readonly int _dstStride = source.Format.CalculateStride(xKernel.Length);
        private readonly int _firstColumn = xKernel.SpanStart;
        private readonly int _columns = xKernel.SpanLength;
        private readonly double _norm = xKernel.Norm * yKernel.Norm;

        public Kernel YKernel { get; } = yKernel;

        public RowPlan Plan { get; } = plan;

        /// <summary>The ring slot of a source or destination row.</summary>
        public Span<double> RingLine(int row) => PaddedRingLine(row)[..Plan.LineLength];

        /// <summary><see cref="RingLine"/> with its padding, as <see cref="WriteRow"/> needs it.</summary>
        public Span<double> PaddedRingLine(int row) => ring.AsSpan(row % Plan.RingLines * Plan.LineStride, Plan.LineStride);

        /// <summary>Decodes source row <paramref name="sy"/>, resampled horizontally when that pass comes first; valid until the next call.</summary>
        public ReadOnlySpan<double> ReadSourceLine(int sy)
        {
            RasterResizeKernels.DecodeRow(source.GetReadOnlyRowSpan(sy), source.Format, _firstColumn, _columns, decoded);
            if (!Plan.HorizontalFirst)
            {
                return decoded.AsSpan(0, Plan.LineLength);
            }

            ResampleRow(decoded, resampled);
            return resampled.AsSpan(0, Plan.LineLength);
        }

        /// <summary>Finishes and packs destination row <paramref name="dy"/> from its vertical sums, which must be padded.</summary>
        public void WriteRow(int dy, ReadOnlySpan<double> sums)
        {
            if (!Plan.HorizontalFirst)
            {
                ResampleRow(sums, resampled);
                sums = resampled;
            }

            RasterResizeKernels.EncodeRow(sums, source.Format, xKernel.Length, destination.AsSpan(dy * _dstStride, _dstStride), _norm);
        }

        private void ResampleRow(ReadOnlySpan<double> src, Span<double> dst) =>
            RasterResizeKernels.ResampleRow(
                src, dst, xKernel.Starts.AsSpan(0, xKernel.Length), xKernel.Counts, xKernel.Weights, xKernel.MaxTaps, Plan.Channels, _firstColumn);
    }

    /// <summary>
    /// Precomputed 1-D resampling weights: for each destination index, a run of source taps (pooled arrays). The runs
    /// start and end in order: neither the first nor the last tap ever moves back from one index to the next.
    /// </summary>
    internal readonly struct Kernel : IDisposable
    {
        /// <summary>The logical number of destination indices.</summary>
        public required int Length { get; init; }

        /// <summary>The first source index of each destination index's taps (rented; valid for <c>0..Length</c>).</summary>
        public required int[] Starts { get; init; }

        /// <summary>The number of taps of each destination index (rented; valid for <c>0..Length</c>).</summary>
        public required int[] Counts { get; init; }

        /// <summary>Weights, <see cref="MaxTaps"/> slots per destination index (rented); each run sums to <see cref="Norm"/>.</summary>
        public required double[] Weights { get; init; }

        /// <summary>The most taps any destination index has (the stride of <see cref="Weights"/>).</summary>
        public required int MaxTaps { get; init; }

        /// <summary>
        /// What each destination index's weights sum to: 1 for normalized filters, the source size for
        /// <see cref="ResizeFilter.Box"/> (whose weights are exact integer overlaps).
        /// </summary>
        public required double Norm { get; init; }

        /// <summary>The lowest source index any destination index reads.</summary>
        public int SpanStart => Starts[0];

        /// <summary>The number of source indices from <see cref="SpanStart"/> through the highest one any destination index reads.</summary>
        public int SpanLength => Starts[Length - 1] + Counts[Length - 1] - Starts[0];

        /// <summary>The most destination indices whose runs of taps are open at the same source index.</summary>
        public int MaxOpenWindows()
        {
            int most = 1;
            int next = 0;
            for (int first = 0; first < Length; first++)
            {
                while (next < Length && Starts[next] < Starts[first] + Counts[first])
                {
                    next++;
                }

                most = Math.Max(most, next - first);
            }

            return most;
        }

        public void Dispose()
        {
            ArrayPool<int>.Shared.Return(Starts);
            ArrayPool<int>.Shared.Return(Counts);
            ArrayPool<double>.Shared.Return(Weights);
        }

        public static int ComputeMaxTaps(int srcSize, int dstSize, ResizeFilter filter)
        {
            double scale = (double)srcSize / dstSize;
            double filterScale = filter == ResizeFilter.Box ? scale : Math.Max(1.0, scale);
            double radius = filter == ResizeFilter.Box ? scale / 2 : Support(filter) * filterScale;
            return (int)Math.Min(srcSize, Math.Ceiling(2 * radius) + 3);
        }

        /// <summary>The kernel of the <paramref name="count"/> destination indices from <paramref name="first"/> of a <paramref name="dstSize"/> resize.</summary>
        public static Kernel Build(int srcSize, int dstSize, ResizeFilter filter, int first, int count)
        {
            double scale = (double)srcSize / dstSize; // source pixels per destination pixel

            // Box integrates the destination pixel's footprint (area averaging); the others widen their support by
            // the shrink ratio when downscaling (anti-aliasing) and keep their natural support when upscaling.
            double filterScale = filter == ResizeFilter.Box ? scale : Math.Max(1.0, scale);
            double radius = filter == ResizeFilter.Box ? scale / 2 : Support(filter) * filterScale;

            int maxTaps = ComputeMaxTaps(srcSize, dstSize, filter);
            int weightLength = CheckedArrayLength((long)count * maxTaps);
            int[]? starts = null;
            int[]? counts = null;
            double[]? weights = null;
            double[]? raw = null;
            bool transferred = false;
            try
            {
                starts = ArrayPool<int>.Shared.Rent(count);
                counts = ArrayPool<int>.Shared.Rent(count);
                weights = ArrayPool<double>.Shared.Rent(weightLength);

                if (filter == ResizeFilter.Box)
                {
                    BuildBox(srcSize, dstSize, first, count, maxTaps, starts, counts, weights);
                    transferred = true;
                    return new Kernel { Length = count, Starts = starts, Counts = counts, Weights = weights, MaxTaps = maxTaps, Norm = srcSize };
                }

                raw = ArrayPool<double>.Shared.Rent(maxTaps);
                Array.Clear(raw, 0, maxTaps);
                for (int d = 0; d < count; d++)
                {
                    long i = (long)first + d;
                    double center = (i + 0.5) * scale;
                    int low = Math.Max(0, (int)Math.Floor(center - radius));
                    int last = Math.Min(srcSize - 1, (int)Math.Ceiling(center + radius));

                    // Collect the nonzero weights of the in-range taps; out-of-range taps are dropped and the rest renormalized.
                    int start = -1;
                    int end = -1;
                    double sum = 0;
                    for (int j = low; j <= last; j++)
                    {
                        double weight = Evaluate(filter, (j + 0.5 - center) / filterScale);
                        if (Math.Abs(weight) < 1e-12)
                        {
                            continue;
                        }

                        if (start < 0)
                        {
                            start = j;
                        }

                        end = j;
                        raw[j - start] = weight;
                        sum += weight;
                    }

                    if (start < 0 || sum <= 0)
                    {
                        // Degenerate window: fall back to the pixel containing the center.
                        start = Math.Clamp((int)Math.Floor(center), 0, srcSize - 1);
                        end = start;
                        raw[0] = 1;
                        sum = 1;
                    }

                    int taps = end - start + 1;
                    starts[d] = start;
                    counts[d] = taps;
                    Span<double> row = weights.AsSpan(d * maxTaps, taps);
                    for (int k = 0; k < taps; k++)
                    {
                        row[k] = raw[k] / sum;
                    }

                    Array.Clear(raw, 0, taps);
                }

                OrderRuns(count, maxTaps, starts, counts, weights);
                transferred = true;
                return new Kernel { Length = count, Starts = starts, Counts = counts, Weights = weights, MaxTaps = maxTaps, Norm = 1.0 };
            }
            finally
            {
                if (raw is not null)
                {
                    ArrayPool<double>.Shared.Return(raw);
                }

                if (!transferred)
                {
                    if (starts is not null)
                    {
                        ArrayPool<int>.Shared.Return(starts);
                    }

                    if (counts is not null)
                    {
                        ArrayPool<int>.Shared.Return(counts);
                    }

                    if (weights is not null)
                    {
                        ArrayPool<double>.Shared.Return(weights);
                    }
                }
            }
        }

        /// <summary>
        /// Extends runs with zero weights so that they start and end in order. A run is shortened where the filter is
        /// zero at its first or last tap, so it can start after, or end before, one of its neighbors. A zero tap leaves the
        /// sum's bits unchanged, and the extended run still fits: it stays inside the filter's support, which moves forward only.
        /// </summary>
        private static void OrderRuns(int count, int maxTaps, int[] starts, int[] counts, double[] weights)
        {
            for (int d = count - 2; d >= 0; d--)
            {
                int extra = starts[d] - starts[d + 1];
                if (extra > 0)
                {
                    Span<double> row = weights.AsSpan(d * maxTaps, counts[d] + extra);
                    row[..counts[d]].CopyTo(row[extra..]);
                    row[..extra].Clear();
                    starts[d] -= extra;
                    counts[d] += extra;
                }
            }

            for (int d = 1; d < count; d++)
            {
                int extra = starts[d - 1] + counts[d - 1] - (starts[d] + counts[d]);
                if (extra > 0)
                {
                    weights.AsSpan((d * maxTaps) + counts[d], extra).Clear();
                    counts[d] += extra;
                }
            }
        }

        /// <summary>
        /// Box weights in units of <c>1 / dstSize</c> source pixels: destination pixel <c>i</c> spans
        /// <c>[i·srcSize, (i+1)·srcSize]</c> and source pixel <c>j</c> spans <c>[j·dstSize, (j+1)·dstSize]</c>; the
        /// weight is their (integer) overlap, and each destination pixel's weights sum to exactly <c>srcSize</c>.
        /// </summary>
        private static void BuildBox(int srcSize, int dstSize, int firstIndex, int length, int maxTaps, int[] starts, int[] counts, double[] weights)
        {
            for (int d = 0; d < length; d++)
            {
                long left = ((long)firstIndex + d) * srcSize;
                long right = left + srcSize;
                int first = (int)(left / dstSize);
                int last = (int)((right - 1) / dstSize);
                int count = last - first + 1;
                starts[d] = first;
                counts[d] = count;

                Span<double> row = weights.AsSpan(d * maxTaps, count);
                for (int k = 0; k < count; k++)
                {
                    long j = first + k;
                    row[k] = Math.Min((j + 1) * dstSize, right) - Math.Max(j * dstSize, left);
                }
            }
        }

        internal static double Support(ResizeFilter filter) => filter switch
        {
            ResizeFilter.Bilinear => 1.0,
            ResizeFilter.Bicubic => 2.0,
            _ => 3.0, // Lanczos3
        };

        internal static double Evaluate(ResizeFilter filter, double x)
        {
            x = Math.Abs(x);
            switch (filter)
            {
                case ResizeFilter.Bilinear:
                    return x < 1.0 ? 1.0 - x : 0.0;
                case ResizeFilter.Bicubic:
                    // Catmull-Rom (Mitchell-Netravali with B = 0, C = 0.5).
                    if (x < 1.0)
                    {
                        return (((1.5 * x) - 2.5) * x * x) + 1.0;
                    }

                    return x < 2.0 ? (((((-0.5 * x) + 2.5) * x) - 4.0) * x) + 2.0 : 0.0;
                default:
                    // Lanczos3: sinc(x) * sinc(x / 3) for |x| < 3.
                    if (x < 1e-9)
                    {
                        return 1.0;
                    }

                    if (x >= 3.0)
                    {
                        return 0.0;
                    }

                    double px = Math.PI * x;
                    return 3.0 * Math.Sin(px) * Math.Sin(px / 3.0) / (px * px);
            }
        }
    }
}
