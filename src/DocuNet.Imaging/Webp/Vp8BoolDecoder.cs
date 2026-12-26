using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace DocuNet.Imaging.Webp;

/// <summary>
/// The boolean entropy decoder of VP8 (RFC 6386 §7). Past the end of its data it reads zero bytes; <see cref="IsOverrun"/>
/// reports a partition whose decoding needed bits beyond its end, which libwebp rejects as a premature end of data.
/// </summary>
internal sealed class Vp8BoolDecoder
{
    private const int ReadAheadBits = 40;

    private readonly byte[] _data;
    private readonly int _end;
    private int _position;

    // The value compared with the split, in the upper 24 bits, then up to 40 bits read ahead, _bits of them valid; when
    // that is negative, the value itself lacks bits. A partition that starts with 0xFF, which no encoder writes, makes the
    // value larger than the range: it then grows until it overflows, so its width is part of what such a file decodes to.
    private ulong _value;
    private int _bits = -8;
    private uint _range = 255;
    private int _overrun;

    public Vp8BoolDecoder(byte[] data, int offset, int length)
    {
        _data = data;
        _position = offset;
        _end = offset + length;
    }

    /// <summary>
    /// True when the bits decoded so far reach past the end of the partition: when more bits were shifted out than it has
    /// before its last byte (the same point at which libwebp's bit reader reports end of file). Zero bytes that were only
    /// read ahead do not count.
    /// </summary>
    public bool IsOverrun => 8L * (_position - _end + _overrun) > _bits;

    /// <summary>Reads one boolean whose probability of being false is <paramref name="probability"/>/256.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ReadBool(int probability)
    {
        if (_bits < 0)
        {
            ReadAhead();
        }

        uint split = 1 + (((_range - 1) * (uint)probability) >> 8);
        ulong bigSplit = (ulong)split << ReadAheadBits;
        if (_value < bigSplit)
        {
            Normalize(split);
            return false;
        }

        _value -= bigSplit;
        Normalize(_range - split);
        return true;
    }

    /// <summary>Scales the range back to at least 128, which takes as many bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Normalize(uint range)
    {
        int shift = BitOperations.LeadingZeroCount(range) - 24;
        _range = range << shift;
        _value <<= shift;
        _bits -= shift;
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

    /// <summary>Appends the next 4 bytes, or the next one near the end of the partition.</summary>
    private void ReadAhead()
    {
        if (_end - _position >= sizeof(uint))
        {
            _value |= (ulong)BinaryPrimitives.ReadUInt32BigEndian(_data.AsSpan(_position)) << (ReadAheadBits - 32 - _bits);
            _bits += 32;
            _position += sizeof(uint);
            return;
        }

        if (_position < _end)
        {
            _value |= (ulong)_data[_position++] << (ReadAheadBits - 8 - _bits);
        }
        else
        {
            _overrun++;
        }

        _bits += 8;
    }
}
