using DocuNet.Pdf.Objects;

namespace DocuNet.Pdf.Parsing;

/// <summary>An indirect object definition <c>N G obj ... endobj</c>: its id plus its value.</summary>
/// <param name="Id">The object number and generation.</param>
/// <param name="Value">The object's value (a <see cref="PdfStream"/> if the definition contained stream data).</param>
internal sealed record PdfIndirectObject(PdfObjectId Id, PdfObject Value);

/// <summary>
/// Builds <see cref="PdfObject"/> trees from the tokens of a <see cref="PdfLexer"/> (ISO 32000-1, §7.3).
/// </summary>
/// <remarks>
/// <para>Parses three kinds of input:</para>
/// <list type="bullet">
///   <item><see cref="ParseObject()"/>: a direct object, e.g. <c>&lt;&lt; /Type /Page /Parent 3 0 R &gt;&gt;</c>.</item>
///   <item><see cref="ParseIndirectObject"/>: a definition <c>12 0 obj ... endobj</c>, including stream data.</item>
///   <item>Indirect references <c>12 0 R</c>, recognised by two-token look-ahead after an integer.</item>
/// </list>
/// <para>
/// A stream's <c>/Length</c> may itself be an indirect reference (<c>/Length 13 0 R</c>), common when a writer
/// only learns the length after streaming the data. Supply a <c>lengthResolver</c> to look it up; if the length
/// is unavailable or wrong, the parser falls back to scanning for the <c>endstream</c> keyword.
/// </para>
/// </remarks>
internal sealed class PdfObjectParser
{
    /// <summary>Maximum nesting of arrays/dictionaries; protects against stack overflow on hostile input.</summary>
    public const int MaxNestingDepth = 256;

    private readonly PdfLexer _lexer;
    private readonly Func<PdfIndirectReference, PdfObject?>? _lengthResolver;

    /// <summary>Creates a parser over <paramref name="lexer"/>.</summary>
    /// <param name="lexer">The token source.</param>
    /// <param name="lengthResolver">Optional callback that resolves an indirect <c>/Length</c> value.</param>
    public PdfObjectParser(PdfLexer lexer, Func<PdfIndirectReference, PdfObject?>? lengthResolver = null)
    {
        ArgumentNullException.ThrowIfNull(lexer);
        _lexer = lexer;
        _lengthResolver = lengthResolver;
    }

    /// <summary>Creates a parser over raw PDF bytes, starting at offset 0.</summary>
    public PdfObjectParser(ReadOnlyMemory<byte> data, Func<PdfIndirectReference, PdfObject?>? lengthResolver = null)
        : this(new PdfLexer(data), lengthResolver)
    {
    }

    /// <summary>The underlying lexer (its <see cref="PdfLexer.Position"/> may be moved freely between calls).</summary>
    public PdfLexer Lexer => _lexer;

    /// <summary>Parses the next direct object (or indirect reference).</summary>
    /// <exception cref="PdfParseException">The input is malformed or ends prematurely.</exception>
    public PdfObject ParseObject() => ParseObject(_lexer.NextToken(), depth: 0);

    /// <summary>Parses an indirect object definition (<c>N G obj ... endobj</c>) starting at <paramref name="offset"/>.</summary>
    public PdfIndirectObject ParseIndirectObjectAt(int offset)
    {
        _lexer.Position = offset;
        return ParseIndirectObject();
    }

    /// <summary>Parses an indirect object definition (<c>N G obj ... endobj</c>) at the current position.</summary>
    /// <exception cref="PdfParseException">The input is not an indirect object definition.</exception>
    public PdfIndirectObject ParseIndirectObject()
    {
        PdfToken number = _lexer.NextToken();
        PdfToken generation = _lexer.NextToken();
        PdfToken keyword = _lexer.NextToken();
        if (number.Kind != PdfTokenKind.Integer || generation.Kind != PdfTokenKind.Integer || !keyword.IsKeyword("obj"u8))
        {
            throw new PdfParseException("Expected an indirect object header 'N G obj'", number.Offset);
        }

        if (number.IntegerValue is < 0 or > int.MaxValue || generation.IntegerValue is < 0 or > int.MaxValue)
        {
            throw new PdfParseException("Indirect object number or generation is out of range", number.Offset);
        }

        var id = new PdfObjectId((int)number.IntegerValue, (int)generation.IntegerValue);

        // Some broken files contain "N G obj endobj" (an empty object); treat it as null.
        PdfToken first = _lexer.NextToken();
        if (first.IsKeyword("endobj"u8))
        {
            return new PdfIndirectObject(id, PdfNull.Instance);
        }

        PdfObject value = ParseObject(first, depth: 0);

        // A dictionary immediately followed by the 'stream' keyword is a stream object.
        if (value is PdfDictionary dictionary && _lexer.PeekToken().IsKeyword("stream"u8))
        {
            _lexer.NextToken(); // consume 'stream'
            value = new PdfStream(dictionary, ReadStreamData(dictionary));
        }

        // 'endobj' is required by the spec, but tolerate its absence (we already have the value).
        if (_lexer.PeekToken().IsKeyword("endobj"u8))
        {
            _lexer.NextToken();
        }

        return new PdfIndirectObject(id, value);
    }

    private PdfObject ParseObject(PdfToken token, int depth)
    {
        if (depth > MaxNestingDepth)
        {
            throw new PdfParseException($"Objects nested deeper than {MaxNestingDepth} levels", token.Offset);
        }

        switch (token.Kind)
        {
            case PdfTokenKind.Integer:
                return (PdfObject?)TryParseReference(token) ?? new PdfInteger(token.IntegerValue);
            case PdfTokenKind.Real:
                return new PdfReal(token.RealValue);
            case PdfTokenKind.Name:
                return PdfName.FromBytes(token.Bytes);
            case PdfTokenKind.LiteralString:
                return new PdfString(token.DecodedBytes!, isHex: false);
            case PdfTokenKind.HexString:
                return new PdfString(token.DecodedBytes!, isHex: true);
            case PdfTokenKind.ArrayStart:
                return ParseArray(depth);
            case PdfTokenKind.DictionaryStart:
                return ParseDictionary(depth);
            case PdfTokenKind.Keyword when token.IsKeyword("true"u8):
                return PdfBoolean.True;
            case PdfTokenKind.Keyword when token.IsKeyword("false"u8):
                return PdfBoolean.False;
            case PdfTokenKind.Keyword when token.IsKeyword("null"u8):
                return PdfNull.Instance;
            case PdfTokenKind.EndOfInput:
                throw new PdfParseException("Unexpected end of input while reading an object", token.Offset);
            default:
                throw new PdfParseException($"Unexpected token {token}", token.Offset);
        }
    }

    /// <summary>
    /// After an integer, looks ahead for "<c>G R</c>". If found, consumes it and returns the reference;
    /// otherwise restores the position and returns null (the integer is just a number).
    /// </summary>
    private PdfIndirectReference? TryParseReference(PdfToken number)
    {
        if (number.IntegerValue is < 0 or > int.MaxValue)
        {
            return null;
        }

        int saved = _lexer.Position;
        PdfToken generation = _lexer.NextToken();
        if (generation.Kind == PdfTokenKind.Integer && generation.IntegerValue is >= 0 and <= int.MaxValue)
        {
            PdfToken r = _lexer.NextToken();
            if (r.IsKeyword("R"u8))
            {
                return new PdfIndirectReference((int)number.IntegerValue, (int)generation.IntegerValue);
            }
        }

        _lexer.Position = saved;
        return null;
    }

    private PdfArray ParseArray(int depth)
    {
        var items = new List<PdfObject>();
        while (true)
        {
            PdfToken token = _lexer.NextToken();
            if (token.Kind == PdfTokenKind.ArrayEnd)
            {
                return new PdfArray(items);
            }

            items.Add(ParseObject(token, depth + 1));
        }
    }

    private PdfDictionary ParseDictionary(int depth)
    {
        var entries = new Dictionary<string, PdfObject>(StringComparer.Ordinal);
        while (true)
        {
            PdfToken token = _lexer.NextToken();
            if (token.Kind == PdfTokenKind.DictionaryEnd)
            {
                return new PdfDictionary(entries);
            }

            if (token.Kind != PdfTokenKind.Name)
            {
                throw new PdfParseException($"Dictionary keys must be names, found {token}", token.Offset);
            }

            string key = PdfName.DecodeValue(token.Bytes);
            PdfToken valueToken = _lexer.NextToken();
            if (valueToken.Kind == PdfTokenKind.DictionaryEnd)
            {
                // A key with no value ("<< /Key >>") is malformed; treat the value as null and finish.
                entries[key] = PdfNull.Instance;
                return new PdfDictionary(entries);
            }

            // If a key appears twice the last value wins.
            entries[key] = ParseObject(valueToken, depth + 1);
        }
    }

    /// <summary>
    /// Reads the bytes between <c>stream</c> and <c>endstream</c>. The lexer is positioned just after the
    /// <c>stream</c> keyword; on return it is positioned just after <c>endstream</c>.
    /// </summary>
    private ReadOnlyMemory<byte> ReadStreamData(PdfDictionary dictionary)
    {
        ReadOnlySpan<byte> data = _lexer.Data.Span;
        int pos = _lexer.Position;

        // The keyword must be followed by CR LF or LF (a lone CR is tolerated). Some writers add spaces first.
        int afterSpaces = pos;
        while (afterSpaces < data.Length && data[afterSpaces] is (byte)' ' or (byte)'\t')
        {
            afterSpaces++;
        }

        if (afterSpaces < data.Length && data[afterSpaces] is (byte)'\r' or (byte)'\n')
        {
            pos = afterSpaces;
            if (data[pos] == (byte)'\r')
            {
                pos++;
            }

            if (pos < data.Length && data[pos] == (byte)'\n')
            {
                pos++;
            }
        }

        int dataStart = pos;
        bool declared = TryGetDeclaredLength(dictionary, out int length);
        long declaredStreamEnd = (long)dataStart + length;
        bool trustDeclared = declared && declaredStreamEnd != _lexer.RejectedDeclaredStreamEnd;
        bool truncated = _lexer.IsTruncated;

        // A window that ends before the stream's data is complete (see PdfByteSource.Parse): ask for one covering the
        // data plus room for the 'endstream' keyword, so that the checks below see the same bytes as in the whole file.
        if (truncated)
        {
            const int KeywordSlack = 256;
            if (afterSpaces >= data.Length)
            {
                throw new PdfWindowExhaustedException();
            }

            if (trustDeclared && declaredStreamEnd + KeywordSlack > data.Length)
            {
                throw new PdfWindowExhaustedException(declaredStreamEnd + KeywordSlack, endStreamSearchFrom: dataStart, declaredStreamEnd: declaredStreamEnd);
            }

            // Whitespace runs to the end of the window: the keyword (if any) lies beyond it.
            if (trustDeclared && SkipWhitespace(data, dataStart + length) + "endstream"u8.Length + 1 > data.Length)
            {
                throw new PdfWindowExhaustedException((long)data.Length * 4);
            }
        }

        // Fast path: trust /Length if it lands exactly on 'endstream'. (Compare against the remaining length rather
        // than computing dataStart + length, which could overflow for a hostile /Length.)
        if (declared
            && length <= data.Length - dataStart
            && IsEndStreamAt(data, dataStart + length, out int afterKeyword))
        {
            _lexer.Position = afterKeyword;
            return _lexer.Data.Slice(dataStart, length);
        }

        // Slow path: /Length is missing or wrong, so search for the 'endstream' keyword instead. In a truncated window
        // the search may need bytes beyond it; the window is then extended just far enough (PdfByteSource scans ahead
        // in chunks rather than growing the window towards the end of the file).
        int keyword = FindEndStream(data, dataStart, truncated, _lexer.ScanBudget, out bool settled);
        if (!settled)
        {
            throw new PdfWindowExhaustedException(endStreamSearchFrom: dataStart);
        }

        if (keyword < 0)
        {
            throw new PdfParseException("Stream is missing its 'endstream' keyword", dataStart);
        }

        int dataEnd = keyword;

        // The end-of-line marker before 'endstream' is not part of the data.
        if (dataEnd > dataStart && data[dataEnd - 1] == (byte)'\n')
        {
            dataEnd--;
        }

        if (dataEnd > dataStart && data[dataEnd - 1] == (byte)'\r')
        {
            dataEnd--;
        }

        _lexer.Position = keyword + "endstream"u8.Length;
        return _lexer.Data[dataStart..dataEnd];
    }

    /// <summary>
    /// Finds the most plausible <c>endstream</c> keyword at or after <paramref name="start"/>, or -1. Binary
    /// stream data may contain the bytes "endstream" by chance, so candidates are ranked: the keyword must end at a
    /// token boundary, and one that starts a line and is followed by <c>endobj</c> is preferred. To keep the
    /// search cheap on damaged files, only a few candidates past the first acceptable one are examined.
    /// </summary>
    /// <param name="data">The bytes searched.</param>
    /// <param name="start">Where the stream data starts.</param>
    /// <param name="truncated">True when the file continues past <paramref name="data"/>.</param>
    /// <param name="budget">Counts the bytes searched, if set.</param>
    /// <param name="settled">
    /// False when <paramref name="truncated"/> and the answer could change with more bytes (the search ran out of
    /// candidates, or ranking one looked at the end of the data).
    /// </param>
    private static int FindEndStream(ReadOnlySpan<byte> data, int start, bool truncated, PdfScanBudget? budget, out bool settled)
    {
        var search = new PdfEndStreamSearch();
        long needed = 0;
        bool stopped = false;
        int pos = start;
        while (pos < data.Length)
        {
            int relative = data[pos..].IndexOf("endstream"u8);
            budget?.Charge(relative < 0 ? data.Length - pos : relative);
            if (relative < 0)
            {
                break;
            }

            int candidate = pos + relative;
            pos = candidate + 1;
            int score = RankEndStreamCandidate(data, candidate, candidate == start, out int candidateNeeds);
            budget?.Charge(candidateNeeds - candidate); // ranking skips whitespace and comments after the keyword
            needed = Math.Max(needed, candidateNeeds);
            if (search.Offer(candidate, score))
            {
                stopped = true;
                break;
            }
        }

        settled = !truncated || (stopped && needed <= data.Length);
        return (int)search.Best;
    }

    /// <summary>
    /// Scores the <c>endstream</c> at <paramref name="candidate"/>: -1 when it does not end at a token boundary,
    /// otherwise +1 when it starts a line and +2 when <c>endobj</c> follows.
    /// </summary>
    /// <param name="data">Bytes containing the candidate; the byte before it must be included unless <paramref name="atStreamStart"/>.</param>
    /// <param name="candidate">The keyword's index in <paramref name="data"/>.</param>
    /// <param name="atStreamStart">True when the keyword starts the stream data (which counts as a line start).</param>
    /// <param name="needed">
    /// An index such that the score is decided by the bytes before it: a result past the end of
    /// <paramref name="data"/> means the score may change when more bytes follow.
    /// </param>
    internal static int RankEndStreamCandidate(ReadOnlySpan<byte> data, int candidate, bool atStreamStart, out int needed)
    {
        int after = candidate + "endstream"u8.Length;
        needed = after + 1;
        if (!IsTokenBoundary(data, after))
        {
            return -1;
        }

        bool atLineStart = atStreamStart || data[candidate - 1] is (byte)'\r' or (byte)'\n';
        int afterWs = SkipWhitespaceAndComments(data, after);
        needed = afterWs + "endobj"u8.Length + 1;
        bool beforeEndObj = data[afterWs..].StartsWith("endobj"u8)
            && IsTokenBoundary(data, afterWs + "endobj"u8.Length);
        return (atLineStart ? 1 : 0) + (beforeEndObj ? 2 : 0);
    }

    private bool TryGetDeclaredLength(PdfDictionary dictionary, out int length)
    {
        length = 0;
        if (!dictionary.TryGetValue("Length", out PdfObject? lengthObject))
        {
            return false;
        }

        if (lengthObject is PdfIndirectReference reference)
        {
            lengthObject = _lengthResolver?.Invoke(reference);
        }

        if (lengthObject is PdfInteger integer && integer.Value is >= 0 and <= int.MaxValue)
        {
            length = (int)integer.Value;
            return true;
        }

        return false;
    }

    /// <summary>
    /// True if, after optional whitespace, the keyword <c>endstream</c> starts at <paramref name="offset"/> and ends
    /// at a token boundary (so <c>endstreaming</c> does not match).
    /// </summary>
    internal static bool IsEndStreamAt(ReadOnlySpan<byte> data, int offset, out int afterKeyword)
    {
        offset = SkipWhitespace(data, offset);
        afterKeyword = offset + "endstream"u8.Length;
        return data[offset..].StartsWith("endstream"u8) && IsTokenBoundary(data, afterKeyword);
    }

    private static int SkipWhitespace(ReadOnlySpan<byte> data, int offset)
    {
        while (offset < data.Length && PdfLexer.IsWhitespace(data[offset]))
        {
            offset++;
        }

        return offset;
    }

    private static int SkipWhitespaceAndComments(ReadOnlySpan<byte> data, int offset)
    {
        while (offset < data.Length)
        {
            if (PdfLexer.IsWhitespace(data[offset]))
            {
                offset++;
            }
            else if (data[offset] == (byte)'%')
            {
                offset++;
                while (offset < data.Length && data[offset] is not ((byte)'\r' or (byte)'\n'))
                {
                    offset++;
                }
            }
            else
            {
                break;
            }
        }

        return offset;
    }

    /// <summary>True at the end of the data or in front of whitespace or a delimiter.</summary>
    private static bool IsTokenBoundary(ReadOnlySpan<byte> data, int offset) =>
        offset >= data.Length || !PdfLexer.IsRegular(data[offset]);
}
