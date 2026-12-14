using System.Text;

namespace DocuNet.Pdf.Objects;

/// <summary>
/// A PDF string: an arbitrary byte sequence written either as a literal <c>(Hello)</c> or as hex <c>&lt;48656C6C6F&gt;</c>.
/// </summary>
/// <remarks>
/// PDF strings are <em>bytes</em>, not text. Their meaning depends on context: in a content stream
/// they are glyph codes for the current font; in metadata (e.g. <c>/Title</c>) they are "text strings"
/// that are either PDFDocEncoding or UTF-16BE with a byte-order mark. <see cref="GetText"/> handles the
/// latter case.
/// </remarks>
public sealed class PdfString : PdfObject
{
    private readonly byte[] _bytes;

    /// <summary>Creates a string from its decoded bytes.</summary>
    /// <param name="bytes">The decoded bytes (escape sequences or hex digits already resolved).</param>
    /// <param name="isHex">True if the string was written in hexadecimal form <c>&lt;...&gt;</c>.</param>
    public PdfString(byte[] bytes, bool isHex = false)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        _bytes = bytes;
        IsHex = isHex;
    }

    /// <summary>The decoded raw bytes of the string.</summary>
    public ReadOnlyMemory<byte> Bytes => _bytes;

    /// <summary>True if the string was written as a hex string <c>&lt;...&gt;</c>; false for a literal <c>(...)</c>.</summary>
    public bool IsHex { get; }

    /// <summary>
    /// PDFDocEncoding (ISO 32000-1, Annex D.2) for the bytes where it differs from Latin-1: 0x18–0x1F and
    /// 0x80–0xA0. Every other byte maps to the Unicode code point of the same value. The three bytes PDFDocEncoding
    /// leaves undefined (0x7F, 0x9F, 0xAD) are kept as their Latin-1 characters so no information is lost.
    /// </summary>
    private const string PdfDocEncodingLow = "\u02D8\u02C7\u02C6\u02D9\u02DD\u02DB\u02DA\u02DC"; // 0x18..0x1F

    private const string PdfDocEncodingHigh = // 0x80..0xA0
        "\u2022\u2020\u2021\u2026\u2014\u2013\u0192\u2044\u2039\u203A\u2212\u2030\u201E\u201C\u201D\u2018" +
        "\u2019\u201A\u2122\uFB01\uFB02\u0141\u0152\u0160\u0178\u017D\u0131\u0142\u0153\u0161\u017E\u009F" +
        "\u20AC";

    /// <summary>
    /// Decodes the bytes as a PDF "text string" (§7.9.2.2): UTF-16BE if they start with <c>FE FF</c>,
    /// UTF-8 if they start with <c>EF BB BF</c> (PDF 2.0), otherwise PDFDocEncoding (e.g. <c>0x80</c> is a bullet •).
    /// </summary>
    public string GetText()
    {
        ReadOnlySpan<byte> span = _bytes;
        if (span is [0xFE, 0xFF, ..])
        {
            return Encoding.BigEndianUnicode.GetString(span[2..]);
        }

        if (span is [0xEF, 0xBB, 0xBF, ..])
        {
            return Encoding.UTF8.GetString(span[3..]);
        }

        return DecodePdfDocEncoding(span);
    }

    /// <summary>Decodes PDFDocEncoding bytes (one character per byte).</summary>
    public static string DecodePdfDocEncoding(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            return string.Empty;
        }

        return string.Create(bytes.Length, bytes, static (chars, source) =>
        {
            for (int i = 0; i < source.Length; i++)
            {
                byte b = source[i];
                chars[i] = b switch
                {
                    >= 0x18 and <= 0x1F => PdfDocEncodingLow[b - 0x18],
                    >= 0x80 and <= 0xA0 => PdfDocEncodingHigh[b - 0x80],
                    _ => (char)b,
                };
            }
        });
    }

    /// <summary>Renders the string in PDF syntax (hex form if it was hex, literal form otherwise).</summary>
    public override string ToString()
    {
        if (IsHex)
        {
            return "<" + Convert.ToHexString(_bytes) + ">";
        }

        var builder = new StringBuilder(_bytes.Length + 2).Append('(');
        foreach (byte b in _bytes)
        {
            switch (b)
            {
                case (byte)'(': builder.Append(@"\("); break;
                case (byte)')': builder.Append(@"\)"); break;
                case (byte)'\\': builder.Append(@"\\"); break;
                case (byte)'\n': builder.Append(@"\n"); break;
                case (byte)'\r': builder.Append(@"\r"); break;
                case (byte)'\t': builder.Append(@"\t"); break;
                case < 0x20 or > 0x7E:
                    builder.Append('\\').Append(Convert.ToString(b, 8).PadLeft(3, '0'));
                    break;
                default: builder.Append((char)b); break;
            }
        }

        return builder.Append(')').ToString();
    }
}
