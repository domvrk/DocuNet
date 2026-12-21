namespace DocuNet.Imaging.Webp;

/// <summary>The least-significant-bit-first writer of a VP8L bitstream.</summary>
internal sealed class Vp8LBitWriter
{
    private byte[] _buffer;
    private int _length;
    private ulong _accumulator;
    private int _bits;

    public Vp8LBitWriter(int capacity) => _buffer = new byte[Math.Max(capacity, 256)];

    /// <summary>The number of bits written so far.</summary>
    public long BitCount => (_length * 8L) + _bits;

    /// <summary>Writes the low <paramref name="count"/> (0 to 32) bits of <paramref name="value"/>.</summary>
    public void WriteBits(uint value, int count)
    {
        if (count == 0)
        {
            return;
        }

        _accumulator |= (ulong)(value & (uint)((1UL << count) - 1)) << _bits;
        _bits += count;
        while (_bits >= 8)
        {
            Put((byte)_accumulator);
            _accumulator >>= 8;
            _bits -= 8;
        }
    }

    /// <summary>Pads the last byte with zero bits and returns the bytes written.</summary>
    public byte[] ToArray()
    {
        if (_bits > 0)
        {
            Put((byte)_accumulator);
            _accumulator = 0;
            _bits = 0;
        }

        return _buffer.AsSpan(0, _length).ToArray();
    }

    private void Put(byte value)
    {
        if (_length == _buffer.Length)
        {
            Array.Resize(ref _buffer, (int)Math.Min(_buffer.Length * 2L, Array.MaxLength));
        }

        _buffer[_length++] = value;
    }
}
