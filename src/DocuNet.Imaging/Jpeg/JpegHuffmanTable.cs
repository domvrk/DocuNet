namespace DocuNet.Imaging.Jpeg;

/// <summary>
/// A canonical Huffman decoding table (T.81 §F.2.2.3). Codes of up to 8 bits are resolved with one table
/// lookup; longer codes fall back to the standard MAXCODE/VALPTR walk.
/// </summary>
internal sealed class JpegHuffmanTable
{
    private const int LookupBits = 8;

    /// <summary>How many bits <see cref="Coefficients"/> resolves at once.</summary>
    internal const int CoefficientLookupBits = 10;

    private readonly byte[] _values;
    private readonly byte[] _lookupLength = new byte[1 << LookupBits]; // 0 = code longer than 8 bits
    private readonly byte[] _lookupSymbol = new byte[1 << LookupBits];
    private readonly int[] _maxCode = new int[17];  // largest code of each length, or -1
    private readonly int[] _valueOffset = new int[17]; // index into _values = code + offset

    /// <param name="counts">Number of codes of each length 1..16.</param>
    /// <param name="values">Symbols in order of increasing code length.</param>
    public JpegHuffmanTable(ReadOnlySpan<byte> counts, ReadOnlySpan<byte> values)
    {
        _values = values.ToArray();
        int code = 0;
        int k = 0;
        for (int length = 1; length <= 16; length++)
        {
            int count = counts[length - 1];
            _valueOffset[length] = k - code;
            for (int i = 0; i < count; i++)
            {
                // The all-ones code of each length is reserved (T.81 C.2), so the last usable code is 2^length - 2.
                if (code >= (1 << length) - 1)
                {
                    throw new ImageCodecException("JPEG: Huffman table has more codes than its code lengths allow");
                }

                if (length <= LookupBits)
                {
                    int shift = LookupBits - length;
                    int first = code << shift;
                    for (int j = 0; j < 1 << shift; j++)
                    {
                        _lookupLength[first + j] = (byte)length;
                        _lookupSymbol[first + j] = values[k];
                    }
                }

                code++;
                k++;
            }

            _maxCode[length] = count > 0 ? code - 1 : -1;
            code <<= 1;
        }
    }

    /// <summary>True when every symbol is a size a DC coefficient can have; some decoders reject a DC table that has any other.</summary>
    public bool HasOnlyDcSymbols => !_values.AsSpan().ContainsAnyExceptInRange((byte)0, (byte)11);

    /// <summary>Decodes the next symbol from <paramref name="reader"/>.</summary>
    public int Decode(ref JpegBitReader reader)
    {
        int peek = reader.Peek(LookupBits);
        int length = _lookupLength[peek];
        if (length != 0)
        {
            reader.Skip(length);
            return _lookupSymbol[peek];
        }

        int code = reader.ReadBits(LookupBits);
        for (length = LookupBits + 1; length <= 16; length++)
        {
            code = (code << 1) | reader.ReadBits(1);
            if (code <= _maxCode[length])
            {
                int index = code + _valueOffset[length];
                if ((uint)index < (uint)_values.Length)
                {
                    return _values[index];
                }

                break;
            }
        }

        throw new ImageCodecException("JPEG: invalid Huffman code in entropy-coded data");
    }

    /// <summary>
    /// For an AC table: what the next <see cref="CoefficientLookupBits"/> bits decode to, namely a run of zeros and the
    /// coefficient after it.
    /// </summary>
    /// <remarks>
    /// Bits 0..7 of an entry are the length of the code with its magnitude bits, bits 12..15 the run, and bits 16..31 the
    /// value. When the magnitude bits do not all fit the lookup, bits 8..11 are their number and the value is 0. A value of 0
    /// without such a number ends the block. An entry of 0 stands for everything else: longer codes, symbols other than
    /// these, and invalid codes.
    /// </remarks>
    public int[] Coefficients => _coefficients ??= BuildCoefficients();

    private int[]? _coefficients;

    private int[] BuildCoefficients()
    {
        int[] table = new int[1 << CoefficientLookupBits];
        int k = 0;
        for (int length = 1; length <= CoefficientLookupBits; length++)
        {
            int free = CoefficientLookupBits - length;
            for (int code = k - _valueOffset[length]; code <= _maxCode[length]; code++, k++)
            {
                Span<int> entries = table.AsSpan(code << free, 1 << free);
                int run = _values[k] >> 4;
                int size = _values[k] & 15;
                int entry = (run << 12) | (length + size);
                if (size is 0 or > 10)
                {
                    entries.Fill(_values[k] == 0 ? length : 0);
                }
                else if (size > free)
                {
                    entries.Fill(entry | (size << 8));
                }
                else
                {
                    int repeat = 1 << (free - size);
                    for (int bits = 0; bits < 1 << size; bits++)
                    {
                        entries.Slice(bits * repeat, repeat).Fill((JpegBitReader.Extend(bits, size) << 16) | entry);
                    }
                }
            }
        }

        return table;
    }
}
