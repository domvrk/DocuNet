using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;

namespace DocuNet.Pdf.Filters;

/// <summary>
/// <c>/ASCIIHexDecode</c> (§7.4.2): two hex digits per byte, e.g. <c>48656C6C6F&gt;</c> → "Hello".
/// </summary>
/// <remarks>
/// Whitespace is ignored, <c>&gt;</c> marks the end of data, and an odd final digit is padded with 0
/// (<c>7&gt;</c> → 0x70).
/// </remarks>
public sealed class AsciiHexDecodeFilter : IPdfStreamFilter
{
    private const string FilterName = "ASCIIHexDecode";

    /// <inheritdoc />
    public string Name => FilterName;

    /// <summary>Decodes with the default output budget.</summary>
    public byte[] Decode(ReadOnlyMemory<byte> input, PdfDictionary? decodeParms) =>
        Decode(input, decodeParms, PdfFilterContext.Default);

    /// <inheritdoc />
    public byte[] Decode(ReadOnlyMemory<byte> input, PdfDictionary? decodeParms, PdfFilterContext context)
    {
        ReadOnlySpan<byte> span = input.Span;

        // The output is at most half the input, so cap the buffer size safely without overflowing int.MaxValue.
        var output = new byte[(int)Math.Min((span.Length + 1L) / 2, context.MaxDecodedBytes)];
        int count = 0;
        int high = -1;
        bool sawEod = false;

        foreach (byte b in span)
        {
            if (b == (byte)'>')
            {
                sawEod = true;
                break; // end-of-data marker
            }

            if (PdfLexer.IsWhitespace(b))
            {
                continue;
            }

            if (!PdfLexer.TryHexValue(b, out int nibble))
            {
                throw new PdfFilterException($"ASCIIHexDecode: invalid character 0x{b:X2}");
            }

            if (high < 0)
            {
                high = nibble;
            }
            else
            {
                context.EnsureWithinBudget(count + 1L, FilterName);
                output[count++] = (byte)((high << 4) | nibble);
                high = -1;
            }
        }

        if (context.Strict && !sawEod)
        {
            throw new PdfFilterException("ASCIIHexDecode: stream ended before EOD marker ('>')");
        }

        if (high >= 0)
        {
            context.EnsureWithinBudget(count + 1L, FilterName);
            output[count++] = (byte)(high << 4);
        }

        return output.AsSpan(0, count).ToArray();
    }
}
