namespace DocuNet.Core.Documents;

/// <summary>
/// The pixel buffers of rendered pages that are encoded, kept for the pages that follow. The garbage collector takes its time
/// to free such buffers: without reuse, a conversion holds several times the pages it works on.
/// </summary>
/// <remarks>
/// Only the canvas of a page comes from here, because it is filled before anything else happens to it: nothing of an earlier
/// page can show through. Only on a thread with a <see cref="Loan"/> is it a used buffer, which comes back only when
/// <see cref="Loan.Return()"/> or <see cref="Release"/> says that nothing refers to it any more; everywhere else it is a new one
/// that belongs to the caller. Buffers are kept as long as there are users (<see cref="Open"/>), and after that until the
/// garbage collector wants them.
/// </remarks>
/// <param name="maxBytes">The most bytes of buffers, free and on loan, to keep (always one buffer).</param>
internal sealed class PageBuffers(long maxBytes)
{
    [ThreadStatic]
    private static Loan? t_loan;

    /// <summary>Smaller buffers are not worth it: the garbage collector takes those of the large object heap late only.</summary>
    private const int MinLength = 85_000;

    private readonly Lock _gate = new();
    private readonly WeakReference<List<byte[]>> _unused = new([]); // the free buffers while there are no users
    private List<byte[]> _free = []; // the one free for the longest time first
    private long _freeBytes;
    private long _lentBytes;
    private int _users;

    /// <summary>The bytes kept for reuse now (for tests).</summary>
    internal long FreeBytes => Volatile.Read(ref _freeBytes);

    /// <summary>A buffer with any content, for a caller that fills all of it at once.</summary>
    public static byte[] Allocate(int length) => t_loan?.Rent(length) ?? GC.AllocateUninitializedArray<byte>(length);

    /// <summary>
    /// Ends the use of a buffer before the page is finished, for those who know that nothing refers to it any more. Does nothing
    /// for a buffer that is not on loan to this thread.
    /// </summary>
    public static void Release(byte[] buffer) => t_loan?.Return(buffer);

    /// <summary>Adds a user.</summary>
    public void Open()
    {
        lock (_gate)
        {
            if (_users++ == 0 && _unused.TryGetTarget(out List<byte[]>? buffers))
            {
                _free = buffers;
                _freeBytes = buffers.Sum(b => (long)b.Length);
            }
        }
    }

    /// <summary>Removes a user. After the last one the garbage collector may take the buffers.</summary>
    public void Close()
    {
        lock (_gate)
        {
            if (--_users == 0)
            {
                _unused.SetTarget(_free);
                _free = [];
                _freeBytes = 0;
            }
        }
    }

    /// <summary>Lends buffers to what this thread does until the loan is disposed.</summary>
    public Loan Lend()
    {
        var loan = new Loan(this);
        SetLoan(loan);
        return loan;
    }

    private static void SetLoan(Loan? loan) => t_loan = loan;

    private byte[] Take(int length)
    {
        lock (_gate)
        {
            int index = _free.FindLastIndex(buffer => buffer.Length == length);
            if (index >= 0)
            {
                byte[] buffer = RemoveAt(index);
                _lentBytes += buffer.Length;
                return buffer;
            }

            _lentBytes += length;

            // Make room: buffers of a size that is no longer needed get old.
            while (_free.Count > 0 && _freeBytes + _lentBytes > maxBytes)
            {
                RemoveAt(0);
            }
        }

        return GC.AllocateUninitializedArray<byte>(length);
    }

    private byte[] RemoveAt(int index)
    {
        byte[] buffer = _free[index];
        _free.RemoveAt(index);
        _freeBytes -= buffer.Length;
        return buffer;
    }

    private void EndLoan(byte[] buffer, bool keep)
    {
        lock (_gate)
        {
            _lentBytes -= buffer.Length;
            if (keep && _users > 0 && (_free.Count == 0 || _freeBytes + _lentBytes + buffer.Length <= maxBytes))
            {
                _free.Add(buffer);
                _freeBytes += buffer.Length;
            }
        }
    }

    /// <summary>What one page borrows.</summary>
    internal sealed class Loan(PageBuffers owner) : IDisposable
    {
        private readonly List<byte[]> _rented = [];

        public byte[] Rent(int length)
        {
            if (length < MinLength)
            {
                return GC.AllocateUninitializedArray<byte>(length);
            }

            byte[] buffer = owner.Take(length);
            _rented.Add(buffer);
            return buffer;
        }

        /// <summary>Gives one buffer back, if it is on loan.</summary>
        public void Return(byte[] buffer)
        {
            int index = _rented.FindIndex(rented => ReferenceEquals(rented, buffer));
            if (index >= 0)
            {
                _rented.RemoveAt(index);
                owner.EndLoan(buffer, keep: true);
            }
        }

        /// <summary>Gives all buffers back: nothing refers to them any more.</summary>
        public void Return() => End(keep: true);

        /// <summary>Ends the loan. Buffers that were not returned are left to the garbage collector.</summary>
        public void Dispose()
        {
            End(keep: false);
            SetLoan(null);
        }

        private void End(bool keep)
        {
            foreach (byte[] buffer in _rented)
            {
                owner.EndLoan(buffer, keep);
            }

            _rented.Clear();
        }
    }
}
