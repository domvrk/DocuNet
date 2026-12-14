using System.Text;

namespace DocuNet.Pdf.Parsing;

/// <summary>A single lexical token produced by <see cref="PdfLexer"/>.</summary>
/// <remarks>
/// Tokens are small value types. Numbers carry their parsed value; names and strings carry their
/// decoded bytes (escapes resolved); every token carries the raw source slice it was read from.
/// </remarks>
internal readonly struct PdfToken
{
    internal PdfToken(PdfTokenKind kind, int offset, ReadOnlyMemory<byte> raw, long integerValue = 0, double realValue = 0, byte[]? bytes = null)
    {
        Kind = kind;
        Offset = offset;
        Raw = raw;
        IntegerValue = integerValue;
        RealValue = realValue;
        DecodedBytes = bytes;
    }

    /// <summary>The token kind.</summary>
    public PdfTokenKind Kind { get; }

    /// <summary>The byte offset of the token's first byte in the lexer input.</summary>
    public int Offset { get; }

    /// <summary>The raw source bytes of the token (e.g. <c>/A#20B</c> or <c>(a\)b)</c>).</summary>
    public ReadOnlyMemory<byte> Raw { get; }

    /// <summary>The value of an <see cref="PdfTokenKind.Integer"/> token.</summary>
    public long IntegerValue { get; }

    /// <summary>The value of a <see cref="PdfTokenKind.Real"/> token (also set for integers).</summary>
    public double RealValue { get; }

    /// <summary>
    /// The decoded bytes of a <see cref="PdfTokenKind.Name"/> (without <c>/</c>, <c>#XX</c> decoded),
    /// <see cref="PdfTokenKind.LiteralString"/> or <see cref="PdfTokenKind.HexString"/> token; empty for other kinds.
    /// </summary>
    /// <remarks>
    /// Names without <c>#</c> escapes (almost all of them) are not copied: their bytes are a slice of the input.
    /// </remarks>
    public ReadOnlySpan<byte> Bytes =>
        DecodedBytes ?? (Kind == PdfTokenKind.Name && !Raw.IsEmpty ? Raw.Span[1..] : ReadOnlySpan<byte>.Empty);

    /// <summary>The decoded bytes when they had to be copied (strings, escaped names); otherwise null.</summary>
    internal byte[]? DecodedBytes { get; }

    /// <summary>True if this is a keyword token whose text equals <paramref name="keyword"/> (e.g. <c>"obj"u8</c>).</summary>
    public bool IsKeyword(ReadOnlySpan<byte> keyword) => Kind == PdfTokenKind.Keyword && Raw.Span.SequenceEqual(keyword);

    /// <summary>Human-readable form for debugging, e.g. <c>Keyword 'obj' @ 12</c>.</summary>
    public override string ToString() => $"{Kind} '{Encoding.Latin1.GetString(Raw.Span)}' @ {Offset}";
}
