namespace DocuNet.Core.Documents;

/// <summary>
/// Marks a lazy <see cref="DocumentPage"/> whose rasterizer is this library's own and may run at the same time as those of
/// other pages. Pages that call code of the application (<see cref="DocumentPage.FromVector"/>,
/// <see cref="DocumentPage.Transform"/>, a PDF with filters or a stream of the application) never carry it.
/// </summary>
/// <param name="Source">What the pages of the same file share.</param>
/// <param name="RasterMayBeLarger">
/// True when the page may render larger than its size in points and the resolution imply (a PDF page that is one image). Its
/// rasterizer states the size it finds with <see cref="PageReservation.Require"/>.
/// </param>
internal sealed record PageConcurrency(IConcurrentPageSource Source, bool RasterMayBeLarger);

/// <summary>
/// The state that the pages of one file share while they are rendered. Rendering must be thread-safe, and its results may
/// depend on the order of the renders only if <see cref="OrderMattered"/> says so afterwards.
/// </summary>
/// <remarks>
/// While a <see cref="PageRun"/> renders pages out of order, the state belongs to it alone: anyone else who needs it (another
/// conversion, a render or a lookup by the application) first calls <see cref="PageRun.Revoke"/>, which leaves the state that
/// rendering in order gives. So nobody else ever sees, or changes, a state that may be rolled back.
/// </remarks>
internal interface IConcurrentPageSource
{
    /// <summary>
    /// True once something has been loaded whose outcome may depend on what was loaded before it (as a damaged or crafted
    /// file can bring about). Never becomes false again.
    /// </summary>
    bool OrderMattered { get; }

    /// <summary>
    /// Gives the state to <paramref name="run"/> until <see cref="EndRun"/>.
    /// </summary>
    /// <returns>
    /// The current state, for <see cref="RestoreState"/>; null, with nothing to end, when the pages must be rendered one by one, in
    /// order, or another run has the state.
    /// </returns>
    object? TryBeginRun(PageRun run);

    /// <summary>Goes back to the state <see cref="TryBeginRun"/> returned. Only for the run that has it, while it renders no page.</summary>
    void RestoreState(object state);

    /// <summary>Takes the state back from <paramref name="run"/>, which renders no page any more.</summary>
    void EndRun(PageRun run);
}

/// <summary>Pages being rendered out of order, on the threads that have entered the run.</summary>
internal abstract class PageRun
{
    [ThreadStatic]
    private static PageRun? t_current;

    /// <summary>True on a thread that renders a page of this run.</summary>
    public bool IsCurrent => ReferenceEquals(t_current, this);

    /// <summary>
    /// Ends the run on behalf of a thread outside it: waits for the pages being rendered, and puts the sources in the state that
    /// rendering in order gives. Returns at once if the run has ended. Must not be called with a lock that a render needs.
    /// </summary>
    public abstract void Revoke();

    /// <summary>What this thread does until the result is disposed belongs to the run.</summary>
    public Scope Enter()
    {
        var scope = new Scope(t_current);
        SetCurrent(this);
        return scope;
    }

    private static void SetCurrent(PageRun? run) => t_current = run;

    internal readonly ref struct Scope(PageRun? outer)
    {
        public void Dispose() => SetCurrent(outer);
    }
}
