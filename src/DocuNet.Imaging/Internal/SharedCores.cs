using System.Runtime.ExceptionServices;

namespace DocuNet.Imaging.Internal;

/// <summary>Runs independent pieces of work on several cores, which calls made at the same time share.</summary>
internal static class SharedCores
{
    /// <summary>The number of calls using several threads now, in the whole process.</summary>
    private static int s_activeCalls;

    /// <summary>
    /// Runs <paramref name="body"/> for 0 to <paramref name="count"/> - 1 on at most <paramref name="maxWorkers"/> threads,
    /// including the calling one, and returns when no thread is running it any more. With one thread it runs in order.
    /// </summary>
    /// <remarks>
    /// A thread that helps one call leaves after its current item when other calls need the core, so many callers do not
    /// flood the thread pool. If <paramref name="body"/> throws, no further items are started, and the exception is
    /// rethrown as it is, not wrapped in an <see cref="AggregateException"/>.
    /// </remarks>
    public static void ForEach(int count, int maxWorkers, Action<int> body)
    {
        int workers = Math.Min(maxWorkers, Math.Min(count, Environment.ProcessorCount));
        if (workers > 1)
        {
            ForEachParallel(count, workers, body);
            return;
        }

        for (int i = 0; i < count; i++)
        {
            body(i);
        }
    }

    private static void ForEachParallel(int count, int workers, Action<int> body)
    {
        int next = -1;
        Interlocked.Increment(ref s_activeCalls);
        try
        {
            // The calling thread takes part, so this completes even when the thread pool has no thread to spare.
            // Worker 0 stays to the end, so every item is processed.
            Parallel.For(0, Math.Clamp(CoresPerCall(), 1, workers), (worker, loop) =>
            {
                do
                {
                    int i = Interlocked.Increment(ref next);
                    if (i >= count || loop.ShouldExitCurrentIteration)
                    {
                        return;
                    }

                    body(i);
                }
                while (worker == 0 || worker < CoresPerCall());
            });
        }
        catch (AggregateException ex)
        {
            ExceptionDispatchInfo.Throw(ex.InnerExceptions[0]);
        }
        finally
        {
            Interlocked.Decrement(ref s_activeCalls);
        }
    }

    private static int CoresPerCall() => Environment.ProcessorCount / Volatile.Read(ref s_activeCalls);
}
