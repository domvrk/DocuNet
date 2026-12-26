using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;

namespace DocuNet.Pdf.Filters;

/// <summary>
/// <c>/ASCII85Decode</c> (§7.4.3): every 5 characters <c>!</c>..<c>u</c> encode 4 bytes in base 85.
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item>Whitespace is ignored; <c>~&gt;</c> marks the end of data (a lone <c>~</c> is an error). An optional leading <c>&lt;~</c> is skipped.</item>
///   <item><c>z</c> is shorthand for <c>!!!!!</c> (four zero bytes) and may only appear between groups.</item>
///   <item>A final partial group of <c>n</c> characters (2–4) is padded with <c>u</c> and yields <c>n − 1</c> bytes.</item>
/// </list>
/// </remarks>
public sealed class Ascii85DecodeFilter : IPdfStreamFilter
{
    private const string FilterName = "ASCII85Decode";

    /// <inheritdoc />
    public string Name => FilterName;

    /// <summary>Decodes with the default output budget.</summary>
    public byte[] Decode(ReadOnlyMemory<byte> input, PdfDictionary? decodeParms) =>
        Decode(input, decodeParms, PdfFilterContext.Default);

    /// <inheritdoc />
    public byte[] Decode(ReadOnlyMemory<byte> input, PdfDictionary? decodeParms, PdfFilterContext context)
    {
        ReadOnlySpan<byte> span = input.Span;
        if (span.StartsWith("<~"u8))
        {
            span = span[2..];
        }

        using var output = new PdfOutputBuffer(context, FilterName, span.Length * 4L / 5 + 4);
        Span<byte> group = stackalloc byte[5];
        int groupLength = 0;
        bool sawEod = false;

        for (int i = 0; i < span.Length; i++)
        {
            byte b = span[i];
            if (b == (byte)'~')
            {
                // The end-of-data marker is the two-character sequence "~>"; a lone '~' is an error.
                if (i + 1 >= span.Length || span[i + 1] != (byte)'>')
                {
                    throw new PdfFilterException("ASCII85Decode: '~' is not followed by '>'");
                }

                sawEod = true;
                break;
            }

            if (PdfLexer.IsWhitespace(b))
            {
                continue;
            }

            if (b == (byte)'z')
            {
                if (groupLength != 0)
                {
                    throw new PdfFilterException("ASCII85Decode: 'z' inside a group");
                }

                output.AddRepeated(0, 4);
                continue;
            }

            if (b is < (byte)'!' or > (byte)'u')
            {
                throw new PdfFilterException($"ASCII85Decode: invalid character 0x{b:X2}");
            }

            group[groupLength++] = b;
            if (groupLength == 5)
            {
                AppendGroup(group, 4, output);
                groupLength = 0;
            }
        }

        if (context.Strict && !sawEod)
        {
            throw new PdfFilterException("ASCII85Decode: stream ended before EOD marker ('~>')");
        }

        switch (groupLength)
        {
            case 0:
                break;
            case 1:
                throw new PdfFilterException("ASCII85Decode: a final group needs at least 2 characters");
            default:
                // Pad with 'u' (the largest digit) so that truncation yields the correct leading bytes.
                group[groupLength..].Fill((byte)'u');
                AppendGroup(group, groupLength - 1, output);
                break;
        }

        return output.ToArray();
    }

    private static void AppendGroup(ReadOnlySpan<byte> group, int byteCount, PdfOutputBuffer output)
    {
        ulong value = 0;
        foreach (byte digit in group)
        {
            value = value * 85 + (ulong)(digit - '!');
        }

        if (value > uint.MaxValue)
        {
            throw new PdfFilterException("ASCII85Decode: group value exceeds 2^32 - 1");
        }

        for (int i = 0; i < byteCount; i++)
        {
            output.Add((byte)(value >> (24 - 8 * i)));
        }
    }
}
