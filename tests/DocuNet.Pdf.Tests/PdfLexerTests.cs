using DocuNet.Pdf.Parsing;
using Xunit;
using static DocuNet.Pdf.Tests.TestHelpers;

namespace DocuNet.Pdf.Tests;

public sealed class PdfLexerTests
{
    private static List<PdfToken> Tokenize(string text)
    {
        var lexer = new PdfLexer(Latin1(text));
        var tokens = new List<PdfToken>();
        for (PdfToken token = lexer.NextToken(); token.Kind != PdfTokenKind.EndOfInput; token = lexer.NextToken())
        {
            tokens.Add(token);
        }

        return tokens;
    }

    [Fact]
    public void Tokenizes_Delimiters_And_Skips_Whitespace_And_Comments()
    {
        List<PdfToken> tokens = Tokenize("<< % a comment\r\n /Key [ 1 ] >>\t\f\0");

        Assert.Equal(
            [PdfTokenKind.DictionaryStart, PdfTokenKind.Name, PdfTokenKind.ArrayStart, PdfTokenKind.Integer, PdfTokenKind.ArrayEnd, PdfTokenKind.DictionaryEnd],
            tokens.Select(t => t.Kind));
    }

    [Theory]
    [InlineData("123", 123L)]
    [InlineData("+17", 17L)]
    [InlineData("-98", -98L)]
    [InlineData("0", 0L)]
    [InlineData("00042", 42L)]
    public void Parses_Integers(string text, long expected)
    {
        PdfToken token = Assert.Single(Tokenize(text));
        Assert.Equal(PdfTokenKind.Integer, token.Kind);
        Assert.Equal(expected, token.IntegerValue);
    }

    [Theory]
    [InlineData("34.5", 34.5)]
    [InlineData("-3.62", -3.62)]
    [InlineData("+123.6", 123.6)]
    [InlineData("4.", 4.0)]
    [InlineData("-.002", -0.002)]
    [InlineData(".5", 0.5)]
    [InlineData("0.0", 0.0)]
    public void Parses_Reals(string text, double expected)
    {
        PdfToken token = Assert.Single(Tokenize(text));
        Assert.Equal(PdfTokenKind.Real, token.Kind);
        Assert.Equal(expected, token.RealValue, 10);
    }

    [Fact]
    public void Huge_Integer_Falls_Back_To_Real()
    {
        PdfToken token = Assert.Single(Tokenize("99999999999999999999999"));
        Assert.Equal(PdfTokenKind.Real, token.Kind);
        Assert.Equal(1e23, token.RealValue, 1e10);
    }

    [Theory]
    [InlineData("", 1)]
    [InlineData("+", 1)]
    [InlineData("-", -1)]
    [InlineData("", 1, ".5")]
    [InlineData("-", -1, ".")]
    public void Overlong_Number_Is_Clamped_To_A_Finite_Real(string sign, int expectedSign, string suffix = "")
    {
        // 400 digits overflow double to infinity; PDF objects must stay finite so they can be written back.
        PdfToken token = Assert.Single(Tokenize(sign + new string('9', 400) + suffix));
        Assert.Equal(PdfTokenKind.Real, token.Kind);
        Assert.True(double.IsFinite(token.RealValue));
        Assert.Equal(expectedSign * (double)float.MaxValue, token.RealValue);
    }

    [Theory]
    [InlineData("-")]
    [InlineData("+.")]
    [InlineData("1.2.3")]
    [InlineData("12abc")]
    public void Malformed_Numbers_Are_Keywords(string text)
    {
        Assert.Equal(PdfTokenKind.Keyword, Assert.Single(Tokenize(text)).Kind);
    }

    [Theory]
    [InlineData("/Type", "Type")]
    [InlineData("/A;Name_With-Various***Characters?", "A;Name_With-Various***Characters?")]
    [InlineData("/1.2", "1.2")]
    [InlineData("/A#20B", "A B")]
    [InlineData("/lime#20Green", "lime Green")]
    [InlineData("/paired#28#29parentheses", "paired()parentheses")]
    [InlineData("/The_Key_of_F#23_Minor", "The_Key_of_F#_Minor")]
    [InlineData("/#41", "A")]
    [InlineData("/Bad#ZZ", "Bad#ZZ")]
    [InlineData("/", "")]
    public void Decodes_Names_With_Hex_Escapes(string text, string expected)
    {
        PdfToken token = Assert.Single(Tokenize(text));
        Assert.Equal(PdfTokenKind.Name, token.Kind);
        Assert.Equal(expected, Ascii(token.Bytes));
    }

    [Fact]
    public void Names_End_At_Delimiters()
    {
        List<PdfToken> tokens = Tokenize("/Name1/Name2[/Name3]");
        Assert.Equal(["Name1", "Name2", "Name3"], tokens.Where(t => t.Kind == PdfTokenKind.Name).Select(t => Ascii(t.Bytes)));
    }

    [Theory]
    [InlineData("(This is a string)", "This is a string")]
    [InlineData("(Strings may contain (balanced) parentheses ( ) and special chars *!&}^%)", "Strings may contain (balanced) parentheses ( ) and special chars *!&}^%")]
    [InlineData("(nested ((deeply)) parens)", "nested ((deeply)) parens")]
    [InlineData(@"(escaped \( and \) parens)", "escaped ( and ) parens")]
    [InlineData(@"(a backslash \\ here)", @"a backslash \ here")]
    [InlineData(@"(\n\r\t\b\f)", "\n\r\t\b\f")]
    [InlineData(@"(\053)", "+")]
    [InlineData(@"(\53)", "+")]
    [InlineData(@"(\0053)", "\u00053")]
    [InlineData(@"(\5x)", "\u0005x")]
    [InlineData(@"(\q)", "q")]
    [InlineData("()", "")]
    public void Decodes_Literal_Strings(string text, string expected)
    {
        PdfToken token = Assert.Single(Tokenize(text));
        Assert.Equal(PdfTokenKind.LiteralString, token.Kind);
        Assert.Equal(expected, Ascii(token.Bytes));
    }

    [Theory]
    [InlineData("(line one\\\nline two)", "line oneline two")]
    [InlineData("(line one\\\r\nline two)", "line oneline two")]
    [InlineData("(line one\\\rline two)", "line oneline two")]
    public void Backslash_Newline_Is_A_Line_Continuation(string text, string expected)
    {
        Assert.Equal(expected, Ascii(Assert.Single(Tokenize(text)).Bytes));
    }

    [Theory]
    [InlineData("(a\r\nb)", "a\nb")]
    [InlineData("(a\rb)", "a\nb")]
    [InlineData("(a\nb)", "a\nb")]
    public void Unescaped_End_Of_Line_Is_Normalised_To_LF(string text, string expected)
    {
        Assert.Equal(expected, Ascii(Assert.Single(Tokenize(text)).Bytes));
    }

    [Theory]
    [InlineData("<4E6F762073686D6F7A206B6120706F702E>", "Nov shmoz ka pop.")]
    [InlineData("<48 65\n6c 6C\t6F>", "Hello")]
    [InlineData("<901FA>", "\u0090\u001F ")]
    [InlineData("<7>", "p")]
    [InlineData("<>", "")]
    public void Decodes_Hex_Strings(string text, string expected)
    {
        PdfToken token = Assert.Single(Tokenize(text));
        Assert.Equal(PdfTokenKind.HexString, token.Kind);
        Assert.Equal(expected, Ascii(token.Bytes));
    }

    [Theory]
    [InlineData("(unterminated")]
    [InlineData("<48656C")]
    [InlineData("<48XY>")]
    [InlineData(")")]
    [InlineData(">")]
    public void Malformed_Input_Throws(string text)
    {
        Assert.Throws<PdfParseException>(() => Tokenize(text));
    }

    [Fact]
    public void Recognises_Keywords()
    {
        string[] keywords = ["true", "false", "null", "obj", "endobj", "stream", "endstream", "R", "xref", "trailer", "startxref"];
        List<PdfToken> tokens = Tokenize(string.Join(' ', keywords));

        Assert.All(tokens, t => Assert.Equal(PdfTokenKind.Keyword, t.Kind));
        Assert.Equal(keywords, tokens.Select(t => Ascii(t.Raw.Span)));
        Assert.True(tokens[3].IsKeyword("obj"u8));
        Assert.False(tokens[3].IsKeyword("endobj"u8));
    }

    [Fact]
    public void Peek_Does_Not_Consume_And_Offsets_Are_Reported()
    {
        var lexer = new PdfLexer(Latin1("  12 0 obj"));
        PdfToken peeked = lexer.PeekToken();
        PdfToken read = lexer.NextToken();

        Assert.Equal(peeked.Offset, read.Offset);
        Assert.Equal(2, read.Offset);
        Assert.Equal(12, read.IntegerValue);
        Assert.Equal(4, lexer.Position);
    }
}
