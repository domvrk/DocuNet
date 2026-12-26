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

    /// <summary>Input bytes between cancellation checks: whitespace produces no output, whose metering checks as well.</summary>
    private const int CancellationCheckInterval = 4096;

    /// <inheritdoc />
    public string Name => FilterName;

    /// <summary>Decodes with the default output budget.</summary>
    public byte[] Decode(ReadOnlyMemory<byte> input, PdfDictionary? decodeParms) =>
        Decode(input, decodeParms, PdfFilterContext.Default);

    /// <inheritdoc />
    public byte[] Decode(ReadOnlyMemory<byte> input, PdfDictionary? decodeParms, PdfFilterContext context)
    {
        ReadOnlySpan<byte> span = input.Span;

        using var output = new PdfOutputBuffer(context, FilterName, (span.Length + 1L) / 2);
        int high = -1;
        bool sawEod = false;

        for (int i = 0; i < span.Length; i++)
        {
            if (i % CancellationCheckInterval == 0)
            {
                context.Meter?.CancellationToken.ThrowIfCancellationRequested();
            }

            byte b = span[i];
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
                output.Add((byte)((high << 4) | nibble));
                high = -1;
            }
        }

        if (context.Strict && !sawEod)
        {
            throw new PdfFilterException("ASCIIHexDecode: stream ended before EOD marker ('>')");
        }

        if (high >= 0)
        {
            output.Add((byte)(high << 4));
        }

        return output.ToArray();
    }
}
