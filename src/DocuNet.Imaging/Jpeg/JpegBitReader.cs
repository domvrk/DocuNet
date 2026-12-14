namespace DocuNet.Imaging.Jpeg;

/// <summary>
/// Reads entropy-coded bits MSB-first, removing the stuffed <c>00</c> after every <c>FF</c> data byte.
/// </summary>
/// <remarks>
/// Once a marker (or the end of the data) is reached, the buffer is padded with zero bits so that table
/// lookups can always peek a full byte, but those padding bits are tracked separately from the real data:
/// consuming any of them means the entropy-coded segment ended too early, which raises an
/// <see cref="ImageCodecException"/> instead of silently decoding fabricated zeros.
/// </remarks>
internal ref struct JpegBitReader
{
    private readonly ReadOnlySpan<byte> _data;
    private ulong _buffer;
    private int _bitCount;   // bits in the buffer, real data and padding
    private int _paddingBits; // trailing zero bits appended after the end of the data

    public JpegBitReader(ReadOnlySpan<byte> data, int position)
    {
        _data = data;
        Position = position;
    }

    /// <summary>Index of the next unread byte (at a marker's <c>FF</c> once <see cref="AtMarker"/> is set).</summary>
    public int Position { get; private set; }

    /// <summary>True once a marker (or the end of the data) has been reached.</summary>
    public bool AtMarker { get; private set; }

    /// <summary>Returns the next <paramref name="count"/> bits without consuming them (may include padding).</summary>
    public int Peek(int count)
    {
        if (_bitCount < count)
        {
            Fill();
        }

        return (int)(_buffer >> (_bitCount - count)) & ((1 << count) - 1);
    }

    /// <summary>Consumes <paramref name="count"/> previously peeked bits, which must all be real data.</summary>
    public void Skip(int count)
    {
        if (count > _bitCount - _paddingBits)
        {
            throw new ImageCodecException("JPEG: entropy-coded data ends prematurely (truncated scan or unexpected marker)");
        }

        _bitCount -= count;
    }

    public int ReadBits(int count)
    {
        if (count == 0)
        {
            return 0;
        }

        int value = Peek(count);
        Skip(count);
        return value;
    }

    /// <summary>Reads <paramref name="size"/> magnitude bits and sign-extends them (T.81 F.2.2.1 EXTEND).</summary>
    public int ReceiveExtend(int size)
    {
        if (size == 0)
        {
            return 0;
        }

        int value = ReadBits(size);
        return value < 1 << (size - 1) ? value - (1 << size) + 1 : value;
    }

    /// <summary>
    /// Handles a restart interval boundary: drops the remaining padding bits of the interval and consumes the
    /// restart marker, which must be exactly <c>RST<paramref name="expected"/></c> (optionally preceded by
    /// <c>FF</c> fill bytes).
    /// </summary>
    /// <exception cref="ImageCodecException">The interval holds extra data, or the marker is missing or out of sequence.</exception>
    public void Restart(int expected)
    {
        if (_bitCount - _paddingBits >= 8)
        {
            throw new ImageCodecException("JPEG: unexpected data before a restart marker");
        }

        _buffer = 0;
        _bitCount = 0;
        _paddingBits = 0;
        AtMarker = false;

        int pos = Position;
        while (pos + 2 < _data.Length && _data[pos] == 0xFF && _data[pos + 1] == 0xFF)
        {
            pos++; // fill bytes
        }

        if (pos + 1 >= _data.Length || _data[pos] != 0xFF || _data[pos + 1] != 0xD0 + expected)
        {
            throw new ImageCodecException($"JPEG: missing or out-of-sequence restart marker (expected RST{expected})");
        }

        Position = pos + 2;
    }

    /// <summary>
    /// Verifies that a completed scan consumed all of its entropy-coded bytes and sits cleanly at the next marker
    /// (allowing optional <c>FF</c> fill bytes before the marker).
    /// </summary>
    /// <exception cref="ImageCodecException">Extra entropy data remains, or no marker terminates the scan.</exception>
    public void FinishScan()
    {
        if (_bitCount - _paddingBits >= 8)
        {
            throw new ImageCodecException("JPEG: unexpected trailing data at the end of a scan");
        }

        int pos = Position;
        while (pos + 2 < _data.Length && _data[pos] == 0xFF && _data[pos + 1] == 0xFF)
        {
            pos++; // fill bytes
        }

        // If EOF was reached with no unread bytes left, let the outer marker loop report the missing EOI cleanly.
        if (pos == _data.Length)
        {
            Position = pos;
            return;
        }

        if (pos + 1 >= _data.Length || _data[pos] != 0xFF || _data[pos + 1] is 0x00 or 0xFF)
        {
            throw new ImageCodecException("JPEG: scan is not terminated by a marker");
        }

        Position = pos;
    }

    private void Fill()
    {
        while (_bitCount <= 56)
        {
            byte next = 0;
            if (!AtMarker)
            {
                if (Position >= _data.Length)
                {
                    AtMarker = true;
                }
                else if (_data[Position] != 0xFF)
                {
                    next = _data[Position++];
                }
                else if (Position + 1 < _data.Length && _data[Position + 1] == 0x00)
                {
                    next = 0xFF;
                    Position += 2;
                }
                else
                {
                    AtMarker = true;
                }
            }

            if (AtMarker)
            {
                _paddingBits += 8;
            }

            _buffer = (_buffer << 8) | next;
            _bitCount += 8;
        }
    }
}
