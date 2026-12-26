using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

/// <summary>Order, errors, limits and threads of <see cref="PagesAhead{T}"/>, with pages that only record how they are rendered.</summary>
public sealed class PagesAheadTests
{
    private const long PageBytes = 10 * 10 * 3;

    /// <summary>Long enough never to expire on a busy build machine; reached only when a test fails.</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pages_Are_Handed_Out_In_Order_While_Several_Render(bool asynchronous)
    {
        var capacity = new RenderCapacity(4, long.MaxValue);
        using var together = new Barrier(2);
        var log = new RenderLog();
        DocumentPage[] pages = Pages(12, new FakeSource(), (i, _) =>
        {
            using IDisposable rendering = log.Enter(i);
            if (i < 2)
            {
                Assert.True(together.SignalAndWait(Timeout), "the first two pages must render at the same time");
            }
        });

        Assert.Equal(Enumerable.Range(0, 12), await TakeAll(pages, capacity, asynchronous));

        Assert.InRange(log.MostAtOnce, 2, 4);
        Assert.Equal(12, log.Started.Count);
        AssertIdle(capacity);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Without_Room_For_Threads_Every_Page_Renders_In_Turn_On_The_Calling_Thread(bool asynchronous)
    {
        var capacity = new RenderCapacity(1, long.MaxValue);
        var log = new RenderLog();
        int thread = Environment.CurrentManagedThreadId;

        Assert.Equal(Enumerable.Range(0, 5), await TakeAll(Pages(5, new FakeSource(), log), capacity, asynchronous));

        Assert.Equal(Enumerable.Range(0, 5).Select(i => (i, thread)), log.Started);
        AssertIdle(capacity);
    }

    [Fact]
    public void Busy_Process_Leaves_The_Work_To_The_Calling_Thread()
    {
        var capacity = new RenderCapacity(2, long.MaxValue);
        capacity.Enter(0); // two other conversions
        capacity.Enter(0);
        var log = new RenderLog();

        TakeAllNow(Pages(6, new FakeSource(), log), capacity);

        Assert.Equal(Enumerable.Range(0, 6).Select(i => (i, Environment.CurrentManagedThreadId)), log.Started);
    }

    [Fact]
    public void Prepared_Pages_Do_Not_Pile_Up_While_The_Output_Is_Slow()
    {
        var capacity = new RenderCapacity(3, long.MaxValue);
        var log = new RenderLog();
        using (PagesAhead<Result> ahead = Ahead(Pages(50, new FakeSource(), log), capacity))
        {
            for (int taken = 1; taken <= 5; taken++)
            {
                ahead.GetNext();

                // While the caller writes this page, the next three are prepared, and no more.
                WaitUntil(() => log.Finished == taken + 3 && capacity.Bytes == 3 * Result.Bytes);
                Assert.Equal(taken + 3, log.Started.Count);
            }
        }

        Assert.Equal(8, log.Started.Count);
        AssertIdle(capacity);
    }

    [Theory]
    [InlineData((3 * PageBytes) - 1, 2)]
    [InlineData((2 * PageBytes) - 1, 1)]
    [InlineData(1, 1)]
    public void The_Byte_Budget_Limits_How_Many_Pages_Render_At_Once(long maxBytes, int expectedAtOnce)
    {
        var capacity = new RenderCapacity(8, maxBytes);
        var log = new RenderLog();

        TakeAllNow(Pages(30, new FakeSource(), log), capacity);

        Assert.InRange(log.MostAtOnce, 1, expectedAtOnce);
        AssertIdle(capacity);
    }

    [Fact]
    public void Pages_Of_Unknown_Size_Stay_Within_The_Budget()
    {
        // The pages claim 10 x 10 pixels but render as 100 x 100; two of those fit.
        var capacity = new RenderCapacity(8, (100 * 100 * 3 * 2) + 10);
        var log = new RenderLog();
        var concurrency = new PageConcurrency(new FakeSource(), RasterMayBeLarger: true);
        DocumentPage[] pages = [.. Enumerable.Range(0, 30).Select(i => DocumentPage.FromCancellableVector(
            10,
            10,
            (_, _) =>
            {
                using IDisposable rendering = log.Enter(i);
                return new RasterImage(100, 100, PixelFormat.Rgb24);
            },
            concurrency))];

        TakeAllNow(pages, capacity);

        Assert.InRange(log.MostAtOnce, 1, 2);
        AssertIdle(capacity);
    }

    [Theory]
    [InlineData(3, 3)]
    [InlineData(2, 2)]
    [InlineData(1, 1)]
    public void Pages_Larger_Than_They_Claim_Reserve_Their_Pixels_Before_They_Allocate_Them(int fitting, int expectedAtOnce)
    {
        // The pages claim 300 bytes and need 30,000. No page may allocate without room, except the one that is due.
        const long Needed = 100 * 100 * 3;
        var capacity = new RenderCapacity(8, (Needed * fitting) + 10);
        var allocated = new RenderLog();
        long mostBytes = 0;
        var concurrency = new PageConcurrency(new FakeSource(), RasterMayBeLarger: true);
        DocumentPage[] pages = [.. Enumerable.Range(0, 40).Select(i => DocumentPage.FromCancellableVector(
            10,
            10,
            (_, _) =>
            {
                PageReservation.Require(Needed);
                using IDisposable allocation = allocated.Enter(i);
                InterlockedMax(ref mostBytes, capacity.Bytes);
                Thread.SpinWait(20_000); // time for others to allocate too
                var image = new RasterImage(100, 100, PixelFormat.Rgb24);
                image.Data.Fill((byte)i);
                return image;
            },
            concurrency))];

        Assert.Equal(Enumerable.Range(0, 40), TakeAllNow(pages, capacity));

        // The page that is due may start while those ahead take all the room.
        Assert.InRange(allocated.MostAtOnce, 1, expectedAtOnce + 1);
        Assert.InRange(mostBytes, Needed, (Needed * (fitting + 1)) + (8 * Result.Bytes) + PageBytes);
        AssertIdle(capacity);

        static void InterlockedMax(ref long target, long value)
        {
            long seen = Volatile.Read(ref target);
            while (value > seen)
            {
                seen = Interlocked.CompareExchange(ref target, value, seen);
            }
        }
    }

    [Fact]
    public void Only_One_Page_Of_Unknown_Size_Is_Ahead_Until_Its_Size_Is_Known()
    {
        var capacity = new RenderCapacity(4, long.MaxValue);
        using var together = new CountdownEvent(3);
        var log = new RenderLog();
        int before = 0;
        var concurrency = new PageConcurrency(new FakeSource(), RasterMayBeLarger: true);
        DocumentPage[] pages = [.. Enumerable.Range(0, 4).Select(i => DocumentPage.FromCancellableVector(
            10,
            10,
            (_, _) =>
            {
                using IDisposable rendering = log.Enter(i);
                if (i == 0)
                {
                    // Nothing else starts while the size of this page is open.
                    SpinWait.SpinUntil(() => log.Started.Count > 1, TimeSpan.FromMilliseconds(50));
                    before = log.Started.Count;
                }

                PageReservation.Require(PageBytes);
                if (i < 3)
                {
                    together.Signal();
                    Assert.True(together.Wait(Timeout), "pages of known size must render at the same time");
                }

                return Image(i);
            },
            concurrency))];

        Assert.Equal(Enumerable.Range(0, 4), TakeAllNow(pages, capacity));

        Assert.Equal(1, before);
        AssertIdle(capacity);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Ending_Early_Puts_Back_The_State_Before_The_Run(bool asynchronous, bool orderMattered)
    {
        var capacity = new RenderCapacity(4, long.MaxValue);
        int state = 5;
        using var handedOut = new ManualResetEventSlim();
        using var changed = new ManualResetEventSlim();
        var source = new FakeSource { Save = () => state, Restore = saved => state = (int)saved };
        DocumentPage[] pages = Pages(10, source, (i, _) =>
        {
            if (i == 1)
            {
                Assert.True(handedOut.Wait(Timeout)); // else the conversion itself puts the order right first
                state = 99;
                source.OrderMattered = orderMattered;
                changed.Set();
            }
        });

        PagesAhead<Result> ahead = Ahead(pages, capacity, asynchronous);
        Assert.Equal(0, (await ahead.GetNextAsync()).Page);
        handedOut.Set();
        Assert.True(changed.Wait(Timeout));
        if (asynchronous)
        {
            await ahead.DisposeAsync();
        }
        else
        {
            DisposeNow(ahead);
        }

        Assert.Equal(5, state);
        Assert.Equal(1, source.Restores);
        Assert.Null(source.Run);
        AssertIdle(capacity);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Revoking_A_Run_Waits_For_Its_Pages_And_Leaves_The_State_Of_Those_Handed_Out(bool asynchronous, bool orderMattered)
    {
        var capacity = new RenderCapacity(4, long.MaxValue);
        var log = new RenderLog();
        var gate = new Lock();
        using var handedOut = new ManualResetEventSlim();
        using var reached = new ManualResetEventSlim();
        var rendered = new List<int>();
        var source = new FakeSource();
        source.Save = () => new List<int>(rendered);
        source.Restore = saved =>
        {
            Assert.Equal(0, log.Rendering);
            rendered = [.. (List<int>)saved];
        };
        DocumentPage[] pages = Pages(20, source, (i, token) =>
        {
            using IDisposable rendering = log.Enter(i);
            lock (gate)
            {
                rendered.Add(i);
            }

            if (i == 3 && !reached.IsSet)
            {
                Assert.True(handedOut.Wait(Timeout)); // else the conversion itself puts the order right first
                source.OrderMattered = orderMattered;
                reached.Set();
                token.WaitHandle.WaitOne(Timeout);
                token.ThrowIfCancellationRequested();
            }
        });

        PagesAhead<Result> ahead = Ahead(pages, capacity, asynchronous);
        Assert.Equal(0, (await ahead.GetNextAsync()).Page);
        handedOut.Set();
        Assert.True(reached.Wait(Timeout));
        PageRun run = Assert.IsAssignableFrom<PageRun>(source.Run);
        Assert.False(run.IsCurrent);
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(run.Revoke)));

        Assert.Null(source.Run);
        Assert.Equal([0], rendered);
        Assert.Equal(1, source.Restores);

        // The rest follows one by one, with no other run.
        source.OrderMattered = false;
        for (int i = 1; i < 20; i++)
        {
            Assert.Equal(i, (await ahead.GetNextAsync()).Page);
            Assert.Null(source.Run);
        }

        Assert.Equal(Enumerable.Range(0, 20), rendered);
        await ahead.DisposeAsync();
        AssertIdle(capacity);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Code_Of_The_Application_Runs_In_Order_On_The_Calling_Thread_With_Nothing_Else_Running(bool asynchronous)
    {
        var capacity = new RenderCapacity(4, long.MaxValue);
        var log = new RenderLog();
        var calls = new List<(int Page, int Thread, int Rendering)>();
        DocumentPage[] pages = Pages(24, new FakeSource(), log);
        pages[5] = DocumentPage.FromVector(10, 10, _ => Call(5));
        pages[12] = pages[12].Transform(image =>
        {
            calls.Add((12, Environment.CurrentManagedThreadId, log.Rendering));
            return image;
        });
        pages[13] = DocumentPage.FromVector(10, 10, _ => Call(13)).Rotate(RotationAngle.Clockwise90);
        int thread = Environment.CurrentManagedThreadId;

        Assert.Equal(Enumerable.Range(0, 24), await TakeAll(pages, capacity, asynchronous));

        Assert.Equal([(5, thread, 0), (12, thread, 0), (13, thread, 0)], calls);
        AssertIdle(capacity);

        RasterImage Call(int page)
        {
            calls.Add((page, Environment.CurrentManagedThreadId, log.Rendering));
            return Image(page);
        }
    }

    [Fact]
    public void Raster_Pages_Stay_On_The_Calling_Thread_And_Do_Not_End_A_Run()
    {
        var capacity = new RenderCapacity(4, long.MaxValue);
        var log = new RenderLog();
        var threads = new ConcurrentDictionary<int, int>();
        DocumentPage[] pages = Pages(9, new FakeSource(), log);
        pages[1] = DocumentPage.FromRaster(Image(1));
        pages[4] = DocumentPage.FromRaster(Image(4));
        using (RenderCapacityScope.Use(capacity))
        using (var ahead = new PagesAhead<Result>(pages, 72, Prepare, _ => 0, asynchronous: false, CancellationToken.None))
        {
            for (int i = 0; i < 9; i++)
            {
                Assert.Equal(i, ahead.GetNext().Page);
            }
        }

        Assert.Equal(Environment.CurrentManagedThreadId, threads[1]);
        Assert.Equal(Environment.CurrentManagedThreadId, threads[4]);

        Result Prepare(RasterImage image, int index, CancellationToken token)
        {
            threads[index] = Environment.CurrentManagedThreadId;
            return new Result(image.Data[0]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Failing_Page_Throws_Its_Own_Exception_In_Its_Turn(bool asynchronous)
    {
        var capacity = new RenderCapacity(4, long.MaxValue);
        var log = new RenderLog();
        DocumentPage[] pages = Pages(20, new FakeSource(), (i, _) =>
        {
            using IDisposable rendering = log.Enter(i);
            if (i >= 6)
            {
                throw new InvalidDataException($"page {i}");
            }
        });
        var taken = new List<int>();

        InvalidDataException ex = await Assert.ThrowsAsync<InvalidDataException>(() => TakeAll(pages, capacity, asynchronous, taken));

        Assert.Equal("page 6", ex.Message);
        Assert.Equal(Enumerable.Range(0, 6), taken);
        Assert.Equal(0, log.Rendering);
        AssertIdle(capacity);
    }

    [Fact]
    public void A_Page_That_Only_Fails_Next_To_Others_Is_Prepared_Again()
    {
        var capacity = new RenderCapacity(4, long.MaxValue);
        int failures = 0;
        DocumentPage[] pages = Pages(20, new FakeSource(), (i, _) =>
        {
            if (i == 7 && Interlocked.Increment(ref failures) == 1)
            {
                throw new OutOfMemoryException();
            }
        });

        Assert.Equal(Enumerable.Range(0, 20), TakeAllNow(pages, capacity));

        Assert.Equal(2, failures);
        AssertIdle(capacity);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disposing_Cancels_And_Waits_For_The_Pages_Being_Prepared(bool asynchronous)
    {
        var capacity = new RenderCapacity(4, long.MaxValue);
        var log = new RenderLog();
        using var others = new CountdownEvent(3);
        DocumentPage[] pages = Pages(20, new FakeSource(), (i, token) =>
        {
            using IDisposable rendering = log.Enter(i);
            if (i > 0)
            {
                others.Signal();
                token.WaitHandle.WaitOne(Timeout);
                Thread.SpinWait(1_000_000); // some time to come to an end
                token.ThrowIfCancellationRequested();
            }
        });

        PagesAhead<Result> ahead = Ahead(pages, capacity, asynchronous);
        Assert.Equal(0, (await ahead.GetNextAsync()).Page);
        Assert.True(others.Wait(Timeout));
        if (asynchronous)
        {
            await ahead.DisposeAsync();
        }
        else
        {
            DisposeNow(ahead);
        }

        Assert.Equal(0, log.Rendering);
        AssertIdle(capacity);
        int started = log.Started.Count;
        await Task.Delay(50);
        Assert.Equal(started, log.Started.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_Reaches_Every_Page_Being_Prepared(bool asynchronous)
    {
        var capacity = new RenderCapacity(4, long.MaxValue);
        var log = new RenderLog();
        using var cancel = new CancellationTokenSource();
        DocumentPage[] pages = Pages(20, new FakeSource(), (i, token) =>
        {
            using IDisposable rendering = log.Enter(i);
            if (i == 3)
            {
                cancel.Cancel();
            }

            if (i >= 3)
            {
                Assert.True(token.WaitHandle.WaitOne(Timeout));
                token.ThrowIfCancellationRequested();
            }
        });

        OperationCanceledException ex = await Assert.ThrowsAsync<OperationCanceledException>(
            () => TakeAll(pages, capacity, asynchronous, cancellationToken: cancel.Token));

        Assert.Equal(cancel.Token, ex.CancellationToken);
        Assert.Equal(0, log.Rendering);
        AssertIdle(capacity);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pages_Whose_Order_Mattered_Are_Rendered_Again_In_Order(bool asynchronous)
    {
        // Every page adds itself to the state and renders as the sum of it. Order matters from page 9 on.
        var source = new FakeSource();
        var gate = new Lock();
        int sum = 0;
        int renders = 0;
        source.Save = () => sum;
        source.Restore = state => sum = (int)state;
        PageConcurrency concurrency = new(source, RasterMayBeLarger: false);
        DocumentPage[] pages = [.. Enumerable.Range(0, 16).Select(i => DocumentPage.FromCancellableVector(
            10,
            10,
            (_, _) =>
            {
                lock (gate)
                {
                    renders++;
                    sum += i;
                    source.OrderMattered |= i == 9;
                    return Image(i < 9 ? i : sum);
                }
            },
            concurrency))];
        int before = DocumentCalls(pages, 2);

        IReadOnlyList<int> result = await TakeAll(pages, new RenderCapacity(4, long.MaxValue), asynchronous);

        Assert.Equal(Enumerable.Range(0, 16).Select(i => i < 9 ? i : before + (i * (i + 1) / 2)), result);
        Assert.Equal(1, source.Restores);
        Assert.Equal(before + 120, sum);
        Assert.True(renders > 16);

        static int DocumentCalls(DocumentPage[] pages, int page)
        {
            pages[page].RenderToRaster(); // changes the state the conversion starts from
            return page;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Page_That_Fails_Finds_Nothing_Of_The_Pages_After_It(bool asynchronous)
    {
        // Page 3 fails ahead, once the page after it has changed the state; the order has not mattered as far as the source knows.
        var gate = new Lock();
        using var later = new ManualResetEventSlim();
        var rendered = new List<int>();
        List<int>? found = null;
        int calls = 0;
        var source = new FakeSource { Save = () => new List<int>(rendered), Restore = saved => rendered = [.. (List<int>)saved] };
        DocumentPage[] pages = Pages(5, source, (i, _) =>
        {
            if (i == 3)
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    Assert.True(later.Wait(Timeout));
                    throw new InvalidDataException();
                }

                found = [.. rendered];
            }

            lock (gate)
            {
                rendered.Add(i);
            }

            if (i == 4)
            {
                later.Set();
            }
        });

        Assert.Equal(Enumerable.Range(0, 5), await TakeAll(pages, new RenderCapacity(5, long.MaxValue), asynchronous));

        Assert.Equal([0, 1, 2], found);
        Assert.Equal(Enumerable.Range(0, 5), rendered);
        Assert.Equal(1, source.Restores);
    }

    [Fact]
    public void Retained_Pixels_Count_On_Top_Of_What_Is_Required()
    {
        var capacity = new RenderCapacity(4, 100);
        using var reservation = new PageReservation(capacity, 0, ahead: true);
        using (PageReservation.Retain(50))
        {
            PageReservation.Require(20);
            Assert.Equal(70, reservation.Bytes);
            using (PageReservation.Retain(10))
            {
                Assert.Throws<PageDeniedException>(() => PageReservation.Require(41));
                Assert.Equal(101, reservation.DeniedBytes);
            }

            PageReservation.Require(50);
            Assert.Equal(100, reservation.Bytes);
        }

        PageReservation.Require(100);
        Assert.Equal(100, capacity.Bytes);
    }

    [Fact]
    public void A_Source_That_Cannot_Save_Its_State_Is_Rendered_In_Turn()
    {
        var log = new RenderLog();
        var source = new FakeSource { Save = () => null };

        TakeAllNow(Pages(6, source, log), new RenderCapacity(4, long.MaxValue));

        Assert.Equal(Enumerable.Range(0, 6).Select(i => (i, Environment.CurrentManagedThreadId)), log.Started);
    }

    [Fact]
    public void Lazy_Operations_Keep_The_Mark_And_Those_Of_The_Application_Drop_It()
    {
        var concurrency = new PageConcurrency(new FakeSource(), RasterMayBeLarger: false);
        DocumentPage page = DocumentPage.FromCancellableVector(10, 10, (_, _) => Image(0), concurrency);

        Assert.Same(concurrency, page.Concurrency);
        Assert.Same(concurrency, page.Rotate(RotationAngle.Clockwise90).Concurrency);
        Assert.Same(concurrency, page.Flip(FlipMode.Horizontal).Concurrency);
        Assert.Same(concurrency, page.AutoOrient().Concurrency);
        Assert.Same(concurrency, page.Rotate(RotationAngle.Clockwise90).AutoOrient().Flip(FlipMode.Vertical).Concurrency);
        Assert.Same(concurrency, page.WithFrameMetadata(null).Concurrency);

        Assert.Null(page.Transform(image => image).Concurrency);
        Assert.Null(page.Transform(image => image).Rotate(RotationAngle.Clockwise90).Concurrency);
        Assert.Null(DocumentPage.FromVector(10, 10, _ => Image(0)).Concurrency);
        Assert.Null(DocumentPage.FromVector(10, 10, _ => Image(0)).Flip(FlipMode.Vertical).Concurrency);
        Assert.Null(DocumentPage.FromRaster(Image(0)).Concurrency);
    }

    [Fact]
    public void Prepared_Pages_Leave_Their_Pixel_Buffers_To_Later_Pages()
    {
        var capacity = new RenderCapacity(3, long.MaxValue);
        var buffers = new ConcurrentDictionary<int, byte>();
        var concurrency = new PageConcurrency(new FakeSource(), RasterMayBeLarger: false);
        DocumentPage[] pages = [.. Enumerable.Range(0, 40).Select(i => DocumentPage.FromCancellableVector(
            10,
            10,
            (_, _) =>
            {
                byte[] pixels = PageBuffers.Allocate(200 * 200 * 3);
                buffers.TryAdd(RuntimeHelpers.GetHashCode(pixels), 0);
                pixels.AsSpan().Fill((byte)i);
                return new RasterImage(200, 200, PixelFormat.Rgb24, pixels);
            },
            concurrency))];

        Assert.Equal(Enumerable.Range(0, 40), TakeAllNow(pages, capacity));

        // At most three pages ahead and the one that is due are prepared at once.
        Assert.InRange(buffers.Count, 1, 4);
        Assert.Equal(0, capacity.Buffers.FreeBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Images_The_Application_Sees_Are_Never_Used_Again(bool asynchronous)
    {
        var capacity = new RenderCapacity(4, long.MaxValue);
        var kept = new Dictionary<int, RasterImage>();
        DocumentPage[] pages = [.. Enumerable.Range(0, 30).Select(i => DocumentPage.FromCancellableVector(
            10,
            10,
            (_, _) =>
            {
                byte[] pixels = PageBuffers.Allocate(200 * 200 * 3);
                pixels.AsSpan().Fill((byte)i);
                return new RasterImage(200, 200, PixelFormat.Rgb24, pixels);
            },
            new PageConcurrency(new FakeSource(), RasterMayBeLarger: false)))];
        foreach (int i in new[] { 9, 10, 20 })
        {
            pages[i] = pages[i].Transform(image => kept[i] = image);
        }

        Assert.Equal(Enumerable.Range(0, 30), await TakeAll(pages, capacity, asynchronous));

        Assert.Equal(3, kept.Count);
        Assert.All(kept, page => Assert.Equal(-1, page.Value.ReadOnlyData.IndexOfAnyExcept((byte)page.Key)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Failed_Page_Leaves_No_Loan_Behind(bool asynchronous)
    {
        var capacity = new RenderCapacity(4, long.MaxValue);
        DocumentPage[] pages = Pages(20, new FakeSource(), (i, _) =>
        {
            PageBuffers.Allocate(100_000);
            if (i == 6)
            {
                throw new InvalidDataException("page 6");
            }
        });

        await Assert.ThrowsAsync<InvalidDataException>(() => TakeAll(pages, capacity, asynchronous));

        AssertIdle(capacity);
        capacity.Buffers.Open();
        long free = capacity.Buffers.FreeBytes;
        PageBuffers.Release(PageBuffers.Allocate(100_001)); // would be kept if this thread still had a loan
        Assert.Equal(free, capacity.Buffers.FreeBytes);
        capacity.Buffers.Close();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Cancellation_Callback_May_Wait_For_The_End(bool asynchronous)
    {
        var capacity = new RenderCapacity(4, long.MaxValue);
        using var cancel = new CancellationTokenSource();
        using var reached = new ManualResetEventSlim();
        using var ended = new ManualResetEventSlim();
        DocumentPage[] pages = Pages(20, new FakeSource(), (i, _) =>
        {
            if (i >= 3)
            {
                reached.Set();
                WaitUntil(() => cancel.IsCancellationRequested);
            }
        });

        // Registered before and after the conversion registers its own callback; the later one runs first.
        bool endedInTime = true;
        using CancellationTokenRegistration before = cancel.Token.Register(() => endedInTime &= ended.Wait(Timeout));
        Task<Exception?> conversion = Task.Run<Exception?>(async () =>
        {
            Exception? error = await Record.ExceptionAsync(() => TakeAll(pages, capacity, asynchronous, cancellationToken: cancel.Token));
            ended.Set();
            return error;
        });
        Assert.True(reached.Wait(Timeout));
        using CancellationTokenRegistration after = cancel.Token.Register(() => endedInTime &= ended.Wait(Timeout));
        await cancel.CancelAsync();

        Assert.IsType<OperationCanceledException>(await conversion);
        Assert.True(endedInTime);
        AssertIdle(capacity);
    }

    [Fact]
    public async Task Conversions_At_Once_Share_The_Limits_And_One_That_Fails_Leaves_The_Others_Alone()
    {
        var capacity = new RenderCapacity(4, 6 * PageBytes);
        var log = new RenderLog();
        using var cancel = new CancellationTokenSource();
        Task<IReadOnlyList<int>>[] good = [.. Enumerable.Range(0, 6).Select(i => Task.Run(() => TakeAll(Pages(60, new FakeSource(), log), capacity, i % 2 == 0)))];
        Task failing = Task.Run(() => TakeAll(
            Pages(60, new FakeSource(), (i, _) => Assert.NotEqual(30, i)), capacity, asynchronous: false));
        Task cancelled = Task.Run(() => TakeAll(
            Pages(60, new FakeSource(), (i, _) => CancelAt(i)), capacity, asynchronous: true, cancellationToken: cancel.Token));

        foreach (Task<IReadOnlyList<int>> conversion in good)
        {
            Assert.Equal(Enumerable.Range(0, 60), await conversion);
        }

        await Assert.ThrowsAsync<Xunit.Sdk.NotEqualException>(() => failing);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);

        // Each conversion always works on the page that is due; only those ahead need a free thread.
        Assert.InRange(log.MostAtOnce, 1, 6 + capacity.MaxThreads);
        AssertIdle(capacity);
        Assert.Equal(0, capacity.Buffers.FreeBytes);

        void CancelAt(int page)
        {
            if (page == 20)
            {
                cancel.Cancel();
            }
        }
    }

    private static DocumentPage[] Pages(int count, FakeSource source, RenderLog log) =>
        Pages(count, source, (i, _) =>
        {
            using IDisposable rendering = log.Enter(i);
            Thread.Yield();
        });

    /// <summary>Pages that call <paramref name="render"/> with their index; the bytes of the image are that index.</summary>
    private static DocumentPage[] Pages(int count, FakeSource source, Action<int, CancellationToken> render)
    {
        var concurrency = new PageConcurrency(source, RasterMayBeLarger: false);
        return [.. Enumerable.Range(0, count).Select(i => DocumentPage.FromCancellableVector(
            10,
            10,
            (_, token) =>
            {
                render(i, token);
                return Image(i);
            },
            concurrency))];
    }

    private static RasterImage Image(int value)
    {
        var image = new RasterImage(10, 10, PixelFormat.Rgb24);
        image.Data.Fill((byte)value);
        return image;
    }

    private static PagesAhead<Result> Ahead(
        DocumentPage[] pages, RenderCapacity capacity, bool asynchronous = false, CancellationToken cancellationToken = default)
    {
        using IDisposable _ = RenderCapacityScope.Use(capacity);
        return new PagesAhead<Result>(
            pages, 72, (image, _, _) => new Result(image.Data[0]), _ => Result.Bytes, asynchronous, cancellationToken);
    }

    private static IReadOnlyList<int> TakeAllNow(DocumentPage[] pages, RenderCapacity capacity)
    {
        Task<IReadOnlyList<int>> all = TakeAll(pages, capacity, asynchronous: false);
        Assert.True(all.IsCompleted);
        return all.GetAwaiter().GetResult();
    }

    private static async Task<IReadOnlyList<int>> TakeAll(
        DocumentPage[] pages, RenderCapacity capacity, bool asynchronous, List<int>? taken = null, CancellationToken cancellationToken = default)
    {
        taken ??= [];
        PagesAhead<Result> ahead = Ahead(pages, capacity, asynchronous, cancellationToken);
        if (!asynchronous)
        {
            TakeEach(ahead, pages.Length, taken);
            return taken;
        }

        await using (ahead)
        {
            for (int i = 0; i < pages.Length; i++)
            {
                taken.Add((await ahead.GetNextAsync()).Page);
            }
        }

        return taken;
    }

    private static void TakeEach(PagesAhead<Result> ahead, int count, List<int> taken)
    {
        using (ahead)
        {
            for (int i = 0; i < count; i++)
            {
                taken.Add(ahead.GetNext().Page);
            }
        }
    }

    private static void DisposeNow(PagesAhead<Result> ahead) => ahead.Dispose();

    private static void AssertIdle(RenderCapacity capacity)
    {
        Assert.Equal(capacity.MaxThreads, capacity.FreeThreads);
        Assert.Equal(0, capacity.Bytes);
    }

    private static void WaitUntil(Func<bool> condition) => Assert.True(SpinWait.SpinUntil(condition, Timeout));

    private sealed record Result(int Page)
    {
        public const long Bytes = 7;
    }

    private sealed class FakeSource : IConcurrentPageSource
    {
        public Func<object?> Save { get; set; } = () => new object();

        public Action<object> Restore { get; set; } = _ => { };

        public int Restores { get; private set; }

        public bool OrderMattered { get; set; }

        public PageRun? Run { get; private set; }

        public object? TryBeginRun(PageRun run)
        {
            object? state = Run is not null || OrderMattered ? null : Save();
            Run = state is null ? Run : run;
            return state;
        }

        public void EndRun(PageRun run) => Run = Run == run ? null : Run;

        public void RestoreState(object state)
        {
            Restores++;
            Restore(state);
        }
    }

    /// <summary>Which pages were rendered, on which thread, and how many at once.</summary>
    private sealed class RenderLog
    {
        private readonly Lock _lock = new();
        private readonly List<(int Page, int Thread)> _started = [];
        private int _finished;

        public IReadOnlyList<(int Page, int Thread)> Started
        {
            get
            {
                lock (_lock)
                {
                    return [.. _started];
                }
            }
        }

        public int Finished
        {
            get
            {
                lock (_lock)
                {
                    return _finished;
                }
            }
        }

        public int Rendering => Started.Count - Finished;

        public int MostAtOnce { get; private set; }

        public IDisposable Enter(int page)
        {
            lock (_lock)
            {
                _started.Add((page, Environment.CurrentManagedThreadId));
                MostAtOnce = Math.Max(MostAtOnce, _started.Count - _finished);
            }

            return new Exit(this);
        }

        private sealed class Exit(RenderLog log) : IDisposable
        {
            public void Dispose()
            {
                lock (log._lock)
                {
                    log._finished++;
                }
            }
        }
    }

    /// <summary>Replaces <see cref="RenderCapacity.Shared"/>, which other tests use at the same time.</summary>
    private static class RenderCapacityScope
    {
        public static IDisposable Use(RenderCapacity capacity)
        {
            RenderCapacity.TestOverride.Value = capacity;
            return new Reset();
        }

        private sealed class Reset : IDisposable
        {
            public void Dispose() => RenderCapacity.TestOverride.Value = null;
        }
    }
}
