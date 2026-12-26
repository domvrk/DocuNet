namespace DocuNet.Imaging.Webp;

/// <summary>
/// The least-significant-bit-first reader of a VP8L (lossless WebP) bitstream (RFC 9649 §3.3). Reading past the end of
/// the data yields zero bits and marks the stream as overrun (<see cref="IsEndOfStream"/>), which the decoder checks
/// regularly and turns into an <see cref="ImageCodecException"/>; reads themselves never throw, so a hostile stream
/// costs no more than the pixels it is allowed to describe.
/// </summary>
internal sealed class Vp8LBitReader
{
    private readonly byte[] _data;
    private readonly int _end;
    private readonly long _totalBits;
    private int _position;
    private ulong _value;
    private int _bits;
    private long _consumed;

    public Vp8LBitReader(byte[] data, int offset, int length)
    {
        _data = data;
        _position = offset;
        _end = offset + length;
        _totalBits = length * 8L;
    }

    /// <summary>True once more bits were consumed than the data holds.</summary>
    public bool IsEndOfStream => _consumed > _totalBits;

    /// <summary>Reads <paramref name="count"/> (0 to 24) bits, least significant first.</summary>
    public int ReadBits(int count)
    {
        if (_bits < count)
        {
            Fill();
        }

        int result = (int)(_value & ((1UL << count) - 1));
        _value >>= count;
        _bits -= count;
        _consumed += count;
        return result;
    }

    /// <summary>Returns the next 15 bits (enough for any prefix code) without consuming them.</summary>
    public int Peek15()
    {
        if (_bits < 15)
        {
            Fill();
        }

        return (int)(_value & 0x7FFF);
    }

    /// <summary>Consumes <paramref name="count"/> bits returned by <see cref="Peek15"/>.</summary>
    public void Skip(int count)
    {
        _value >>= count;
        _bits -= count;
        _consumed += count;
    }

    /// <summary>Tops the window up to at least 57 bits; past the end of the data, zero bits are appended.</summary>
    private void Fill()
    {
        while (_bits <= 56)
        {
            if (_position < _end)
            {
                _value |= (ulong)_data[_position++] << _bits;
            }

            _bits += 8;
        }
    }
}
