using DocuNet.Pdf.Objects;

namespace DocuNet.Pdf.Filters;

/// <summary>
/// <c>/RunLengthDecode</c> (§7.4.5): a simple byte-oriented run-length encoding.
/// </summary>
/// <remarks>
/// Each run starts with a length byte <c>n</c>: 0–127 means "copy the next n + 1 bytes literally",
/// 129–255 means "repeat the next byte 257 − n times", and 128 marks the end of data. A run cut short by the end
/// of the input is an error.
/// </remarks>
public sealed class RunLengthDecodeFilter : IPdfStreamFilter
{
    private const string FilterName = "RunLengthDecode";

    /// <inheritdoc />
    public string Name => FilterName;

    /// <summary>Decodes with the default output budget.</summary>
    public byte[] Decode(ReadOnlyMemory<byte> input, PdfDictionary? decodeParms) =>
        Decode(input, decodeParms, PdfFilterContext.Default);

    /// <inheritdoc />
    public byte[] Decode(ReadOnlyMemory<byte> input, PdfDictionary? decodeParms, PdfFilterContext context)
    {
        ReadOnlySpan<byte> span = input.Span;
        using var output = new PdfOutputBuffer(context, FilterName, span.Length * 2L);
        int pos = 0;
        bool sawEod = false;

        while (pos < span.Length)
        {
            int length = span[pos++];
            if (length == 128)
            {
                sawEod = true;
                break;
            }

            if (length < 128)
            {
                int count = length + 1;
                if (count > span.Length - pos)
                {
                    throw new PdfFilterException("RunLengthDecode: literal run is truncated");
                }

                output.Add(span.Slice(pos, count));
                pos += count;
            }
            else
            {
                if (pos >= span.Length)
                {
                    throw new PdfFilterException("RunLengthDecode: repeat run is missing its byte");
                }

                output.AddRepeated(span[pos++], 257 - length);
            }
        }

        if (context.Strict && !sawEod)
        {
            throw new PdfFilterException("RunLengthDecode: stream ended before EOD marker (128)");
        }

        return output.ToArray();
    }
}
