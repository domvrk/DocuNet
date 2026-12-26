using System.Collections.Concurrent;
using DocuNet.Imaging.Internal;
using Xunit;

namespace DocuNet.Imaging.Tests;

public sealed class ParallelItemsTests
{
    [Theory]
    [InlineData(0, 4)]
    [InlineData(1, 4)]
    [InlineData(7, 2)]
    [InlineData(1000, 1)]
    [InlineData(1000, 3)]
    [InlineData(1000, int.MaxValue)]
    public void Every_Item_Runs_Once(int count, int maxWorkers)
    {
        int[] runs = new int[count];
        ParallelItems.ForEach(count, maxWorkers, i => Interlocked.Increment(ref runs[i]));
        Assert.All(runs, n => Assert.Equal(1, n));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void One_Worker_Runs_The_Items_In_Order_On_The_Calling_Thread(int maxWorkers)
    {
        var items = new List<int>();
        int caller = Environment.CurrentManagedThreadId;
        ParallelItems.ForEach(50, maxWorkers, i =>
        {
            Assert.Equal(caller, Environment.CurrentManagedThreadId);
            items.Add(i);
        });
        Assert.Equal(Enumerable.Range(0, 50), items);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void No_More_Than_The_Given_Number_Of_Items_Run_At_Once(int maxWorkers)
    {
        int running = 0;
        int most = 0;
        ParallelItems.ForEach(100, maxWorkers, _ =>
        {
            int now = Interlocked.Increment(ref running);
            for (int seen = most; now > seen; seen = most)
            {
                Interlocked.CompareExchange(ref most, now, seen);
            }

            Thread.SpinWait(2000);
            Interlocked.Decrement(ref running);
        });
        Assert.InRange(most, 1, maxWorkers);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(int.MaxValue)]
    public void No_Two_Items_Run_At_Once_With_The_Same_Worker_Number(int maxWorkers)
    {
        int workers = Math.Min(maxWorkers, Environment.ProcessorCount);
        int[] running = new int[workers];
        int overlaps = 0;
        int runs = 0;
        ParallelItems.ForEach(1000, maxWorkers, (_, worker) =>
        {
            if (Interlocked.Increment(ref running[worker]) != 1)
            {
                Interlocked.Increment(ref overlaps);
            }

            Thread.SpinWait(500);
            Interlocked.Decrement(ref running[worker]);
            Interlocked.Increment(ref runs);
        });
        Assert.Equal(0, overlaps);
        Assert.Equal(1000, runs);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void An_Exception_Is_Rethrown_As_It_Is_When_No_Item_Is_Running_Anymore(int maxWorkers)
    {
        var failure = new InvalidDataException("item 5");
        int running = 0;
        int started = 0;
        InvalidDataException thrown = Assert.Throws<InvalidDataException>(() => ParallelItems.ForEach(1_000_000, maxWorkers, i =>
        {
            Interlocked.Increment(ref started);
            Interlocked.Increment(ref running);
            try
            {
                if (i == 5)
                {
                    throw failure;
                }

                Thread.SpinWait(200);
            }
            finally
            {
                Interlocked.Decrement(ref running);
            }
        }));

        Assert.Same(failure, thrown);
        Assert.Equal(0, running);
        Assert.True(started < 1_000_000, "items were started after the failure");
    }

    [Fact]
    public void Several_Failing_Items_Still_Give_One_Plain_Exception()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        OperationCanceledException thrown = Assert.Throws<OperationCanceledException>(() =>
            ParallelItems.ForEach(100, 4, _ => cancelled.Token.ThrowIfCancellationRequested()));
        Assert.Equal(cancelled.Token, thrown.CancellationToken);

        // A failed call gives its share of the cores back, and the next one works.
        int runs = 0;
        ParallelItems.ForEach(100, 4, _ => Interlocked.Increment(ref runs));
        Assert.Equal(100, runs);
    }

    /// <summary>All pool threads are busy with callers, so none is free to help: each caller has to finish on its own.</summary>
    [Fact]
    public async Task Many_Callers_On_The_Thread_Pool_All_Finish()
    {
        int runs = 0;
        await Task.WhenAll(Enumerable.Range(0, Environment.ProcessorCount * 4).Select(_ => Task.Run(() =>
            ParallelItems.ForEach(64, int.MaxValue, _ =>
            {
                Thread.SpinWait(2000);
                Interlocked.Increment(ref runs);
            }))));
        Assert.Equal(Environment.ProcessorCount * 4 * 64, runs);
    }

    [Fact]
    public void Helpers_Leave_When_As_Many_Other_Calls_Are_Running_As_There_Are_Cores()
    {
        int others = Environment.ProcessorCount;
        if (others == 1)
        {
            return; // nothing runs in parallel
        }

        const int Items = 400;
        using var othersRunning = new CountdownEvent(others);
        using var firstDone = new ManualResetEventSlim();
        var threads = new List<Thread>();
        var itemsPerThread = new ConcurrentDictionary<int, int>();
        bool crowded = false;
        try
        {
            ParallelItems.ForEach(Items + 1, int.MaxValue, i =>
            {
                if (i == 0)
                {
                    // Start other calls, each of which stays in its first items until this call is done.
                    for (int t = 0; t < others; t++)
                    {
                        int first = 0;
                        var thread = new Thread(() => ParallelItems.ForEach(2, 2, _ =>
                        {
                            if (Interlocked.Exchange(ref first, 1) == 0)
                            {
                                othersRunning.Signal();
                            }

                            firstDone.Wait();
                        }));
                        thread.Start();
                        threads.Add(thread);
                    }

                    othersRunning.Wait();
                    Volatile.Write(ref crowded, true);
                }
                else if (Volatile.Read(ref crowded))
                {
                    itemsPerThread.AddOrUpdate(Environment.CurrentManagedThreadId, 1, (_, n) => n + 1);
                }
                else
                {
                    SpinWait.SpinUntil(() => Volatile.Read(ref crowded)); // keep the items for later
                }
            });
        }
        finally
        {
            firstDone.Set();
            threads.ForEach(t => t.Join());
        }

        // A helper may have been about to start one more item.
        int byOneThread = itemsPerThread.Values.Max();
        int byAll = itemsPerThread.Values.Sum();
        Assert.InRange(byAll - byOneThread, 0, Environment.ProcessorCount);
        Assert.InRange(byAll, Items - Environment.ProcessorCount, Items);
    }
}
