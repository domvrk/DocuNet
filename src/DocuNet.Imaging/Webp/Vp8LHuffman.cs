namespace DocuNet.Imaging.Webp;

/// <summary>
/// Canonical prefix codes of a VP8L bitstream (RFC 9649 §3.7), as two-level lookup tables held in one shared pool.
/// </summary>
/// <remarks>
/// A code is identified by its offset in the pool and the number of bits of its root table (at most 8, fewer for a
/// short code, so the thousands of trivial codes a file may declare stay small). Each entry packs the symbol (low 16 bits)
/// and the number of bits it consumes (bits 16 to 23); a root entry with <see cref="SubTableFlag"/> set instead points
/// to a sub-table (low 16 bits: its offset from the root table, bits 16 to 23: its index width) for codes longer than
/// the root. Only complete codes are accepted, except a code of a single symbol, which takes no bits at all.
/// </remarks>
internal sealed class Vp8LHuffman
{
    public const int MaxCodeLength = 15;
    private const int MaxRootBits = 8;
    private const int SubTableFlag = 1 << 24;

    private readonly long _maxEntries;
    private int[] _pool;
    private int _used;

    /// <param name="maxEntries">The most table entries the pool may hold in all (a budget against hostile files).</param>
    public Vp8LHuffman(long maxEntries)
    {
        _maxEntries = Math.Max(0, maxEntries);
        // The pool never holds more than its budget, not even before the first code is built.
        _pool = new int[(int)Math.Min(1024, _maxEntries)];
    }

    /// <summary>
    /// Builds the code of <paramref name="codeLengths"/> (0 for an unused symbol); returns its handle (pool offset in
    /// the low 24 bits, root bits above), or -1 when the lengths do not describe a complete prefix code.
    /// </summary>
    /// <exception cref="ImageCodecException">The pool would exceed its budget.</exception>
    public int Build(ReadOnlySpan<int> codeLengths)
    {
        Span<int> count = stackalloc int[MaxCodeLength + 1];
        int symbols = 0;
        int single = 0;
        int maxLength = 0;
        for (int symbol = 0; symbol < codeLengths.Length; symbol++)
        {
            int length = codeLengths[symbol];
            if (length > 0)
            {
                count[length]++;
                symbols++;
                single = symbol;
                maxLength = Math.Max(maxLength, length);
            }
        }

        if (symbols == 0)
        {
            return -1;
        }

        if (symbols == 1)
        {
            int at = Allocate(1);
            _pool[at] = single;
            return at;
        }

        // Kraft: the code must be neither over- nor under-subscribed.
        int left = 1;
        for (int length = 1; length <= MaxCodeLength; length++)
        {
            left = (left << 1) - count[length];
            if (left < 0)
            {
                return -1;
            }
        }

        if (left != 0)
        {
            return -1;
        }

        int rootBits = Math.Min(MaxRootBits, maxLength);
        int rootSize = 1 << rootBits;

        Span<int> nextCode = stackalloc int[MaxCodeLength + 2];
        int code = 0;
        for (int length = 1; length <= MaxCodeLength; length++)
        {
            code = (code + count[length - 1]) << 1;
            nextCode[length] = code;
        }

        // Size the sub-tables: one per root prefix shared by codes longer than the root, as wide as the longest of them.
        Span<int> subBits = stackalloc int[rootSize];
        subBits.Clear();
        if (maxLength > rootBits)
        {
            Span<int> probe = stackalloc int[MaxCodeLength + 2];
            nextCode.CopyTo(probe);
            for (int symbol = 0; symbol < codeLengths.Length; symbol++)
            {
                int length = codeLengths[symbol];
                if (length > rootBits)
                {
                    int reversed = Reverse(probe[length]++, length);
                    int prefix = reversed & (rootSize - 1);
                    subBits[prefix] = Math.Max(subBits[prefix], length - rootBits);
                }
            }
        }

        int total = rootSize;
        for (int prefix = 0; prefix < rootSize; prefix++)
        {
            if (subBits[prefix] > 0)
            {
                total += 1 << subBits[prefix];
            }
        }

        int start = Allocate(total);
        Span<int> table = _pool.AsSpan(start, total);
        int subOffset = rootSize;
        for (int prefix = 0; prefix < rootSize; prefix++)
        {
            if (subBits[prefix] > 0)
            {
                table[prefix] = SubTableFlag | (subBits[prefix] << 16) | subOffset;
                subOffset += 1 << subBits[prefix];
            }
        }

        for (int symbol = 0; symbol < codeLengths.Length; symbol++)
        {
            int length = codeLengths[symbol];
            if (length == 0)
            {
                continue;
            }

            int reversed = Reverse(nextCode[length]++, length);
            if (length <= rootBits)
            {
                for (int k = reversed; k < rootSize; k += 1 << length)
                {
                    table[k] = symbol | (length << 16);
                }
            }
            else
            {
                int pointer = table[reversed & (rootSize - 1)];
                int width = (pointer >> 16) & 0xFF;
                int offset = pointer & 0xFFFF;
                int subLength = length - rootBits;
                for (int k = reversed >> rootBits; k < 1 << width; k += 1 << subLength)
                {
                    table[offset + k] = symbol | (subLength << 16);
                }
            }
        }

        return start | (rootBits << 24);
    }

    /// <summary>Reads one symbol of the code <paramref name="handle"/> (see <see cref="Build"/>).</summary>
    public int ReadSymbol(int handle, Vp8LBitReader reader)
    {
        int start = handle & 0xFFFFFF;
        int rootBits = handle >>> 24;
        int bits = reader.Peek15();
        int entry = _pool[start + (bits & ((1 << rootBits) - 1))];
        if ((entry & SubTableFlag) != 0)
        {
            int width = (entry >> 16) & 0xFF;
            entry = _pool[start + (entry & 0xFFFF) + ((bits >> rootBits) & ((1 << width) - 1))];
            reader.Skip(rootBits);
        }

        reader.Skip((entry >> 16) & 0xFF);
        return entry & 0xFFFF;
    }

    /// <summary>True when the code <paramref name="handle"/> has a single symbol, which takes no bits.</summary>
    public bool IsTrivial(int handle, out int symbol)
    {
        symbol = _pool[handle & 0xFFFFFF] & 0xFFFF;
        return handle >>> 24 == 0;
    }

    private int Allocate(int size)
    {
        if (_used + (long)size > _maxEntries)
        {
            throw ImageCodecException.PixelLimitExceeded("WebP: the prefix codes of the image exceed the decode buffer limit");
        }

        if (_used + size > _pool.Length)
        {
            long capacity = Math.Min(Math.Max(_pool.Length * 2L, _used + (long)size), Math.Min(_maxEntries, Array.MaxLength));
            Array.Resize(ref _pool, (int)capacity);
        }

        int start = _used;
        _used += size;
        return start;
    }

    /// <summary>Reverses the low <paramref name="length"/> bits of <paramref name="code"/>.</summary>
    internal static int Reverse(int code, int length)
    {
        int result = 0;
        for (int i = 0; i < length; i++)
        {
            result = (result << 1) | ((code >> i) & 1);
        }

        return result;
    }
}
