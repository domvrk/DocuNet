using System.Globalization;

namespace DocuNet.Pdf.Parsing;

/// <summary>
/// A byte-level PDF tokenizer (ISO 32000-1, §7.2 "Lexical conventions").
/// </summary>
/// <remarks>
/// <para>
/// PDF syntax is built from three classes of bytes:
/// <list type="bullet">
///   <item><b>Whitespace</b>: NUL, TAB, LF, FF, CR and SPACE. Runs of whitespace separate tokens.</item>
///   <item><b>Delimiters</b>: <c>( ) &lt; &gt; [ ] { } / %</c>. They start/end tokens on their own.</item>
///   <item><b>Regular</b>: everything else. Runs of regular bytes form numbers and keywords.</item>
/// </list>
/// A <c>%</c> starts a comment that runs to the end of the line.
/// </para>
/// <para>
/// The lexer works directly over the input bytes and never copies them, except to produce decoded
/// name/string bytes. <see cref="Position"/> is settable so callers can jump to an offset taken from
/// the cross-reference table, or step past stream data that is not tokenized.
/// </para>
/// </remarks>
internal sealed class PdfLexer
{
    private readonly ReadOnlyMemory<byte> _data;

    /// <summary>Creates a lexer over <paramref name="data"/>, positioned at <paramref name="position"/>.</summary>
    public PdfLexer(ReadOnlyMemory<byte> data, int position = 0)
    {
        _data = data;
        Position = position;
    }

    /// <summary>
    /// Creates a lexer over a window of a larger file. When <paramref name="truncated"/>, the file continues past the
    /// window: reaching the window's end throws <see cref="PdfWindowExhaustedException"/> instead of treating it as
    /// the end of input, so the caller can retry with a larger window (see <see cref="PdfByteSource.Parse{T}"/>).
    /// </summary>
    internal PdfLexer(ReadOnlyMemory<byte> data, int position, bool truncated)
        : this(data, position)
    {
        IsTruncated = truncated;
    }

    /// <summary>True when the data is a window that does not reach the end of the file.</summary>
    internal bool IsTruncated { get; }

    /// <summary>
    /// The file offset of the first byte of the data, added to the offsets reported by this lexer's exceptions so they
    /// are file offsets when the data is a slice of the file. <see cref="Position"/> and token offsets stay relative.
    /// </summary>
    internal long ErrorBaseOffset { get; init; }

    /// <summary>When set, the bytes examined are counted against this budget.</summary>
    internal PdfScanBudget? ScanBudget { get; init; }

    /// <summary>
    /// Window-relative offset of a stream's declared <c>/Length</c> endpoint that <see cref="PdfByteSource.Parse{T}"/>
    /// already probed and confirmed does not hold <c>endstream</c>, or -1. When matched, the parser skips the bogus
    /// declared length and uses the scanned <c>endstream</c> instead of throwing <see cref="PdfWindowExhaustedException"/>
    /// for it again.
    /// </summary>
    internal long RejectedDeclaredStreamEnd { get; init; } = -1;

    /// <summary>The complete input.</summary>
    public ReadOnlyMemory<byte> Data => _data;

    /// <summary>The offset of the next byte to be read.</summary>
    public int Position { get; set; }

    /// <summary>
    /// True when <paramref name="pos"/> is inside the data. At the end of a truncated window this throws instead of
    /// answering false, since the byte exists in the file but has not been read.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private bool InRange(int pos, int length)
    {
        if (pos < length)
        {
            return true;
        }

        return IsTruncated ? throw new PdfWindowExhaustedException() : false;
    }

    /// <summary>PDF whitespace: NUL, HT, LF, FF, CR, SP (Table 1).</summary>
    public static bool IsWhitespace(byte b) => b is 0x00 or 0x09 or 0x0A or 0x0C or 0x0D or 0x20;

    /// <summary>PDF delimiters: <c>( ) &lt; &gt; [ ] { } / %</c> (Table 2).</summary>
    public static bool IsDelimiter(byte b) =>
        b is (byte)'(' or (byte)')' or (byte)'<' or (byte)'>' or (byte)'[' or (byte)']' or (byte)'{' or (byte)'}' or (byte)'/' or (byte)'%';

    /// <summary>A regular character is anything that is neither whitespace nor a delimiter.</summary>
    public static bool IsRegular(byte b) => !IsWhitespace(b) && !IsDelimiter(b);

    /// <summary>Skips whitespace and <c>%</c> comments.</summary>
    public void SkipWhitespaceAndComments()
    {
        ReadOnlySpan<byte> data = _data.Span;
        int pos = Position;
        while (InRange(pos, data.Length))
        {
            byte b = data[pos];
            if (IsWhitespace(b))
            {
                pos++;
            }
            else if (b == (byte)'%')
            {
                // A comment runs to (but not including) the next CR or LF.
                while (InRange(pos, data.Length) && data[pos] is not ((byte)'\r' or (byte)'\n'))
                {
                    pos++;
                }
            }
            else
            {
                break;
            }
        }

        Position = pos;
    }

    /// <summary>Returns the next token without consuming it.</summary>
    public PdfToken PeekToken()
    {
        int saved = Position;
        PdfToken token = NextToken();
        Position = saved;
        return token;
    }

    /// <summary>Reads and returns the next token.</summary>
    /// <exception cref="PdfParseException">The input is malformed (e.g. an unterminated string).</exception>
    public PdfToken NextToken()
    {
        if (ScanBudget is null)
        {
            return ReadToken();
        }

        int start = Position;
        PdfToken token;
        try
        {
            token = ReadToken();
        }
        catch (PdfParseException)
        {
            // What was skipped before the malformed token counts too. A malformed string has charged its own bytes and
            // left Position at its start. (An exhausted window is charged when it is read again, see PdfByteSource.Parse.)
            ScanBudget.Charge(Position - start);
            throw;
        }

        ScanBudget.Charge(Position - start);
        return token;
    }

    private PdfToken ReadToken()
    {
        SkipWhitespaceAndComments();
        ReadOnlySpan<byte> data = _data.Span;
        int start = Position;
        if (!InRange(start, data.Length))
        {
            return new PdfToken(PdfTokenKind.EndOfInput, start, ReadOnlyMemory<byte>.Empty);
        }

        switch (data[start])
        {
            case (byte)'[':
                Position++;
                return Simple(PdfTokenKind.ArrayStart, start);
            case (byte)']':
                Position++;
                return Simple(PdfTokenKind.ArrayEnd, start);
            case (byte)'{' or (byte)'}':
                // Braces only appear in PostScript calculator functions (Type 4); expose them as keywords.
                Position++;
                return Simple(PdfTokenKind.Keyword, start);
            case (byte)'<':
                if (InRange(start + 1, data.Length) && data[start + 1] == (byte)'<')
                {
                    Position += 2;
                    return Simple(PdfTokenKind.DictionaryStart, start);
                }

                return ReadHexString(start);
            case (byte)'>':
                if (InRange(start + 1, data.Length) && data[start + 1] == (byte)'>')
                {
                    Position += 2;
                    return Simple(PdfTokenKind.DictionaryEnd, start);
                }

                throw Error("Unexpected '>' outside of a hex string", start);
            case (byte)'(':
                return ReadLiteralString(start);
            case (byte)')':
                throw Error("Unbalanced ')' outside of a literal string", start);
            case (byte)'/':
                return ReadName(start);
            default:
                return ReadNumberOrKeyword(start);
        }
    }

    private PdfParseException Error(string message, int position) => new(message, ErrorBaseOffset + position);

    private PdfToken Simple(PdfTokenKind kind, int start) => new(kind, start, _data[start..Position]);

    /// <summary>
    /// Reads a run of regular characters and classifies it as an integer, a real or a keyword.
    /// Valid numbers: <c>123</c>, <c>+17</c>, <c>-98</c>, <c>34.5</c>, <c>-.002</c>, <c>4.</c> (no exponents).
    /// </summary>
    private PdfToken ReadNumberOrKeyword(int start)
    {
        ReadOnlySpan<byte> data = _data.Span;
        int end = start;
        while (InRange(end, data.Length) && IsRegular(data[end]))
        {
            end++;
        }

        Position = end;
        ReadOnlyMemory<byte> raw = _data[start..end];
        ReadOnlySpan<byte> text = raw.Span;

        if (TryClassifyNumber(text, out bool isReal))
        {
            if (!isReal && long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long integer))
            {
                return new PdfToken(PdfTokenKind.Integer, start, raw, integerValue: integer, realValue: integer);
            }

            // Reals (and integers too large for 64 bits) are parsed as doubles. An overlong digit run (hundreds of
            // digits) overflows to infinity, which no PDF object can hold or be written back as: clamp it to the
            // implementation limit for reals (about +/-3.403e38, ISO 32000-1 Annex C), as other readers do, so every
            // parsed number stays finite.
            double real = double.Parse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
            if (!double.IsFinite(real))
            {
                real = double.IsNegative(real) ? -float.MaxValue : float.MaxValue;
            }

            return new PdfToken(PdfTokenKind.Real, start, raw, realValue: real);
        }

        return new PdfToken(PdfTokenKind.Keyword, start, raw);
    }

    /// <summary>Checks the PDF number grammar: <c>[+-]? digits* ('.' digits*)?</c> with at least one digit.</summary>
    private static bool TryClassifyNumber(ReadOnlySpan<byte> text, out bool isReal)
    {
        isReal = false;
        int i = 0;
        if (i < text.Length && text[i] is (byte)'+' or (byte)'-')
        {
            i++;
        }

        bool sawDigit = false;
        for (; i < text.Length; i++)
        {
            byte b = text[i];
            if (char.IsAsciiDigit((char)b))
            {
                sawDigit = true;
            }
            else if (b == (byte)'.' && !isReal)
            {
                isReal = true;
            }
            else
            {
                return false;
            }
        }

        return sawDigit;
    }

    /// <summary>
    /// Reads <c>/Name</c>. A <c>#</c> followed by two hex digits encodes one byte, so <c>/A#20B</c> is "A B".
    /// </summary>
    /// <remarks>
    /// Names without <c>#</c> are returned without copying (the token's bytes are a slice of the input); only
    /// escaped names are decoded into a new array.
    /// </remarks>
    private PdfToken ReadName(int start)
    {
        ReadOnlySpan<byte> data = _data.Span;
        int end = start + 1; // skip '/'
        bool hasEscape = false;
        while (InRange(end, data.Length) && IsRegular(data[end]))
        {
            hasEscape |= data[end] == (byte)'#';
            end++;
        }

        Position = end;
        ReadOnlyMemory<byte> raw = _data[start..end];
        return new PdfToken(PdfTokenKind.Name, start, raw, bytes: hasEscape ? DecodeNameEscapes(data[(start + 1)..end], start) : null);
    }

    /// <exception cref="PdfParseException">The name contains the escape <c>#00</c>: names cannot contain NUL (§7.3.5).</exception>
    private byte[] DecodeNameEscapes(ReadOnlySpan<byte> name, int start)
    {
        byte[] decoded = new byte[name.Length]; // escapes only ever shrink the name
        int count = 0;
        int pos = 0;
        while (pos < name.Length)
        {
            byte b = name[pos];
            if (b == (byte)'#' && pos + 2 < name.Length && TryHexValue(name[pos + 1], out int hi) && TryHexValue(name[pos + 2], out int lo))
            {
                if ((hi | lo) == 0)
                {
                    // Names cannot contain NUL (§7.3.5). Keeping "#00" literally would make /A#00B decode to the same
                    // key as the valid /A#2300B, so a malformed key could overwrite a valid dictionary entry.
                    throw Error("Invalid name escape #00: PDF names cannot contain NUL", start + 1 + pos);
                }

                decoded[count++] = (byte)((hi << 4) | lo);
                pos += 3;
            }
            else
            {
                // A '#' not followed by two hex digits is kept literally (PDF 1.1-style names).
                decoded[count++] = b;
                pos++;
            }
        }

        return count == decoded.Length ? decoded : decoded.AsSpan(0, count).ToArray();
    }

    /// <summary>
    /// Reads a literal string <c>( ... )</c>. Balanced inner parentheses need no escaping; supported escapes are
    /// <c>\n \r \t \b \f \( \) \\</c>, octal <c>\ddd</c> (1–3 digits) and a backslash-newline line continuation.
    /// An unescaped CR or CR+LF inside the string is normalised to a single LF, as the specification requires.
    /// </summary>
    private PdfToken ReadLiteralString(int start)
    {
        ReadOnlySpan<byte> data = _data.Span;
        int pos = start + 1; // skip '('
        int depth = 1;
        var bytes = new List<byte>(32);

        while (true)
        {
            if (!InRange(pos, data.Length))
            {
                ScanBudget?.Charge(pos - start);
                throw Error("Unterminated literal string", start);
            }

            byte b = data[pos++];
            switch (b)
            {
                case (byte)'(':
                    depth++;
                    bytes.Add(b);
                    break;

                case (byte)')':
                    if (--depth == 0)
                    {
                        Position = pos;
                        return new PdfToken(PdfTokenKind.LiteralString, start, _data[start..pos], bytes: [.. bytes]);
                    }

                    bytes.Add(b);
                    break;

                case (byte)'\r':
                    // Unescaped end-of-line (CR or CR LF) becomes a single LF.
                    if (InRange(pos, data.Length) && data[pos] == (byte)'\n')
                    {
                        pos++;
                    }

                    bytes.Add((byte)'\n');
                    break;

                case (byte)'\\':
                    pos = ReadEscape(data, pos, bytes);
                    break;

                default:
                    bytes.Add(b);
                    break;
            }
        }
    }

    /// <summary>Decodes one escape sequence; <paramref name="pos"/> points just past the backslash.</summary>
    private int ReadEscape(ReadOnlySpan<byte> data, int pos, List<byte> output)
    {
        if (!InRange(pos, data.Length))
        {
            return pos; // A trailing lone backslash; the caller will report the unterminated string.
        }

        byte e = data[pos++];
        switch (e)
        {
            case (byte)'n': output.Add((byte)'\n'); break;
            case (byte)'r': output.Add((byte)'\r'); break;
            case (byte)'t': output.Add((byte)'\t'); break;
            case (byte)'b': output.Add((byte)'\b'); break;
            case (byte)'f': output.Add((byte)'\f'); break;
            case (byte)'(' or (byte)')' or (byte)'\\': output.Add(e); break;

            case (byte)'\r':
                // Line continuation: backslash + EOL (CR, LF or CR LF) produces nothing.
                if (InRange(pos, data.Length) && data[pos] == (byte)'\n')
                {
                    pos++;
                }

                break;
            case (byte)'\n':
                break;

            case >= (byte)'0' and <= (byte)'7':
                // Octal \d, \dd or \ddd. High-order overflow (e.g. \777) is ignored per the spec.
                int value = e - '0';
                for (int digits = 1; digits < 3 && InRange(pos, data.Length) && data[pos] is >= (byte)'0' and <= (byte)'7'; digits++)
                {
                    value = (value << 3) | (data[pos++] - '0');
                }

                output.Add((byte)value);
                break;

            default:
                // An unknown escape: the backslash is ignored and the character kept.
                output.Add(e);
                break;
        }

        return pos;
    }

    /// <summary>
    /// Reads a hex string <c>&lt;48 65 6C&gt;</c>. Whitespace is ignored; an odd final digit is padded with 0
    /// (so <c>&lt;901FA&gt;</c> is the bytes 90 1F A0).
    /// </summary>
    private PdfToken ReadHexString(int start)
    {
        ReadOnlySpan<byte> data = _data.Span;
        int pos = start + 1; // skip '<'
        var bytes = new List<byte>(16);
        int pendingHigh = -1;

        while (true)
        {
            if (!InRange(pos, data.Length))
            {
                ScanBudget?.Charge(pos - start);
                throw Error("Unterminated hex string", start);
            }

            byte b = data[pos++];
            if (b == (byte)'>')
            {
                break;
            }

            if (IsWhitespace(b))
            {
                continue;
            }

            if (!TryHexValue(b, out int nibble))
            {
                ScanBudget?.Charge(pos - start);
                throw Error($"Invalid character '{(char)b}' in hex string", pos - 1);
            }

            if (pendingHigh < 0)
            {
                pendingHigh = nibble;
            }
            else
            {
                bytes.Add((byte)((pendingHigh << 4) | nibble));
                pendingHigh = -1;
            }
        }

        if (pendingHigh >= 0)
        {
            bytes.Add((byte)(pendingHigh << 4));
        }

        Position = pos;
        return new PdfToken(PdfTokenKind.HexString, start, _data[start..pos], bytes: [.. bytes]);
    }

    /// <summary>Converts an ASCII hex digit (<c>0-9 A-F a-f</c>) to its value.</summary>
    internal static bool TryHexValue(byte b, out int value)
    {
        value = b switch
        {
            >= (byte)'0' and <= (byte)'9' => b - '0',
            >= (byte)'A' and <= (byte)'F' => b - 'A' + 10,
            >= (byte)'a' and <= (byte)'f' => b - 'a' + 10,
            _ => -1,
        };
        return value >= 0;
    }
}
