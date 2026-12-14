using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;
using Xunit;
using static DocuNet.Pdf.Tests.TestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>End-to-end tests against the ground-truth fixtures in <c>test-data/pdfs</c>.</summary>
public sealed class PdfDocumentIntegrationTests
{
    private static PdfDocument OpenFixture(string name) => PdfDocument.OpenFile(FixturePath(name));

    private static string PageContent(PdfPage page) => Ascii(page.GetDecodedContentBytes());

    [Theory]
    [InlineData("01-minimal-uncompressed.pdf")]
    [InlineData("02-flate-compressed-stream.pdf")]
    [InlineData("03-chained-stream-filters.pdf")]
    [InlineData("04-multipage-text-and-state.pdf")]
    [InlineData("05-embedded-images.pdf")]
    [InlineData("06-incremental-update.pdf")]
    [InlineData("07-xref-stream-pdf15.pdf")]
    public void Every_Fixture_Opens_Without_Rebuilding_The_Xref(string name)
    {
        PdfDocument document = OpenFixture(name);

        Assert.False(document.CrossReferenceTable.WasRebuilt);
        Assert.True(document.Catalog.IsName("Type", "Catalog"));
        Assert.True(document.PageCount >= 1);
        Assert.All(document.Pages, page => Assert.NotEmpty(page.GetDecodedContentBytes()));
    }

    [Fact]
    public void Open_Overloads_Agree()
    {
        string path = FixturePath("01-minimal-uncompressed.pdf");
        using FileStream file = File.OpenRead(path);

        PdfDocument fromStream = PdfDocument.Open(file);
        PdfDocument fromMemory = PdfDocument.Open(File.ReadAllBytes(path));

        Assert.Equal(fromMemory.PageCount, fromStream.PageCount);
        Assert.Equal(PageContent(fromMemory.Pages[0]), PageContent(fromStream.Pages[0]));
    }

    [Fact]
    public void Fixture01_Minimal_Uncompressed()
    {
        PdfDocument document = OpenFixture("01-minimal-uncompressed.pdf");

        Assert.Equal("1.4", document.Version);
        Assert.Equal(1, document.PageCount);

        PdfPage page = Assert.Single(document.Pages);
        Assert.Equal(new PdfRectangle(0, 0, 612, 792), page.MediaBox);
        Assert.Equal(page.MediaBox, page.CropBox);
        Assert.Equal(0, page.Rotation);

        string content = PageContent(page);
        Assert.Contains("0.15 0.45 0.85 rg", content);
        Assert.Contains("72 580 200 120 re f", content);
    }

    [Fact]
    public void Fixture02_Flate_Compressed_Stream()
    {
        PdfDocument document = OpenFixture("02-flate-compressed-stream.pdf");
        PdfPage page = Assert.Single(document.Pages);

        PdfStream contents = Assert.Single(page.GetContentStreams());
        Assert.True(contents.Dictionary.IsName("Filter", "FlateDecode"));

        string content = PageContent(page);
        Assert.Contains("180 600 300 360 520 480 c", content); // cubic Bezier
        Assert.Contains("0.90 0.25 0.25 rg 72 640 100 60 re f", content);
        Assert.Contains("0.25 0.75 0.35 rg 192 640 100 60 re f", content);
        Assert.Contains("0.20 0.45 0.90 rg 312 640 100 60 re f", content);
        Assert.Contains("0.95 0.75 0.15 rg 432 640 100 60 re f", content);
    }

    [Fact]
    public void Fixture03_Chained_Stream_Filters()
    {
        PdfDocument document = OpenFixture("03-chained-stream-filters.pdf");
        PdfPage page = Assert.Single(document.Pages);

        IReadOnlyList<PdfStream> streams = page.GetContentStreams();
        Assert.Equal(3, streams.Count);
        Assert.True(streams[0].Dictionary.IsName("Filter", "ASCIIHexDecode"));
        Assert.True(streams[1].Dictionary.IsName("Filter", "ASCII85Decode"));
        Assert.True(streams[2].Dictionary.TryGetArray("Filter", out PdfArray chain) && chain.Count == 2);

        string content = PageContent(page);
        int red = content.IndexOf("0.85 0.25 0.25 rg 72 600 140 100 re f", StringComparison.Ordinal);
        int green = content.IndexOf("0.20 0.70 0.35 rg 236 600 140 100 re f", StringComparison.Ordinal);
        int blue = content.IndexOf("0.20 0.45 0.85 rg 400 600 140 100 re f", StringComparison.Ordinal);

        Assert.True(red >= 0 && green > red && blue > green, content); // all three, in /Contents order
    }

    [Fact]
    public void Fixture04_Multipage_Text_And_State()
    {
        PdfDocument document = OpenFixture("04-multipage-text-and-state.pdf");

        Assert.Equal(3, document.PageCount);
        Assert.Equal([(612.0, 792.0), (792.0, 612.0), (595.0, 842.0)], document.Pages.Select(p => (p.MediaBox.Width, p.MediaBox.Height)));
        Assert.Equal([0, 1, 2], document.Pages.Select(p => p.Index));

        foreach (PdfPage page in document.Pages)
        {
            Assert.True(page.Resources.TryGetDictionary("Font", out PdfDictionary fonts, document));
            Assert.Equal(["F1", "F2", "F3"], fonts.Keys.Order());
            Assert.True(fonts.TryGetDictionary("F2", out PdfDictionary bold, document));
            Assert.True(bold.IsName("BaseFont", "Helvetica-Bold"));
        }

        string page3 = PageContent(document.Pages[2]);
        Assert.Contains(@"(Escaped parens: \(hello\) and backslash: \\) Tj", page3);

        // Parsing the literal string itself resolves the escapes.
        int start = page3.IndexOf("(Escaped", StringComparison.Ordinal);
        var lexer = new PdfLexer(Latin1(page3), start);
        Assert.Equal(@"Escaped parens: (hello) and backslash: \", Ascii(lexer.NextToken().Bytes));
    }

    [Fact]
    public void Fixture05_Embedded_Images()
    {
        PdfDocument document = OpenFixture("05-embedded-images.pdf");
        PdfPage page = Assert.Single(document.Pages);

        Dictionary<string, PdfImageXObject> images = page.GetImageXObjects().ToDictionary(i => i.Name);
        Assert.Equal(["ImGray", "ImJpeg", "ImMono", "ImRgb"], images.Keys.Order());
        Assert.All(images.Values, image => Assert.Equal((16, 16), (image.Width, image.Height)));

        PdfImageXObject rgb = images["ImRgb"];
        Assert.Equal(768, rgb.GetDecodedBytes().Length);
        Assert.Equal("DeviceRGB", Assert.IsType<PdfName>(rgb.ColorSpace).Value);
        Assert.Equal(8, rgb.BitsPerComponent);
        Assert.Null(rgb.ImageCodecFilter);
        byte[] rgbPixels = rgb.GetDecodedBytes();
        Assert.Equal([0, 0, 160], rgbPixels[..3]);          // pixel (0,0): x*17, y*17, 160
        Assert.Equal([17 * 15, 0, 160], rgbPixels[45..48]); // pixel (15,0)

        Assert.Equal(256, images["ImGray"].GetDecodedBytes().Length);

        PdfImageXObject mono = images["ImMono"];
        Assert.Equal(1, mono.BitsPerComponent);
        Assert.Equal(32, mono.GetDecodedBytes().Length);

        PdfImageXObject jpeg = images["ImJpeg"];
        Assert.Equal("DCTDecode", jpeg.ImageCodecFilter);
        ReadOnlySpan<byte> raw = jpeg.RawData.Span;
        Assert.Equal([0xFF, 0xD8], raw[..2].ToArray());
        Assert.Equal([0xFF, 0xD9], raw[^2..].ToArray());

        // Decoding passes the JPEG through untouched and reports the pending codec instead of throwing.
        var decoded = jpeg.Decode();
        Assert.False(decoded.IsFullyDecoded);
        Assert.Equal(raw.ToArray(), decoded.Data);
        Assert.Equal(raw.ToArray(), document.DecodeStream(jpeg.Stream));
    }

    [Fact]
    public void Fixture06_Incremental_Update_Shadows_Object_1()
    {
        PdfDocument document = OpenFixture("06-incremental-update.pdf");

        PdfStream updated = Assert.IsType<PdfStream>(document.GetObject(1));
        string objectOne = Ascii(document.DecodeStream(updated));
        Assert.Contains("0.15 0.70 0.30 rg", objectOne);
        Assert.DoesNotContain("0.9 0.1 0.1 rg", objectOne);

        string content = PageContent(Assert.Single(document.Pages));
        Assert.Contains("0.15 0.70 0.30 rg", content);
        Assert.DoesNotContain("0.9 0.1 0.1 rg", content);

        Assert.True(document.Trailer.TryGetLong("Prev", out _));
    }

    [Fact]
    public void Fixture07_Xref_Stream_And_Object_Stream()
    {
        PdfDocument document = OpenFixture("07-xref-stream-pdf15.pdf");

        Assert.Equal("1.5", document.Version);
        Assert.Contains(document.CrossReferenceTable.Entries.Values, e => e.Type == PdfXrefEntryType.Compressed);

        // The catalog itself lives inside the /ObjStm.
        Assert.True(document.Trailer.TryGetReference("Root", out PdfIndirectReference root));
        Assert.True(document.CrossReferenceTable.TryGetEntry(root.ObjectNumber, out PdfXrefEntry rootEntry));
        Assert.Equal(PdfXrefEntryType.Compressed, rootEntry.Type);

        PdfPage page = Assert.Single(document.Pages);
        Assert.Equal(new PdfRectangle(0, 0, 612, 792), page.MediaBox);
        Assert.Contains("0.25 0.35 0.75 rg", PageContent(page));
    }

    [Fact]
    public void Resolve_Follows_References_And_Caches_Objects()
    {
        PdfDocument document = OpenFixture("01-minimal-uncompressed.pdf");
        var pagesRef = Assert.IsType<PdfIndirectReference>(document.Catalog["Pages"]);

        PdfObject first = document.Resolve(pagesRef);
        PdfObject second = document.Resolve(pagesRef);

        Assert.Same(first, second);
        Assert.True(Assert.IsType<PdfDictionary>(first).IsName("Type", "Pages"));
        Assert.Same(PdfNull.Instance, document.Resolve(new PdfIndirectReference(999, 0)));
        Assert.Same(PdfNull.Instance, document.Resolve(null));
        Assert.NotNull(document.Resolve<PdfDictionary>(pagesRef));
        Assert.Null(document.Resolve<PdfArray>(pagesRef));
    }
}

/// <summary>Document-level behaviour on synthetic files: inheritance, cycles and robustness.</summary>
public sealed class PdfDocumentBehaviourTests
{
    [Fact]
    public void Pages_Inherit_Attributes_From_Ancestors()
    {
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [3 0 R 5 0 R] /Count 3 /MediaBox [0 0 500 500] /Rotate 90 /Resources << /Font << /F1 9 0 R >> >> >>");
        pdf.Object(3, "<< /Type /Pages /Parent 2 0 R /Kids [4 0 R] /Count 1 /Rotate -90 /CropBox [10 10 600 600] >>");
        pdf.Object(4, "<< /Type /Page /Parent 3 0 R >>");
        pdf.Object(5, "<< /Type /Page /Parent 2 0 R /MediaBox [200 300 0 0] /Rotate 450 /Resources << >> >>");
        pdf.XrefTable(6, "/Root 1 0 R");

        PdfDocument document = PdfDocument.Open(pdf.ToArray());

        Assert.Equal(2, document.PageCount);
        PdfPage first = document.Pages[0];
        Assert.Equal(new PdfRectangle(0, 0, 500, 500), first.MediaBox);
        Assert.Equal(new PdfRectangle(10, 10, 500, 500), first.CropBox); // clipped to the media box
        Assert.Equal(270, first.Rotation);                               // -90 normalised
        Assert.True(first.Resources.ContainsKey("Font"));

        PdfPage second = document.Pages[1];
        Assert.Equal(new PdfRectangle(0, 0, 200, 300), second.MediaBox); // corners normalised
        Assert.Equal(90, second.Rotation);                                // 450 normalised
        Assert.Empty(second.Resources);                                   // own (empty) resources win
        Assert.Empty(second.GetContentStreams());
    }

    [Fact]
    public void Cyclic_Page_Tree_Does_Not_Hang()
    {
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [3 0 R 2 0 R] /Count 1 >>");
        pdf.Object(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 10 10] >>");
        pdf.XrefTable(4, "/Root 1 0 R");

        Assert.Equal(1, PdfDocument.Open(pdf.ToArray()).PageCount);
    }

    [Fact]
    public void Self_Referencing_Objects_Resolve_Without_Recursion()
    {
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [] /Count 0 >>");
        pdf.Object(3, "4 0 R");
        pdf.Object(4, "3 0 R");
        pdf.RawStream(5, "<< /Length 5 0 R >>", Latin1("payload")); // a /Length that refers to its own stream
        pdf.XrefTable(6, "/Root 1 0 R");

        PdfDocument document = PdfDocument.Open(pdf.ToArray());

        Assert.Same(PdfNull.Instance, document.Resolve(new PdfIndirectReference(3, 0)));
        var stream = Assert.IsType<PdfStream>(document.GetObject(5));
        Assert.Equal("payload", Ascii(stream.RawData.Span));
    }

    [Fact]
    public void Indirect_Length_Is_Resolved_Through_The_Document()
    {
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [] /Count 0 >>");
        pdf.Write("3 0 obj\n<< /Length 4 0 R >>\nstream\nab endstream cd\nendstream\nendobj\n");
        long offset3 = pdf.Position - "3 0 obj\n<< /Length 4 0 R >>\nstream\nab endstream cd\nendstream\nendobj\n".Length;
        pdf.Object(4, "15");
        long xref = pdf.Position;
        pdf.Write(
            $"xref\n0 5\n0000000000 65535 f \n{pdf.OffsetOf(1):D10} 00000 n \n{pdf.OffsetOf(2):D10} 00000 n \n{offset3:D10} 00000 n \n{pdf.OffsetOf(4):D10} 00000 n \n" +
            $"trailer\n<< /Size 5 /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");

        PdfDocument document = PdfDocument.Open(pdf.ToArray());

        var stream = Assert.IsType<PdfStream>(document.GetObject(3));
        Assert.Equal("ab endstream cd", Ascii(stream.RawData.Span));
    }

    [Fact]
    public void Catalog_Version_Overrides_Older_Header_Version()
    {
        var pdf = new PdfTestBuilder("1.4");
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R /Version /1.7 >>");
        pdf.Object(2, "<< /Type /Pages /Kids [] /Count 0 >>");
        pdf.XrefTable(3, "/Root 1 0 R");

        PdfDocument document = PdfDocument.Open(pdf.ToArray());

        Assert.Equal("1.4", document.HeaderVersion);
        Assert.Equal("1.7", document.Version);
        Assert.Equal(0, document.PageCount);
    }

    [Fact]
    public void Leading_Garbage_Before_Header_Is_Tolerated()
    {
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [] /Count 0 >>");
        pdf.XrefTable(3, "/Root 1 0 R");
        byte[] withGarbage = [.. Latin1("GARBAGE\r\n"), .. pdf.ToArray()];

        PdfDocument document = PdfDocument.Open(withGarbage);

        Assert.False(document.CrossReferenceTable.WasRebuilt);
        Assert.True(document.Catalog.IsName("Type", "Catalog"));
    }

    [Fact]
    public void Non_Pdf_Input_Is_Rejected()
    {
        Assert.Throws<PdfParseException>(() => PdfDocument.Open(Latin1("Just some text, not a PDF.")));
    }
}
