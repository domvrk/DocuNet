using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using DocuNet.Core.Imaging;

namespace DocuNet.Core.Documents;

/// <summary>
/// Renders and encodes the pages of a document for a writer that needs them in order. Pages marked with
/// <see cref="DocumentPage.Concurrency"/> are prepared ahead on thread-pool threads while there is room in the
/// <see cref="RenderCapacity"/>; all others when their turn comes, on the thread that asks for them and with nothing else
/// running. The results, and the exceptions, are those of preparing one page after another.
/// </summary>
/// <remarks>
/// <para>
/// Pages are prepared ahead in <em>runs</em>, which end before a page that calls code of the application. The calling thread
/// prepares pages too and only ever waits for one that is already being prepared, so a busy thread pool cannot stall it.
/// </para>
/// <para>
/// A page that fails ahead is prepared again in its turn, which reports the error. Before that, or when the order of the pages
/// may have mattered (<see cref="IConcurrentPageSource.OrderMattered"/>), all sources are put back to their state before the run
/// and the pages already handed out are rendered again in order to bring them to where they would have been.
/// When the conversion ends early instead (it is cancelled, or the output fails), the sources keep their state before the run.
/// Sources for which the order has not mattered yet are no exception: what a page ahead has loaded could change what a later
/// render finds.
/// </para>
/// <para>
/// During a run its sources belong to it alone. Anyone else who uses one, on any thread, ends the run first
/// (<see cref="PageRun.Revoke"/>); the rest of the pages then follows one by one, as others are using the file too.
/// </para>
/// <para>
/// The bytes of a page are reserved before it starts. One that may turn out larger than expected starts ahead only when
/// the size of all others is known, reserves the rest before it allocates its pixels (<see cref="PageReservation"/>), and
/// waits for its turn or for room if that fails.
/// </para>
/// <para>Used by one thread at a time. Once disposed, no page is being prepared any more.</para>
/// </remarks>
/// <typeparam name="T">A prepared page.</typeparam>
internal sealed class PagesAhead<T> : IDisposable, IAsyncDisposable
    where T : class
{
    private readonly IReadOnlyList<DocumentPage> _pages;
    private readonly double _dpi;
    private readonly Func<RasterImage, int, CancellationToken, T> _prepare;
    private readonly Func<T, long> _heldBytes;
    private readonly RenderCapacity _capacity = RenderCapacity.Current;
    private readonly CancellationToken _cancellationToken;

    /// <summary>Pages before this one are not followed by a run: waiting asynchronously could move a later page of the application to another thread. No run follows at all once one was revoked.</summary>
    private int _firstRunStart;

    private readonly object _gate = new();
    private int _next;
    private bool _closed;

    // The current run. Fields below are guarded by _gate.
    private readonly Queue<Slot> _window = new();
    private Run? _run;
    private bool _stopping;
    private bool _recovering; // a thread puts the sources in order, then ends the run
    private int _runStart;
    private int _runEnd;
    private int _queuedWorkers;
    private int _running;
    private int _unknownRunning; // running pages that may turn out larger than what is reserved for them
    private TaskCompletionSource? _progress; // completed when a page is finished or the run ends, for GetNextAsync

    /// <param name="pages">The pages.</param>
    /// <param name="dpi">The resolution lazy pages are rendered at.</param>
    /// <param name="prepare">
    /// Encodes a rendered page, given with its index. Called on any thread, for several pages at once. The result must not
    /// refer to the image, whose buffer is used again.
    /// </param>
    /// <param name="heldBytes">The size of a prepared page.</param>
    /// <param name="asynchronous">True when <see cref="GetNextAsync"/> is used, false for <see cref="GetNext"/>.</param>
    /// <param name="cancellationToken">Cancels preparing pages.</param>
    public PagesAhead(
        IReadOnlyList<DocumentPage> pages,
        double dpi,
        Func<RasterImage, int, CancellationToken, T> prepare,
        Func<T, long> heldBytes,
        bool asynchronous,
        CancellationToken cancellationToken)
    {
        _pages = pages;
        _dpi = dpi;
        _prepare = prepare;
        _heldBytes = heldBytes;
        _cancellationToken = cancellationToken;
        _capacity.Buffers.Open();
        if (_capacity.MaxThreads < 2 || !double.IsFinite(dpi) || dpi <= 0)
        {
            _firstRunStart = pages.Count;
        }
        else if (asynchronous)
        {
            _firstRunStart = pages.Count;
            while (_firstRunStart > 0 && !CallsApplication(pages[_firstRunStart - 1]))
            {
                _firstRunStart--;
            }
        }
    }

    private enum SlotState
    {
        /// <summary>Not started.</summary>
        Waiting,

        /// <summary>Not started, and only the calling thread may do it (a raster page, which needs no rendering).</summary>
        InTurnOnly,
        Running,
        Done,
        Failed,
    }

    /// <summary>The next page, prepared.</summary>
    public T GetNext()
    {
        T? result;
        while (!TryGetNext(out result))
        {
            lock (_gate)
            {
                while (MustWait())
                {
                    Monitor.Wait(_gate);
                }
            }
        }

        return result;
    }

    /// <summary>The next page, prepared. Completes synchronously unless another thread is busy with it.</summary>
    public async ValueTask<T> GetNextAsync()
    {
        T? result;
        while (!TryGetNext(out result))
        {
            await WaitAsync().ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>Stops preparing pages, and returns once no page is being prepared.</summary>
    public void Dispose()
    {
        bool recover;
        lock (_gate)
        {
            StopRun();
            while (MustWait())
            {
                Monitor.Wait(_gate);
            }

            recover = TryStartRecovery();
        }

        Close(recover);
    }

    /// <inheritdoc cref="Dispose"/>
    public async ValueTask DisposeAsync()
    {
        while (true)
        {
            bool recover;
            lock (_gate)
            {
                StopRun();
                recover = !MustWait() && TryStartRecovery();
                if (recover || _run is null)
                {
                    Close(recover);
                    return;
                }
            }

            await WaitAsync().ConfigureAwait(false);
        }
    }

    private void Close(bool recover)
    {
        if (recover)
        {
            // The conversion ended early: no page is needed any more, only a state that shows nothing of the pages ahead.
            RecoverOrder(replay: false);
        }

        if (!_closed)
        {
            _closed = true;
            _capacity.Buffers.Close();
        }
    }

    /// <summary>Does whatever the calling thread can do towards the next page; false when it has to wait for other threads.</summary>
    private bool TryGetNext([NotNullWhen(true)] out T? result)
    {
        bool recover = false;
        while (true)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            Slot slot;
            Run run;
            bool ahead = false;
            lock (_gate)
            {
                if (_run is null && !TryStartRun())
                {
                    break;
                }

                run = _run!;
                if (_stopping)
                {
                    recover = TryStartRecovery();
                    if (recover)
                    {
                        break;
                    }

                    result = null;
                    return false;
                }

                FillWindow();
                Slot head = _window.Peek();
                if (head.State == SlotState.Done)
                {
                    if (_pages[_next].Concurrency is { Source.OrderMattered: true })
                    {
                        StopRun();
                        continue;
                    }

                    result = head.Result!;
                    _capacity.Release(head.Bytes);
                    _window.Dequeue();
                    if (++_next == _runEnd)
                    {
                        EndRun();
                    }
                    else
                    {
                        FillWindow();
                    }

                    return true;
                }

                if (head.State == SlotState.Failed)
                {
                    StopRun();
                    continue;
                }

                if (head.State != SlotState.Running)
                {
                    slot = head;
                    slot.Bytes = EstimateBytes(slot);
                    _capacity.Enter(slot.Bytes);
                    Start(slot);
                }
                else if (ClaimAhead() is { } other)
                {
                    slot = other;
                    ahead = true;
                }
                else
                {
                    result = null;
                    return false;
                }
            }

            RunPage(run, slot, ahead);
        }

        if (recover)
        {
            RecoverOrder(replay: true);
        }

        result = PrepareInTurn();
        return true;
    }

    /// <summary>Prepares the next page outside a run.</summary>
    private T PrepareInTurn()
    {
        T result = InTurn(_next, () => Prepare(_next, _cancellationToken));
        _next++;
        return result;
    }

    /// <summary>Counts the page that <paramref name="action"/> renders, whether or not there is room for it.</summary>
    private TResult InTurn<TResult>(int index, Func<TResult> action)
    {
        long bytes = EstimateBytes(_pages[index]);
        _capacity.Enter(bytes);
        using var reservation = new PageReservation(_capacity, bytes, ahead: false);
        try
        {
            return action();
        }
        finally
        {
            _capacity.Finish(reservation.Bytes, heldBytes: 0);
        }
    }

    /// <summary>Renders and encodes a page. Kept out of line so that the raster is unreachable as soon as this returns.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private T Prepare(int index, CancellationToken cancellationToken)
    {
        RasterImage image = _pages[index].RenderToRaster(_dpi, cancellationToken);
        if (!_pages[index].IsRaster)
        {
            PageReservation.Account(image.ReadOnlyData.Length);
        }

        return _prepare(image, index, cancellationToken);
    }

    /// <summary>Starts a run at the next page if there are at least two pages to prepare at once.</summary>
    private bool TryStartRun()
    {
        if (_next < _firstRunStart || _next + 1 >= _pages.Count || _pages[_next].Concurrency is null)
        {
            return false;
        }

        var run = new Run(this);
        int end = _next;
        int concurrentPages = 0;
        for (; end < _pages.Count && !CallsApplication(_pages[end]); end++)
        {
            if (_pages[end].Concurrency is not { Source: var source })
            {
                continue;
            }

            if (!run.SavedStates.ContainsKey(source))
            {
                if (source.TryBeginRun(run) is not { } state)
                {
                    break; // as if it called the application
                }

                run.SavedStates.Add(source, state);
            }

            concurrentPages++;
        }

        if (concurrentPages < 2)
        {
            run.End();
            return false;
        }

        _runStart = _next;
        _runEnd = end;
        _stopping = false;
        _run = run;
        return true;
    }

    /// <summary>Lets no further page start, and cancels those being prepared.</summary>
    private void StopRun()
    {
        if (_run is not null && !_stopping)
        {
            _stopping = true;
            _run.Stop.Cancel();
        }
    }

    /// <summary>Makes the calling thread the one to call <see cref="RecoverOrder"/>, once a stopped run prepares no page any more.</summary>
    private bool TryStartRecovery()
    {
        if (_run is null || !_stopping || MustWait())
        {
            return false;
        }

        _recovering = true;
        return true;
    }

    private void EndRun()
    {
        foreach (Slot slot in _window)
        {
            if (slot.State == SlotState.Done)
            {
                _capacity.Release(slot.Bytes);
            }
        }

        _window.Clear();
        _run?.End();
        _run = null;
        _stopping = false;
        _recovering = false;
        ReportProgress();
    }

    /// <summary>
    /// Ends a stopped run (see <see cref="TryStartRecovery"/>). All sources get back their state before
    /// the run and, with <paramref name="replay"/>, from there the state that rendering the pages handed out so far gives them.
    /// </summary>
    private void RecoverOrder(bool replay)
    {
        Run run = _run!;
        try
        {
            foreach ((IConcurrentPageSource source, object state) in run.SavedStates)
            {
                source.RestoreState(state);
            }

            if (!replay)
            {
                return;
            }

            using PageRun.Scope scope = run.Enter();
            for (int i = _runStart; i < _next; i++)
            {
                if (_pages[i].Concurrency is not null)
                {
                    int index = i;
                    InTurn(index, () => _pages[index].RenderToRaster(_dpi, _cancellationToken));
                }
            }
        }
        finally
        {
            lock (_gate)
            {
                EndRun();
            }
        }
    }

    /// <summary>See <see cref="PageRun.Revoke"/>. Called on any thread, also between two pages on the one that asks for them.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "The error of a page of this conversion is not the caller's.")]
    private void Revoke(Run run)
    {
        lock (_gate)
        {
            if (_run != run)
            {
                return;
            }

            _firstRunStart = _pages.Count;
            StopRun();
            while (_run == run && MustWait())
            {
                Monitor.Wait(_gate);
            }

            if (_run != run)
            {
                return;
            }

            TryStartRecovery();
        }

        try
        {
            RecoverOrder(replay: true);
        }
        catch (Exception)
        {
            // Cancelled, or the file was closed: the conversion notices itself. The pages up to there are in order.
        }
    }

    /// <summary>Extends the window to as many pages as there may be threads, and asks the thread pool for help with them.</summary>
    private void FillWindow()
    {
        while (_window.Count < _capacity.MaxThreads && _next + _window.Count < _runEnd)
        {
            int index = _next + _window.Count;
            _window.Enqueue(new Slot(index, MayBeLarger(index)) { State = _pages[index].Concurrency is null ? SlotState.InTurnOnly : SlotState.Waiting });
        }

        int wanted = Math.Min(_window.Count(s => s.State == SlotState.Waiting), _capacity.FreeThreads);
        for (; _queuedWorkers < wanted; _queuedWorkers++)
        {
            ThreadPool.QueueUserWorkItem(static ahead => ahead.Work(), this, preferLocal: false);
        }
    }

    /// <summary>A thread-pool work item: prepares one page, if there is one to prepare.</summary>
    private void Work()
    {
        Slot? slot;
        Run? run;
        lock (_gate)
        {
            _queuedWorkers--;
            run = _run;
            if (run is null || _stopping || (slot = ClaimAhead()) is null)
            {
                return;
            }
        }

        RunPage(run, slot, ahead: true);
    }

    /// <summary>Starts the first page not started yet if there is room for it.</summary>
    private Slot? ClaimAhead()
    {
        foreach (Slot slot in _window)
        {
            if (slot.State == SlotState.Failed)
            {
                return null; // the pages after it may never be needed
            }

            if (slot.State != SlotState.Waiting)
            {
                continue;
            }

            slot.Bytes = EstimateBytes(slot);
            if ((slot.SizeUnknown && _unknownRunning > 0) || !_capacity.TryEnter(slot.Bytes))
            {
                return null;
            }

            Start(slot);
            return slot;
        }

        return null;
    }

    private void Start(Slot slot)
    {
        slot.State = SlotState.Running;
        _running++;
        if (slot.SizeUnknown)
        {
            _unknownRunning++;
        }
    }

    /// <summary>The page has reserved what it needs, so others of unknown size may start.</summary>
    private void SizeEstablished(Slot slot)
    {
        lock (_gate)
        {
            if (slot.SizeUnknown)
            {
                slot.SizeUnknown = false;
                _unknownRunning--;
                if (!_stopping)
                {
                    FillWindow();
                }
            }
        }
    }

    /// <summary>Prepares a started page and records the outcome.</summary>
    /// <param name="run">The current run.</param>
    /// <param name="slot">The page.</param>
    /// <param name="ahead">False for the page that is due, which is not cancelled with the run and needs no room.</param>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A failed page is prepared again in its turn, which throws.")]
    private void RunPage(Run run, Slot slot, bool ahead)
    {
        T? result = null;
        using PageRun.Scope scope = run.Enter();
        using var reservation = new PageReservation(_capacity, slot.Bytes, ahead, slot.SizeUnknown ? () => SizeEstablished(slot) : null);
        try
        {
            // No code of the application is involved, which could keep an image.
            using PageBuffers.Loan? loan = _pages[slot.Index].Concurrency is null ? null : _capacity.Buffers.Lend();
            result = Prepare(slot.Index, ahead ? run.Stop.Token : _cancellationToken);
            loan?.Return();
        }
        catch (Exception)
        {
            // See SlotState.Failed.
        }

        lock (_gate)
        {
            long held = result is null ? 0 : _heldBytes(result);
            _capacity.Finish(reservation.Bytes, held);
            slot.Bytes = held;
            slot.Result = result;
            slot.NeededBytes = reservation.DeniedBytes;
            slot.State = SlotState.Done;
            if (result is null)
            {
                slot.State = slot.NeededBytes > 0 ? SlotState.Waiting : SlotState.Failed;
            }

            if (slot.SizeUnknown)
            {
                slot.SizeUnknown = false;
                _unknownRunning--;
            }

            _running--;
            if (!_stopping)
            {
                FillWindow();
            }

            ReportProgress();
        }
    }

    private void ReportProgress()
    {
        Monitor.PulseAll(_gate);
        _progress?.TrySetResult();
        _progress = null;
    }

    private bool MustWait() => _stopping ? _running > 0 || _recovering : _window.TryPeek(out Slot? head) && head.State == SlotState.Running;

    private Task WaitAsync()
    {
        lock (_gate)
        {
            if (!MustWait())
            {
                return Task.CompletedTask;
            }

            // Completed for any page: the caller looks again.
            _progress ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _progress.Task;
        }
    }

    private bool MayBeLarger(int index) => _pages[index].Concurrency is { RasterMayBeLarger: true };

    /// <summary>The bytes to reserve for a page: what it was found to need, or else its expected size.</summary>
    private long EstimateBytes(Slot slot) => Math.Max(slot.NeededBytes, EstimateBytes(_pages[slot.Index]));

    /// <summary>The expected size of the raster of a lazy page (3 bytes per pixel); 0 for a raster page, which exists already.</summary>
    private long EstimateBytes(DocumentPage page)
    {
        if (page.IsRaster)
        {
            return 0;
        }

        double scale = _dpi / 72;
        return (long)Math.Min(Math.Ceiling(page.WidthPoints * scale) * Math.Ceiling(page.HeightPoints * scale) * 3, 1L << 60);
    }

    private static bool CallsApplication(DocumentPage page) => !page.IsRaster && page.Concurrency is null;

    private sealed class Run(PagesAhead<T> owner) : PageRun
    {
        /// <summary>The sources that belong to the run, with their states before it.</summary>
        public Dictionary<IConcurrentPageSource, object> SavedStates { get; } = [];

        /// <summary>Cancels the pages prepared ahead.</summary>
        public CancellationTokenSource Stop { get; } = CancellationTokenSource.CreateLinkedTokenSource(owner._cancellationToken);

        public override void Revoke() => owner.Revoke(this);

        public void End()
        {
            foreach (IConcurrentPageSource source in SavedStates.Keys)
            {
                source.EndRun(this);
            }

            Stop.Dispose();
        }
    }

    private sealed class Slot(int index, bool sizeUnknown)
    {
        public int Index { get; } = index;

        public SlotState State { get; set; }

        public T? Result { get; set; }

        /// <summary>True while the page may still need more than <see cref="Bytes"/>.</summary>
        public bool SizeUnknown { get; set; } = sizeUnknown;

        /// <summary>What the page needs, when it was found to be larger than there was room for; else 0.</summary>
        public long NeededBytes { get; set; }

        /// <summary>The bytes counted for the page: its raster while it is being prepared, then its result.</summary>
        public long Bytes { get; set; }
    }
}
