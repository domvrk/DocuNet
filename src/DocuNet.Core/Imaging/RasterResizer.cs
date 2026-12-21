using System.Buffers;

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
/// The first pass runs along one axis a line at a time into a small ring holding just the lines the second pass's
/// filter window needs, so the working memory is bounded by the second filter's width, not by the image. The pass
/// order (horizontal first or vertical first) is chosen to keep that ring small.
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

        int channels = ChannelCount(source.Format);
        int xMaxTaps = Kernel.ComputeMaxTaps(source.Width, scaledWidth, filter);
        int yMaxTaps = Kernel.ComputeMaxTaps(source.Height, scaledHeight, filter);
        CheckedArrayLength((long)dstWidth * xMaxTaps);
        CheckedArrayLength((long)dstHeight * yMaxTaps);

        // The pass order is chosen from the full scaled size, exactly as a full resize chooses it, so a window sums
        // its taps in the same order and is byte-identical to resizing fully and then cropping.
        bool byRows = (long)Math.Min(yMaxTaps, source.Height) * scaledWidth <= (long)Math.Min(xMaxTaps, source.Width) * scaledHeight;

        using Kernel xKernel = Kernel.Build(source.Width, scaledWidth, filter, windowX, dstWidth);
        using Kernel yKernel = Kernel.Build(source.Height, scaledHeight, filter, windowY, dstHeight);

        // The ring holds whole lines of the first pass's output (dstWidth-long rows when going horizontal first,
        // dstHeight-long columns when going vertical first), no more of them than the window's source span along the
        // second axis; the first pass decodes only the window's source span along the first axis.
        int ringLines = byRows ? Math.Min(yMaxTaps, yKernel.SpanLength) : Math.Min(xMaxTaps, xKernel.SpanLength);
        int ringLength = CheckedArrayLength((long)ringLines * (byRows ? dstWidth : dstHeight) * channels);
        CheckedArrayLength((long)(byRows ? xKernel.SpanLength : yKernel.SpanLength) * channels);

        byte[] result = new byte[source.Format.CalculateBufferSize(dstWidth, dstHeight)];
        if (byRows)
        {
            ResizeHorizontalFirst(source, result, xKernel, yKernel, channels, ringLength);
        }
        else
        {
            ResizeVerticalFirst(source, result, xKernel, yKernel, channels, ringLength);
        }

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

    /// <summary>Resamples each source row horizontally into a ring of rows, then each destination row vertically.</summary>
    private static void ResizeHorizontalFirst(RasterImage source, byte[] destination, Kernel xKernel, Kernel yKernel, int channels, int ringLength)
    {
        PixelFormat format = source.Format;
        int dstWidth = xKernel.Length;
        int dstHeight = yKernel.Length;

        // Any vertical window has at most MaxTaps distinct rows, so slot (row % capacity) never evicts a row the
        // current window still needs.
        int rowLength = dstWidth * channels;
        int capacity = ringLength / rowLength;
        int firstColumn = xKernel.SpanStart;
        int columns = xKernel.SpanLength;
        int decodedLength = columns * channels;

        double[]? ring = null;
        int[]? slotRow = null;
        double[]? decoded = null;
        double[]? accumulator = null;
        try
        {
            ring = ArrayPool<double>.Shared.Rent(ringLength);
            slotRow = ArrayPool<int>.Shared.Rent(capacity);
            decoded = ArrayPool<double>.Shared.Rent(decodedLength);
            accumulator = ArrayPool<double>.Shared.Rent(rowLength);
            Array.Fill(slotRow, -1, 0, capacity);
            double norm = xKernel.Norm * yKernel.Norm;
            int dstStride = format.CalculateStride(dstWidth);
            Span<double> accSpan = accumulator.AsSpan(0, rowLength);
            Span<double> decSpan = decoded.AsSpan(0, decodedLength);

            for (int dy = 0; dy < dstHeight; dy++)
            {
                accSpan.Clear();
                int start = yKernel.Starts[dy];
                int count = yKernel.Counts[dy];
                ReadOnlySpan<double> weights = yKernel.Weights.AsSpan(dy * yKernel.MaxTaps, count);

                for (int k = 0; k < count; k++)
                {
                    int sy = start + k;
                    int slot = sy % capacity;
                    Span<double> row = ring.AsSpan(slot * rowLength, rowLength);
                    if (slotRow[slot] != sy)
                    {
                        ReadOnlySpan<byte> srcRow = source.GetReadOnlyRowSpan(sy);
                        for (int x = 0; x < columns; x++)
                        {
                            DecodePixel(srcRow, format, firstColumn + x, decSpan.Slice(x * channels, channels));
                        }

                        ResampleLine(decSpan, row, xKernel, channels, firstColumn);
                        slotRow[slot] = sy;
                    }

                    RasterSimd.AddScaled(accSpan, row, weights[k]);
                }

                Span<byte> dstRow = destination.AsSpan(dy * dstStride, dstStride);
                for (int dx = 0; dx < dstWidth; dx++)
                {
                    EncodePixel(accSpan.Slice(dx * channels, channels), format, dx, dstRow, norm);
                }
            }
        }
        finally
        {
            if (ring is not null)
            {
                ArrayPool<double>.Shared.Return(ring);
            }

            if (slotRow is not null)
            {
                ArrayPool<int>.Shared.Return(slotRow);
            }

            if (decoded is not null)
            {
                ArrayPool<double>.Shared.Return(decoded);
            }

            if (accumulator is not null)
            {
                ArrayPool<double>.Shared.Return(accumulator);
            }
        }
    }

    /// <summary>Resamples each source column vertically into a ring of columns, then each destination column horizontally.</summary>
    private static void ResizeVerticalFirst(RasterImage source, byte[] destination, Kernel xKernel, Kernel yKernel, int channels, int ringLength)
    {
        PixelFormat format = source.Format;
        int dstWidth = xKernel.Length;
        int dstHeight = yKernel.Length;

        // Any horizontal window has at most MaxTaps distinct columns, so slot (column % capacity) never evicts a
        // column the current window still needs.
        int columnLength = dstHeight * channels;
        int capacity = ringLength / columnLength;
        int firstRow = yKernel.SpanStart;
        int rows = yKernel.SpanLength;
        int decodedLength = rows * channels;

        double[]? ring = null;
        int[]? slotColumn = null;
        double[]? decoded = null;
        double[]? accumulator = null;
        try
        {
            ring = ArrayPool<double>.Shared.Rent(ringLength);
            slotColumn = ArrayPool<int>.Shared.Rent(capacity);
            decoded = ArrayPool<double>.Shared.Rent(decodedLength);
            accumulator = ArrayPool<double>.Shared.Rent(columnLength);
            Array.Fill(slotColumn, -1, 0, capacity);
            double norm = xKernel.Norm * yKernel.Norm;
            int dstStride = format.CalculateStride(dstWidth);
            Span<double> accSpan = accumulator.AsSpan(0, columnLength);
            Span<double> decSpan = decoded.AsSpan(0, decodedLength);

            for (int dx = 0; dx < dstWidth; dx++)
            {
                accSpan.Clear();
                int start = xKernel.Starts[dx];
                int count = xKernel.Counts[dx];
                ReadOnlySpan<double> weights = xKernel.Weights.AsSpan(dx * xKernel.MaxTaps, count);

                for (int k = 0; k < count; k++)
                {
                    int sx = start + k;
                    int slot = sx % capacity;
                    Span<double> column = ring.AsSpan(slot * columnLength, columnLength);
                    if (slotColumn[slot] != sx)
                    {
                        for (int y = 0; y < rows; y++)
                        {
                            DecodePixel(source.GetReadOnlyRowSpan(firstRow + y), format, sx, decSpan.Slice(y * channels, channels));
                        }

                        ResampleLine(decSpan, column, yKernel, channels, firstRow);
                        slotColumn[slot] = sx;
                    }

                    RasterSimd.AddScaled(accSpan, column, weights[k]);
                }

                for (int dy = 0; dy < dstHeight; dy++)
                {
                    EncodePixel(accSpan.Slice(dy * channels, channels), format, dx, destination.AsSpan(dy * dstStride, dstStride), norm);
                }
            }
        }
        finally
        {
            if (ring is not null)
            {
                ArrayPool<double>.Shared.Return(ring);
            }

            if (slotColumn is not null)
            {
                ArrayPool<int>.Shared.Return(slotColumn);
            }

            if (decoded is not null)
            {
                ArrayPool<double>.Shared.Return(decoded);
            }

            if (accumulator is not null)
            {
                ArrayPool<double>.Shared.Return(accumulator);
            }
        }
    }

    internal static int ChannelCount(PixelFormat format) => format.GetChannelCount();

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
    /// Applies a 1-D kernel to one line of interleaved channels (a row or a column) whose first element is source
    /// index <paramref name="srcOffset"/>.
    /// </summary>
    private static void ResampleLine(ReadOnlySpan<double> src, Span<double> dst, Kernel kernel, int channels, int srcOffset)
    {
        int dstLength = kernel.Length;
        for (int d = 0; d < dstLength; d++)
        {
            int count = kernel.Counts[d];
            ReadOnlySpan<double> weights = kernel.Weights.AsSpan(d * kernel.MaxTaps, count);
            int s = (kernel.Starts[d] - srcOffset) * channels;
            int o = d * channels;
            for (int c = 0; c < channels; c++)
            {
                double sum = 0;
                for (int k = 0, si = s + c; k < count; k++, si += channels)
                {
                    sum += weights[k] * src[si];
                }

                dst[o + c] = sum;
            }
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
                byte alphaByte = ToByte(rawAlpha / norm);
                if (alphaByte == 0 || rawAlpha <= 0)
                {
                    // Fully transparent: no meaningful color survives, so leave transparent black.
                    return;
                }

                int i = x * 4;
                dstRow[i] = ToByte(src[0] / rawAlpha);
                dstRow[i + 1] = ToByte(src[1] / rawAlpha);
                dstRow[i + 2] = ToByte(src[2] / rawAlpha);
                dstRow[i + 3] = alphaByte;
                break;
            }
            case PixelFormat.Rgb24:
            case PixelFormat.Bgr24:
            {
                int i = x * 3;
                dstRow[i] = ToByte(src[0] / norm);
                dstRow[i + 1] = ToByte(src[1] / norm);
                dstRow[i + 2] = ToByte(src[2] / norm);
                break;
            }
            case PixelFormat.Gray8:
                dstRow[x] = ToByte(src[0] / norm);
                break;
            case PixelFormat.GrayAlpha16:
            {
                double rawAlpha = src[1];
                byte alphaByte = ToByte(rawAlpha / norm);
                if (alphaByte == 0 || rawAlpha <= 0)
                {
                    return;
                }

                int i = x * 2;
                dstRow[i] = ToByte(src[0] / rawAlpha);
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
                if (ToByte(src[0] / norm) >= MonoThreshold)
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

    private static byte ToByte(double value) => (byte)(Math.Clamp(value, 0.0, 255.0) + 0.5);

    private static int CheckedArrayLength(long length) =>
        length <= Array.MaxLength
            ? (int)length
            : throw new ArgumentOutOfRangeException(nameof(length), length, "The resize needs a working buffer larger than an array can hold.");

    /// <summary>Precomputed 1-D resampling weights: for each destination index, a run of source taps (pooled arrays).</summary>
    private readonly struct Kernel : IDisposable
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
        public int SpanStart
        {
            get
            {
                int min = int.MaxValue;
                for (int d = 0; d < Length; d++)
                {
                    min = Math.Min(min, Starts[d]);
                }

                return Length == 0 ? 0 : min;
            }
        }

        /// <summary>The number of source indices from <see cref="SpanStart"/> through the highest one any destination index reads.</summary>
        public int SpanLength
        {
            get
            {
                int min = int.MaxValue;
                int max = -1;
                for (int d = 0; d < Length; d++)
                {
                    min = Math.Min(min, Starts[d]);
                    max = Math.Max(max, Starts[d] + Counts[d] - 1);
                }

                return max < 0 ? 0 : max - min + 1;
            }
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
