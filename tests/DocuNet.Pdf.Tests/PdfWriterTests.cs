using System.Text;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>Serialization and file-structure tests for <see cref="PdfWriter"/>.</summary>
public sealed class PdfWriterTests
{
    private static string S(PdfObject value) => Encoding.Latin1.GetString(PdfWriter.Serialize(value));

    /// <summary>Serializes then parses back with the reader's object parser.</summary>
    private static PdfObject RoundTrip(PdfObject value) => new PdfObjectParser(PdfWriter.Serialize(value)).ParseObject();

    [Fact]
    public void Overlong_Parsed_Numbers_Serialize_And_Round_Trip()
    {
        // Regression: a 400-digit number used to parse as infinity and then throw from FormatRealExact on write.
        PdfObject parsed = new PdfObjectParser(Encoding.Latin1.GetBytes($"[{new string('9', 400)} -{new string('1', 400)}.5]")).ParseObject();

        PdfObject reparsed = RoundTrip(parsed);

        PdfArray array = Assert.IsType<PdfArray>(reparsed);
        Assert.Equal((double)float.MaxValue, Assert.IsType<PdfReal>(array[0]).Value);
        Assert.Equal(-(double)float.MaxValue, Assert.IsType<PdfReal>(array[1]).Value);
        Assert.DoesNotContain("E", S(parsed), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Serializes_Scalars()
    {
        Assert.Equal("null", S(PdfNull.Instance));
        Assert.Equal("true", S(PdfBoolean.True));
        Assert.Equal("false", S(PdfBoolean.False));
        Assert.Equal("-42", S(I(-42)));
        Assert.Equal("9223372036854775807", S(I(long.MaxValue)));
        Assert.Equal("12 0 R", S(new PdfIndirectReference(12, 0)));
        Assert.Equal("[1 /A (b) [] << >>]", S(A(I(1), N("A"), new PdfString("b"u8.ToArray()), A(), D())));
        Assert.Equal("<< /Type /Page /Count 3 >>", S(D(("Type", N("Page")), ("Count", I(3)))));
    }

    [Theory]
    [InlineData(0.5, "0.5")]
    [InlineData(-0.25, "-0.25")]
    [InlineData(612.0, "612")]
    [InlineData(1e-7, "0")]
    [InlineData(-1e-9, "0")]
    [InlineData(0.000001, "0.000001")]
    [InlineData(1e20, "100000000000000000000")]
    [InlineData(1234567.125, "1234567.125")]
    [InlineData(1.0 / 3.0, "0.333333")]
    public void Reals_Use_Invariant_Culture_Without_Exponents(double value, string expected)
    {
        string formatted = PdfWriter.FormatReal(value);
        Assert.Equal(expected, formatted);
        Assert.DoesNotContain("E", formatted, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(0.5, "0.5")]
    [InlineData(-0.25, "-0.25")]
    [InlineData(612.0, "612")]
    [InlineData(-0.0, "0")]
    [InlineData(1e-7, "0.0000001")]
    [InlineData(-1.5e-9, "-0.0000000015")]
    [InlineData(0.000001, "0.000001")]
    [InlineData(1e20, "100000000000000000000")]
    [InlineData(1.25e22, "12500000000000000000000")]
    [InlineData(1234567.125, "1234567.125")]
    [InlineData(612.123456789, "612.123456789")]
    [InlineData(1.0 / 3.0, "0.3333333333333333")]
    [InlineData(0.1 + 0.2, "0.30000000000000004")]
    public void Real_Objects_Keep_Full_Precision_Without_Exponents(double value, string expected)
    {
        string text = S(new PdfReal(value));
        Assert.Equal(expected, text);
        Assert.DoesNotContain("E", text, StringComparison.OrdinalIgnoreCase);
        double parsed = RoundTrip(new PdfReal(value)) switch
        {
            PdfReal real => real.Value,
            PdfInteger integer => integer.Value,
            var other => throw new Xunit.Sdk.XunitException($"unexpected {other}"),
        };
        Assert.Equal(value, parsed);
    }

    [Fact]
    public void Reals_Ignore_The_Current_Culture()
    {
        System.Globalization.CultureInfo saved = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            Assert.Equal("1.5", PdfWriter.FormatReal(1.5));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = saved;
        }
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void Non_Finite_Reals_Are_Rejected(double value) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => PdfWriter.FormatReal(value));

    [Theory]
    [InlineData("Type", "/Type")]
    [InlineData("A B", "/A#20B")]
    [InlineData("A#B", "/A#23B")]
    [InlineData("a/b(c)<d>[e]{f}%g", "/a#2Fb#28c#29#3Cd#3E#5Be#5D#7Bf#7D#25g")]
    [InlineData("tab\there", "/tab#09here")]
    [InlineData("café", "/caf#E9")]
    [InlineData("\u00FF\u0001", "/#FF#01")]
    [InlineData("", "/")]
    public void Names_Escape_Whitespace_Delimiters_Hash_And_Non_Ascii(string value, string expected)
    {
        Assert.Equal(expected, S(N(value)));
        Assert.Equal(value, Assert.IsType<PdfName>(RoundTrip(N(value))).Value);
    }

    [Theory]
    [InlineData("nul\0byte")]
    [InlineData("\u65E5\u672C")]
    [InlineData("emoji\U0001F600")]
    public void Names_With_Nul_Or_Non_Latin1_Characters_Are_Rejected(string value) =>
        Assert.Throws<InvalidOperationException>(() => PdfWriter.Serialize(N(value)));

    [Fact]
    public void Reals_That_Would_Read_Back_As_Infinity_Are_Rejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => PdfWriter.FormatReal(double.MaxValue));
        Assert.Throws<ArgumentOutOfRangeException>(() => PdfWriter.FormatReal(-double.MaxValue));

        string large = PdfWriter.FormatReal(1e300);
        Assert.DoesNotContain("E", large, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1e300, double.Parse(large, System.Globalization.CultureInfo.InvariantCulture), 1e286);
    }

    [Fact]
    public void Literal_Strings_Escape_Parens_Backslashes_And_Control_Bytes()
    {
        byte[] bytes = [.. "a(b)c\\d"u8, (byte)'\n', (byte)'\r', (byte)'\t', 0x08, 0x0C, 0x00, (byte)'7', 0xFF];
        string serialized = S(new PdfString(bytes));
        Assert.Equal(@"(a\(b\)c\\d\n\r\t\b\f\0007\377)", serialized);

        PdfString parsed = Assert.IsType<PdfString>(RoundTrip(new PdfString(bytes)));
        Assert.Equal(bytes, parsed.Bytes.ToArray());
    }

    [Fact]
    public void Hex_Strings_Round_Trip()
    {
        byte[] bytes = [0x00, 0xAB, 0xFF, 0x10];
        Assert.Equal("<00ABFF10>", S(new PdfString(bytes, isHex: true)));
        PdfString parsed = Assert.IsType<PdfString>(RoundTrip(new PdfString(bytes, isHex: true)));
        Assert.Equal(bytes, parsed.Bytes.ToArray());
        Assert.True(parsed.IsHex);
    }

    [Fact]
    public void Streams_Get_An_Accurate_Length_Replacing_Stale_Values()
    {
        var stream = new PdfStream(D(("Length", I(999)), ("Filter", N("FlateDecode"))), "hello"u8.ToArray());
        string text = S(stream);
        Assert.Equal("<< /Filter /FlateDecode /Length 5 >>\nstream\nhello\nendstream", text);
        Assert.Throws<InvalidOperationException>(() => PdfWriter.Serialize(A(stream)));
    }

    [Fact]
    public void Writes_Header_Binary_Comment_Xref_Trailer_And_Eof()
    {
        using var output = new MemoryStream();
        var writer = new PdfWriter(output);
        PdfIndirectReference catalog = writer.Allocate();
        PdfIndirectReference pages = writer.WriteObject(D(("Type", N("Pages")), ("Kids", A()), ("Count", I(0))));
        writer.WriteObject(catalog, D(("Type", N("Catalog")), ("Pages", pages)));
        PdfIndirectReference info = writer.WriteObject(D(("Title", new PdfString("T"u8.ToArray()))));
        writer.Finish(catalog, info);

        byte[] bytes = output.ToArray();
        Assert.Equal("%PDF-1.4\n"u8.ToArray(), bytes[..9]);
        Assert.Equal(new byte[] { (byte)'%', 0xE2, 0xE3, 0xCF, 0xD3, (byte)'\n' }, bytes[9..15]);

        string text = Encoding.Latin1.GetString(bytes);
        Assert.Contains("xref\n0 4\n0000000000 65535 f \n", text);
        Assert.Contains("trailer\n<< /Size 4 /Root 1 0 R /Info 3 0 R >>\nstartxref\n", text);
        Assert.EndsWith("%%EOF\n", text);
        Assert.True(writer.IsFinished);

        // Every xref entry points exactly at "n 0 obj".
        int xref = text.LastIndexOf("xref\n0 4\n", StringComparison.Ordinal);
        string[] lines = text[xref..].Split('\n');
        for (int n = 1; n <= 3; n++)
        {
            Assert.Equal(20, lines[2 + n].Length + 1); // 20 bytes including the newline
            int offset = int.Parse(lines[2 + n][..10], System.Globalization.CultureInfo.InvariantCulture);
            Assert.StartsWith($"{n} 0 obj\n", text[offset..], StringComparison.Ordinal);
        }

        int startxref = int.Parse(text[(text.LastIndexOf("startxref\n", StringComparison.Ordinal) + 10)..].Split('\n')[0], System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(xref, startxref);

        PdfDocument document = PdfDocument.Open(bytes);
        Assert.False(document.CrossReferenceTable.WasRebuilt);
        Assert.Equal("1.4", document.Version);
        Assert.Equal(0, document.PageCount);
        Assert.True(document.Trailer.ContainsKey("Info"));
    }

    [Fact]
    public void Offsets_Are_Absolute_On_A_Seekable_Stream_With_A_Prefix()
    {
        using var output = new MemoryStream();
        output.Write("JUNK"u8); // the PDF starts 4 bytes into the stream
        PdfWriter writer = WriteMinimalDocument(output);

        byte[] complete = output.ToArray();
        Assert.Equal(complete.Length, writer.Position);
        AssertXrefMatches(complete, objectCount: 2);
    }

    [Fact]
    public void Offsets_Are_Absolute_On_A_Non_Seekable_Stream_Given_Its_Initial_Offset()
    {
        using var backing = new MemoryStream();
        backing.Write("JUNK"u8);
        PdfWriter writer = WriteMinimalDocument(new ForwardOnlyStream(backing, readable: false), initialOffset: 4);

        byte[] complete = backing.ToArray();
        Assert.Equal(complete.Length, writer.Position);
        AssertXrefMatches(complete, objectCount: 2);
    }

    [Fact]
    public void Offsets_Default_To_Zero_Origin_On_A_Non_Seekable_Stream()
    {
        using var backing = new MemoryStream();
        backing.Write("JUNK"u8);
        PdfWriter writer = WriteMinimalDocument(new ForwardOnlyStream(backing, readable: false));

        byte[] pdf = backing.ToArray()[4..];
        Assert.Equal(pdf.Length, writer.Position);
        AssertXrefMatches(pdf, objectCount: 2);
        PdfDocument document = PdfDocument.Open(pdf);
        Assert.False(document.CrossReferenceTable.WasRebuilt);
        Assert.True(document.Catalog.IsName("Type", "Catalog"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PdfWriter(new ForwardOnlyStream(backing, readable: false), initialOffset: -1));
    }

    [Fact]
    public void Object_Offsets_Are_Limited_To_Ten_Digits()
    {
        // The header is 15 bytes, so object 1 starts exactly at the largest 10-digit offset.
        var stream = new CountingStream(9_999_999_999 - 15);
        var writer = new PdfWriter(stream);
        PdfIndirectReference first = writer.WriteObject(PdfNull.Instance);
        Assert.Equal(1, first.ObjectNumber);
        Assert.Contains("1 0 obj", stream.Text, StringComparison.Ordinal);

        // The next object would need an 11-digit offset: refused, and no object number is left allocated.
        int size = writer.Size;
        Assert.Throws<InvalidOperationException>(() => writer.WriteObject(PdfNull.Instance));
        Assert.Equal(size, writer.Size);
        PdfIndirectReference reserved = writer.Allocate();
        Assert.Throws<InvalidOperationException>(() => writer.WriteObject(reserved, PdfNull.Instance));

        // Just below the boundary the entry is written with exactly ten digits.
        var below = new CountingStream(9_999_999_000);
        var small = new PdfWriter(below);
        PdfIndirectReference root = small.WriteObject(D(("Type", N("Catalog"))));
        small.Finish(root);
        Assert.Contains("9999999015 00000 n \n", below.Text, StringComparison.Ordinal);
        Assert.Contains("startxref\n99999990", below.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Failed_Serialization_Leaves_No_Orphan_Object()
    {
        using var output = new MemoryStream();
        var writer = new PdfWriter(output);
        long position = writer.Position;

        Assert.Throws<InvalidOperationException>(() => writer.WriteObject(D(("Bad\0Name", I(1)))));
        Assert.Throws<InvalidOperationException>(() => writer.WriteObject(A(new PdfStream(PdfDictionary.Empty, Array.Empty<byte>()))));
        Assert.Equal(1, writer.Size);
        Assert.Equal(position, writer.Position);

        PdfIndirectReference catalog = writer.WriteObject(D(("Type", N("Catalog"))));
        Assert.Equal(1, catalog.ObjectNumber);
        writer.Finish(catalog); // no "allocated but never written" object
    }

    [Fact]
    public void A_Failed_Output_Write_Faults_The_Writer()
    {
        var failing = new FailingStream(failAfterBytes: 40);
        var writer = new PdfWriter(failing);
        Assert.Throws<IOException>(() => writer.WriteObject(new PdfString(new byte[100])));
        Assert.True(writer.IsFaulted);

        Assert.Throws<InvalidOperationException>(() => writer.WriteObject(PdfNull.Instance));
        Assert.Throws<InvalidOperationException>(() => writer.Allocate());
        Assert.Throws<InvalidOperationException>(() => writer.Finish(new PdfIndirectReference(1, 0)));
    }

    [Fact]
    public void Finish_Requires_Root_And_Info_Written_By_This_Writer()
    {
        using var output = new MemoryStream();
        var writer = new PdfWriter(output);
        PdfIndirectReference catalog = writer.WriteObject(D(("Type", N("Catalog"))));
        PdfIndirectReference pending = writer.Allocate();

        Assert.Throws<ArgumentException>(() => writer.Finish(new PdfIndirectReference(99, 0)));
        Assert.Throws<ArgumentException>(() => writer.Finish(new PdfIndirectReference(1, 1)));
        Assert.Throws<ArgumentException>(() => writer.Finish(pending));
        Assert.Throws<ArgumentException>(() => writer.Finish(catalog, new PdfIndirectReference(0, 0)));
        Assert.Throws<ArgumentException>(() => writer.Finish(catalog, pending));
        Assert.False(writer.IsFinished);
        Assert.Equal(-1, output.ToArray().AsSpan().IndexOf("xref"u8)); // nothing of the trailer was written

        writer.WriteObject(pending, D());
        writer.Finish(catalog, pending);
        Assert.True(writer.IsFinished);
    }

    [Fact]
    public void Writer_Enforces_Its_Object_Lifecycle()
    {
        using var output = new MemoryStream();
        var writer = new PdfWriter(output);
        PdfIndirectReference catalog = writer.Allocate();
        PdfIndirectReference pending = writer.Allocate();

        Assert.Throws<InvalidOperationException>(() => writer.WriteObject(new PdfIndirectReference(99, 0), PdfNull.Instance));
        writer.WriteObject(catalog, D(("Type", N("Catalog"))));
        Assert.Throws<InvalidOperationException>(() => writer.WriteObject(catalog, PdfNull.Instance));
        Assert.Throws<InvalidOperationException>(() => writer.Finish(catalog)); // `pending` never written

        writer.WriteObject(pending, PdfNull.Instance);
        writer.Finish(catalog);
        Assert.Throws<InvalidOperationException>(() => writer.Allocate());
        Assert.Throws<InvalidOperationException>(() => writer.Finish(catalog));
        Assert.Throws<ArgumentException>(() => new PdfWriter(output, "1.4; drop"));
    }

    [Fact]
    public void Complex_Objects_Round_Trip_Through_The_Reader()
    {
        PdfDictionary original = D(
            ("Name With Space", N("Val#ue")),
            ("Nested", A(I(1), new PdfReal(2.5), PdfBoolean.True, PdfNull.Instance, new PdfString("x(y)"u8.ToArray()))),
            ("Ref", new PdfIndirectReference(7, 0)));

        PdfDictionary parsed = Assert.IsType<PdfDictionary>(RoundTrip(original));
        Assert.Equal("Val#ue", Assert.IsType<PdfName>(parsed.Get("Name With Space")).Value);
        PdfArray nested = Assert.IsType<PdfArray>(parsed.Get("Nested"));
        Assert.Equal(5, nested.Count);
        Assert.Equal(2.5, Assert.IsType<PdfReal>(nested[1]).Value);
        Assert.Equal("x(y)"u8.ToArray(), Assert.IsType<PdfString>(nested[4]).Bytes.ToArray());
        Assert.Equal(7, Assert.IsType<PdfIndirectReference>(parsed.Get("Ref")).ObjectNumber);
    }

    private static PdfWriter WriteMinimalDocument(Stream output, long initialOffset = 0)
    {
        var writer = new PdfWriter(output, initialOffset: initialOffset);
        PdfIndirectReference catalog = writer.Allocate();
        PdfIndirectReference pages = writer.WriteObject(D(("Type", N("Pages")), ("Kids", A()), ("Count", I(0))));
        writer.WriteObject(catalog, D(("Type", N("Catalog")), ("Pages", pages)));
        writer.Finish(catalog);
        return writer;
    }

    /// <summary>Checks every xref entry and <c>startxref</c> against the complete output, prefix included.</summary>
    private static void AssertXrefMatches(byte[] complete, int objectCount)
    {
        string text = Encoding.Latin1.GetString(complete);
        int xref = text.LastIndexOf($"xref\n0 {objectCount + 1}\n", StringComparison.Ordinal);
        Assert.True(xref >= 0);
        string[] lines = text[xref..].Split('\n');
        for (int n = 1; n <= objectCount; n++)
        {
            long offset = long.Parse(lines[2 + n][..10], System.Globalization.CultureInfo.InvariantCulture);
            Assert.StartsWith($"{n} 0 obj\n", text[(int)offset..], StringComparison.Ordinal);
        }

        int startxref = int.Parse(
            text[(text.LastIndexOf("startxref\n", StringComparison.Ordinal) + 10)..].Split('\n')[0],
            System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(xref, startxref);
    }

    /// <summary>A seekable stream that starts at a huge position and only keeps the text written to it.</summary>
    private sealed class CountingStream(long start) : Stream
    {
        private readonly StringBuilder _text = new();

        public string Text => _text.ToString();

        public override bool CanRead => false;

        public override bool CanSeek => true;

        public override bool CanWrite => true;

        public override long Length => Position;

        public override long Position { get; set; } = start;

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            _text.Append(Encoding.Latin1.GetString(buffer, offset, count));
            Position += count;
        }
    }

    /// <summary>A stream whose writes fail once more than <c>failAfterBytes</c> bytes would have been written.</summary>
    private sealed class FailingStream(int failAfterBytes) : Stream
    {
        private long _written;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (_written + count > failAfterBytes)
            {
                throw new IOException("Simulated network failure.");
            }

            _written += count;
        }
    }
}
