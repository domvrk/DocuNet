using DocuNet.Pdf.Objects;

namespace DocuNet.Pdf.Filters;

/// <summary>
/// <c>/LZWDecode</c> (§7.4.4): Lempel-Ziv-Welch compression with 9–12 bit codes, as used by older PDFs.
/// </summary>
/// <remarks>
/// Code 256 clears the table, 257 ends the data. With <c>/EarlyChange 1</c> (the default) the code width grows
/// one code earlier than strictly necessary, matching most historical encoders. Predictors are supported as
/// for <see cref="FlateDecodeFilter"/>.
/// </remarks>
public sealed class LzwDecodeFilter : IPdfStreamFilter
{
    private const int ClearTable = 256;
    private const int EndOfData = 257;
    private const int MaxCodes = 4096;

    private const string FilterName = "LZWDecode";

    /// <inheritdoc />
    public string Name => FilterName;

    /// <summary>Decodes with the default output budget.</summary>
    public byte[] Decode(ReadOnlyMemory<byte> input, PdfDictionary? decodeParms) =>
        Decode(input, decodeParms, PdfFilterContext.Default);

    /// <inheritdoc />
    public byte[] Decode(ReadOnlyMemory<byte> input, PdfDictionary? decodeParms, PdfFilterContext context)
    {
        int earlyChange = 1;
        if (decodeParms is not null && decodeParms.ContainsKey("EarlyChange")
            && (!decodeParms.TryGetInt("EarlyChange", out earlyChange) || earlyChange is not (0 or 1)))
        {
            throw new PdfFilterException("LZWDecode: /EarlyChange must be 0 or 1");
        }

        return PdfPredictor.Decode(Decompress(input.Span, earlyChange, context), decodeParms, lenient: !context.Strict);
    }

    private static byte[] Decompress(ReadOnlySpan<byte> input, int earlyChange, PdfFilterContext context)
    {
        // Each table entry is stored as (prefix code, last byte, length) so strings are rebuilt on demand.
        var prefix = new int[MaxCodes];
        var suffix = new byte[MaxCodes];
        var length = new int[MaxCodes];
        for (int i = 0; i < 256; i++)
        {
            prefix[i] = -1;
            suffix[i] = (byte)i;
            length[i] = 1;
        }

        using var output = new PdfOutputBuffer(context, FilterName, input.Length * 3L);
        var scratch = new byte[MaxCodes];
        int nextCode = 258;
        int codeWidth = 9;
        int previous = -1;
        long bitBuffer = 0;
        int bitCount = 0;
        int pos = 0;

        while (true)
        {
            while (bitCount < codeWidth && pos < input.Length)
            {
                bitBuffer = (bitBuffer << 8) | input[pos++];
                bitCount += 8;
            }

            if (bitCount < codeWidth)
            {
                if (context.Strict)
                {
                    throw new PdfFilterException("LZWDecode: stream ended before EOD code");
                }

                break; // ran out of data without an EOD code
            }

            int code = (int)((bitBuffer >> (bitCount - codeWidth)) & ((1 << codeWidth) - 1));
            bitCount -= codeWidth;

            if (code == ClearTable)
            {
                nextCode = 258;
                codeWidth = 9;
                previous = -1;
                continue;
            }

            if (code == EndOfData)
            {
                break;
            }

            if (previous < 0)
            {
                if (code > 255)
                {
                    throw new PdfFilterException("LZWDecode: first code after a clear must be a literal");
                }

                output.Add((byte)code);
                previous = code;
                continue;
            }

            // The "KwKwK" case: the code is the entry about to be added.
            bool isNew = code >= nextCode;
            if (code > nextCode)
            {
                throw new PdfFilterException("LZWDecode: invalid code");
            }

            int stringCode = isNew ? previous : code;
            int stringLength = length[stringCode];
            for (int i = stringLength - 1, c = stringCode; i >= 0; i--, c = prefix[c])
            {
                scratch[i] = suffix[c];
            }

            byte firstByte = scratch[0];
            output.Add(scratch.AsSpan(0, stringLength));
            if (isNew)
            {
                output.Add(firstByte);
            }

            if (nextCode < MaxCodes)
            {
                prefix[nextCode] = previous;
                suffix[nextCode] = firstByte;
                length[nextCode] = length[previous] + 1;
                nextCode++;
            }

            if (nextCode + earlyChange >= (1 << codeWidth) && codeWidth < 12)
            {
                codeWidth++;
            }

            previous = code;
        }

        return output.ToArray();
    }
}
