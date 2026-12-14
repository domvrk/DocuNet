namespace DocuNet.Imaging.Jpeg;

/// <summary>
/// A canonical Huffman decoding table (T.81 §F.2.2.3). Codes of up to 8 bits are resolved with one table
/// lookup; longer codes fall back to the standard MAXCODE/VALPTR walk.
/// </summary>
internal sealed class JpegHuffmanTable
{
    private const int LookupBits = 8;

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
}
