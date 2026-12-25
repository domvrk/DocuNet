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
    public static byte[] Encode(ReadOnlySpan<byte> data)
    {
        var writer = new BitWriter();
        var table = new Dictionary<int, int>();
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
            if (table.TryGetValue(key, out int code))
            {
                current = code;
                continue;
            }

            Emit(current);
            table[key] = next++;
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

    private sealed class BitWriter
    {
        private readonly MemoryStream _output = new();
        private int _buffer;
        private int _count;

        public void Write(int code, int width)
        {
            _buffer = (_buffer << width) | code;
            _count += width;
            while (_count >= 8)
            {
                _output.WriteByte((byte)(_buffer >> (_count - 8)));
                _count -= 8;
            }

            _buffer &= (1 << _count) - 1;
        }

        public byte[] ToArray()
        {
            if (_count > 0)
            {
                _output.WriteByte((byte)(_buffer << (8 - _count)));
                _count = 0;
            }

            return _output.ToArray();
        }
    }
}
