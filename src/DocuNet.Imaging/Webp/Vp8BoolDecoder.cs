using System.Numerics;

namespace DocuNet.Imaging.Webp;

/// <summary>
/// The boolean entropy decoder of VP8 (RFC 6386 §7). Past the end of its data it reads zero bytes; <see cref="IsOverrun"/>
/// reports a partition whose decoding needed bits beyond its end, which libwebp rejects as a premature end of data.
/// </summary>
internal sealed class Vp8BoolDecoder
{
    private readonly byte[] _data;
    private readonly int _end;
    private int _position;
    private uint _value;
    private uint _range = 255;
    private int _bitCount;
    private int _overrun;

    public Vp8BoolDecoder(byte[] data, int offset, int length)
    {
        _data = data;
        _position = offset;
        _end = offset + length;
        _value = (uint)((NextByte() << 8) | NextByte());
    }

    /// <summary>
    /// True when the bits decoded so far reach past the end of the partition. The 16-bit window holds one byte ahead of
    /// the bits in use, so one byte read past the end is legitimate as long as none of its bits was shifted in
    /// (the same point at which libwebp's bit reader reports end of file).
    /// </summary>
    public bool IsOverrun => _overrun > 1 || (_overrun == 1 && _bitCount > 0);

    /// <summary>Reads one boolean whose probability of being false is <paramref name="probability"/>/256.</summary>
    public bool ReadBool(int probability)
    {
        uint split = 1 + (((_range - 1) * (uint)probability) >> 8);
        uint bigSplit = split << 8;
        bool bit;
        if (_value >= bigSplit)
        {
            bit = true;
            _range -= split;
            _value -= bigSplit;
        }
        else
        {
            bit = false;
            _range = split;
        }

        if (_range < 128)
        {
            int shift = BitOperations.LeadingZeroCount(_range) - 24;
            _value <<= shift;
            _range <<= shift;
            _bitCount += shift;
            if (_bitCount >= 8)
            {
                _bitCount -= 8;
                _value |= (uint)NextByte() << _bitCount;
            }
        }

        return bit;
    }

    /// <summary>Reads an unsigned <paramref name="bits"/>-bit literal, most significant bit first (RFC 6386 §8.2).</summary>
    public int ReadLiteral(int bits)
    {
        int value = 0;
        while (bits-- > 0)
        {
            value = (value << 1) | (ReadBool(128) ? 1 : 0);
        }

        return value;
    }

    /// <summary>Reads a <paramref name="bits"/>-bit magnitude followed by a sign bit.</summary>
    public int ReadSignedLiteral(int bits)
    {
        int value = ReadLiteral(bits);
        return ReadBool(128) ? -value : value;
    }

    /// <summary>Reads a flag, then a signed literal when the flag is set (0 otherwise).</summary>
    public int ReadOptionalSigned(int bits) => ReadBool(128) ? ReadSignedLiteral(bits) : 0;

    private int NextByte()
    {
        if (_position < _end)
        {
            return _data[_position++];
        }

        _overrun++;
        return 0;
    }
}
