namespace DocuNet.Core.Imaging;

/// <summary>
/// Deterministic row-band parallelism for embarrassingly parallel raster operations: splits work into one contiguous
/// band per worker above <see cref="PixelThreshold"/> so small images pay zero threading overhead and cache locality
/// stays high.
/// </summary>
internal static class ParallelRows
{
    /// <summary>Minimum pixel count (512 × 512) before splitting rows across threads.</summary>
    internal const long PixelThreshold = 262_144;

    /// <summary>Minimum row count so threading overhead never exceeds useful work.</summary>
    internal const int MinRows = 16;

    /// <summary>True when a <paramref name="width"/> × <paramref name="height"/> image is large enough to parallelize.</summary>
    public static bool ShouldParallelize(int width, int height) =>
        height >= MinRows && (long)width * height >= PixelThreshold && Environment.ProcessorCount > 1;

    /// <summary>
    /// Runs <paramref name="body"/> over disjoint row bands <c>[startY, endY)</c> covering <c>[0, height)</c>,
    /// in parallel when large enough and sequentially otherwise.
    /// </summary>
    public static void ForRange(int width, int height, Action<int, int> body)
    {
        if (!ShouldParallelize(width, height))
        {
            body(0, height);
            return;
        }

        int workers = Math.Min(Environment.ProcessorCount, height);
        Parallel.For(0, workers, chunk =>
        {
            int startY = (int)((long)chunk * height / workers);
            int endY = (int)((long)(chunk + 1) * height / workers);
            body(startY, endY);
        });
    }
}
