namespace DocuNet.Imaging.Tiff;

/// <summary>TIFF LZW (TIFF 6.0 §13): 9-12 bit codes packed MSB first, 256 = clear table, 257 = end of information.</summary>
/// <remarks>
/// The code width grows one code "early": the decoder switches to n + 1 bits as soon as its next free table
/// entry reaches 2^n - 1 (511, 1023, 2047), which is what every TIFF writer does.
/// </remarks>
internal static class TiffLzw
{
    private const int ClearCode = 256;
    private const int EndCode = 257;
    private const int FirstFree = 258;
    private const int TableSize = 4096;

    /// <summary>
    /// Decodes into <paramref name="output"/>, returning the bytes produced. Decoding stops at the
    /// end-of-information code or once the output is exactly full; it returns fewer bytes only when the input
    /// runs out first (a truncated strip).
    /// </summary>
    /// <param name="input">The LZW-coded strip.</param>
    /// <param name="output">Receives the decoded bytes.</param>
    /// <param name="scratch">Dictionary buffers, reused across strips to avoid per-strip allocations.</param>
    /// <param name="cancellationToken">Checked every few thousand codes.</param>
    /// <exception cref="ImageCodecException">The data is corrupt, or a string would run past the end of the output.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static int Decode(ReadOnlySpan<byte> input, Span<byte> output, Scratch scratch, CancellationToken cancellationToken = default)
    {
        if (input.Length >= 2 && input[0] == 0 && (input[1] & 1) != 0)
        {
            throw new ImageCodecException("TIFF: old-style (pre-6.0, LSB-first) LZW is not supported");
        }

        // A table entry is (prefix code, final byte); strings are rebuilt back to front by following prefixes.
        // Entries 0..255 are the fixed single-byte strings set up once by Scratch; only 258+ are rewritten here.
        short[] prefix = scratch.Prefix;
        byte[] suffix = scratch.Suffix;
        short[] length = scratch.Length;
        byte[] first = scratch.First;

        int next = FirstFree;
        int width = 9;
        int previous = -1;
        int o = 0;
        long bitPos = 0;
        long totalBits = input.Length * 8L;
        uint codes = 0;

        while (o < output.Length && bitPos + width <= totalBits)
        {
            if ((codes++ & 0xFFF) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            int code = ReadCode(input, bitPos, width);
            bitPos += width;

            if (code == EndCode)
            {
                break;
            }

            if (code == ClearCode)
            {
                next = FirstFree;
                width = 9;
                previous = -1;
                continue;
            }

            if (previous < 0)
            {
                if (code > 255)
                {
                    throw new ImageCodecException("TIFF: corrupt LZW data (first code after a clear must be a literal)");
                }

                output[o++] = (byte)code;
                previous = code;
                continue;
            }

            byte firstByte;
            if (code < next)
            {
                firstByte = first[code];
            }
            else if (code == next)
            {
                firstByte = first[previous]; // the KwKwK case: the code being defined right now
            }
            else
            {
                throw new ImageCodecException("TIFF: corrupt LZW data (code not yet defined)");
            }

            if (next < TableSize)
            {
                prefix[next] = (short)previous;
                suffix[next] = firstByte;
                length[next] = (short)(length[previous] + 1);
                first[next] = first[previous];
                next++;
                if (next >= (1 << width) - 1 && width < 12)
                {
                    width++;
                }
            }

            o = WriteString(code, prefix, suffix, length, output, o);
            previous = code;
        }

        return o;
    }

    internal static int ByteIndexForBit(long bitPos) => (int)(bitPos >> 3);

    internal static int ReadCode(ReadOnlySpan<byte> input, long bitPos, int width)
    {
        // Gather the (at most three) bytes spanned by the code.
        int byteIndex = ByteIndexForBit(bitPos);
        int value = input[byteIndex] << 16;
        if (byteIndex + 1 < input.Length)
        {
            value |= input[byteIndex + 1] << 8;
        }

        if (byteIndex + 2 < input.Length)
        {
            value |= input[byteIndex + 2];
        }

        return (value >> (24 - (int)(bitPos & 7) - width)) & ((1 << width) - 1);
    }

    /// <summary>Writes the string for <paramref name="code"/>; returns the new position.</summary>
    /// <exception cref="ImageCodecException">The string does not fit in the remaining output.</exception>
    private static int WriteString(int code, short[] prefix, byte[] suffix, short[] length, Span<byte> output, int o)
    {
        int len = length[code];
        if (len > output.Length - o)
        {
            throw new ImageCodecException("TIFF: LZW data decodes to more bytes than the strip holds");
        }

        int end = o + len;
        for (int pos = end - 1; pos >= o; pos--)
        {
            output[pos] = suffix[code];
            code = prefix[code];
        }

        return end;
    }

    /// <summary>Encodes <paramref name="data"/> as one LZW stream (clear code first, end-of-information last).</summary>
    /// <param name="data">The bytes to encode.</param>
    /// <param name="scratch">
    /// The string table and output buffer, reused across strips to avoid per-strip allocations. It carries nothing from one
    /// strip to the next, but must not be used by two threads at once.
    /// </param>
    public static byte[] Encode(ReadOnlySpan<byte> data, EncodeScratch scratch)
    {
        BitWriter writer = scratch.Writer;
        StringHash table = scratch.Strings;
        writer.Reset();
        table.Clear();
        int next = FirstFree;
        int width = 9;

        // Every emitted data code reserves a table slot, keeping "next" one ahead of the decoder's counter:
        // the decoder reads each code at the width it has after defining the previous entry.
        void Emit(int code)
        {
            if (next >= 1 << width && width < 12)
            {
                width++;
            }

            writer.Write(code, width);
        }

        Emit(ClearCode);
        int current = -1;
        foreach (byte b in data)
        {
            if (current < 0)
            {
                current = b;
                continue;
            }

            int key = (current << 8) | b;
            int slot = table.Find(key, out int code);
            if (code >= 0)
            {
                current = code;
                continue;
            }

            Emit(current);
            table.Set(slot, key, next++);
            current = b;

            if (next == TableSize - 2)
            {
                Emit(ClearCode);
                table.Clear();
                next = FirstFree;
                width = 9;
            }
        }

        if (current >= 0)
        {
            Emit(current);
            next++;
        }

        Emit(EndCode);
        return writer.ToArray();
    }

    /// <summary>The decoder's string table, allocated once and reused for every strip of a file.</summary>
    internal sealed class Scratch
    {
        public Scratch()
        {
            for (int i = 0; i < 256; i++)
            {
                Suffix[i] = (byte)i;
                First[i] = (byte)i;
                Length[i] = 1;
            }
        }

        public short[] Prefix { get; } = new short[TableSize];
        public byte[] Suffix { get; } = new byte[TableSize];
        public short[] Length { get; } = new short[TableSize];
        public byte[] First { get; } = new byte[TableSize];
    }

    /// <summary>The encoder's string table and output buffer, allocated once and reused for every strip of a file.</summary>
    internal sealed class EncodeScratch
    {
        internal StringHash Strings { get; } = new();
        internal BitWriter Writer { get; } = new();
    }

    /// <summary>
    /// The encoder's string table: an open-addressing hash from (prefix code, byte) to code. It has twice as many slots as
    /// there are codes, so it is never more than half full and probing always ends at a free slot.
    /// </summary>
    internal sealed class StringHash
    {
        private const int SizeBits = 13;

        private readonly int[] _keys = new int[1 << SizeBits]; // key + 1, so that 0 is free
        private readonly short[] _codes = new short[1 << SizeBits];

        /// <summary>
        /// Looks up <paramref name="key"/>; returns its slot, or the free one to pass to <see cref="Set"/> when
        /// <paramref name="code"/> is -1.
        /// </summary>
        public int Find(int key, out int code)
        {
            int[] keys = _keys;
            int slot = (int)(((uint)key * 2654435761u) >> (32 - SizeBits));
            while (keys[slot] != 0)
            {
                if (keys[slot] == key + 1)
                {
                    code = _codes[slot];
                    return slot;
                }

                slot = (slot + 1) & ((1 << SizeBits) - 1);
            }

            code = -1;
            return slot;
        }

        public void Set(int slot, int key, int code)
        {
            _keys[slot] = key + 1;
            _codes[slot] = (short)code;
        }

        public void Clear() => Array.Clear(_keys);
    }

    /// <summary>Packs codes MSB first into a growing buffer that is kept between strips.</summary>
    internal sealed class BitWriter
    {
        private byte[] _output = new byte[4096];
        private int _length;
        private int _buffer;
        private int _count;

        public void Reset()
        {
            _length = 0;
            _buffer = 0;
            _count = 0;
        }

        public void Write(int code, int width)
        {
            _buffer = (_buffer << width) | code;
            _count += width;
            while (_count >= 8)
            {
                WriteByte((byte)(_buffer >> (_count - 8)));
                _count -= 8;
            }

            _buffer &= (1 << _count) - 1;
        }

        /// <summary>Pads the last byte with zero bits and returns a copy of the output.</summary>
        public byte[] ToArray()
        {
            if (_count > 0)
            {
                WriteByte((byte)(_buffer << (8 - _count)));
                _count = 0;
            }

            return _output.AsSpan(0, _length).ToArray();
        }

        private void WriteByte(byte value)
        {
            if (_length == _output.Length)
            {
                // Doubles, up to the largest array the runtime allows; beyond that Resize throws as a MemoryStream would.
                Array.Resize(ref _output, (int)Math.Max(_length + 1L, Math.Min(_length * 2L, Array.MaxLength)));
            }

            _output[_length++] = value;
        }
    }
}
