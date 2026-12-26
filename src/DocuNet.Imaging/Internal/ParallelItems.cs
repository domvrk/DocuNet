using System.Runtime.ExceptionServices;

namespace DocuNet.Imaging.Internal;

/// <summary>Processes independent parts of an image on several cores, which it shares with other images processed at the same time.</summary>
internal static class ParallelItems
{
    /// <summary>The number of calls using several threads now, in the whole process.</summary>
    private static int s_activeCalls;

    /// <summary>
    /// Runs <paramref name="body"/> for 0 to <paramref name="count"/> - 1 on at most <paramref name="maxWorkers"/> threads,
    /// including the calling one, and returns when no thread is running it anymore. With one thread it runs in order.
    /// </summary>
    /// <remarks>
    /// Calls made at the same time share the cores: a thread helping one call leaves after its current item when other
    /// calls need the core. If <paramref name="body"/> throws, no further items are started, and the exception is rethrown
    /// as it is, not wrapped in an <see cref="AggregateException"/>.
    /// </remarks>
    public static void ForEach(int count, int maxWorkers, Action<int> body) => ForEach(count, maxWorkers, (i, _) => body(i));

    /// <summary>
    /// As <see cref="ForEach(int, int, Action{int})"/>, but also passes <paramref name="body"/> the number of the worker
    /// running the item, for buffers that are reused from item to item: it is less than
    /// <see cref="Environment.ProcessorCount"/>, and no two items of a call run at the same time with the same number.
    /// </summary>
    public static void ForEach(int count, int maxWorkers, Action<int, int> body)
    {
        int workers = Math.Min(maxWorkers, Math.Min(count, Environment.ProcessorCount));
        if (workers <= 1)
        {
            for (int i = 0; i < count; i++)
            {
                body(i, 0);
            }

            return;
        }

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

                    body(i, worker);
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
