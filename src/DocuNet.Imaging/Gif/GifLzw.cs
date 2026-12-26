using System.Runtime.CompilerServices;

namespace DocuNet.Imaging.Gif;

/// <summary>
/// GIF LZW (GIF89a appendix F): variable-width codes packed LSB first into sub-blocks of at most 255 bytes.
/// </summary>
/// <remarks>
/// With a minimum code size of n, codes 0 .. 2^n - 1 are the color indices, 2^n clears the table and 2^n + 1 ends the
/// data; further codes name strings as they are defined. Codes start n + 1 bits wide and grow when the decoder's next
/// free entry needs another bit, up to 12 bits. A full table (4096 entries) stays in use until a clear code ("deferred clear").
/// </remarks>
internal static class GifLzw
{
    public const int MinCodeSize = 2;
    public const int MaxCodeSize = 8;

    private const int MaxWidth = 12;
    private const int TableSize = 1 << MaxWidth;

    /// <summary>How many codes are decoded between two checks for cancellation (a code is at most 4096 pixels).</summary>
    private const int DecodeCheckInterval = 1 << 12;

    /// <summary>How many pixels are encoded between two checks for cancellation.</summary>
    private const int EncodeCheckInterval = 1 << 16;

    /// <summary>Decodes one image, filling <paramref name="output"/> exactly. Codes after the last pixel are not read.</summary>
    /// <param name="data">The file.</param>
    /// <param name="offset">Where the first sub-block starts; the chain of sub-blocks must be complete.</param>
    /// <param name="minimumCodeSize">The LZW minimum code size, 2..8.</param>
    /// <param name="output">Receives one color index per pixel.</param>
    /// <param name="table">The string table, reused between images.</param>
    /// <param name="cancellationToken">Checked at the start and regularly while decoding.</param>
    /// <exception cref="ImageCodecException">The codes are corrupt, or end before (or run past) the last pixel.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static void Decode(
        ReadOnlySpan<byte> data, int offset, int minimumCodeSize, Span<byte> output, StringTable table, CancellationToken cancellationToken)
    {
        var reader = new CodeReader(data, offset);
        short[] prefix = table.Prefix;
        byte[] suffix = table.Suffix;
        byte[] first = table.First;
        short[] length = table.Length;
        int clearCode = 1 << minimumCodeSize;
        table.Reset(clearCode);

        int next = clearCode + 2;
        int width = minimumCodeSize + 1;
        int previous = -1;
        int o = 0;
        int untilCheck = 0;
        while (o < output.Length)
        {
            // Counts codes, not pixels: clear codes produce none, so a file may hold any number of them.
            if (untilCheck-- == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                untilCheck = DecodeCheckInterval;
            }

            int code = reader.Read(width);
            if (code < 0 || code == clearCode + 1)
            {
                throw new ImageCodecException($"GIF: the LZW data ends after {o} of {output.Length} pixels");
            }

            if (code == clearCode)
            {
                next = clearCode + 2;
                width = minimumCodeSize + 1;
                previous = -1;
                continue;
            }

            if (previous < 0)
            {
                if (code > clearCode)
                {
                    throw new ImageCodecException("GIF: corrupt LZW data (the first code must be a color index)");
                }
            }
            else if (code > next || (code == next && next == TableSize))
            {
                throw new ImageCodecException("GIF: corrupt LZW data (code not yet defined)");
            }
            else if (next < TableSize)
            {
                prefix[next] = (short)previous;
                suffix[next] = first[code == next ? previous : code]; // equal: the code being defined right now (KwKwK)
                first[next] = first[previous];
                length[next] = (short)(length[previous] + 1);
                next++;
                if (next == 1 << width && width < MaxWidth)
                {
                    width++;
                }
            }

            int count = length[code];
            if (count > output.Length - o)
            {
                throw new ImageCodecException("GIF: the LZW data decodes to more pixels than the frame has");
            }

            // Strings are rebuilt back to front by following the prefixes.
            int entry = code;
            for (int position = o + count - 1; position >= o; position--)
            {
                output[position] = suffix[entry];
                entry = prefix[entry];
            }

            o += count;
            previous = code;
        }
    }

    /// <summary>Writes the minimum code size byte, the sub-blocks holding <paramref name="indices"/> and the block terminator.</summary>
    /// <param name="indices">One color index per pixel (at least one), each below 2^<paramref name="minimumCodeSize"/>.</param>
    /// <param name="minimumCodeSize">The LZW minimum code size, 2..8.</param>
    /// <param name="output">The output.</param>
    /// <param name="cancellationToken">Checked at the start and regularly while encoding.</param>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Encode(ReadOnlySpan<byte> indices, int minimumCodeSize, Stream output, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        output.WriteByte((byte)minimumCodeSize);
        var writer = new CodeWriter(output);
        var strings = new StringHash();
        int clearCode = 1 << minimumCodeSize;
        int next = clearCode + 2;
        int width = minimumCodeSize + 1;

        writer.Write(clearCode, width);
        int current = indices[0];
        for (int i = 1; i < indices.Length; i++)
        {
            if (i % EncodeCheckInterval == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            byte index = indices[i];
            int key = (current << 8) | index;
            int slot = strings.Find(key, out int code);
            if (code >= 0)
            {
                current = code;
                continue;
            }

            writer.Write(current, width);
            current = index;
            if (next == TableSize)
            {
                writer.Write(clearCode, width);
                strings.Clear();
                next = clearCode + 2;
                width = minimumCodeSize + 1;
                continue;
            }

            if (next == 1 << width)
            {
                width++; // the decoder, one entry behind, has just defined the last entry that fits the old width
            }

            strings.Set(slot, key, next++);
        }

        writer.Write(current, width);
        if (next == 1 << width && width < MaxWidth)
        {
            width++;
        }

        writer.Write(clearCode + 1, width);
        writer.Finish();
    }

    /// <summary>The decoder's string table: every entry is an earlier entry (its prefix) and a final index.</summary>
    internal sealed class StringTable
    {
        public short[] Prefix { get; } = new short[TableSize];

        public byte[] Suffix { get; } = new byte[TableSize];

        public byte[] First { get; } = new byte[TableSize];

        public short[] Length { get; } = new short[TableSize];

        /// <summary>Sets up the single-index strings; the other entries are always written before they are used.</summary>
        public void Reset(int colors)
        {
            for (int i = 0; i < colors; i++)
            {
                Suffix[i] = (byte)i;
                First[i] = (byte)i;
                Length[i] = 1;
            }
        }
    }

    /// <summary>The encoder's string table: an open-addressing hash from (prefix code, index) to code.</summary>
    private sealed class StringHash
    {
        private const int SizeBits = MaxWidth + 1;

        private readonly uint[] _entries = new uint[1 << SizeBits]; // key (20 bits), then code (12 bits); no code is 0, so 0 is free

        /// <summary>
        /// Looks up <paramref name="key"/>; returns its slot, or the free one to pass to <see cref="Set"/> when
        /// <paramref name="code"/> is -1.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Find(int key, out int code)
        {
            uint[] entries = _entries;
            int slot = (int)(((uint)key * 2654435761u) >> (32 - SizeBits));
            while (true)
            {
                uint entry = entries[slot & (entries.Length - 1)];
                if (entry >> MaxWidth == (uint)key && entry != 0)
                {
                    code = (int)(entry & (TableSize - 1));
                    return slot;
                }

                if (entry == 0)
                {
                    code = -1;
                    return slot;
                }

                slot = (slot + 1) & (entries.Length - 1);
            }
        }

        public void Set(int slot, int key, int code) => _entries[slot] = ((uint)key << MaxWidth) | (uint)code;

        public void Clear() => Array.Clear(_entries);
    }

    /// <summary>Reads codes across sub-block boundaries.</summary>
    private ref struct CodeReader(ReadOnlySpan<byte> data, int offset)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _position = offset;
        private int _blockRemaining;
        private uint _bits;
        private int _bitCount;

        /// <summary>The next code, or -1 when the sub-blocks do not hold another whole one (and must not be read further).</summary>
        public int Read(int width)
        {
            while (_bitCount < width)
            {
                if (_blockRemaining == 0)
                {
                    _blockRemaining = _data[_position++];
                    if (_blockRemaining == 0)
                    {
                        return -1;
                    }
                }

                _bits |= (uint)_data[_position++] << _bitCount;
                _bitCount += 8;
                _blockRemaining--;
            }

            int code = (int)(_bits & ((1u << width) - 1));
            _bits >>= width;
            _bitCount -= width;
            return code;
        }
    }

    /// <summary>Packs codes into sub-blocks.</summary>
    private sealed class CodeWriter(Stream output)
    {
        private readonly byte[] _block = new byte[256]; // the length byte, then up to 255 bytes
        private int _length;
        private uint _bits;
        private int _bitCount;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write(int code, int width)
        {
            _bits |= (uint)code << _bitCount;
            _bitCount += width;
            while (_bitCount >= 8)
            {
                WriteByte((byte)_bits);
                _bits >>= 8;
                _bitCount -= 8;
            }
        }

        /// <summary>Writes the remaining bits and the block terminator.</summary>
        public void Finish()
        {
            if (_bitCount > 0)
            {
                WriteByte((byte)_bits);
            }

            if (_length > 0)
            {
                WriteBlock();
            }

            output.WriteByte(0);
        }

        private void WriteByte(byte value)
        {
            _block[++_length] = value;
            if (_length == 255)
            {
                WriteBlock();
            }
        }

        private void WriteBlock()
        {
            _block[0] = (byte)_length;
            output.Write(_block, 0, _length + 1);
            _length = 0;
        }
    }
}
