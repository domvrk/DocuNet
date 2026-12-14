using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Imaging.Ccitt;
using DocuNet.Imaging.Jpeg;
using DocuNet.Imaging.Png;
using DocuNet.Pdf.Filters;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;
using static DocuNet.Pdf.Tests.RenderTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// Lenient (error-recovering) opening and rendering of the damaged fixtures in <c>test-data/pdfs-corrupt</c>, the
/// strict behaviour on the same files, and the resource budgets that stay enforced in lenient mode.
/// </summary>
public sealed class CorruptPdfResilienceTests
{
    private const string TruncatedEofAndXref = "corrupt-01-truncated-eof-and-xref.pdf";
    private const string GarbagePrefixAndSuffix = "corrupt-02-garbage-prefix-and-suffix.pdf";
    private const string WrongStreamLength = "corrupt-03-wrong-stream-length.pdf";
    private const string TruncatedFlateContent = "corrupt-04-truncated-flate-content.pdf";
    private const string TruncatedEmbeddedJpeg = "corrupt-05-truncated-embedded-jpeg.pdf";
    private const string BrokenImageWithValidContent = "corrupt-06-broken-image-with-valid-content.pdf";
    private const string GenerationMismatch = "corrupt-07-generation-mismatch.pdf";
    private const string TruncatedCcittFax = "corrupt-08-truncated-ccitt-fax.pdf";

    private static readonly Lazy<string> CorruptDirectory = new(FindCorruptDirectory);

    private static readonly PdfRenderOptions At72Dpi = new() { Dpi = 72 };

    private static readonly string[] FixtureNames =
    [
        TruncatedEofAndXref,
        GarbagePrefixAndSuffix,
        WrongStreamLength,
        TruncatedFlateContent,
        TruncatedEmbeddedJpeg,
        BrokenImageWithValidContent,
        GenerationMismatch,
        TruncatedCcittFax,
    ];

    public static TheoryData<string> AllFixtures => [.. FixtureNames];

    // ---------------------------------------------------------------- corpus integrity

    [Fact]
    public void The_Corpus_Holds_All_Eight_Fixtures()
    {
        string[] files = [.. Directory.GetFiles(CorruptDirectory.Value, "*.pdf").Select(Path.GetFileName).Order(StringComparer.Ordinal)!];
        Assert.Equal(FixtureNames.Order(StringComparer.Ordinal), files);
    }

    [Theory]
    [MemberData(nameof(AllFixtures))]
    public void Every_Fixture_Opens_And_Renders_In_Lenient_Mode(string fileName)
    {
        PdfDocument document = OpenLenient(fileName);
        Assert.True(document.IsLenient);
        PdfPage page = Assert.Single(document.Pages);

        PdfRenderResult result = page.RenderWithDiagnostics(At72Dpi);
        Assert.True(result.Image.Width > 0 && result.Image.Height > 0);
        Assert.True(result.Warnings.Count <= At72Dpi.MaxWarnings);
        Assert.All(result.Warnings, warning => Assert.False(string.IsNullOrWhiteSpace(warning)));

        // Something was recovered: no fixture renders as a blank page.
        Assert.True(Count(result.Image, c => !IsWhite(c)) > 0, $"{fileName} rendered blank");
    }

    [Fact]
    public void Lenient_Is_Off_By_Default()
    {
        Assert.False(new PdfOpenOptions().Lenient);
        Assert.False(PdfOpenOptions.Strict.Lenient);
        Assert.True(PdfOpenOptions.LenientMode.Lenient);
        Assert.False(PdfDocument.Open(Fixture(WrongStreamLength)).IsLenient);
        Assert.False(new PdfCodec().IsLenient);
        Assert.True(new PdfCodec(lenient: true).IsLenient);
    }

    // ---------------------------------------------------------------- 1. truncated xref / trailer / %%EOF

    [Fact]
    public void Truncated_Eof_And_Xref_Rebuilds_The_Xref_And_Renders_The_Rectangle()
    {
        PdfDocument document = OpenLenient(TruncatedEofAndXref);
        Assert.True(document.CrossReferenceTable.WasRebuilt);

        PdfRenderResult result = document.Pages[0].RenderWithDiagnostics(At72Dpi);
        AssertBlueRectangle(result.Image);
        Assert.Empty(result.Warnings);
    }

    // ---------------------------------------------------------------- 2. junk prefix, junk suffix, bad startxref

    [Fact]
    public void Garbage_Prefix_Is_Rejected_Strictly_And_Recovered_Leniently()
    {
        byte[] data = Fixture(GarbagePrefixAndSuffix);
        Assert.Throws<PdfParseException>(() => PdfDocument.Open(data));
        Assert.Throws<PdfParseException>(() => PdfDocument.Open(data, PdfOpenOptions.Strict));

        PdfDocument document = PdfDocument.Open(data, PdfOpenOptions.LenientMode);
        Assert.Equal("1.4", document.HeaderVersion);
        AssertBlueRectangle(document.Pages[0].RenderWithDiagnostics(At72Dpi).Image);
    }

    // ---------------------------------------------------------------- 3. wrong /Length

    [Fact]
    public void Wrong_Stream_Lengths_Recover_Both_Content_Streams()
    {
        PdfRenderResult result = OpenLenient(WrongStreamLength).Pages[0].RenderWithDiagnostics(At72Dpi);
        AssertBlueRectangle(result.Image);

        // The second stream (declared 9,999,999 bytes long) draws a green bar at (60, 170)-(140, 190).
        AssertNear(Rgb(0, 1, 0), At(result.Image, 100, 180));
        AssertWhite(At(result.Image, 30, 180));
    }

    // ---------------------------------------------------------------- 4. truncated Flate content

    [Fact]
    public void Truncated_Flate_Content_Keeps_The_Operators_Before_The_Damage_With_A_Warning()
    {
        PdfRenderResult result = OpenLenient(TruncatedFlateContent).Pages[0].RenderWithDiagnostics(At72Dpi);
        AssertBlueRectangle(result.Image);

        // The red square drawn at the very end of the stream was lost with the truncated data.
        Assert.Equal(0, Count(result.Image, IsRed));
        string warning = Assert.Single(result.Warnings);
        Assert.Contains("content stream 1 is damaged", warning, StringComparison.Ordinal);
        Assert.Contains("recovered", warning, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 5. truncated JPEG

    [Fact]
    public void Truncated_Jpeg_Recovers_The_Decoded_Mcus_And_The_Vector_Content()
    {
        PdfRenderResult result = OpenLenient(TruncatedEmbeddedJpeg).Pages[0].RenderWithDiagnostics(At72Dpi);
        RasterImage image = result.Image;

        // The vector strip at the bottom of the page.
        AssertNear(Rgb(0, 0, 1), At(image, 100, 15));

        // The image spans (20, 40)-(180, 200); its top MCU row (red | green) was decoded.
        RgbaColor topLeft = At(image, 60, 160);
        RgbaColor topRight = At(image, 140, 160);
        Assert.True(topLeft.R > 180 && topLeft.G < 90 && topLeft.B < 90, $"expected red, got {topLeft}");
        Assert.True(topRight.G > 150 && topRight.R < 90 && topRight.B < 110, $"expected green, got {topRight}");

        // The missing bottom MCU row is filled with a neutral color, not the blue/yellow of the lost data.
        RgbaColor bottomLeft = At(image, 60, 80);
        Assert.InRange(Math.Abs(bottomLeft.R - bottomLeft.B), 0, 16);

        string warning = Assert.Single(result.Warnings);
        Assert.Contains("JPEG", warning, StringComparison.Ordinal);
        Assert.Contains("partially recovered", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void Truncated_Jpeg_Is_Rejected_Strictly()
    {
        PdfPage page = PdfDocument.Open(Fixture(TruncatedEmbeddedJpeg)).Pages[0];
        Assert.Throws<ImageCodecException>(() => page.Render(72));
        Assert.Throws<ImageCodecException>(() => page.RenderWithDiagnostics(At72Dpi with { Lenient = false }));

        // A lenient render can be requested per call on a strictly opened document.
        PdfRenderResult lenient = page.RenderWithDiagnostics(At72Dpi with { Lenient = true });
        Assert.NotEmpty(lenient.Warnings);
    }

    [Fact]
    public void Truncated_Jpeg_Is_Extracted_Partially_From_A_Lenient_Document()
    {
        Assert.ThrowsAny<Exception>(() => PdfDocument.Open(Fixture(TruncatedEmbeddedJpeg)).Pages[0].ExtractImages());

        RasterImage image = Assert.Single(OpenLenient(TruncatedEmbeddedJpeg).Pages[0].ExtractImages());
        Assert.Equal(16, image.Width);
        Assert.Equal(16, image.Height);
        RgbaColor topLeft = image.GetPixel(3, 3);
        Assert.True(topLeft.R > 180 && topLeft.G < 90, $"expected red, got {topLeft}");
    }

    // ---------------------------------------------------------------- 6. broken image next to valid content

    [Fact]
    public void Broken_Image_Is_Skipped_And_The_Rest_Of_The_Page_Renders()
    {
        PdfRenderResult result = OpenLenient(BrokenImageWithValidContent).Pages[0].RenderWithDiagnostics(At72Dpi);
        RasterImage image = result.Image;

        AssertNear(Rgb(0, 1, 0), At(image, 100, 50));   // before the image
        AssertNear(Rgb(0, 1, 0), At(image, 100, 190));  // after the image
        AssertWhite(At(image, 100, 140));               // where the broken image would have been

        string warning = Assert.Single(result.Warnings);
        Assert.Contains("/Broken", warning, StringComparison.Ordinal);
        Assert.Contains("skipped", warning, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 7. generation mismatch

    [Fact]
    public void Generation_Mismatch_Resolves_Only_In_Lenient_Mode()
    {
        // Strict: "1 0 R" does not name "1 2 obj", so the page has no content (§7.3.10).
        PdfDocument strict = PdfDocument.Open(Fixture(GenerationMismatch));
        Assert.IsType<PdfNull>(strict.GetObject(new PdfObjectId(1, 0)));
        Assert.Empty(strict.Pages[0].GetContentStreams());
        RasterImage blank = strict.Pages[0].Render(72);
        Assert.Equal(0, Count(blank, c => !IsWhite(c)));

        PdfDocument lenient = OpenLenient(GenerationMismatch);
        Assert.IsType<PdfStream>(lenient.GetObject(new PdfObjectId(1, 0)));
        AssertBlueRectangle(lenient.Pages[0].Render(At72Dpi));
    }

    [Fact]
    public void Lenient_Generation_Fallback_Still_Honours_Free_Entries()
    {
        // Object 4 is listed as free: even a lenient reader must not resurrect the deleted object.
        var builder = new PdfTestBuilder();
        builder.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        builder.Object(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        builder.Object(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Contents 4 0 R >>");
        builder.Stream(4, "", Encoding.ASCII.GetBytes("0 0 1 rg 0 0 100 100 re f"));
        byte[] data = builder.ToArray();

        // Rewrite the xref with object 4 marked free.
        string xref = "xref\n0 5\n0000000000 65535 f \n"
            + $"{builder.OffsetOf(1):D10} 00000 n \n{builder.OffsetOf(2):D10} 00000 n \n{builder.OffsetOf(3):D10} 00000 n \n"
            + "0000000000 00001 f \n";
        string tail = xref + $"trailer\n<< /Size 5 /Root 1 0 R >>\nstartxref\n{data.Length}\n%%EOF\n";
        byte[] pdf = [.. data, .. Encoding.ASCII.GetBytes(tail)];

        PdfDocument document = PdfDocument.Open(pdf, PdfOpenOptions.LenientMode);
        Assert.IsType<PdfNull>(document.GetObject(new PdfObjectId(4, 0)));
        Assert.IsType<PdfNull>(document.GetObject(new PdfObjectId(4, 1)));
    }

    // ---------------------------------------------------------------- 8. truncated CCITT fax

    [Fact]
    public void Truncated_Ccitt_Fax_Keeps_The_Decoded_Rows()
    {
        PdfRenderResult result = OpenLenient(TruncatedCcittFax).Pages[0].RenderWithDiagnostics(At72Dpi);
        RasterImage image = result.Image;
        Assert.Equal(64, image.Width);
        Assert.Equal(64, image.Height);

        // Rows 0-23 hold the black bar in columns 16-47; the rows that were never encoded stay white.
        for (int y = 0; y < 24; y++)
        {
            AssertWhite(image.GetPixel(8, y));
            AssertBlack(image.GetPixel(16, y));
            AssertBlack(image.GetPixel(47, y));
            AssertWhite(image.GetPixel(48, y));
        }

        for (int y = 24; y < 64; y++)
        {
            AssertWhite(image.GetPixel(32, y));
        }

        string warning = Assert.Single(result.Warnings);
        Assert.Contains("24 of 64 rows", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void Truncated_Ccitt_Fax_Is_Rejected_Strictly()
    {
        PdfPage page = PdfDocument.Open(Fixture(TruncatedCcittFax)).Pages[0];
        PdfParseException ex = Assert.Throws<PdfParseException>(() => page.ExtractImages());
        Assert.Contains("EOFB", ex.Message, StringComparison.Ordinal);

        // Strict rendering never paints the partial image.
        RasterImage strict = page.Render(72);
        Assert.Equal(0, Count(strict, IsDark));

        RasterImage lenient = Assert.Single(OpenLenient(TruncatedCcittFax).Pages[0].ExtractImages());
        Assert.Equal(64, lenient.Height);
    }

    // ---------------------------------------------------------------- headerless files

    [Fact]
    public void Headerless_File_Is_Rejected_Strictly_And_Rebuilt_Leniently()
    {
        byte[] original = Fixture(TruncatedEofAndXref);
        string text = Encoding.Latin1.GetString(original);
        int firstObject = text.IndexOf("1 0 obj", StringComparison.Ordinal);
        Assert.True(firstObject > 0);
        byte[] headerless = original[firstObject..];

        Assert.Throws<PdfParseException>(() => PdfDocument.Open(headerless));

        PdfDocument document = PdfDocument.Open(headerless, PdfOpenOptions.LenientMode);
        Assert.Equal("1.4", document.HeaderVersion);
        AssertBlueRectangle(document.Pages[0].Render(At72Dpi));
    }

    [Fact]
    public void Lenient_Mode_Still_Rejects_Data_With_Nothing_To_Recover()
    {
        byte[] noise = Encoding.ASCII.GetBytes(new string('z', 4096));
        Assert.Throws<PdfParseException>(() => PdfDocument.Open(noise, PdfOpenOptions.LenientMode));
    }

    // ---------------------------------------------------------------- codec / registry

    [Theory]
    [MemberData(nameof(AllFixtures))]
    public void Lenient_Registry_Converts_Every_Fixture_To_Png(string fileName)
    {
        CodecRegistry registry = new CodecRegistry().RegisterDefaultImageCodecs().RegisterPdfCodec(lenient: true);
        byte[] png;
        if (fileName == GarbagePrefixAndSuffix)
        {
            // Stream conversion sniffs only the first 1 KiB (where the specification allows the header), so a file with
            // 2 KiB of junk before %PDF- is not auto-detected; decode it with the registered (lenient) PDF codec and
            // encode through the registry.
            Assert.Throws<NotSupportedException>(() => Convert(registry, Fixture(fileName), DocumentFormat.Png));
            Assert.True(registry.TryGetCodec(DocumentFormat.Pdf, out IFormatCodec pdfCodec));
            Document document = Decode(pdfCodec, Fixture(fileName));
            using var output = new MemoryStream();
            registry.Encode(document, DocumentFormat.Png, output);
            png = output.ToArray();
        }
        else
        {
            png = Convert(registry, Fixture(fileName), DocumentFormat.Png);
        }

        Assert.Equal(DocumentFormat.Png, registry.DetectFormat(png));
        RasterImage raster = Decode(new PngCodec(), png).Pages[0].RenderToRaster();
        Assert.True(raster.Width > 0 && raster.Height > 0);
        Assert.True(Count(raster, c => !IsWhite(c), dpi: 72) > 0, $"{fileName} converted to a blank PNG");
    }

    [Fact]
    public void Lenient_Registry_Conversion_Recovers_The_Pixels()
    {
        CodecRegistry registry = new CodecRegistry().RegisterDefaultImageCodecs().RegisterPdfCodec(limits: null, imageOptions: null, PdfOpenOptions.LenientMode);
        byte[] png = Convert(registry, Fixture(GenerationMismatch), DocumentFormat.Png);
        RasterImage raster = Decode(new PngCodec(), png).Pages[0].RenderToRaster();

        double dpi = raster.Width / 200.0 * 72;
        AssertNear(Rgb(0, 0, 1), At(raster, 100, 100, dpi));
        AssertWhite(At(raster, 10, 10, dpi));
    }

    [Fact]
    public void Strict_Registry_Rejects_What_The_Lenient_One_Recovers()
    {
        CodecRegistry strict = Registry();
        Assert.Throws<PdfParseException>(() => Decode(new PdfCodec(), Fixture(GarbagePrefixAndSuffix)));
        Assert.Throws<ImageCodecException>(() => Convert(strict, Fixture(TruncatedEmbeddedJpeg), DocumentFormat.Png));
    }

    // ---------------------------------------------------------------- budgets stay enforced in lenient mode

    [Fact]
    public void Lenient_Codec_Enforces_MaxInputBytes()
    {
        var codec = new PdfCodec(lenient: true, new ImageDecodeLimits { MaxInputBytes = 100 });
        ImageCodecException ex = Assert.Throws<ImageCodecException>(() => Decode(codec, Fixture(GarbagePrefixAndSuffix)));
        Assert.True(ex.IsLimitExceeded);
    }

    [Fact]
    public void Lenient_Codec_Enforces_MaxPages()
    {
        var codec = new PdfCodec(lenient: true, new ImageDecodeLimits { MaxPages = 1 });
        Assert.Single(Decode(codec, Fixture(TruncatedEofAndXref)).Pages);

        ImageCodecException ex = Assert.Throws<ImageCodecException>(
            () => Decode(codec, File.ReadAllBytes(TestHelpers.FixturePath("04-multipage-text-and-state.pdf"))));
        Assert.True(ex.IsLimitExceeded);
    }

    [Theory]
    [MemberData(nameof(AllFixtures))]
    public void Lenient_Render_Enforces_MaxPixelBufferBytes(string fileName)
    {
        PdfPage page = OpenLenient(fileName).Pages[0];
        // 256 bytes: less than any page canvas or decoded image of the corpus (the fax renders natively as 512 bytes of Mono1).
        var limits = new ImageDecodeLimits { MaxPixelBufferBytes = 256 };
        ImageCodecException ex = Assert.Throws<ImageCodecException>(
            () => page.RenderWithDiagnostics(new PdfRenderOptions { Dpi = 300, Limits = limits }));
        Assert.True(ex.IsLimitExceeded);
    }

    [Fact]
    public void Lenient_Render_Enforces_MaxTotalPixelBytes()
    {
        PdfPage page = OpenLenient(BrokenImageWithValidContent).Pages[0];
        var limits = new ImageDecodeLimits { MaxTotalPixelBytes = 50_000 };
        ImageCodecException ex = Assert.Throws<ImageCodecException>(
            () => page.RenderWithDiagnostics(new PdfRenderOptions { Dpi = 72, Limits = limits }));
        Assert.True(ex.IsLimitExceeded);
    }

    [Fact]
    public void Lenient_Render_Enforces_The_Page_Size_Limit()
    {
        PdfPage page = OpenLenient(GenerationMismatch).Pages[0];
        var limits = new ImageDecodeLimits { MaxWidth = 100, MaxHeight = 100 };
        ImageCodecException ex = Assert.Throws<ImageCodecException>(() => page.Render(new PdfRenderOptions { Dpi = 72, Limits = limits }));
        Assert.True(ex.IsLimitExceeded);
    }

    [Fact]
    public void Lenient_Render_Enforces_The_Image_Draw_Budget_Even_For_Broken_Images()
    {
        // 5,000 draws of a corrupt image: each would be skipped with a warning, but the draw budget still applies.
        var builder = new PdfTestBuilder();
        builder.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        builder.Object(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        builder.Object(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Resources << /XObject << /Im 5 0 R >> >> /Contents 4 0 R >>");
        var content = new StringBuilder();
        for (int i = 0; i < 5000; i++)
        {
            content.Append("q 10 0 0 10 0 0 cm /Im Do Q\n");
        }

        builder.Stream(4, "", Encoding.ASCII.GetBytes(content.ToString()));
        builder.Stream(
            5,
            "/Type /XObject /Subtype /Image /Width 2 /Height 2 /ColorSpace /DeviceGray /BitsPerComponent 8 /Filter /FlateDecode",
            [0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07]);
        builder.XrefTable(6, "/Root 1 0 R");

        PdfPage page = PdfDocument.Open(builder.ToArray(), PdfOpenOptions.LenientMode).Pages[0];
        ImageCodecException ex = Assert.Throws<ImageCodecException>(() => page.RenderWithDiagnostics(At72Dpi));
        Assert.True(ex.IsLimitExceeded);
        Assert.Contains("images", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Lenient_Render_Enforces_MaxDecodedStreamBytes()
    {
        var smallBudget = new PdfFilterPipeline(
            [new FlateDecodeFilter(), new AsciiHexDecodeFilter(), new Ascii85DecodeFilter(), new LzwDecodeFilter(), new RunLengthDecodeFilter()])
        {
            MaxDecodedStreamBytes = 1024,
        };

        // The truncated stream still decodes to ~7.8 KB before the damage: more than the 1 KiB budget.
        PdfDocument document = PdfDocument.Open(Fixture(TruncatedFlateContent), new PdfOpenOptions { Lenient = true, Filters = smallBudget });
        ImageCodecException ex = Assert.Throws<ImageCodecException>(() => document.Pages[0].RenderWithDiagnostics(At72Dpi));
        Assert.True(ex.IsLimitExceeded);
    }

    [Fact]
    public void Warnings_Are_Bounded_By_MaxWarnings()
    {
        PdfPage page = OpenLenient(BrokenImageWithValidContent).Pages[0];
        Assert.Empty(page.RenderWithDiagnostics(At72Dpi with { MaxWarnings = 0 }).Warnings);
        Assert.Throws<ArgumentOutOfRangeException>(() => page.RenderWithDiagnostics(At72Dpi with { MaxWarnings = -1 }));
    }

    [Fact]
    public void Lenient_Render_Of_An_Intact_File_Has_No_Warnings()
    {
        PdfDocument document = PdfDocument.Open(File.ReadAllBytes(TestHelpers.FixturePath("01-minimal-uncompressed.pdf")), PdfOpenOptions.LenientMode);
        PdfRenderResult lenient = document.Pages[0].RenderWithDiagnostics(At72Dpi);
        Assert.Empty(lenient.Warnings);

        RasterImage strict = PdfDocument.Open(File.ReadAllBytes(TestHelpers.FixturePath("01-minimal-uncompressed.pdf"))).Pages[0].Render(72);
        AssertPixelsEqual(strict, lenient.Image);
    }

    // ---------------------------------------------------------------- warnings saturate at a positive MaxWarnings

    [Fact]
    public void Positive_MaxWarnings_Saturates_At_The_Limit()
    {
        string content = string.Concat(Enumerable.Range(0, 5).Select(i => $"q 10 0 0 10 {i * 15} 0 cm /Im{i} Do Q\n"));
        byte[] pdf = PagePdf(content, writer =>
            [("XObject", D([.. Enumerable.Range(0, 5).Select(i => ($"Im{i}", (PdfObject)writer.WriteObject(BrokenFlateImage())))]))]);
        PdfPage page = PdfDocument.Open(pdf, PdfOpenOptions.LenientMode).Pages[0];

        Assert.Equal(5, page.RenderWithDiagnostics(At72Dpi).Warnings.Count);

        IReadOnlyList<string> capped = page.RenderWithDiagnostics(At72Dpi with { MaxWarnings = 2 }).Warnings;
        Assert.Equal(2, capped.Count);
        Assert.Contains("/Im0", capped[0], StringComparison.Ordinal);
        Assert.Contains("/Im1", capped[1], StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- CCITT fax: mid-data damage, missing /Columns

    [Fact]
    public void Ccitt_Fax_Damaged_Mid_Data_Keeps_The_Rows_Before_The_Damage()
    {
        RasterImage source = DiagonalBars(64, 64);
        byte[] encoded = CcittGroup4.Encode(source);
        byte[] damaged = (byte[])encoded.Clone();
        damaged.AsSpan(encoded.Length / 2).Clear(); // all-zero bits are not a valid Group 4 code

        PdfRenderResult result = PdfDocument.Open(CcittPdf(damaged, columns: 64), PdfOpenOptions.LenientMode).Pages[0].RenderWithDiagnostics(At72Dpi);
        RasterImage image = result.Image;
        Assert.Equal((64, 64), (image.Width, image.Height));

        string warning = Assert.Single(result.Warnings);
        Match match = Regex.Match(warning, @"after (\d+) of 64 rows", RegexOptions.None, TimeSpan.FromSeconds(1));
        Assert.True(match.Success, warning);
        int rows = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        Assert.InRange(rows, 1, 63);

        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < 64; x++)
            {
                Assert.Equal(IsDark(source.GetPixel(x, y)), IsDark(image.GetPixel(x, y)));
            }
        }

        for (int y = rows + 1; y < 64; y++)
        {
            AssertWhite(image.GetPixel(32, y));
        }

        // Strict reading rejects the damaged fax data.
        Assert.Throws<PdfParseException>(() => PdfDocument.Open(CcittPdf(damaged, columns: 64)).Pages[0].ExtractImages());
    }

    [Fact]
    public void Ccitt_Fax_Without_Columns_Defaults_To_The_Width_Only_In_Lenient_Mode()
    {
        RasterImage source = DiagonalBars(64, 32);
        byte[] pdf = CcittPdf(CcittGroup4.Encode(source), columns: null, height: 32);

        PdfParseException ex = Assert.Throws<PdfParseException>(() => PdfDocument.Open(pdf).Pages[0].ExtractImages());
        Assert.Contains("/Columns 1728", ex.Message, StringComparison.Ordinal);

        RasterImage image = Assert.Single(PdfDocument.Open(pdf, PdfOpenOptions.LenientMode).Pages[0].ExtractImages());
        AssertPixelsEqual(source, image);
    }

    // ---------------------------------------------------------------- JPEG: restart-marker damage, nothing decodable

    [Fact]
    public void Jpeg_With_A_Damaged_Restart_Marker_Keeps_The_Mcus_Before_It()
    {
        byte[] jpeg = RedGreenJpeg(restartInterval: 1);
        int rst0 = FindJpegMarker(jpeg, 0xD0, FindJpegMarker(jpeg, 0xDA, 0));
        Assert.True(rst0 > 0);
        byte[] damaged = (byte[])jpeg.Clone();
        damaged[rst0 + 1] = 0xD5; // RST5 where RST0 is expected

        byte[] pdf = ImagePdfBytes(writer => writer.WriteObject(new PdfStream(D([.. JpegEntries(16, 8)]), damaged)));
        Assert.Throws<ImageCodecException>(() => PdfDocument.Open(pdf).Pages[0].Render(72));

        PdfRenderResult result = PdfDocument.Open(pdf, PdfOpenOptions.LenientMode).Pages[0].RenderWithDiagnostics(At72Dpi);
        RasterImage image = result.Image; // the full-page image, at its native 16 x 8 resolution
        Assert.Equal((16, 8), (image.Width, image.Height));

        RgbaColor left = image.GetPixel(3, 4);
        Assert.True(left.R > 180 && left.G < 90 && left.B < 90, $"expected red, got {left}");

        // The second MCU was never committed: it stays neutral gray instead of a damaged color.
        RgbaColor right = image.GetPixel(12, 4);
        Assert.InRange(Math.Abs(right.R - right.G), 0, 8);
        Assert.InRange(Math.Abs(right.R - right.B), 0, 8);

        string warning = Assert.Single(result.Warnings);
        Assert.Contains("restart marker", warning, StringComparison.Ordinal);
        Assert.Contains("partially recovered", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void Jpeg_With_No_Complete_Mcu_Is_Skipped_Instead_Of_Painted_Gray()
    {
        byte[] jpeg = RedGreenJpeg(restartInterval: 0);
        int sos = FindJpegMarker(jpeg, 0xDA, 0);
        int scanStart = sos + 2 + ((jpeg[sos + 2] << 8) | jpeg[sos + 3]);
        byte[] truncated = jpeg[..(scanStart + 1)];

        byte[] pdf = PagePdf("0 0 1 rg 0 0 100 100 re f q 50 0 0 50 25 25 cm /Im0 Do Q", writer =>
            [("XObject", D(("Im0", writer.WriteObject(new PdfStream(D([.. JpegEntries(16, 8)]), truncated)))))]);
        PdfRenderResult result = PdfDocument.Open(pdf, PdfOpenOptions.LenientMode).Pages[0].RenderWithDiagnostics(At72Dpi);

        AssertNear(Rgb(0, 0, 1), At(result.Image, 50, 50)); // the earlier content shows through
        string warning = Assert.Single(result.Warnings);
        Assert.Contains("skipped", warning, StringComparison.Ordinal);
        Assert.Contains("no complete MCU", warning, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- header far into the file, prefixed offsets

    [Fact]
    public void Deep_Header_Keeps_Its_Declared_Version()
    {
        var builder = new PdfTestBuilder("1.6");
        builder.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        builder.Object(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        builder.Object(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] >>");
        builder.XrefTable(4, "/Root 1 0 R");
        byte[] pdf = [.. Encoding.ASCII.GetBytes(new string('j', 3000)), .. builder.ToArray()];

        Assert.Throws<PdfParseException>(() => PdfDocument.Open(pdf));

        PdfDocument document = PdfDocument.Open(pdf, PdfOpenOptions.LenientMode);
        Assert.Equal("1.6", document.HeaderVersion);
        Assert.Equal("1.6", document.Version);
        Assert.Single(document.Pages);
    }

    [Fact]
    public void Prefixed_Incremental_File_With_File_Relative_Offsets_Keeps_Its_Deletions()
    {
        byte[] prefix = Encoding.ASCII.GetBytes(new string('#', 300) + "\n");
        long shift = prefix.Length;

        var builder = new PdfTestBuilder();
        builder.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        builder.Object(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        builder.Object(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Contents 4 0 R >>");
        builder.Stream(4, "", Encoding.ASCII.GetBytes("0 0 1 rg 0 0 100 100 re f"));

        // Revision 1 lists object 4; revision 2 deletes it. Every offset counts from the start of the file.
        long xref1 = builder.Position + shift;
        builder.Write("xref\n0 5\n0000000000 65535 f \n"
            + string.Concat(Enumerable.Range(1, 4).Select(n => $"{builder.OffsetOf(n) + shift:D10} 00000 n \n"))
            + $"trailer\n<< /Size 5 /Root 1 0 R >>\nstartxref\n{xref1}\n%%EOF\n");
        long xref2 = builder.Position + shift;
        builder.Write("xref\n0 1\n0000000004 65535 f \n4 1\n0000000000 00001 f \n"
            + $"trailer\n<< /Size 5 /Root 1 0 R /Prev {xref1} >>\nstartxref\n{xref2}\n%%EOF\n");
        byte[] pdf = [.. prefix, .. builder.ToArray()];

        foreach (PdfOpenOptions options in new[] { PdfOpenOptions.Strict, PdfOpenOptions.LenientMode })
        {
            PdfDocument document = PdfDocument.Open(pdf, options);
            Assert.False(document.CrossReferenceTable.WasRebuilt);
            Assert.IsType<PdfNull>(document.GetObject(new PdfObjectId(4, 0)));
            Assert.IsType<PdfNull>(document.GetObject(new PdfObjectId(4, 1)));
            Assert.IsType<PdfDictionary>(document.GetObject(3));
            Assert.Empty(document.Pages[0].GetContentStreams());
            Assert.Equal(0, Count(document.Pages[0].Render(At72Dpi), c => !IsWhite(c)));
        }
    }

    // ---------------------------------------------------------------- MaxDecodedStreamBytes caps every stream

    [Fact]
    public void MaxDecodedStreamBytes_Caps_Image_Streams()
    {
        var header = ImageHeader(64, 64, N("DeviceGray"), 8);
        header.Add(("Filter", N("FlateDecode")));
        byte[] pdf = ImagePdfBytes(writer => writer.WriteObject(new PdfStream(D([.. header]), TestHelpers.ZlibCompress(new byte[64 * 64]))));
        PdfDocument document = PdfDocument.Open(pdf, new PdfOpenOptions { Lenient = true, Filters = SmallBudgetPipeline() });

        Assert.True(Assert.Throws<ImageCodecException>(() => document.Pages[0].RenderWithDiagnostics(At72Dpi)).IsLimitExceeded);
        Assert.True(Assert.Throws<ImageCodecException>(() => document.Pages[0].ExtractImages()).IsLimitExceeded);

        // The same file renders with the default budget.
        Assert.Empty(PdfDocument.Open(pdf, PdfOpenOptions.LenientMode).Pages[0].RenderWithDiagnostics(At72Dpi).Warnings);
    }

    [Fact]
    public void MaxDecodedStreamBytes_Caps_Form_Streams()
    {
        byte[] pdf = PagePdf("/Fm0 Do", writer =>
            [("XObject", D(("Fm0", writer.WriteObject(new PdfStream(
                D(("Type", N("XObject")), ("Subtype", N("Form")), ("BBox", A(I(0), I(0), I(100), I(100)))),
                Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("q Q\n", 600)) + "0 0 1 rg 0 0 100 100 re f"))))))]);

        PdfDocument limited = PdfDocument.Open(pdf, new PdfOpenOptions { Lenient = true, Filters = SmallBudgetPipeline() });
        Assert.True(Assert.Throws<ImageCodecException>(() => limited.Pages[0].RenderWithDiagnostics(At72Dpi)).IsLimitExceeded);

        AssertNear(Rgb(0, 0, 1), At(PdfDocument.Open(pdf, PdfOpenOptions.LenientMode).Pages[0].Render(At72Dpi), 50, 50));
    }

    [Fact]
    public void MaxDecodedStreamBytes_Caps_Font_Streams()
    {
        string cmap = "/CIDInit /ProcSet findresource begin 12 dict begin begincmap\n"
            + string.Concat(Enumerable.Repeat("% padding padding padding padding padding\n", 60))
            + "1 begincodespacerange <00> <FF> endcodespacerange\n1 beginbfchar <41> <0041> endbfchar\nendcmap end end\n";
        byte[] pdf = PagePdf("BT /F1 24 Tf 10 40 Td (A) Tj ET", writer =>
        {
            PdfIndirectReference toUnicode = writer.WriteObject(new PdfStream(PdfDictionary.Empty, Encoding.ASCII.GetBytes(cmap)));
            PdfDictionary font = D(("Type", N("Font")), ("Subtype", N("Type1")), ("BaseFont", N("Helvetica")), ("ToUnicode", toUnicode));
            return [("Font", D(("F1", font)))];
        });

        PdfDocument limited = PdfDocument.Open(pdf, new PdfOpenOptions { Lenient = true, Filters = SmallBudgetPipeline() });
        Assert.True(Assert.Throws<ImageCodecException>(() => limited.Pages[0].RenderWithDiagnostics(At72Dpi)).IsLimitExceeded);

        Assert.True(Count(PdfDocument.Open(pdf, PdfOpenOptions.LenientMode).Pages[0].Render(At72Dpi), IsDark) > 0);
    }

    [Fact]
    public void A_Soft_Mask_Over_Its_Decode_Budget_Is_Not_Dropped_As_Broken()
    {
        var maskHeader = ImageHeader(4, 4, N("DeviceGray"), 8);
        maskHeader.Add(("Filter", N("FlateDecode")));
        byte[] pdf = ImagePdfBytes(writer =>
        {
            PdfIndirectReference mask = writer.WriteObject(new PdfStream(D([.. maskHeader]), TestHelpers.ZlibCompress(new byte[1 << 20])));
            return writer.WriteObject(new PdfStream(D([.. ImageHeader(4, 4, N("DeviceGray"), 8), ("SMask", mask)]), new byte[16]));
        });

        PdfPage page = PdfDocument.Open(pdf, PdfOpenOptions.LenientMode).Pages[0];
        Assert.True(Assert.Throws<ImageCodecException>(() => page.ExtractImages()).IsLimitExceeded);
        Assert.True(Assert.Throws<ImageCodecException>(() => page.RenderWithDiagnostics(At72Dpi)).IsLimitExceeded);
    }

    [Fact]
    public void Native_Page_Image_Must_Fit_MaxTotalPixelBytes()
    {
        byte[] pdf = ImagePdfBytes(writer => writer.WriteObject(new PdfStream(D([.. ImageHeader(20, 20, N("DeviceGray"), 8)]), new byte[400])));
        var limits = new ImageDecodeLimits { MaxTotalPixelBytes = 300 };
        ImageCodecException ex = Assert.Throws<ImageCodecException>(
            () => PdfDocument.Open(pdf, PdfOpenOptions.LenientMode).Pages[0].RenderWithDiagnostics(new PdfRenderOptions { Dpi = 1, Limits = limits }));
        Assert.True(ex.IsLimitExceeded);
    }

    [Fact]
    public void Raw_Image_Stream_Must_Fit_MaxInputBytes()
    {
        PdfDocument document = ImagePdf(ImageHeader(20, 20, N("DeviceGray"), 8), new byte[400]);
        ImageCodecException ex = Assert.Throws<ImageCodecException>(() => document.Pages[0].ExtractImages(new ImageDecodeLimits { MaxInputBytes = 100 }));
        Assert.True(ex.IsLimitExceeded);
        Assert.Single(document.Pages[0].ExtractImages(new ImageDecodeLimits { MaxInputBytes = 400 }));
    }

    // ---------------------------------------------------------------- content stream isolation, inline images

    [Fact]
    public void A_Content_Stream_Ending_Mid_Token_Does_Not_Swallow_The_Next_One()
    {
        var builder = new PdfTestBuilder();
        builder.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        builder.Object(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        builder.Object(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Contents [4 0 R 5 0 R] >>");
        builder.Stream(4, "", Encoding.ASCII.GetBytes("0 0 1 rg 10 10 30 30 re f [ (unterminated"));
        builder.Stream(5, "", Encoding.ASCII.GetBytes("1 0 0 rg 60 60 30 30 re f"));
        builder.XrefTable(6, "/Root 1 0 R");

        RasterImage image = PdfDocument.Open(builder.ToArray(), PdfOpenOptions.LenientMode).Pages[0].Render(At72Dpi);
        AssertNear(Rgb(0, 0, 1), At(image, 25, 25));
        AssertNear(Rgb(1, 0, 0), At(image, 75, 75));
    }

    [Fact]
    public void A_Truncated_Inline_Image_Does_Not_Swallow_The_Rest_Of_The_Content()
    {
        // The 4x4 gray image needs 16 bytes but has 8: EI comes before the expected end of the data.
        byte[] content =
        [
            .. Encoding.ASCII.GetBytes("0 0 1 rg 0 0 40 40 re f q 40 0 0 40 0 60 cm BI /W 4 /H 4 /CS /G /BPC 8 ID "),
            .. Enumerable.Repeat((byte)0x80, 8),
            .. Encoding.ASCII.GetBytes(" EI Q 1 0 0 rg 60 60 40 40 re f"),
        ];
        var builder = new PdfTestBuilder();
        builder.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        builder.Object(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        builder.Object(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Contents 4 0 R >>");
        builder.Stream(4, "", content);
        builder.XrefTable(5, "/Root 1 0 R");

        RasterImage image = PdfDocument.Open(builder.ToArray(), PdfOpenOptions.LenientMode).Pages[0].Render(At72Dpi);
        AssertNear(Rgb(0, 0, 1), At(image, 20, 20));
        AssertNear(Rgb(1, 0, 0), At(image, 80, 80));
    }

    // ---------------------------------------------------------------- predictors, soft masks, page tree

    [Fact]
    public void Png_Predicted_Image_With_A_Short_Last_Row_Keeps_The_Complete_Rows()
    {
        var header = ImageHeader(4, 4, N("DeviceGray"), 8);
        header.Add(("Filter", N("FlateDecode")));
        header.Add(("DecodeParms", D(("Predictor", I(12)), ("Columns", I(4)))));
        byte[] predicted = [0, 10, 20, 30, 40, 0, 50, 60, 70, 80, 0, 90, 100];
        byte[] pdf = ImagePdfBytes(writer => writer.WriteObject(new PdfStream(D([.. header]), TestHelpers.ZlibCompress(predicted))));

        Assert.Throws<PdfParseException>(() => PdfDocument.Open(pdf).Pages[0].ExtractImages());

        RasterImage image = Assert.Single(PdfDocument.Open(pdf, PdfOpenOptions.LenientMode).Pages[0].ExtractImages());
        Assert.Equal(10, image.GetPixel(0, 0).R);
        Assert.Equal(80, image.GetPixel(3, 1).R);
        Assert.Equal(0, image.GetPixel(0, 2).R); // the incomplete row and the missing one are zero-filled
        Assert.Equal(0, image.GetPixel(3, 3).R);
    }

    [Fact]
    public void Soft_Mask_With_A_Malformed_Filter_Falls_Back_To_The_Base_Image()
    {
        byte[] pdf = ImagePdfBytes(writer =>
        {
            PdfIndirectReference mask = writer.WriteObject(new PdfStream(D([.. ImageHeader(2, 2, N("DeviceGray"), 8), ("Filter", I(42))]), new byte[4]));
            return writer.WriteObject(new PdfStream(D([.. ImageHeader(2, 2, N("DeviceGray"), 8), ("SMask", mask)]), new byte[] { 0, 85, 170, 255 }));
        });

        PdfPage page = PdfDocument.Open(pdf, PdfOpenOptions.LenientMode).Pages[0];
        RasterImage image = Assert.Single(page.ExtractImages());
        Assert.Equal(PixelFormat.Gray8, image.Format);
        Assert.Equal(170, image.GetPixel(0, 1).R);

        PdfRenderResult result = page.RenderWithDiagnostics(At72Dpi);
        Assert.Contains(result.Warnings, w => w.Contains("/SMask", StringComparison.Ordinal));
    }

    [Fact]
    public void Untyped_Pages_Root_Without_Kids_Triggers_Orphan_Page_Recovery()
    {
        var builder = new PdfTestBuilder();
        builder.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        builder.Object(2, "<< /Count 1 >>");
        builder.Object(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R >>");
        builder.Stream(4, "", Encoding.ASCII.GetBytes("0 0 1 rg 40 40 120 120 re f"));
        builder.XrefTable(5, "/Root 1 0 R");
        byte[] pdf = builder.ToArray();

        Assert.Empty(PdfDocument.Open(pdf).Pages[0].GetContentStreams()); // strict: the root itself is the (blank) page

        PdfPage page = Assert.Single(PdfDocument.Open(pdf, PdfOpenOptions.LenientMode).Pages);
        AssertBlueRectangle(page.Render(At72Dpi));
    }

    // ---------------------------------------------------------------- Adler-32, API shape

    [Fact]
    public void Strict_Flate_Accepts_An_Adler32_Ending_In_A_Whitespace_Byte()
    {
        foreach (byte last in new byte[] { 0x0A, 0x0D, 0x20 })
        {
            byte[] data = FindDataWithAdler32LastByte(last);
            byte[] zlib = TestHelpers.ZlibCompress(data);
            Assert.Equal(last, zlib[^1]);

            var strict = new PdfFilterContext(1 << 20, strict: true);
            Assert.Equal(data, FlateDecodeFilter.Inflate(zlib, strict));
            Assert.Equal(data, FlateDecodeFilter.Inflate(new byte[][] { zlib, "\r\n"u8.ToArray() }.SelectMany(b => b).ToArray(), strict)); // EOL counted in /Length
        }
    }

    [Fact]
    public void Existing_Overloads_Bind_Without_Ambiguity()
    {
        byte[] pdf = File.ReadAllBytes(TestHelpers.FixturePath("01-minimal-uncompressed.pdf"));
        Assert.False(PdfDocument.Open(pdf).IsLenient);
        Assert.False(PdfDocument.Open(pdf, default).IsLenient);
        Assert.False(PdfDocument.Open(pdf, default(PdfOpenOptions)).IsLenient);
        Assert.False(PdfDocument.Open(new MemoryStream(pdf), default).IsLenient);
        Assert.False(new PdfCodec(null).IsLenient);
        Assert.False(new PdfCodec(null, null).IsLenient);
        Assert.True(new PdfCodec(null, null, PdfOpenOptions.LenientMode).IsLenient);
        Assert.True(new CodecRegistry().RegisterPdfCodec(null, null).TryGetCodec(DocumentFormat.Pdf, out _));
    }

    // ---------------------------------------------------------------- helpers

    private static PdfStream BrokenFlateImage() =>
        new(D([.. ImageHeader(2, 2, N("DeviceGray"), 8), ("Filter", N("FlateDecode"))]), new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07 });

    private static PdfFilterPipeline SmallBudgetPipeline() => new(
        [new FlateDecodeFilter(), new AsciiHexDecodeFilter(), new Ascii85DecodeFilter(), new LzwDecodeFilter(), new RunLengthDecodeFilter()])
    {
        MaxDecodedStreamBytes = 1024,
    };

    /// <summary>A Mono1 image whose rows each hold a 16-pixel black bar that moves one pixel per row.</summary>
    private static RasterImage DiagonalBars(int width, int height)
    {
        var image = new RasterImage(width, height, PixelFormat.Mono1);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int start = y % (width - 16);
                image.SetPixel(x, y, x >= start && x < start + 16 ? RgbaColor.Black : RgbaColor.White);
            }
        }

        return image;
    }

    /// <summary>A one-page PDF whose full-page image is the Group 4 fax <paramref name="data"/>, 64 pixels wide.</summary>
    private static byte[] CcittPdf(byte[] data, int? columns, int height = 64)
    {
        var parms = new List<(string Key, PdfObject Value)> { ("K", I(-1)) };
        if (columns is int c)
        {
            parms.Add(("Columns", I(c)));
        }

        List<(string Key, PdfObject Value)> entries = ImageHeader(64, height, N("DeviceGray"), 1);
        entries.Add(("Filter", N("CCITTFaxDecode")));
        entries.Add(("DecodeParms", D([.. parms])));
        return ImagePdfBytes(writer => writer.WriteObject(new PdfStream(D([.. entries]), data)));
    }

    /// <summary>A 16 x 8 baseline JPEG (no chroma subsampling, so two 8 x 8 MCUs): red on the left, green on the right.</summary>
    private static byte[] RedGreenJpeg(int restartInterval)
    {
        var image = new RasterImage(16, 8, PixelFormat.Rgb24);
        for (int y = 0; y < 8; y++)
        {
            for (int x = 0; x < 16; x++)
            {
                image.SetPixel(x, y, x < 8 ? new RgbaColor(255, 0, 0) : new RgbaColor(0, 255, 0));
            }
        }

        var codec = new JpegCodec(encoderOptions: new JpegEncoderOptions { ChromaSubsampling = JpegChromaSubsampling.Yuv444, RestartInterval = restartInterval });
        return Encode(codec, DocuNet.Core.Documents.Document.FromRaster(image), new EncodeOptions { Quality = 95 });
    }

    private static List<(string Key, PdfObject Value)> JpegEntries(int width, int height)
    {
        List<(string Key, PdfObject Value)> entries = ImageHeader(width, height, N("DeviceRGB"), 8);
        entries.Add(("Filter", N("DCTDecode")));
        return entries;
    }

    private static int FindJpegMarker(byte[] jpeg, byte marker, int from)
    {
        for (int i = from; i + 1 < jpeg.Length; i++)
        {
            if (jpeg[i] == 0xFF && jpeg[i + 1] == marker)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Some short input whose Adler-32 checksum ends with <paramref name="last"/>.</summary>
    private static byte[] FindDataWithAdler32LastByte(byte last)
    {
        for (int i = 0; i < 1_000_000; i++)
        {
            byte[] data = [.. "sample "u8, .. BitConverter.GetBytes(i)];
            uint s1 = 1;
            uint s2 = 0;
            foreach (byte b in data)
            {
                s1 = (s1 + b) % 65521;
                s2 = (s2 + s1) % 65521;
            }

            if ((byte)s1 == last)
            {
                return data;
            }
        }

        throw new InvalidOperationException("no such input found");
    }


    private static PdfDocument OpenLenient(string fileName) => PdfDocument.Open(Fixture(fileName), PdfOpenOptions.LenientMode);

    private static byte[] Fixture(string fileName) => File.ReadAllBytes(Path.Combine(CorruptDirectory.Value, fileName));

    /// <summary>The blue rectangle at (40, 40)-(160, 160) on a 200 x 200 pt page rendered at 72 DPI.</summary>
    private static void AssertBlueRectangle(RasterImage image)
    {
        Assert.Equal(200, image.Width);
        Assert.Equal(200, image.Height);
        AssertNear(Rgb(0, 0, 1), At(image, 100, 100));
        AssertNear(Rgb(0, 0, 1), At(image, 45, 45));
        AssertNear(Rgb(0, 0, 1), At(image, 155, 155));
        AssertWhite(At(image, 20, 20));
        AssertWhite(At(image, 180, 100));
        Assert.Equal(120 * 120, Count(image, c => c.B > 200 && c.R < 50 && c.G < 50));
    }

    private static string FindCorruptDirectory()
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "test-data", "pdfs-corrupt");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new DirectoryNotFoundException("Could not locate test-data/pdfs-corrupt above " + AppContext.BaseDirectory);
    }
}
