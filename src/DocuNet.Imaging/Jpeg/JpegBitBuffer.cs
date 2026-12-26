using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace DocuNet.Imaging.Jpeg;

/// <summary>
/// Entropy-coded bits of a scan gathered in pooled memory, most significant first and without byte stuffing, so that they can
/// still be appended to a file at any bit position.
/// </summary>
internal sealed class JpegBitBuffer : IDisposable
{
    private byte[] _bytes = [];
    private int _length;

    /// <summary>The last bits written, of which the low <see cref="_bitCount"/> (fewer than 32) are not in <see cref="_bytes"/> yet.</summary>
    private ulong _bits;
    private int _bitCount;

    /// <summary>
    /// Where each interval ended by <see cref="EndInterval"/> ends, in bits from the start. The next one starts with a whole
    /// byte.
    /// </summary>
    public readonly List<int> IntervalEnds = [];

    /// <summary>The bits of all ended intervals, each padded to whole bytes with zeros, and whole bytes of the next one.</summary>
    public ReadOnlySpan<byte> Bytes => _bytes.AsSpan(0, _length);

    /// <summary>Makes room for <paramref name="bytes"/> more bytes and one <see cref="EndInterval"/>; nothing else grows the buffer.</summary>
    public void Reserve(int bytes)
    {
        int needed = checked(_length + bytes + (2 * sizeof(uint)));
        if (needed <= _bytes.Length)
        {
            return;
        }

        byte[] larger = ArrayPool<byte>.Shared.Rent((int)Math.Min(Array.MaxLength, Math.Max(needed, _bytes.Length * 2L)));
        _bytes.AsSpan(0, _length).CopyTo(larger);
        Dispose();
        _bytes = larger;
    }

    /// <summary>Appends the low <paramref name="count"/> bits (at most 32) of <paramref name="bits"/>, whose other bits are zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(uint bits, int count)
    {
        _bits = (_bits << count) | bits;
        _bitCount += count;
        if (_bitCount >= 32)
        {
            _bitCount -= 32;
            BinaryPrimitives.WriteUInt32BigEndian(_bytes.AsSpan(_length), (uint)(_bits >> _bitCount));
            _length += sizeof(uint);
        }
    }

    /// <summary>Ends a restart interval, or the part of one that is in this buffer.</summary>
    public void EndInterval()
    {
        IntervalEnds.Add(checked((_length * 8) + _bitCount));
        for (; _bitCount > 0; _bitCount -= 8)
        {
            _bytes[_length++] = (byte)((_bits << 8) >> _bitCount);
        }

        _bitCount = 0;
    }

    public void Clear()
    {
        IntervalEnds.Clear();
        _length = 0;
        _bitCount = 0;
    }

    /// <summary>Returns the memory to the pool. The buffer can be used again after <see cref="Clear"/> and <see cref="Reserve"/>.</summary>
    public void Dispose()
    {
        if (_bytes.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(_bytes);
            _bytes = [];
        }
    }
}
