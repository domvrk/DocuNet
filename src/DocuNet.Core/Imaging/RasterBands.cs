using System.Runtime.ExceptionServices;

namespace DocuNet.Core.Imaging;

/// <summary>Runs filters whose bands each need working rows of their own, on top of <see cref="ParallelRows"/>.</summary>
internal static class RasterBands
{
    /// <summary>
    /// The most working memory the bands of one filter may use together (64 MB). A single band may need more; it then runs
    /// alone.
    /// </summary>
    internal const long MaxWorkingBytes = 64L * 1024 * 1024;

    /// <summary>
    /// Runs <paramref name="body"/> over disjoint row bands <c>[startY, endY)</c> covering <c>[0, height)</c>, in parallel
    /// when the image is large enough. An exception reaches the caller as thrown, not in an <see cref="AggregateException"/>.
    /// </summary>
    /// <param name="width">The image width in pixels.</param>
    /// <param name="height">The image height in pixels.</param>
    /// <param name="bandBytes">The working memory of one band, which limits how many run at once.</param>
    /// <param name="body">The work for one band.</param>
    /// <param name="maxBands">The most bands, for bodies whose repeated work grows with their number.</param>
    public static void Run(int width, int height, long bandBytes, Action<int, int> body, int maxBands = int.MaxValue)
    {
        try
        {
            ParallelRows.ForRange(width, height, (int)Math.Min(maxBands, MaxWorkingBytes / bandBytes), body);
        }
        catch (AggregateException failure)
        {
            ExceptionDispatchInfo.Throw(failure.InnerExceptions[0]);
        }
    }
}
