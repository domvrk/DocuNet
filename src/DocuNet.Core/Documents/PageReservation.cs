namespace DocuNet.Core.Documents;

/// <summary>
/// The bytes counted in the <see cref="RenderCapacity"/> for the page prepared on this thread. Whoever renders the page calls
/// <see cref="Require"/> with the size of its pixels before allocating them, so a page that is larger than its size in points
/// implies (see <see cref="PageConcurrency.RasterMayBeLarger"/>) never takes memory that was not reserved.
/// </summary>
internal sealed class PageReservation : IDisposable
{
    [ThreadStatic]
    private static PageReservation? t_current;

    private readonly PageReservation? _outer;
    private readonly RenderCapacity _capacity;
    private readonly bool _ahead;
    private readonly Action? _established;
    private long _retained; // see Retain

    /// <summary>Makes <paramref name="bytes"/>, which are counted already, the reservation of this thread until it is disposed.</summary>
    /// <param name="capacity">Where the bytes are counted; the caller takes <see cref="Bytes"/> out again.</param>
    /// <param name="bytes">The bytes counted so far.</param>
    /// <param name="ahead">True for a page that is not due yet, which gives up when there is no room for it.</param>
    /// <param name="established">Called whenever the size of the page is stated.</param>
    public PageReservation(RenderCapacity capacity, long bytes, bool ahead, Action? established = null)
    {
        _capacity = capacity;
        _ahead = ahead;
        _established = established;
        Bytes = bytes;
        _outer = t_current;
        SetCurrent(this);
    }

    /// <summary>The bytes counted for the page now.</summary>
    public long Bytes { get; private set; }

    /// <summary>What the page needs when there was no room for it, else 0.</summary>
    public long DeniedBytes { get; private set; }

    /// <summary>
    /// States, before allocating them, that the page rendered on this thread needs <paramref name="bytes"/> for its pixels,
    /// everything stated earlier included, except what is declared with <see cref="Retain"/>.
    /// </summary>
    /// <exception cref="PageDeniedException">The page is prepared ahead and there is no room for it now.</exception>
    public static void Require(long bytes) => t_current?.Reserve(t_current._retained + bytes, mayDeny: true);

    /// <summary>Like <see cref="Require"/> for pixels that exist already, so never fails.</summary>
    public static void Account(long bytes) => t_current?.Reserve(bytes, mayDeny: false);

    /// <summary>
    /// Until the result is disposed, <see cref="Require"/> counts <paramref name="bytes"/> on top of what it is given: pixels this
    /// thread keeps meanwhile, which the code that states the size of others does not know about.
    /// </summary>
    public static RetainedScope Retain(long bytes) => new(t_current, bytes);

    public void Dispose() => SetCurrent(_outer);

    private static void SetCurrent(PageReservation? reservation) => t_current = reservation;

    private void Reserve(long bytes, bool mayDeny)
    {
        long more = bytes - Bytes;
        if (more > 0)
        {
            if (!_ahead || !mayDeny)
            {
                _capacity.Grow(more);
            }
            else if (!_capacity.TryGrow(more))
            {
                DeniedBytes = bytes;
                throw new PageDeniedException();
            }

            Bytes = bytes;
        }

        _established?.Invoke();
    }

    internal readonly ref struct RetainedScope
    {
        private readonly PageReservation? _reservation;
        private readonly long _bytes;

        public RetainedScope(PageReservation? reservation, long bytes)
        {
            _reservation = reservation;
            _bytes = bytes;
            if (reservation is not null)
            {
                reservation._retained += bytes;
            }
        }

        public void Dispose()
        {
            if (_reservation is not null)
            {
                _reservation._retained -= _bytes;
            }
        }
    }
}

/// <summary>Ends the rendering of a page for which there is no room yet; it is rendered later. Never leaves <see cref="PagesAhead{T}"/>.</summary>
internal sealed class PageDeniedException() : OperationCanceledException("There is no room for the page yet.");
