using System.Buffers;
using System.Numerics;

namespace DocuNet.Pdf.Filters;

/// <summary>
/// A growable byte buffer for filter output that enforces the decode budget before every write.
/// </summary>
/// <remarks>
/// <para>
/// The output is collected in pooled segments that are never copied while growing; <see cref="ToArray"/> joins them once,
/// into an array of exactly the decoded size. No segment is larger than what is left of the budget.
/// </para>
/// <para>
/// When the decoded size is known beforehand, the output is written straight into an array of that size instead, which
/// <see cref="ToArray"/> returns without any copy. The size is only a hint: longer output continues in pooled segments,
/// shorter output is trimmed, and the budget applies either way.
/// </para>
/// </remarks>
internal sealed class PdfOutputBuffer : IDisposable
{
    private const int MinSegmentBytes = 256;
    private const int MaxSegmentBytes = 1024 * 1024;

    private readonly PdfFilterContext _context;
    private readonly string _filterName;
    private readonly int _limit;
    private readonly ArrayPool<byte> _pool;

    // The array of the known size, which is handed out as the result and therefore never pooled.
    private readonly byte[]? _exact;

    // Segments before the current one; each is filled completely.
    private readonly List<byte[]> _filled = [];
    private byte[] _current;
    private int _currentCount;
    private int _count;

    /// <summary>Creates a buffer.</summary>
    /// <param name="context">The decode budget.</param>
    /// <param name="filterName">The filter named in budget errors.</param>
    /// <param name="estimatedLength">A guess of the output size, used to choose the size of the first pooled segment.</param>
    /// <param name="knownLength">The output size when it is known (and plausible for the input), otherwise 0.</param>
    /// <param name="pool">The pool to rent segments from; the shared pool by default.</param>
    public PdfOutputBuffer(
        PdfFilterContext context, string filterName, long estimatedLength, long knownLength = 0, ArrayPool<byte>? pool = null)
    {
        _context = context;
        _filterName = filterName;
        _limit = context.MaxDecodedBytes;
        _pool = pool ?? ArrayPool<byte>.Shared;
        if (knownLength > 0 && knownLength <= Math.Min(_limit, Array.MaxLength))
        {
            // Only bytes that were written are ever handed out, so the array need not be cleared.
            _exact = GC.AllocateUninitializedArray<byte>((int)knownLength);
            _current = _exact;
        }
        else
        {
            _current = RentSegment(estimatedLength);
        }
    }

    public int Count => _count;

    public void Add(byte value)
    {
        Reserve(1);
        if (_currentCount == _current.Length)
        {
            NextSegment();
        }

        _current[_currentCount++] = value;
        _count++;
    }

    public void Add(ReadOnlySpan<byte> values)
    {
        Reserve(values.Length);
        while (!values.IsEmpty)
        {
            Span<byte> free = FreeSpace(values.Length);
            values[..free.Length].CopyTo(free);
            values = values[free.Length..];
        }
    }

    public void AddRepeated(byte value, int repeat)
    {
        Reserve(repeat);
        while (repeat > 0)
        {
            Span<byte> free = FreeSpace(repeat);
            free.Fill(value);
            repeat -= free.Length;
        }
    }

    /// <summary>The output, in an array of exactly its size.</summary>
    public byte[] ToArray()
    {
        if (_exact is not null && _count == _exact.Length)
        {
            return _exact;
        }

        if (_count == 0)
        {
            return [];
        }

        byte[] result = GC.AllocateUninitializedArray<byte>(_count);
        int position = 0;
        foreach (byte[] segment in _filled)
        {
            segment.CopyTo(result, position);
            position += segment.Length;
        }

        _current.AsSpan(0, _currentCount).CopyTo(result.AsSpan(position));
        return result;
    }

    /// <summary>Returns the pooled segments. Arrays handed out by <see cref="ToArray"/> stay valid.</summary>
    public void Dispose()
    {
        foreach (byte[] segment in _filled)
        {
            Return(segment);
        }

        _filled.Clear();
        Return(_current);
        _current = [];
        _currentCount = 0;
        _count = 0;
    }

    /// <summary>Charges the meter and checks the budget for <paramref name="extra"/> more bytes, before any is written.</summary>
    private void Reserve(int extra)
    {
        _context.Meter?.Charge(extra);
        if (extra > _limit - _count)
        {
            _context.EnsureWithinBudget((long)_count + extra, _filterName);
        }
    }

    /// <summary>Claims up to <paramref name="wanted"/> (at least one) contiguous bytes, which the caller must fill.</summary>
    private Span<byte> FreeSpace(int wanted)
    {
        if (_currentCount == _current.Length)
        {
            NextSegment();
        }

        Span<byte> free = _current.AsSpan(_currentCount, Math.Min(wanted, _current.Length - _currentCount));
        _currentCount += free.Length;
        _count += free.Length;
        return free;
    }

    private void NextSegment()
    {
        byte[] next = RentSegment(_current.Length * 2L);
        _filled.Add(_current);
        _current = next;
        _currentCount = 0;
    }

    /// <summary>
    /// Rents a segment of about <paramref name="wanted"/> bytes that is no larger than the remaining budget. Pools round
    /// requests up to a power of two, so near the limit the request is the power of two below what remains (except that
    /// pools have no arrays under 16 bytes).
    /// </summary>
    private byte[] RentSegment(long wanted)
    {
        uint size = BitOperations.RoundUpToPowerOf2((uint)Math.Clamp(wanted, MinSegmentBytes, MaxSegmentBytes));
        uint remaining = (uint)Math.Max(_limit - _count, 1);
        if (size > remaining)
        {
            size = 1u << BitOperations.Log2(remaining);
        }

        return _pool.Rent((int)size);
    }

    private void Return(byte[] segment)
    {
        if (!ReferenceEquals(segment, _exact))
        {
            _pool.Return(segment);
        }
    }
}
