using System.Buffers.Binary;
using System.Runtime.CompilerServices;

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

        return Extend(ReadBits(size), size);
    }

    /// <summary>
    /// Decodes the AC coefficients of a block from zigzag position <paramref name="k"/> to <paramref name="end"/>, for as long
    /// as single lookups in <paramref name="table"/> (see <see cref="JpegHuffmanTable.Coefficients"/>) resolve them.
    /// </summary>
    /// <returns>
    /// A position past <paramref name="end"/> when the block is complete, else the position reached. The symbol there is still
    /// unread and has to be decoded bit by bit: its code is long, it stands for something else, or it is an error.
    /// </returns>
    /// <remarks>
    /// Nothing is read ahead that decoding symbol by symbol would not also have read by then, so what <see cref="Restart"/>
    /// and <see cref="FinishScan"/> find after damaged data does not depend on this shortcut.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public int ReadCoefficients<TBlock>(ReadOnlySpan<int> table, int k, int end, scoped TBlock block)
        where TBlock : struct, ICoefficientBlock, allows ref struct
    {
        // Local copies stay in registers. The unread bits are at the top of `bits`, with zeros below them.
        int count = _bitCount;
        ulong bits = count == 0 ? 0 : _buffer << (64 - count);
        while (k <= end)
        {
            if (count < 8)
            {
                _buffer = bits >> (64 - count);
                _bitCount = count;
                Fill(); // to 57 bits or more
                count = _bitCount;
                bits = _buffer << (64 - count);
            }

            int entry = table[(int)(bits >> (64 - JpegHuffmanTable.CoefficientLookupBits))];
            int length = entry & 0xFF;
            int position = k + ((entry >> 12) & 15);
            if (length == 0 || length > count - _paddingBits || position > end)
            {
                break;
            }

            int value = entry >> 16;
            int size = (entry >> 8) & 15;
            if (size != 0)
            {
                value = Extend((int)((bits << (length - size)) >> (64 - size)), size);
            }

            bits <<= length;
            count -= length;
            if (value == 0)
            {
                k = end + 1; // end of block
                break;
            }

            block.Set(position, value);
            k = position + 1;
        }

        _buffer = bits >> (64 - count);
        _bitCount = count;
        return k;
    }

    /// <summary>The signed value coded by <paramref name="size"/> magnitude bits (T.81 F.2.2.1 EXTEND).</summary>
    public static int Extend(int bits, int size) => bits < 1 << (size - 1) ? bits - (1 << size) + 1 : bits;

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
        // The usual case of the loop below in one step: the next bytes hold no FF, so they are all data.
        if (!AtMarker && Position + 8 <= _data.Length)
        {
            ulong next8 = BinaryPrimitives.ReadUInt64BigEndian(_data[Position..]);
            ulong zeroIfFF = ~next8;
            if (((zeroIfFF - 0x0101010101010101) & next8 & 0x8080808080808080) == 0)
            {
                int bytes = (64 - _bitCount) / 8;
                _buffer = bytes == 8 ? next8 : (_buffer << (bytes * 8)) | (next8 >> (64 - (bytes * 8)));
                _bitCount += bytes * 8;
                Position += bytes;
                return;
            }
        }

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

/// <summary>Takes the coefficients of a block from <see cref="JpegBitReader.ReadCoefficients"/>.</summary>
internal interface ICoefficientBlock
{
    /// <summary>Stores a nonzero coefficient.</summary>
    /// <param name="position">Its zigzag position.</param>
    /// <param name="value">Its value as coded, of at most 10 bits.</param>
    void Set(int position, int value);
}
