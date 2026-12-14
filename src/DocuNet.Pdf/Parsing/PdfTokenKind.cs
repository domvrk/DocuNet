namespace DocuNet.Pdf.Parsing;

/// <summary>The kinds of token produced by <see cref="PdfLexer"/>.</summary>
internal enum PdfTokenKind
{
    /// <summary>No more input.</summary>
    EndOfInput = 0,

    /// <summary>An integer such as <c>42</c> or <c>-7</c>.</summary>
    Integer,

    /// <summary>A real number such as <c>3.14</c> or <c>-.5</c>.</summary>
    Real,

    /// <summary>A name such as <c>/Type</c>.</summary>
    Name,

    /// <summary>A literal string <c>(...)</c>.</summary>
    LiteralString,

    /// <summary>A hexadecimal string <c>&lt;...&gt;</c>.</summary>
    HexString,

    /// <summary><c>[</c></summary>
    ArrayStart,

    /// <summary><c>]</c></summary>
    ArrayEnd,

    /// <summary><c>&lt;&lt;</c></summary>
    DictionaryStart,

    /// <summary><c>&gt;&gt;</c></summary>
    DictionaryEnd,

    /// <summary>
    /// A bare word: <c>true</c>, <c>false</c>, <c>null</c>, <c>obj</c>, <c>endobj</c>, <c>stream</c>,
    /// <c>endstream</c>, <c>R</c>, <c>xref</c>, <c>trailer</c>, <c>startxref</c>, a content-stream operator
    /// such as <c>re</c>, or a PostScript brace <c>{</c> / <c>}</c>.
    /// </summary>
    Keyword,
}
