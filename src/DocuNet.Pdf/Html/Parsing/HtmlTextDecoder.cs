using System.Text;

namespace DocuNet.Pdf.Html;

/// <summary>
/// Decodes HTML bytes to text: an explicit encoding, else a byte order mark, else a <c>&lt;meta&gt;</c> charset
/// declaration (outside comments) in the first 1024 bytes (UTF-8 or Latin-1/Windows-1252 family), else UTF-8.
/// Like a browser, it never rejects input: an explicit encoding created to throw on invalid bytes decodes them to
/// U+FFFD instead.
/// </summary>
internal static class HtmlTextDecoder
{
    private const int SniffLength = 1024;

    private static readonly string[] Windows1252Labels =
    [
        "iso-8859-1", "iso8859-1", "latin1", "l1", "windows-1252", "cp1252", "us-ascii", "ascii", "iso_8859-1", "x-cp1252", "cp819", "ibm819",
    ];

    public static string Decode(ReadOnlySpan<byte> bytes, Encoding? encoding)
    {
        if (encoding is not null)
        {
            ReadOnlySpan<byte> preamble = encoding.Preamble;
            ReadOnlySpan<byte> payload = preamble.Length > 0 && bytes.StartsWith(preamble) ? bytes[preamble.Length..] : bytes;
            if (encoding.DecoderFallback is DecoderExceptionFallback)
            {
                return WithReplacementFallback(encoding).GetString(payload);
            }

            try
            {
                return encoding.GetString(payload);
            }
            catch (DecoderFallbackException)
            {
                return WithReplacementFallback(encoding).GetString(payload);
            }
        }

        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            return Encoding.UTF8.GetString(bytes[3..]);
        }

        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]))
        {
            return Encoding.Unicode.GetString(bytes[2..]);
        }

        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]))
        {
            return Encoding.BigEndianUnicode.GetString(bytes[2..]);
        }

        return IsWindows1252(SniffCharset(bytes[..Math.Min(bytes.Length, SniffLength)]))
            ? DecodeWindows1252(bytes)
            : Encoding.UTF8.GetString(bytes);
    }

    /// <summary>
    /// A copy of <paramref name="encoding"/> that decodes invalid bytes to U+FFFD without mutating the caller's instance.
    /// </summary>
    private static Encoding WithReplacementFallback(Encoding encoding)
    {
        var lenient = (Encoding)encoding.Clone();
        lenient.DecoderFallback = new DecoderReplacementFallback("\uFFFD");
        return lenient;
    }

    private static bool IsWindows1252(string? label) => label is not null && Array.IndexOf(Windows1252Labels, label) >= 0;

    /// <summary>
    /// The charset declared by the first <c>&lt;meta&gt;</c> tag in the prefix that declares one (a <c>charset</c>
    /// attribute or a <c>content</c> value with <c>charset=</c>), lower case, or null. Comments and whole tags
    /// (including their quoted attribute values) are skipped, so text such as <c>&lt;!-- charset=... --&gt;</c> or
    /// <c>title="&lt;meta charset=..."</c> outside a <c>meta</c> tag is never taken for a declaration.
    /// </summary>
    private static string? SniffCharset(ReadOnlySpan<byte> prefix)
    {
        string text = Encoding.Latin1.GetString(prefix).ToLowerInvariant();
        int position = 0;
        while (true)
        {
            int lt = text.IndexOf('<', position);
            if (lt < 0)
            {
                return null;
            }

            if (string.CompareOrdinal(text, lt, "<!--", 0, 4) == 0)
            {
                int commentEnd = text.IndexOf("-->", lt + 4, StringComparison.Ordinal);
                if (commentEnd < 0)
                {
                    return null;
                }

                position = commentEnd + 3;
                continue;
            }

            if (lt + 1 >= text.Length || !(char.IsAsciiLetter(text[lt + 1]) || text[lt + 1] is '/' or '!' or '?'))
            {
                position = lt + 1; // a '<' in text, not a tag
                continue;
            }

            int tagEnd = TagEnd(text, lt + 1);
            if (string.CompareOrdinal(text, lt, "<meta", 0, 5) == 0
                && lt + 5 < text.Length && (char.IsWhiteSpace(text[lt + 5]) || text[lt + 5] == '/')
                && CharsetIn(text[(lt + 5)..tagEnd]) is { } charset)
            {
                return charset;
            }

            position = tagEnd;
        }
    }

    /// <summary>The index of the <c>&gt;</c> ending the tag whose text starts at <paramref name="start"/> (quoted attribute values skipped), or the text length.</summary>
    private static int TagEnd(string text, int start)
    {
        int i = start;
        while (i < text.Length && text[i] != '>')
        {
            if (text[i] == '=')
            {
                i++;
                while (i < text.Length && char.IsWhiteSpace(text[i]))
                {
                    i++;
                }

                if (i < text.Length && text[i] is '"' or '\'')
                {
                    int close = text.IndexOf(text[i], i + 1);
                    i = close < 0 ? text.Length : close + 1;
                }

                continue;
            }

            i++;
        }

        return i;
    }

    /// <summary>
    /// The value after the first <c>charset=</c> in a tag's attribute text, or null. <c>charset</c> must start an
    /// attribute name or a <c>content</c> parameter (preceded by whitespace, a quote or <c>;</c>), so attributes such
    /// as <c>data-charset</c> do not count.
    /// </summary>
    private static string? CharsetIn(string tag)
    {
        int index = tag.IndexOf("charset", StringComparison.Ordinal);
        while (index >= 0)
        {
            if (index > 0 && !(char.IsWhiteSpace(tag[index - 1]) || tag[index - 1] is ';' or '"' or '\''))
            {
                index = tag.IndexOf("charset", index + 7, StringComparison.Ordinal);
                continue;
            }

            int i = index + 7;
            while (i < tag.Length && char.IsWhiteSpace(tag[i]))
            {
                i++;
            }

            if (i < tag.Length && tag[i] == '=')
            {
                i++;
                while (i < tag.Length && (char.IsWhiteSpace(tag[i]) || tag[i] is '"' or '\''))
                {
                    i++;
                }

                int start = i;
                while (i < tag.Length && (char.IsAsciiLetterOrDigit(tag[i]) || tag[i] is '-' or '_' or ':' or '.'))
                {
                    i++;
                }

                return i > start ? tag[start..i] : null;
            }

            index = tag.IndexOf("charset", index + 7, StringComparison.Ordinal);
        }

        return null;
    }

    /// <summary>Windows-1252 (which HTML uses for every Latin-1 label): Latin-1 with 0x80..0x9F remapped.</summary>
    private static string DecodeWindows1252(ReadOnlySpan<byte> bytes)
    {
        var chars = new char[bytes.Length];
        for (int i = 0; i < bytes.Length; i++)
        {
            chars[i] = (char)HtmlEntities.MapWindows1252(bytes[i]);
        }

        return new string(chars);
    }
}
