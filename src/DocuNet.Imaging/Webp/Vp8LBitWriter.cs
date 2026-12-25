using System.Buffers.Binary;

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
        _accumulator |= (ulong)(value & (uint)((1UL << count) - 1)) << _bits;
        _bits += count;
        if (_bits >= 32)
        {
            PutWord((uint)_accumulator);
            _accumulator >>= 32;
            _bits -= 32;
        }
    }

    /// <summary>Pads the last byte with zero bits and returns the bytes written.</summary>
    public byte[] ToArray()
    {
        int rest = (_bits + 7) / 8;
        PutWord((uint)_accumulator);
        _length -= 4 - rest;
        _accumulator = 0;
        _bits = 0;
        return _buffer.AsSpan(0, _length).ToArray();
    }

    private void PutWord(uint value)
    {
        if (_buffer.Length - _length < sizeof(uint))
        {
            Array.Resize(ref _buffer, (int)Math.Min(_buffer.Length * 2L, Array.MaxLength));
        }

        BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(_length), value);
        _length += sizeof(uint);
    }
}
