namespace DocuNet.Pdf.Filters;

/// <summary>
/// A growable byte buffer for filter output that enforces the decode budget before every growth step.
/// </summary>
internal sealed class PdfOutputBuffer
{
    private readonly PdfFilterContext _context;
    private readonly string _filterName;
    private byte[] _buffer;
    private int _count;

    public PdfOutputBuffer(PdfFilterContext context, string filterName, long expectedLength)
    {
        _context = context;
        _filterName = filterName;
        int minInitial = Math.Min(16, context.MaxDecodedBytes);
        _buffer = new byte[(int)Math.Clamp(expectedLength, minInitial, context.MaxDecodedBytes)];
    }

    public int Count => _count;

    public void Add(byte value)
    {
        _context.Meter?.Charge(1);
        Reserve(1);
        _buffer[_count++] = value;
    }

    public void Add(ReadOnlySpan<byte> values)
    {
        _context.Meter?.Charge(values.Length);
        Reserve(values.Length);
        values.CopyTo(_buffer.AsSpan(_count));
        _count += values.Length;
    }

    public void AddRepeated(byte value, int repeat)
    {
        _context.Meter?.Charge(repeat);
        Reserve(repeat);
        _buffer.AsSpan(_count, repeat).Fill(value);
        _count += repeat;
    }

    public byte[] ToArray() => _count == _buffer.Length ? _buffer : _buffer.AsSpan(0, _count).ToArray();

    private void Reserve(int extra)
    {
        long required = (long)_count + extra;
        if (required <= _buffer.Length)
        {
            return;
        }

        _context.EnsureWithinBudget(required, _filterName);
        long grown = Math.Min(Math.Max(required, (long)_buffer.Length * 2), _context.MaxDecodedBytes);
        Array.Resize(ref _buffer, (int)grown);
    }
}
