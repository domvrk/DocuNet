using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;
using Xunit;
using static DocuNet.Pdf.Tests.TestHelpers;

namespace DocuNet.Pdf.Tests;

public sealed class PdfObjectParserTests
{
    [Fact]
    public void Parses_Scalars()
    {
        Assert.Same(PdfNull.Instance, Parse("null"));
        Assert.Same(PdfBoolean.True, Parse("true"));
        Assert.Same(PdfBoolean.False, Parse("false"));
        Assert.Equal(new PdfInteger(-42), Parse("-42"));
        Assert.Equal(new PdfReal(3.25), Parse("3.25"));
        Assert.Equal(new PdfName("Type"), Parse("/Type"));
    }

    [Fact]
    public void Parses_Strings_And_Remembers_Their_Form()
    {
        var literal = Assert.IsType<PdfString>(Parse("(Hi \\(there\\))"));
        var hex = Assert.IsType<PdfString>(Parse("<4869>"));

        Assert.False(literal.IsHex);
        Assert.Equal("Hi (there)", literal.GetText());
        Assert.True(hex.IsHex);
        Assert.Equal("Hi", hex.GetText());
    }

    [Fact]
    public void String_Text_Honours_Utf16_Byte_Order_Mark()
    {
        var text = Assert.IsType<PdfString>(Parse("<FEFF00480069263A>"));
        Assert.Equal("Hi☺", text.GetText());
    }

    [Fact]
    public void Parses_Indirect_References()
    {
        var reference = Assert.IsType<PdfIndirectReference>(Parse("12 0 R"));
        Assert.Equal(12, reference.ObjectNumber);
        Assert.Equal(0, reference.Generation);
        Assert.Equal(new PdfObjectId(12, 0), reference.Id);
    }

    [Fact]
    public void Distinguishes_References_From_Plain_Numbers_In_Arrays()
    {
        var array = Assert.IsType<PdfArray>(Parse("[1 2 3 0 R 4 5 R 6 -1 0]"));

        Assert.Equal(7, array.Count);
        Assert.Equal(new PdfInteger(1), array[0]);
        Assert.Equal(new PdfInteger(2), array[1]);
        Assert.Equal(new PdfIndirectReference(3, 0), array[2]);
        Assert.Equal(new PdfIndirectReference(4, 5), array[3]);
        Assert.Equal(new PdfInteger(6), array[4]);
        Assert.Equal(new PdfInteger(-1), array[5]);
        Assert.Equal(new PdfInteger(0), array[6]);
    }

    [Fact]
    public void Trailing_R_After_Numbers_Is_An_Error_Outside_References()
    {
        // "-1 0 R" leaves a lone R keyword which is not a valid object.
        Assert.Throws<PdfParseException>(() => Parse("[-1 0 R]"));
    }

    [Fact]
    public void Parses_Nested_Arrays_And_Dictionaries()
    {
        var dict = Assert.IsType<PdfDictionary>(Parse("""
            << /Type /Page
               /MediaBox [0 0 612.0 792]
               /Resources << /Font << /F1 5 0 R >> /ProcSet [/PDF /Text] >>
               /Empty << >>
               /Nothing null
               /Flag true
            >>
            """));

        Assert.True(dict.IsName("Type", "Page"));
        Assert.True(dict.TryGetArray("MediaBox", out PdfArray mediaBox));
        Assert.True(mediaBox.TryGetNumbers(out double[] box));
        Assert.Equal([0, 0, 612, 792], box);
        Assert.True(mediaBox.TryGetInt(2, out int width)); // 612.0 is accepted as a whole number
        Assert.Equal(612, width);

        Assert.True(dict.TryGetDictionary("Resources", out PdfDictionary resources));
        Assert.True(resources.TryGetDictionary("Font", out PdfDictionary fonts));
        Assert.True(fonts.TryGetReference("F1", out PdfIndirectReference f1));
        Assert.Equal(5, f1.ObjectNumber);
        Assert.True(resources.TryGetArray("ProcSet", out PdfArray procSet));
        Assert.True(procSet.TryGetName(1, out PdfName text) && text.Is("Text"));

        Assert.True(dict.TryGetDictionary("Empty", out PdfDictionary empty));
        Assert.Empty(empty);
        Assert.Same(PdfNull.Instance, dict["Nothing"]);
        Assert.True(dict.TryGetBoolean("Flag", out bool flag) && flag);
    }

    [Fact]
    public void Typed_Helpers_Return_False_On_Type_Mismatch_Or_Missing_Key()
    {
        var dict = Assert.IsType<PdfDictionary>(Parse("<< /A 1 /B /Name >>"));

        Assert.False(dict.TryGetName("A", out _));
        Assert.False(dict.TryGetInt("B", out _));
        Assert.False(dict.TryGetInt("Missing", out _));
        Assert.Null(dict.Get("Missing"));
    }

    [Fact]
    public void Typed_Helpers_Follow_References_With_A_Resolver()
    {
        var dict = Assert.IsType<PdfDictionary>(Parse("<< /Count 7 0 R /Kids 8 0 R >>"));
        var resolver = new MapResolver(new()
        {
            [7] = new PdfInteger(3),
            [8] = new PdfArray(new PdfInteger(1), new PdfInteger(2)),
        });

        Assert.False(dict.TryGetInt("Count", out _)); // without a resolver the value is a reference
        Assert.True(dict.TryGetInt("Count", out int count, resolver));
        Assert.Equal(3, count);
        Assert.True(dict.TryGetArray("Kids", out PdfArray kids, resolver));
        Assert.Equal(2, kids.Count);
    }

    [Fact]
    public void Dictionary_Keys_Must_Be_Names()
    {
        Assert.Throws<PdfParseException>(() => Parse("<< 1 2 >>"));
    }

    [Fact]
    public void Deep_Nesting_Is_Rejected_Instead_Of_Overflowing_The_Stack()
    {
        string deep = new string('[', 10_000) + new string(']', 10_000);
        Assert.Throws<PdfParseException>(() => Parse(deep));
    }

    [Fact]
    public void Parses_Indirect_Object_Definition()
    {
        var parser = new PdfObjectParser(Latin1("7 2 obj\n<< /Type /Catalog >>\nendobj\n8 0 obj 42 endobj"));

        PdfIndirectObject first = parser.ParseIndirectObject();
        PdfIndirectObject second = parser.ParseIndirectObject();

        Assert.Equal(new PdfObjectId(7, 2), first.Id);
        Assert.True(Assert.IsType<PdfDictionary>(first.Value).IsName("Type", "Catalog"));
        Assert.Equal(new PdfObjectId(8, 0), second.Id);
        Assert.Equal(new PdfInteger(42), second.Value);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void Parses_Streams_With_LF_Or_CRLF_After_Keyword(string eol)
    {
        var parser = new PdfObjectParser(Latin1($"1 0 obj\n<< /Length 5 >>\nstream{eol}Hello\nendstream\nendobj"));

        var stream = Assert.IsType<PdfStream>(parser.ParseIndirectObject().Value);
        Assert.Equal("Hello", Ascii(stream.RawData.Span));
    }

    [Fact]
    public void Stream_Data_May_Contain_The_Endstream_Keyword_When_Length_Is_Correct()
    {
        string payload = "a endstream b";
        var parser = new PdfObjectParser(Latin1($"1 0 obj << /Length {payload.Length} >> stream\n{payload}\nendstream endobj"));

        var stream = Assert.IsType<PdfStream>(parser.ParseIndirectObject().Value);
        Assert.Equal(payload, Ascii(stream.RawData.Span));
    }

    [Fact]
    public void Resolves_Indirect_Length_Through_Callback()
    {
        var parser = new PdfObjectParser(
            Latin1("1 0 obj << /Length 9 0 R >> stream\r\nABC\r\nendstream endobj"),
            reference => reference.ObjectNumber == 9 ? new PdfInteger(3) : null);

        var stream = Assert.IsType<PdfStream>(parser.ParseIndirectObject().Value);
        Assert.Equal("ABC", Ascii(stream.RawData.Span));
    }

    [Theory]
    [InlineData("<< /Length 999 >>")]  // wrong length
    [InlineData("<< /Length 9 0 R >>")] // unresolvable indirect length
    [InlineData("<< >>")]              // missing length
    public void Falls_Back_To_Scanning_For_Endstream(string dictionary)
    {
        var parser = new PdfObjectParser(Latin1($"1 0 obj {dictionary} stream\r\nPayload bytes\r\nendstream\nendobj\n2 0 obj 5 endobj"));

        var stream = Assert.IsType<PdfStream>(parser.ParseIndirectObject().Value);
        Assert.Equal("Payload bytes", Ascii(stream.RawData.Span));
        Assert.Equal(new PdfObjectId(2, 0), parser.ParseIndirectObject().Id); // positioned correctly afterwards
    }

    [Fact]
    public void Missing_Endobj_Is_Tolerated()
    {
        var parser = new PdfObjectParser(Latin1("1 0 obj << /A 1 >>\n2 0 obj (two) endobj"));

        Assert.IsType<PdfDictionary>(parser.ParseIndirectObject().Value);
        Assert.Equal("two", Assert.IsType<PdfString>(parser.ParseIndirectObject().Value).GetText());
    }

    [Fact]
    public void ToString_Renders_Pdf_Syntax()
    {
        PdfObject obj = Parse("<< /Kids [1 0 R 2 0 R] /Name /A#20B /Str (x\\)y) /Hex <0aff> /N 1.5 /B true /Z null >>");
        Assert.Equal("<< /Kids [1 0 R 2 0 R] /Name /A#20B /Str (x\\)y) /Hex <0AFF> /N 1.5 /B true /Z null >>", obj.ToString());
    }

    private sealed class MapResolver(Dictionary<int, PdfObject> objects) : IPdfObjectResolver
    {
        public PdfObject Resolve(PdfObject? obj) => obj is PdfIndirectReference r
            ? objects.GetValueOrDefault(r.ObjectNumber, PdfNull.Instance)
            : obj ?? PdfNull.Instance;
    }
}
