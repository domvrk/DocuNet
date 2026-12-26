using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace DocuNet.Core.Imaging;

/// <summary>
/// The adaptive modes of <see cref="RasterImage.Binarize"/>: compares every pixel with the statistics of the window around
/// it, clipped to the image.
/// </summary>
/// <remarks>
/// <para>
/// Each band of rows keeps the sum (and sum of squares) of every column over the window's rows, updated by one entering and
/// one leaving row per output row. A prefix sum along the row then gives each window sum in O(1). All sums are 64-bit
/// integers, so none can overflow.
/// </para>
/// <para>
/// The vector code runs the same <see langword="double"/> operations in the same order as the code for single pixels, without
/// fused multiply-add, so both give the same thresholds to the last bit.
/// </para>
/// <para>
/// The row loops are marked <see cref="MethodImplOptions.AggressiveOptimization"/> because a process that converts a few
/// pages, or a few hundred small images, would otherwise spend most of its time in their unoptimized first-tier versions.
/// </para>
/// </remarks>
internal static class RasterAdaptiveThreshold
{
    /// <summary>
    /// The pixels from which an image is worth the vector code (512 × 512): compiling it takes longer than a first call for a
    /// smaller image.
    /// </summary>
    internal const long MinVectorPixels = ParallelRows.PixelThreshold;

    /// <summary>The four lowest bits of the index in reverse order: the first pixel of a byte is its highest bit.</summary>
    private static ReadOnlySpan<byte> ReversedBits => [0, 8, 4, 12, 2, 10, 6, 14, 1, 9, 5, 13, 3, 11, 7, 15];

    /// <summary>Writes the thresholded pixels of <paramref name="source"/> to <paramref name="result"/>, a zeroed <see cref="PixelFormat.Mono1"/> image of the same size.</summary>
    /// <param name="source">The image to threshold.</param>
    /// <param name="result">The image to write.</param>
    /// <param name="radius">The pixels of the window on each side of its center.</param>
    /// <param name="sauvola">Whether to use Sauvola's threshold instead of Bradley's.</param>
    /// <param name="k">The sensitivity.</param>
    public static void Run(RasterImage source, RasterImage result, int radius, bool sauvola, double k)
    {
        // Every band first sums the rows of its own first window, which other bands sum too: limit the repeated rows to
        // twice the image.
        long windowRows = Math.Min((2L * radius) + 1, source.Height);
        int maxBands = (int)Math.Min(int.MaxValue, 2L * source.Height / windowRows);
        long bandBytes = 36L * (source.Width + 1L);
        RasterBands.Run(
            source.Width, source.Height, bandBytes, (startY, endY) => ThresholdBand(source, result, radius, sauvola, k, startY, endY), maxBands);
    }

    /// <summary>Thresholds the rows <c>[startY, endY)</c>.</summary>
    private static void ThresholdBand(RasterImage source, RasterImage result, int radius, bool sauvola, double k, int startY, int endY)
    {
        int width = source.Width;
        int height = source.Height;
        int reach = Math.Min(radius, width - 1);
        bool vectors = BitConverter.IsLittleEndian && Avx2.IsSupported && (long)width * height >= MinVectorPixels;
        long[] columnSums = new long[width];
        long[] columnSquares = sauvola ? new long[width] : [];
        long[] sums = new long[checked(width + 1)];
        long[] squares = sauvola ? new long[checked(width + 1)] : [];
        byte[] noRow = new byte[width];
        bool convert = source.Format != PixelFormat.Gray8;
        byte[] enteringRow = convert ? new byte[width] : [];
        byte[] leavingRow = convert ? new byte[width] : [];
        byte[] currentRow = convert ? new byte[width] : [];

        // The window's rows for output row y are [y - radius, y + radius] clipped; start with those of the band's first row.
        int last = (int)Math.Min((long)startY + radius, height - 1L);
        for (int y = Math.Max(0, startY - radius); y <= last; y++)
        {
            MoveWindow(Levels(source, y, enteringRow), noRow, columnSums, columnSquares, vectors);
        }

        for (int y = startY; y < endY; y++)
        {
            if (y > startY)
            {
                long entering = (long)y + radius;
                long leaving = (long)y - radius - 1;
                MoveWindow(
                    entering < height ? Levels(source, (int)entering, enteringRow) : noRow,
                    leaving >= 0 ? Levels(source, (int)leaving, leavingRow) : noRow,
                    columnSums,
                    columnSquares,
                    vectors);
            }

            Accumulate(columnSums, sums);
            if (sauvola)
            {
                Accumulate(columnSquares, squares);
            }

            long rows = Math.Min(height - 1L, (long)y + radius) - Math.Max(0L, (long)y - radius) + 1;
            ThresholdRow(Levels(source, y, currentRow), sums, squares, reach, rows, k, result.GetRowSpan(y), vectors);
        }
    }

    private static ReadOnlySpan<byte> Levels(RasterImage source, int y, Span<byte> buffer) =>
        RasterGray.Levels(source.GetReadOnlyRowSpan(y), source.Format, source.Width, buffer);

    /// <summary>
    /// Adds the gray levels of the row <paramref name="entering"/> the window to the column sums, and subtracts those of the
    /// row <paramref name="leaving"/> it. <paramref name="columnSquares"/> is empty when the squares are not needed.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void MoveWindow(
        ReadOnlySpan<byte> entering, ReadOnlySpan<byte> leaving, Span<long> columnSums, Span<long> columnSquares, bool vectors)
    {
        bool withSquares = columnSquares.Length != 0;
        int x = vectors ? MoveWindowVectors(entering, leaving, columnSums, columnSquares) : 0;
        for (; x < entering.Length; x++)
        {
            int added = entering[x];
            int removed = leaving[x];
            columnSums[x] += added - removed;
            if (withSquares)
            {
                columnSquares[x] += (added * added) - (removed * removed);
            }
        }
    }

    /// <summary>The part of <see cref="MoveWindow"/> that vectors can do. Returns the number of columns done.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int MoveWindowVectors(
        ReadOnlySpan<byte> entering, ReadOnlySpan<byte> leaving, Span<long> columnSums, Span<long> columnSquares)
    {
        int x = 0;
        for (; x <= entering.Length - 16; x += 8)
        {
            // a² − b² = (a − b)(a + b)
            Vector256<int> added = Avx2.ConvertToVector256Int32(Vector128.Create(entering.Slice(x, 16)));
            Vector256<int> removed = Avx2.ConvertToVector256Int32(Vector128.Create(leaving.Slice(x, 16)));
            Vector256<int> difference = added - removed;
            AddTo(columnSums.Slice(x, 8), difference);
            if (columnSquares.Length != 0)
            {
                AddTo(columnSquares.Slice(x, 8), difference * (added + removed));
            }
        }

        return x;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddTo(Span<long> totals, Vector256<int> values)
    {
        (Vector256.Create(totals[..4]) + Avx2.ConvertToVector256Int64(values.GetLower())).CopyTo(totals[..4]);
        (Vector256.Create(totals.Slice(4, 4)) + Avx2.ConvertToVector256Int64(values.GetUpper())).CopyTo(totals.Slice(4, 4));
    }

    /// <summary>Sets <c>sums[i]</c> to the sum of the first <c>i</c> values.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Accumulate(ReadOnlySpan<long> values, Span<long> sums)
    {
        long sum = 0;
        sums[0] = 0;
        sums = sums.Slice(1, values.Length);
        for (int i = 0; i < values.Length; i++)
        {
            sum += values[i];
            sums[i] = sum;
        }
    }

    /// <summary>
    /// Thresholds one row. <paramref name="sums"/> and <paramref name="squares"/> are the prefix sums of the column sums over
    /// the window's <paramref name="rows"/> rows; <paramref name="squares"/> is empty for Bradley's threshold. The window has
    /// <paramref name="reach"/> columns, fewer than the row, on each side of the pixel.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ThresholdRow(
        ReadOnlySpan<byte> gray, ReadOnlySpan<long> sums, ReadOnlySpan<long> squares, int reach, long rows, double k, Span<byte> dst, bool vectors)
    {
        int x = vectors ? ThresholdVectors(gray, sums, squares, reach, rows, k, dst) : 0;
        for (; x < gray.Length; x++)
        {
            double count = WindowColumns(x, reach, gray.Length) * rows;
            double mean = WindowSum(sums, x, reach) / count;
            double threshold;
            if (squares.Length != 0)
            {
                double variance = Math.Max(0.0, (WindowSum(squares, x, reach) / count) - (mean * mean));
                threshold = mean * (1 + (k * ((Math.Sqrt(variance) / 128.0) - 1)));
            }
            else
            {
                threshold = mean * (1 - k);
            }

            int value = gray[x];
            if (value > threshold || (value >= threshold && value >= 128))
            {
                dst[x >> 3] |= (byte)(0x80 >> (x & 7));
            }
        }
    }

    /// <summary>The part of <see cref="ThresholdRow"/> that vectors can do. Returns the number of pixels done, a multiple of 8.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int ThresholdVectors(
        ReadOnlySpan<byte> gray, ReadOnlySpan<long> sums, ReadOnlySpan<long> squares, int reach, long rows, double k, Span<byte> dst)
    {
        int x = 0;
        for (; x <= gray.Length - 8; x += 8)
        {
            Vector128<byte> levels = Vector128.CreateScalarUnsafe(BitConverter.ToUInt64(gray.Slice(x, 8))).AsByte();
            Vector256<int> values = Avx2.ConvertToVector256Int32(levels);
            int first = White(values.GetLower(), Thresholds(sums, squares, x, reach, rows, k));
            int second = White(values.GetUpper(), Thresholds(sums, squares, x + 4, reach, rows, k));
            dst[x >> 3] = (byte)((ReversedBits[first] << 4) | ReversedBits[second]);
        }

        return x;
    }

    /// <summary>
    /// The thresholds of the four pixels from <paramref name="x"/>, computed as <see cref="ThresholdRow"/> does for a single
    /// pixel.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Thresholds(ReadOnlySpan<long> sums, ReadOnlySpan<long> squares, int x, int reach, long rows, double k)
    {
        int width = sums.Length - 1;
        bool inside = x >= reach && x < width - reach - 3;
        Vector256<double> count = inside ? Vector256.Create((double)(((2L * reach) + 1) * rows)) : ClippedCounts(x, reach, width, rows);
        Vector256<double> mean = WindowSums(sums, x, reach, inside) / count;
        if (squares.Length == 0)
        {
            return mean * Vector256.Create(1 - k);
        }

        Vector256<double> variance = Vector256.Max(Vector256<double>.Zero, (WindowSums(squares, x, reach, inside) / count) - (mean * mean));
        Vector256<double> one = Vector256.Create(1.0);
        return mean * (one + (Vector256.Create(k) * ((Vector256.Sqrt(variance) / Vector256.Create(128.0)) - one)));
    }

    /// <summary>The window sums of the four pixels from <paramref name="x"/>; <paramref name="inside"/> when no window is clipped.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> WindowSums(ReadOnlySpan<long> prefix, int x, int reach, bool inside) =>
        inside
            ? Vector256.ConvertToDouble(Vector256.Create(prefix.Slice(x + reach + 1, 4)) - Vector256.Create(prefix.Slice(x - reach, 4)))
            : ClippedSums(prefix, x, reach);

    [MethodImpl(MethodImplOptions.AggressiveOptimization | MethodImplOptions.NoInlining)]
    private static Vector256<double> ClippedSums(ReadOnlySpan<long> prefix, int x, int reach) => Vector256.Create(
        (double)WindowSum(prefix, x, reach), WindowSum(prefix, x + 1, reach), WindowSum(prefix, x + 2, reach), WindowSum(prefix, x + 3, reach));

    [MethodImpl(MethodImplOptions.AggressiveOptimization | MethodImplOptions.NoInlining)]
    private static Vector256<double> ClippedCounts(int x, int reach, int width, long rows) => Vector256.Create(
        (double)(WindowColumns(x, reach, width) * rows),
        WindowColumns(x + 1, reach, width) * rows,
        WindowColumns(x + 2, reach, width) * rows,
        WindowColumns(x + 3, reach, width) * rows);

    /// <summary>The sum over the window columns of pixel <paramref name="x"/> that are inside the image.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long WindowSum(ReadOnlySpan<long> prefix, int x, int reach)
    {
        int width = prefix.Length - 1;
        return prefix[WindowEnd(x, reach, width)] - prefix[Math.Max(0, x - reach)];
    }

    /// <summary>The number of window columns of pixel <paramref name="x"/> that are inside the image.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long WindowColumns(int x, int reach, int width) => WindowEnd(x, reach, width) - Math.Max(0, x - reach);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int WindowEnd(int x, int reach, int width) => x >= width - reach ? width : x + reach + 1;

    /// <summary>The mask of the pixels that are white: above their threshold, or at it and at least 128. The first pixel is the lowest bit.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int White(Vector128<int> levels, Vector256<double> thresholds)
    {
        Vector256<double> values = Avx.ConvertToVector256Double(levels);
        Vector256<double> white = Vector256.GreaterThan(values, thresholds)
            | (Vector256.GreaterThanOrEqual(values, thresholds) & Vector256.GreaterThanOrEqual(values, Vector256.Create(128.0)));
        return Avx.MoveMask(white);
    }
}
