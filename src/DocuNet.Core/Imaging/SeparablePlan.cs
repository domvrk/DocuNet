using System.Numerics;

namespace DocuNet.Core.Imaging;

/// <summary>
/// How <see cref="RasterFilters.Separable(RasterImage, double[], FilteredRowHandler)"/> splits an image: the size of its
/// row batches and the number of workers, limited so that its scratch memory stays bounded for very wide rows.
/// </summary>
/// <param name="Batches">The number of batches the output rows are split into, as evenly as possible.</param>
/// <param name="RingRows">The horizontally filtered rows kept: the kernel's window over the largest batch.</param>
/// <param name="Workers">The most row bands processed concurrently.</param>
/// <param name="SweepRows">The most output rows a worker accumulates together in the vertical pass.</param>
/// <param name="WindowBytes">The bytes of the ring rows that even a single output row needs.</param>
/// <param name="ExtraBytes">The bytes of the other ring rows and of the buffers of all workers.</param>
internal readonly record struct SeparablePlan(int Batches, int RingRows, int Workers, int SweepRows, long WindowBytes, long ExtraBytes)
{
    /// <summary>
    /// The default limit of <see cref="ExtraBytes"/>: enough for every worker of a 16-processor machine on a 24-megapixel
    /// photo. Only one worker filtering one row at a time may exceed it, when the row is that long.
    /// </summary>
    public const long DefaultBudget = 64L << 20;

    /// <summary>The preferred <see cref="SweepRows"/>, whose windows overlap almost entirely and so are read from cache.</summary>
    private const int MaxSweepRows = 8;

    /// <summary>
    /// Plans the filter of an image for up to <paramref name="processors"/> workers: the most workers, then the longest
    /// sweep, whose buffers fit in <paramref name="budget"/> bytes.
    /// </summary>
    public static SeparablePlan Create(int width, int height, int channels, int radius, int processors, long budget = DefaultBudget)
    {
        bool parallel = height >= ParallelRows.MinRows && (long)width * height >= ParallelRows.PixelThreshold;
        for (int workers = parallel ? Math.Min(processors, height) : 1; workers >= 1; workers--)
        {
            for (int sweepRows = MaxSweepRows; sweepRows >= 1; sweepRows /= 2)
            {
                SeparablePlan plan = Layout(width, height, channels, radius, workers, sweepRows);
                if (plan.ExtraBytes <= budget && (long)sweepRows * width * channels <= Array.MaxLength)
                {
                    return plan;
                }
            }
        }

        return Layout(width, height, channels, radius, workers: 1, sweepRows: 1);
    }

    /// <summary>The plan for a given number of workers and sweep rows, whatever its size.</summary>
    private static SeparablePlan Layout(int width, int height, int channels, int radius, int workers, int sweepRows)
    {
        long rowLength = (long)width * channels;
        long ringRowBytes = RentedBytes(rowLength, sizeof(float));
        int windowRows = (int)Math.Min((2L * radius) + 1, height);

        // A parallel batch must hold enough pixels to be worth the threads.
        long minBatchRows = workers > 1 ? (ParallelRows.PixelThreshold + width - 1) / width : 1;
        int batches = (int)Math.Max(1, height / Math.Max(minBatchRows, (long)workers * sweepRows));
        int largestBatch = (int)(((long)height + batches - 1) / batches);
        int ringRows = (int)Math.Min((2L * radius) + largestBatch, height);
        long extraBytes = ((ringRows - windowRows) * ringRowBytes) + (workers * WorkerBytes(rowLength, sweepRows));
        return new SeparablePlan(batches, ringRows, workers, sweepRows, windowRows * ringRowBytes, extraBytes);
    }

    /// <summary>
    /// The bytes one worker rents. The buffers of both passes count, since the pool keeps those of the first pass during
    /// the second, and so do two rows of doubles for the row handler (the most <see cref="RasterImage.UnsharpMask"/> rents).
    /// </summary>
    private static long WorkerBytes(long rowLength, int sweepRows) =>
        RentedBytes(rowLength, sizeof(float))
        + RentedBytes(rowLength + RasterFilters.EdgePadding, sizeof(double))
        + RentedBytes(sweepRows * rowLength, sizeof(double))
        + RentedBytes(2 * rowLength, sizeof(double));

    /// <summary>
    /// The bytes behind a rental of <paramref name="length"/> elements from the shared array pool, which rounds lengths up
    /// to a power of two of at least 16, except those above 2³⁰.
    /// </summary>
    private static long RentedBytes(long length, int elementSize) =>
        (length > 1 << 30 ? length : (long)BitOperations.RoundUpToPowerOf2((ulong)Math.Max(length, 16))) * elementSize;
}
