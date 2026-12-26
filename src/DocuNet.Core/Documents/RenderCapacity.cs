namespace DocuNet.Core.Documents;

/// <summary>
/// How many pages may be prepared at once, and how many bytes they may take. All conversions of a process share
/// <see cref="Shared"/>, so on a busy server each works on its own thread only, as if there were no <see cref="PagesAhead{T}"/>.
/// </summary>
/// <param name="maxThreads">The most threads that prepare pages.</param>
/// <param name="maxBytes">The most bytes of pages being prepared, or prepared and not yet written.</param>
internal sealed class RenderCapacity(int maxThreads, long maxBytes)
{
    private int _threads;
    private long _bytes;

    /// <summary>More threads are faster still, but every page being prepared needs its own memory.</summary>
    private const int MostThreads = 4;

    /// <summary>
    /// One thread per core, up to <see cref="MostThreads"/>, and 128 MiB (five letter pages at 300 dpi) or an eighth of the memory
    /// available to the process.
    /// </summary>
    public static RenderCapacity Shared { get; } =
        new(Math.Min(Environment.ProcessorCount, MostThreads), Math.Min(128L * 1024 * 1024, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 8));

    /// <summary>Test hook: when set (for the current async flow), replaces <see cref="Shared"/>.</summary>
    internal static readonly AsyncLocal<RenderCapacity?> TestOverride = new();

    /// <summary><see cref="Shared"/>, outside tests.</summary>
    public static RenderCapacity Current => TestOverride.Value ?? Shared;

    public int MaxThreads { get; } = maxThreads;

    /// <summary>
    /// The buffers all conversions share. Half as many bytes more than for pages: otherwise pages that use up their limit would push out
    /// the buffers the next ones need.
    /// </summary>
    public PageBuffers Buffers { get; } = new(maxBytes + Math.Min(maxBytes / 2, long.MaxValue - maxBytes));

    public int FreeThreads => Math.Max(0, MaxThreads - Volatile.Read(ref _threads));

    /// <summary>The bytes counted now (for tests).</summary>
    internal long Bytes => Volatile.Read(ref _bytes);

    /// <summary>Counts a page that is due now, whether or not there is room.</summary>
    public void Enter(long bytes)
    {
        Interlocked.Increment(ref _threads);
        Interlocked.Add(ref _bytes, bytes);
    }

    /// <summary>Counts a page prepared ahead, if there is room for it.</summary>
    public bool TryEnter(long bytes)
    {
        if (Interlocked.Increment(ref _threads) > MaxThreads)
        {
            Interlocked.Decrement(ref _threads);
            return false;
        }

        if (Interlocked.Add(ref _bytes, bytes) > maxBytes)
        {
            Finish(bytes, heldBytes: 0);
            return false;
        }

        return true;
    }

    /// <summary>Counts more bytes for a page that is counted already, whether or not there is room.</summary>
    public void Grow(long bytes) => Interlocked.Add(ref _bytes, bytes);

    /// <summary>Counts more bytes for a page that is counted already, if there is room for them.</summary>
    public bool TryGrow(long bytes)
    {
        if (Interlocked.Add(ref _bytes, bytes) > maxBytes)
        {
            Interlocked.Add(ref _bytes, -bytes);
            return false;
        }

        return true;
    }

    /// <summary>A page that was counted with <paramref name="bytes"/> is prepared; its result takes <paramref name="heldBytes"/>.</summary>
    public void Finish(long bytes, long heldBytes)
    {
        Interlocked.Decrement(ref _threads);
        Interlocked.Add(ref _bytes, heldBytes - bytes);
    }

    /// <summary>A result is no longer held.</summary>
    public void Release(long heldBytes) => Interlocked.Add(ref _bytes, -heldBytes);
}
