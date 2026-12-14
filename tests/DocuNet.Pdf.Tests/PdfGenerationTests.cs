using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Jpeg;
using DocuNet.Imaging.Tests;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;
using static DocuNet.Pdf.Tests.RenderTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>Tests for generating text and vector PDFs: <see cref="PdfDocumentBuilder.AddTextPage"/>, <see cref="PdfPageBuilder"/>, fonts and page sizes.</summary>
public sealed class PdfGenerationTests
{
    private const double Dpi = 150;

    private static readonly RgbaColor Red = new(255, 0, 0);
    private static readonly RgbaColor Blue = new(0, 0, 255);
    private static readonly RgbaColor HalfRed = new(255, 0, 0, 128);

    private static PdfDocument OpenStrict(byte[] pdf)
    {
        PdfDocument document = PdfDocument.Open(pdf, PdfOpenOptions.Strict);
        Assert.False(document.IsLenient);
        Assert.False(document.CrossReferenceTable.WasRebuilt);
        return document;
    }

    private static string Content(PdfPage page) => Encoding.Latin1.GetString(page.GetDecodedContentBytes());

    private static int Occurrences(string haystack, string pattern) => Regex.Count(haystack, pattern, RegexOptions.None, TimeSpan.FromSeconds(5));

    private static RasterImage RenderStrict(PdfPage page)
    {
        PdfRenderResult result = page.RenderWithDiagnostics(new PdfRenderOptions { Dpi = Dpi, Lenient = false });
        Assert.Empty(result.Warnings);
        return result.Image;
    }

    // ---- The headline scenario ---------------------------------------------------------------------------------

    [Fact]
    public void Two_Text_Pages_With_Defaults_Produce_A_Valid_Letter_Pdf_With_One_Shared_Helvetica()
    {
        byte[] pdf = new PdfDocumentBuilder()
            .AddTextPage("Test PDF Page 1")
            .AddTextPage("Test PDF Page 2")
            .ToByteArray();

        string raw = Encoding.Latin1.GetString(pdf);
        Assert.StartsWith("%PDF-1.4", raw, StringComparison.Ordinal);
        Assert.EndsWith("%%EOF\n", raw, StringComparison.Ordinal);
        Assert.Equal(1, Occurrences(raw, @"/BaseFont /Helvetica(?![-\w])"));
        Assert.Equal(1, Occurrences(raw, @"/Type /Font(?!\w)"));
        Assert.Equal(1, Occurrences(raw, "/Type /FontDescriptor"));
        Assert.Contains("/Encoding /WinAnsiEncoding", raw, StringComparison.Ordinal);

        PdfDocument document = OpenStrict(pdf);
        Assert.Equal(2, document.PageCount);

        PdfIndirectReference? sharedFont = null;
        for (int i = 0; i < 2; i++)
        {
            PdfPage page = document.Pages[i];
            Assert.Equal(0, page.MediaBox.Left);
            Assert.Equal(0, page.MediaBox.Bottom);
            Assert.Equal(612, page.MediaBox.Width);
            Assert.Equal(792, page.MediaBox.Height);

            PdfStream contents = Assert.Single(page.GetContentStreams());
            Assert.True(contents.Dictionary.IsName("Filter", "FlateDecode"));
            Assert.Contains($"(Test PDF Page {i + 1}) Tj", Content(page), StringComparison.Ordinal);
            Assert.Contains("/F1 12 Tf", Content(page), StringComparison.Ordinal);

            PdfDictionary fonts = Assert.IsType<PdfDictionary>(page.Resources.Get("Font", document));
            PdfIndirectReference reference = Assert.IsType<PdfIndirectReference>(fonts.Get("F1"));
            sharedFont ??= reference;
            Assert.Equal(sharedFont, reference);

            PdfDictionary font = Assert.IsType<PdfDictionary>(document.Resolve(reference));
            Assert.True(font.IsName("Subtype", "Type1"));
            Assert.True(font.IsName("BaseFont", "Helvetica"));
        }
    }

    [Fact]
    public void Two_Text_Pages_Render_Dark_Text_In_The_Top_Left_Margin_And_Differ()
    {
        byte[] pdf = new PdfDocumentBuilder().AddTextPage("Test PDF Page 1").AddTextPage("Test PDF Page 2").ToByteArray();
        PdfDocument document = OpenStrict(pdf);

        RasterImage first = RenderStrict(document.Pages[0]);
        RasterImage second = RenderStrict(document.Pages[1]);
        Assert.Equal(1275, first.Width);
        Assert.Equal(1650, first.Height);

        // Baseline 12pt below the 1-inch top margin: the text sits in y 700..720 (PDF space), starting at x = 72.
        var textBand = (72.0, 700.0, 300.0, 722.0);
        foreach (RasterImage page in new[] { first, second })
        {
            Assert.True(Count(page, IsDark, Dpi, textBand) > 200, "expected dark text pixels in the top-left margin");
            Assert.Equal(0, Count(page, IsInk, Dpi, (0, 0, 612, 690))); // nothing below the first line
            Assert.Equal(0, Count(page, IsInk, Dpi, (0, 0, 70, 792))); // nothing in the left margin
            Assert.Equal(0, Count(page, IsInk, Dpi, (0, 724, 612, 792))); // nothing in the top margin
        }

        // "Test PDF Page " is identical on both pages; only the final digit differs.
        double digitX = 72 + PdfStandardFontMetrics.MeasureText("Test PDF Page ", 12);
        var prefix = (72.0, 700.0, digitX - 1, 722.0);
        var digit = (digitX, 700.0, digitX + 8, 722.0);
        Assert.Equal(Count(first, IsDark, Dpi, prefix), Count(second, IsDark, Dpi, prefix));
        Assert.NotEqual(Signature(first, digit), Signature(second, digit));
        Assert.False(first.ReadOnlyData.SequenceEqual(second.ReadOnlyData));
    }

    private static string Signature(RasterImage image, (double X0, double Y0, double X1, double Y1) region)
    {
        var builder = new StringBuilder();
        double scale = Dpi / 72;
        for (int y = (int)(image.Height - (region.Y1 * scale)); y < (int)(image.Height - (region.Y0 * scale)); y++)
        {
            for (int x = (int)(region.X0 * scale); x < (int)(region.X1 * scale); x++)
            {
                builder.Append(IsDark(image.GetPixel(x, y)) ? '#' : '.');
            }
        }

        return builder.ToString();
    }

    [Fact]
    public void ToByteArray_Equals_ToArray_And_Output_Is_Deterministic()
    {
        static PdfDocumentBuilder Build() => new PdfDocumentBuilder().AddTextPage("Hello").AddPage(p => p.DrawRectangle(10, 10, 50, 50, HalfRed));
        Assert.Equal(Build().ToArray(), Build().ToByteArray());
    }

    [Fact]
    public void Long_Text_Page_Wraps_Within_Margins_And_Flows_Onto_More_Pages()
    {
        string text = string.Join(' ', Enumerable.Repeat("The quick brown fox jumps over the lazy dog.", 400));
        var builder = new PdfDocumentBuilder().AddTextPage(text);
        Assert.True(builder.PageCount > 1);

        PdfDocument document = OpenStrict(builder.ToArray());
        Assert.Equal(builder.PageCount, document.PageCount);
        foreach (PdfPage page in document.Pages)
        {
            foreach (Match match in Regex.Matches(Content(page), @"\((.*?)\) Tj", RegexOptions.None, TimeSpan.FromSeconds(5)))
            {
                Assert.True(PdfStandardFontMetrics.MeasureText(match.Groups[1].Value, 12) <= 612 - 144 + 1e-9);
            }
        }

        RasterImage rendered = RenderStrict(document.Pages[0]);
        Assert.Equal(0, Count(rendered, IsInk, Dpi, (0, 0, 612, 60)));
        Assert.Equal(0, Count(rendered, IsInk, Dpi, (542, 0, 612, 792)));
        Assert.True(Count(rendered, IsDark, Dpi, (72, 72, 540, 720)) > 10_000);
    }

    [Fact]
    public void AddTextPage_Honours_Size_Font_Color_And_Margin()
    {
        PdfDocument document = OpenStrict(new PdfDocumentBuilder()
            .AddTextPage("Bold red A4", PdfPageSize.A4, fontSize: 20, font: PdfStandardFont.TimesBold, color: Red, margin: 36)
            .ToArray());
        PdfPage page = document.Pages[0];
        Assert.Equal(595.28, page.MediaBox.Width, 6);
        Assert.Equal(841.89, page.MediaBox.Height, 6);

        string content = Content(page);
        Assert.Contains("1 0 0 rg", content, StringComparison.Ordinal);
        Assert.Contains("/F6 20 Tf", content, StringComparison.Ordinal);
        Assert.Contains("36 785.89 Td", content, StringComparison.Ordinal);

        PdfDictionary fonts = Assert.IsType<PdfDictionary>(page.Resources.Get("Font", document));
        Assert.True(Assert.IsType<PdfDictionary>(fonts.Get("F6", document)).IsName("BaseFont", "Times-Bold"));
        Assert.True(Count(RenderStrict(page), IsRed, Dpi) > 100);
    }

    [Fact]
    public void AddTextPage_Validates_Arguments()
    {
        var builder = new PdfDocumentBuilder();
        Assert.Throws<ArgumentNullException>(() => builder.AddTextPage(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddTextPage("x", fontSize: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddTextPage("x", fontSize: double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddTextPage("x", margin: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddTextPage("x", margin: 306));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddTextPage("x", font: (PdfStandardFont)99));
        Assert.Throws<ArgumentException>(() => builder.AddTextPage("x", size: default(PdfPageSize)));
        Assert.Equal(0, builder.PageCount);

        // An empty text still makes one (blank) page.
        Assert.Equal(1, builder.AddTextPage(string.Empty).PageCount);
        Assert.Single(OpenStrict(builder.ToArray()).Pages);
    }

    // ---- AddPage / PdfPageBuilder ------------------------------------------------------------------------------

    [Fact]
    public void AddPage_With_Several_Fonts_Colors_And_Alpha_Shares_Fonts_And_ExtGStates_Across_Pages()
    {
        PdfStandardFont[] fonts = [PdfStandardFont.Helvetica, PdfStandardFont.HelveticaBold, PdfStandardFont.TimesRoman, PdfStandardFont.Courier];
        void Draw(PdfPageBuilder page)
        {
            double y = page.Height - 72;
            foreach (PdfStandardFont font in fonts)
            {
                page.DrawText(font.ToString(), 72, y, 18, font, Blue);
                y -= 30;
            }

            page.DrawText("Translucent", 72, y, 18, color: HalfRed)
                .DrawRectangle(300, 300, 100, 100, fillColor: HalfRed)
                .DrawLine(300, 280, 400, 280, 4, new RgbaColor(0, 0, 0, 64));
        }

        byte[] pdf = new PdfDocumentBuilder().AddPage(Draw).AddPage(Draw, PdfPageSize.A4).ToArray();
        string raw = Encoding.Latin1.GetString(pdf);
        Assert.Equal(4, Occurrences(raw, @"/Type /Font(?!\w)"));
        Assert.Equal(4, Occurrences(raw, "/Type /FontDescriptor"));
        foreach (string name in new[] { "Helvetica", "Helvetica-Bold", "Times-Roman", "Courier" })
        {
            Assert.Equal(1, Occurrences(raw, $@"/BaseFont /{name}(?![-\w])"));
        }

        Assert.Equal(2, Occurrences(raw, "/Type /ExtGState")); // fill 128 (text + rectangle) and stroke 64
        Assert.Equal(1, Occurrences(raw, @"/ca 0\.502"));
        Assert.Equal(1, Occurrences(raw, @"/CA 0\.251"));

        PdfDocument document = OpenStrict(pdf);
        PdfPage first = document.Pages[0];
        string content = Content(first);
        Assert.Contains("/GSf80 gs", content, StringComparison.Ordinal);
        Assert.Contains("/GSs40 gs", content, StringComparison.Ordinal);
        Assert.Contains("0 0 1 rg", content, StringComparison.Ordinal);

        PdfDictionary states = Assert.IsType<PdfDictionary>(first.Resources.Get("ExtGState", document));
        PdfDictionary states2 = Assert.IsType<PdfDictionary>(document.Pages[1].Resources.Get("ExtGState", document));
        Assert.Equal(states.Get("GSf80"), states2.Get("GSf80"));

        RasterImage image = RenderStrict(first);
        Assert.True(Count(image, c => c.B > 180 && c.R < 100 && c.G < 100, Dpi) > 500, "blue text");
        RgbaColor blended = At(image, 350, 350, Dpi);
        Assert.InRange(blended.R, 250, 255);
        Assert.InRange(blended.G, 120, 135); // 50% red over white
        Assert.InRange(blended.B, 120, 135);
        RgbaColor line = At(image, 350, 280, Dpi);
        Assert.InRange(line.R, 180, 200); // 25% black over white
    }

    [Fact]
    public void Font_Widths_Are_Written_And_Used_For_Layout()
    {
        PdfDocument document = OpenStrict(new PdfDocumentBuilder()
            .AddPage(p => p.DrawText("W", 10, 10, font: PdfStandardFont.TimesRoman).DrawText("x", 10, 30, font: PdfStandardFont.Symbol))
            .ToArray());
        PdfDictionary fonts = Assert.IsType<PdfDictionary>(document.Pages[0].Resources.Get("Font", document));

        PdfDictionary times = Assert.IsType<PdfDictionary>(fonts.Get("F5", document));
        Assert.True(times.TryGetInt("FirstChar", out int first));
        Assert.True(times.TryGetInt("LastChar", out int last));
        Assert.Equal((32, 255), (first, last));
        PdfArray widths = Assert.IsType<PdfArray>(times.Get("Widths", document));
        Assert.Equal(224, widths.Count);
        Assert.True(widths.TryGetNumber('W' - 32, out double w));
        Assert.Equal(944, w);

        PdfDictionary symbol = Assert.IsType<PdfDictionary>(fonts.Get("F13", document));
        Assert.True(symbol.IsName("BaseFont", "Symbol"));
        Assert.False(symbol.ContainsKey("Encoding"));
        Assert.Equal(95, Assert.IsType<PdfArray>(symbol.Get("Widths", document)).Count);
    }

    [Fact]
    public void DrawParagraph_Wraps_Words_Keeps_Newlines_And_Breaks_Long_Words()
    {
        const double maxWidth = 200;
        string paragraph = "Lorem ipsum dolor sit amet, consectetur adipiscing elit, sed do eiusmod tempor incididunt ut labore.\n\nSecond   paragraph\nSupercalifragilisticexpialidociousSupercalifragilisticexpialidocious end";
        List<string> lines = PdfPageBuilder.WrapText(paragraph, maxWidth, 12, PdfStandardFont.Helvetica);

        foreach (string line in lines)
        {
            Assert.True(PdfStandardFontMetrics.MeasureText(line, 12) <= maxWidth, $"'{line}' is too wide");
        }

        int blank = lines.IndexOf(string.Empty);
        Assert.True(blank > 1, "the first paragraph wraps onto several lines");
        Assert.Equal("Second paragraph", lines[blank + 1]);
        Assert.StartsWith("Supercalifragilistic", lines[blank + 2], StringComparison.Ordinal);
        Assert.True(lines.Count - (blank + 2) >= 2, "the long word is broken across lines");
        Assert.DoesNotContain(" ", lines[blank + 2], StringComparison.Ordinal);
        Assert.True(PdfStandardFontMetrics.MeasureText(lines[blank + 2], 12) > maxWidth - 12, "broken pieces fill the line");
        Assert.EndsWith(" end", lines[^1], StringComparison.Ordinal);
        Assert.Equal(
            "Supercalifragilisticexpialidocious".Length * 2,
            string.Concat(lines.Skip(blank + 2)).Replace(" end", string.Empty, StringComparison.Ordinal).Length);

        double bottom = 0;
        PdfDocument document = OpenStrict(new PdfDocumentBuilder()
            .AddPage(p => bottom = p.DrawParagraph(paragraph, 72, 720, maxWidth))
            .ToArray());
        Assert.Equal(720 - (lines.Count * 15), bottom, 9);

        string content = Content(document.Pages[0]);
        Assert.Contains("15 TL 72 708 Td", content, StringComparison.Ordinal);
        Assert.Equal(lines.Count - 1, Occurrences(content, @"T\*"));

        RasterImage image = RenderStrict(document.Pages[0]);
        Assert.Equal(0, Count(image, IsInk, Dpi, (72 + maxWidth + 2, 0, 612, 792)));
        Assert.True(Count(image, IsDark, Dpi, (72, bottom, 72 + maxWidth, 720)) > 1000);
    }

    [Fact]
    public void DrawText_Splits_Lines_And_Validates_Arguments()
    {
        PdfDocument document = OpenStrict(new PdfDocumentBuilder()
            .AddPage(p => p.DrawText("one\r\ntwo\nthree", 50, 700, 10))
            .ToArray());
        string content = Content(document.Pages[0]);
        Assert.Contains("12 TL 50 700 Td", content, StringComparison.Ordinal);
        Assert.Contains("(one) Tj\nT*\n(two) Tj\nT*\n(three) Tj", content, StringComparison.Ordinal);

        var builder = new PdfDocumentBuilder();
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddPage(p => p.DrawText("x", double.NaN, 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddPage(p => p.DrawText("x", 0, double.PositiveInfinity)));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddPage(p => p.DrawText("x", 0, 0, fontSize: 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddPage(p => p.DrawText("x", 0, 0, fontSize: -3)));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddPage(p => p.DrawParagraph("x", 0, 0, maxWidth: 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddPage(p => p.DrawParagraph("x", 0, 0, 100, lineHeightMultiplier: double.NaN)));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddPage(p => p.DrawLine(0, 0, 1, 1, lineWidth: -1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddPage(p => p.DrawRectangle(0, 0, double.NaN, 1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddPage(p => p.DrawImage(Pattern(2, 2, PixelFormat.Rgb24), 0, 0, 0, 10)));
        Assert.Throws<ArgumentNullException>(() => builder.AddPage(null!));
        Assert.Equal(0, builder.PageCount);

        PdfPageBuilder? escaped = null;
        builder.AddPage(p => escaped = p);
        Assert.Throws<InvalidOperationException>(() => escaped!.DrawText("late", 0, 0));
    }

    [Fact]
    public void Lines_And_Rectangles_Render_With_Fill_Stroke_And_Both()
    {
        PdfDocument document = OpenStrict(new PdfDocumentBuilder()
            .AddPage(p => p
                .DrawLine(50, 700, 550, 700, 4, Red)
                .DrawRectangle(50, 400, 100, 100, fillColor: Blue)
                .DrawRectangle(200, 400, 100, 100, strokeColor: Red, strokeWidth: 6)
                .DrawRectangle(350, 400, 100, 100, fillColor: Blue, strokeColor: Red, strokeWidth: 6)
                .DrawRectangle(50, 200, 100, 100))
            .ToArray());
        string content = Content(document.Pages[0]);
        Assert.Contains("4 w 1 0 0 RG\n50 700 m 550 700 l S", content, StringComparison.Ordinal);
        Assert.Contains("50 400 100 100 re f\n", content, StringComparison.Ordinal);
        Assert.Contains("200 400 100 100 re S\n", content, StringComparison.Ordinal);
        Assert.Contains("350 400 100 100 re B\n", content, StringComparison.Ordinal);
        Assert.Contains("50 200 100 100 re S\n", content, StringComparison.Ordinal);
        Assert.DoesNotContain(" gs", content, StringComparison.Ordinal); // everything opaque

        RasterImage image = RenderStrict(document.Pages[0]);
        Assert.True(IsRed(At(image, 300, 700, Dpi)));
        AssertNear(Blue, At(image, 100, 450, Dpi));
        AssertWhite(At(image, 250, 450, Dpi)); // stroke only: hollow
        Assert.True(IsRed(At(image, 200, 450, Dpi)));
        AssertNear(Blue, At(image, 400, 450, Dpi));
        Assert.True(IsRed(At(image, 350, 450, Dpi)));
        AssertBlack(At(image, 50, 250, Dpi)); // default: black outline
        AssertWhite(At(image, 100, 250, Dpi));
    }

    [Fact]
    public void DrawImage_Embeds_Rgba_With_SMask_And_Icc_Profile_Once()
    {
        byte[] profile = IccTestProfiles.Srgb();
        RasterImage rgba = Pattern(16, 16, PixelFormat.Rgba32);
        RasterImage tagged = Pattern(8, 8, PixelFormat.Rgb24).WithIccProfile(profile);
        var solid = new RasterImage(4, 4, PixelFormat.Rgb24);
        for (int y = 0; y < 4; y++)
        {
            for (int x = 0; x < 4; x++)
            {
                solid.SetPixel(x, y, Red);
            }
        }

        byte[] pdf = new PdfDocumentBuilder()
            .AddPage(p => p
                .DrawImage(rgba, 72, 72, 160, 160)
                .DrawImage(tagged, 300, 72, 80, 80)
                .DrawImage(solid, 100, 500, 200, 100))
            .AddPage(p => p.DrawImage(tagged, 0, 0, 50, 50, new PdfImageEncodingOptions { Compression = PdfImageCompression.Jpeg }))
            .AddImagePage(tagged)
            .ToArray();
        Assert.Equal(1, Occurrences(Encoding.Latin1.GetString(pdf), "/Alternate /DeviceRGB"));

        PdfDocument document = OpenStrict(pdf);
        PdfPage page = document.Pages[0];
        Assert.Contains("q 160 0 0 160 72 72 cm /Im1 Do Q", Content(page), StringComparison.Ordinal);

        IReadOnlyList<PdfImageXObject> images = page.GetImageXObjects();
        Assert.Equal(["Im1", "Im2", "Im3"], images.Select(i => i.Name).Order(StringComparer.Ordinal));
        PdfImageXObject im1 = images.Single(i => i.Name == "Im1");
        Assert.IsType<PdfStream>(im1.Stream.Dictionary.Get("SMask", document));
        AssertPixelsEqual(rgba, im1.ToRasterImage());

        PdfImageXObject im2 = images.Single(i => i.Name == "Im2");
        PdfArray colorSpace = Assert.IsType<PdfArray>(im2.ColorSpace);
        Assert.True(colorSpace.TryGetName(0, out PdfName family));
        Assert.Equal("ICCBased", family.Value);
        Assert.Equal(profile, im2.ToRasterImage().GetIccProfileBytes());

        PdfImageXObject jpeg = Assert.Single(document.Pages[1].GetImageXObjects());
        Assert.Equal("DCTDecode", jpeg.ImageCodecFilter);

        RasterImage rendered = RenderStrict(page);
        Assert.True(IsRed(At(rendered, 200, 550, Dpi)));
        AssertWhite(At(rendered, 50, 550, Dpi));
    }

    [Fact]
    public void Text_Image_Drawn_And_Jpeg_Pages_Mix_In_One_Document()
    {
        byte[] jpeg = Encode(new JpegCodec(), Document.FromRaster(Pattern(24, 16, PixelFormat.Rgb24)), new EncodeOptions { Quality = 90 });
        RasterImage gray = Pattern(10, 20, PixelFormat.Gray8, dpiX: 144, dpiY: 144);

        byte[] pdf = new PdfDocumentBuilder { Title = "Mixed — €" }
            .AddTextPage("Cover page")
            .AddImagePage(gray)
            .AddPage(p => p.DrawText("Drawn", 72, 720).DrawRectangle(72, 600, 100, 50, Red), PdfPageSize.Legal.Landscape())
            .AddJpegPage(jpeg)
            .AddTextPage("Back page", PdfPageSize.A5, font: PdfStandardFont.Courier)
            .ToArray();

        PdfDocument document = OpenStrict(pdf);
        Assert.Equal(5, document.PageCount);
        Assert.Equal((612.0, 792.0), (document.Pages[0].MediaBox.Width, document.Pages[0].MediaBox.Height));
        Assert.Equal((5.0, 10.0), (document.Pages[1].MediaBox.Width, document.Pages[1].MediaBox.Height));
        Assert.Equal((1008.0, 612.0), (document.Pages[2].MediaBox.Width, document.Pages[2].MediaBox.Height));
        Assert.Equal((24.0, 16.0), (document.Pages[3].MediaBox.Width, document.Pages[3].MediaBox.Height));
        Assert.Equal(419.53, document.Pages[4].MediaBox.Width, 6);

        // Image pages keep their exact historical layout.
        Assert.Equal("q 5 0 0 10 0 0 cm /Im0 Do Q\n", Content(document.Pages[1]));
        AssertPixelsEqual(gray, Assert.Single(document.Pages[1].GetImageXObjects()).ToRasterImage());
        Assert.Equal("DCTDecode", Assert.Single(document.Pages[3].GetImageXObjects()).ImageCodecFilter);

        // Helvetica is shared by pages 1 and 3; Courier is used once.
        string raw = Encoding.Latin1.GetString(pdf);
        Assert.Equal(1, Occurrences(raw, @"/BaseFont /Helvetica(?![-\w])"));
        Assert.Equal(1, Occurrences(raw, @"/BaseFont /Courier(?![-\w])"));

        foreach (PdfPage page in document.Pages)
        {
            Assert.True(Count(RenderStrict(page), IsInk, Dpi) > 0, $"page {page.Index + 1} is blank");
        }
    }

    // ---- Page sizes --------------------------------------------------------------------------------------------

    [Fact]
    public void Page_Size_Presets_And_Helpers()
    {
        Assert.Equal((612.0, 792.0), (PdfPageSize.Letter.Width, PdfPageSize.Letter.Height));
        Assert.Equal((595.28, 841.89), (PdfPageSize.A4.WidthPoints, PdfPageSize.A4.HeightPoints));
        Assert.Equal((612.0, 1008.0), (PdfPageSize.Legal.Width, PdfPageSize.Legal.Height));
        Assert.Equal((419.53, 595.28), (PdfPageSize.A5.Width, PdfPageSize.A5.Height));
        Assert.Equal((792.0, 1224.0), (PdfPageSize.Tabloid.Width, PdfPageSize.Tabloid.Height));

        Assert.Equal(PdfPageSize.Letter, PdfPageSize.FromInches(8.5, 11));
        PdfPageSize a4 = PdfPageSize.FromMillimeters(210, 297);
        Assert.Equal(595.28, a4.Width, 2);
        Assert.Equal(841.89, a4.Height, 2);

        PdfPageSize landscape = PdfPageSize.Letter.Landscape();
        Assert.Equal((792.0, 612.0), (landscape.Width, landscape.Height));
        Assert.True(landscape.IsLandscape);
        Assert.Equal(landscape, landscape.Landscape());
        Assert.Equal(PdfPageSize.Letter, landscape.Portrait());
        Assert.Equal(PdfPageSize.Letter, PdfPageSize.Letter.Portrait());
        var square = new PdfPageSize(100, 100);
        Assert.Equal(square, square.Landscape());
        Assert.Equal(square, square.Portrait());
        Assert.Equal("612 x 792 pt", PdfPageSize.Letter.ToString());

        PdfPage page = OpenStrict(new PdfDocumentBuilder().AddPage(_ => { }, PdfPageSize.FromInches(4, 6).Landscape()).ToArray()).Pages[0];
        Assert.Equal((432.0, 288.0), (page.MediaBox.Width, page.MediaBox.Height));
    }

    [Theory]
    [InlineData(double.NaN, 100)]
    [InlineData(100, double.NaN)]
    [InlineData(double.PositiveInfinity, 100)]
    [InlineData(100, double.NegativeInfinity)]
    [InlineData(0, 100)]
    [InlineData(100, -1)]
    [InlineData(1e-8, 100)]
    [InlineData(100, 0.0009)]
    public void Page_Size_Rejects_Invalid_Dimensions(double width, double height)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PdfPageSize(width, height));
        Assert.Throws<ArgumentOutOfRangeException>(() => PdfPageSize.FromInches(width, height));
        Assert.Throws<ArgumentOutOfRangeException>(() => PdfPageSize.FromMillimeters(width, height));
    }

    [Fact]
    public void Default_Page_Size_Struct_Is_Rejected()
    {
        Assert.Throws<ArgumentException>(() => new PdfDocumentBuilder().AddPage(_ => { }, default(PdfPageSize)));
    }

    // ---- Fonts, encoding and escaping --------------------------------------------------------------------------

    [Fact]
    public void Standard_Fonts_Have_Exact_Base_Names_And_Metrics()
    {
        Assert.Equal(14, Enum.GetValues<PdfStandardFont>().Length);
        Assert.Equal("Helvetica", PdfStandardFontMetrics.GetBaseFontName(PdfStandardFont.Helvetica));
        Assert.Equal("Helvetica-BoldOblique", PdfStandardFontMetrics.GetBaseFontName(PdfStandardFont.HelveticaBoldOblique));
        Assert.Equal("Times-Roman", PdfStandardFontMetrics.GetBaseFontName(PdfStandardFont.TimesRoman));
        Assert.Equal("Times-BoldItalic", PdfStandardFontMetrics.GetBaseFontName(PdfStandardFont.TimesBoldItalic));
        Assert.Equal("Courier-Oblique", PdfStandardFontMetrics.GetBaseFontName(PdfStandardFont.CourierOblique));
        Assert.Equal("ZapfDingbats", PdfStandardFontMetrics.GetBaseFontName(PdfStandardFont.ZapfDingbats));
        Assert.Throws<ArgumentOutOfRangeException>(() => PdfStandardFontMetrics.GetBaseFontName((PdfStandardFont)42));

        // Adobe AFM widths.
        Assert.Equal(278, PdfStandardFontMetrics.GetCharWidth(PdfStandardFont.Helvetica, ' '));
        Assert.Equal(667, PdfStandardFontMetrics.GetCharWidth(PdfStandardFont.Helvetica, 'A'));
        Assert.Equal(191, PdfStandardFontMetrics.GetCharWidth(PdfStandardFont.Helvetica, '\''));
        Assert.Equal(556, PdfStandardFontMetrics.GetCharWidth(PdfStandardFont.Helvetica, '€'));
        Assert.Equal(1000, PdfStandardFontMetrics.GetCharWidth(PdfStandardFont.Helvetica, '—'));
        Assert.Equal(737, PdfStandardFontMetrics.GetCharWidth(PdfStandardFont.Helvetica, '©'));
        Assert.Equal(556, PdfStandardFontMetrics.GetCharWidth(PdfStandardFont.Helvetica, 'é'));
        Assert.Equal(722, PdfStandardFontMetrics.GetCharWidth(PdfStandardFont.HelveticaBold, 'A'));
        Assert.Equal(611, PdfStandardFontMetrics.GetCharWidth(PdfStandardFont.HelveticaBoldOblique, 'n'));
        Assert.Equal(250, PdfStandardFontMetrics.GetCharWidth(PdfStandardFont.TimesRoman, ' '));
        Assert.Equal(889, PdfStandardFontMetrics.GetCharWidth(PdfStandardFont.TimesRoman, 'Æ'));
        Assert.Equal(1000, PdfStandardFontMetrics.GetCharWidth(PdfStandardFont.TimesBold, 'W'));
        Assert.Equal(611, PdfStandardFontMetrics.GetCharWidth(PdfStandardFont.TimesItalic, 'A'));
        Assert.Equal(667, PdfStandardFontMetrics.GetCharWidth(PdfStandardFont.TimesBoldItalic, 'A'));
        Assert.Equal(713, PdfStandardFontMetrics.GetCharWidth(PdfStandardFont.Symbol, '"'));
        Assert.Equal(974, PdfStandardFontMetrics.GetCharWidth(PdfStandardFont.ZapfDingbats, '!'));

        foreach (PdfStandardFont courier in new[] { PdfStandardFont.Courier, PdfStandardFont.CourierBold, PdfStandardFont.CourierOblique, PdfStandardFont.CourierBoldOblique })
        {
            Assert.Equal(72, PdfStandardFontMetrics.MeasureText("Hello, Wörld", 10, courier), 9);
        }

        Assert.Equal((722 + 556 + 222 + 222 + 556) * 12 / 1000.0, PdfStandardFontMetrics.MeasureText("Hello", 12), 9);
        Assert.Equal(0, PdfStandardFontMetrics.MeasureText(string.Empty, 12));
        Assert.Throws<ArgumentOutOfRangeException>(() => PdfStandardFontMetrics.MeasureText("x", 0));
        Assert.Equal(PdfStandardFontMetrics.MeasureText("Hi", 9), PdfPageBuilder.MeasureText("Hi", 9));

        // Every text font has a positive width for every encodable WinAnsi code, so measuring never depends on the OS.
        foreach (PdfStandardFont font in Enum.GetValues<PdfStandardFont>().Where(PdfStandardFontMetrics.UsesWinAnsiEncoding))
        {
            for (int c = 0x20; c <= 0xFF; c++)
            {
                if (c is not (0x7F or >= 0x80 and < 0xA0))
                {
                    Assert.True(PdfStandardFontMetrics.GetCharWidth(font, (char)c) > 0, $"{font} U+{c:X4}");
                }
            }
        }
    }

    [Fact]
    public void WinAnsi_Encoding_Covers_Typography_And_Replaces_Unrepresentable_Characters()
    {
        byte[] encoded = PdfStandardFontMetrics.Encode(PdfStandardFont.Helvetica, "Café — 100€ © 2026 (test)\\path “q” ‘s’ • … ™ Œœ Ÿ ž");
        Assert.Equal(
            "Café \u0097 100\u0080 © 2026 (test)\\path \u0093q\u0094 \u0091s\u0092 \u0095 \u0085 \u0099 \u008C\u009C \u009F \u009E",
            Encoding.Latin1.GetString(encoded));

        Assert.Equal("a?b?c?", Encoding.Latin1.GetString(PdfStandardFontMetrics.Encode(PdfStandardFont.Helvetica, "a😀b中cΔ")));
        Assert.Equal("a b", Encoding.Latin1.GetString(PdfStandardFontMetrics.Encode(PdfStandardFont.TimesRoman, "a\tb\u0001\n")));
        Assert.Equal("ab?", Encoding.Latin1.GetString(PdfStandardFontMetrics.Encode(PdfStandardFont.Symbol, "abé")));
        Assert.Equal("?", Encoding.Latin1.GetString(PdfStandardFontMetrics.Encode(PdfStandardFont.Helvetica, "\uD83D"))); // lone surrogate
        Assert.True(PdfStandardFontMetrics.UsesWinAnsiEncoding(PdfStandardFont.CourierBoldOblique));
        Assert.False(PdfStandardFontMetrics.UsesWinAnsiEncoding(PdfStandardFont.ZapfDingbats));
    }

    [Fact]
    public void Special_Characters_Are_Escaped_And_Unicode_Never_Crashes()
    {
        const string text = "Café — 100€ © 2026 (test)\\path";
        byte[] pdf = new PdfDocumentBuilder()
            .AddTextPage(text)
            .AddPage(p => p.DrawText("Emoji 😀 and 中文 (ok)", 72, 700).DrawParagraph("👍🏽 🎉🎉🎉 \u0000 ‮ rtl", 72, 600, 100))
            .ToArray();

        PdfDocument document = OpenStrict(pdf);
        string content = Content(document.Pages[0]);
        Assert.Contains(@"(Caf\351 \227 100\200 \251 2026 \(test\)\\path) Tj", content, StringComparison.Ordinal);
        Assert.Contains(@"(Emoji ? and ?? \(ok\)) Tj", Content(document.Pages[1]), StringComparison.Ordinal);

        byte[] raw = [(byte)'a', (byte)'(', (byte)'b', (byte)')', (byte)'c', (byte)'\\', (byte)'d', (byte)'\n', (byte)'\r', (byte)'\t', 1, 0xFF];
        Assert.Equal(@"(a\(b\)c\\d\n\r\t\001\377)", PdfPageBuilder.LiteralString(raw));

        RasterImage image = RenderStrict(document.Pages[0]);
        Assert.True(Count(image, IsDark, Dpi, (72, 700, 400, 722)) > 300);
    }

    // ---- Review fixes: font descriptors, atomic drawing, widths, minimum sizes, pagination ---------------------

    [Fact]
    public void Every_Standard_Font_Has_A_Complete_Type1_Dictionary_With_A_Shared_FontDescriptor()
    {
        PdfStandardFont[] all = Enum.GetValues<PdfStandardFont>();
        void Draw(PdfPageBuilder page)
        {
            double y = page.Height - 40;
            foreach (PdfStandardFont font in all)
            {
                page.DrawText("Abc", 40, y, 10, font);
                y -= 14;
            }
        }

        byte[] pdf = new PdfDocumentBuilder().AddPage(Draw).AddPage(Draw).ToArray();
        string raw = Encoding.Latin1.GetString(pdf);
        Assert.Equal(14, Occurrences(raw, @"/Type /Font(?!\w)"));
        Assert.Equal(14, Occurrences(raw, "/Type /FontDescriptor")); // once per font per document, not per page

        PdfDocument document = OpenStrict(pdf);
        PdfDictionary fonts = Assert.IsType<PdfDictionary>(document.Pages[0].Resources.Get("Font", document));
        PdfDictionary fonts2 = Assert.IsType<PdfDictionary>(document.Pages[1].Resources.Get("Font", document));
        foreach (PdfStandardFont font in all)
        {
            string resource = PdfPageBuilder.FontResourceName(font);
            string baseFont = PdfStandardFontMetrics.GetBaseFontName(font);
            bool winAnsi = PdfStandardFontMetrics.UsesWinAnsiEncoding(font);
            Assert.Equal(fonts.Get(resource), fonts2.Get(resource));

            // ISO 32000-1 Table 111.
            PdfDictionary dict = Assert.IsType<PdfDictionary>(fonts.Get(resource, document));
            Assert.True(dict.IsName("Type", "Font"));
            Assert.True(dict.IsName("Subtype", "Type1"));
            Assert.True(dict.IsName("BaseFont", baseFont));
            Assert.Equal(winAnsi, dict.IsName("Encoding", "WinAnsiEncoding"));
            Assert.True(dict.TryGetInt("FirstChar", out int first));
            Assert.True(dict.TryGetInt("LastChar", out int last));
            Assert.Equal((32, winAnsi ? 255 : 126), (first, last));
            PdfArray widths = Assert.IsType<PdfArray>(dict.Get("Widths", document));
            Assert.Equal(last - first + 1, widths.Count);
            Assert.True(widths.TryGetNumber('A' - 32, out double widthA));
            Assert.Equal(PdfStandardFontMetrics.GetCharWidth(font, 'A'), widthA);

            // The descriptor is an indirect object (ISO 32000-1 Table 122).
            Assert.IsType<PdfIndirectReference>(dict.Get("FontDescriptor"));
            PdfDictionary descriptor = Assert.IsType<PdfDictionary>(dict.Get("FontDescriptor", document));
            Assert.True(descriptor.IsName("Type", "FontDescriptor"));
            Assert.True(descriptor.IsName("FontName", baseFont));
            Assert.True(descriptor.TryGetInt("Flags", out int flags));
            Assert.Equal(winAnsi ? 32 : 4, flags & (32 | 4)); // Nonsymbolic for text fonts, Symbolic otherwise
            PdfArray bbox = Assert.IsType<PdfArray>(descriptor.Get("FontBBox", document));
            Assert.Equal(4, bbox.Count);
            Assert.True(bbox.TryGetNumber(1, out double lly) && lly < 0);
            Assert.True(bbox.TryGetNumber(3, out double ury) && ury > 0);
            Assert.True(descriptor.TryGetNumber("ItalicAngle", out double italicAngle));
            Assert.True(descriptor.TryGetNumber("Ascent", out double ascent) && ascent > 0);
            Assert.True(descriptor.TryGetNumber("Descent", out double descent) && descent < 0);
            Assert.True(descriptor.TryGetNumber("CapHeight", out double capHeight) && capHeight > 0);
            Assert.True(descriptor.TryGetNumber("StemV", out double stemV) && stemV > 0);
            Assert.Equal((flags & 64) != 0, italicAngle < 0);
        }

        PdfDictionary helvetica = Assert.IsType<PdfDictionary>(Assert.IsType<PdfDictionary>(fonts.Get("F1", document)).Get("FontDescriptor", document));
        Assert.Contains("/FontName /Helvetica /Flags 32 /FontBBox [-166 -225 1000 931] /ItalicAngle 0 /Ascent 718 /Descent -207 /CapHeight 718 /StemV 88", raw, StringComparison.Ordinal);
        Assert.True(helvetica.TryGetInt("StemV", out int helveticaStem) && helveticaStem == 88);
        Assert.Contains("/FontName /Times-Italic /Flags 98 /FontBBox [-169 -217 1010 883] /ItalicAngle -15.5", raw, StringComparison.Ordinal);
        Assert.Contains("/FontName /Courier /Flags 35 ", raw, StringComparison.Ordinal);
        Assert.Contains("/FontName /ZapfDingbats /Flags 4 ", raw, StringComparison.Ordinal);

        foreach (PdfPage page in document.Pages)
        {
            RenderStrict(page);
        }
    }

    [Fact]
    public void Failed_AddPage_Callback_Adds_No_Page_And_Closes_The_Page_Builder()
    {
        var builder = new PdfDocumentBuilder();
        PdfPageBuilder? captured = null;
        Assert.Throws<FormatException>(() => builder.AddPage(p =>
        {
            captured = p;
            p.DrawText("half drawn", 72, 700);
            throw new FormatException("boom");
        }));

        Assert.Equal(0, builder.PageCount);
        Assert.NotNull(captured);
        Assert.Throws<InvalidOperationException>(() => captured.DrawLine(0, 0, 1, 1));
        Assert.Throws<InvalidOperationException>(() => captured.DrawText("late", 0, 0));

        // The builder still works afterwards.
        Assert.Single(OpenStrict(builder.AddTextPage("after").ToArray()).Pages);
    }

    [Fact]
    public void Rejected_Drawing_Calls_Leave_The_Content_Stream_Balanced_And_Resources_Unchanged()
    {
        byte[] pdf = new PdfDocumentBuilder()
            .AddPage(p =>
            {
                p.DrawText("ok", 72, 700);

                // Each of these used to fail half-way, after "q", a font or an /ExtGState had been added.
                Assert.Throws<ArgumentOutOfRangeException>(() => p.DrawParagraph("x", 72, 600, 100, color: HalfRed, lineHeightMultiplier: 1e-6));
                Assert.Throws<ArgumentOutOfRangeException>(() => p.DrawParagraph("x", 72, 600, 100, fontSize: 1e300, font: PdfStandardFont.Courier, lineHeightMultiplier: 1e10));
                Assert.Throws<ArgumentOutOfRangeException>(() => p.DrawParagraph("x", 72, -1.7e308, 100, fontSize: 1e308, font: PdfStandardFont.TimesRoman));
                Assert.Throws<ArgumentOutOfRangeException>(() => p.DrawText("x", 72, 600, fontSize: 1.7e308, font: PdfStandardFont.Symbol, color: HalfRed));
                Assert.Throws<ArgumentOutOfRangeException>(() => p.DrawText("x", double.MaxValue, 600, color: HalfRed));
                Assert.Throws<ArgumentOutOfRangeException>(() => p.DrawLine(0, 0, double.MaxValue, 0, color: new RgbaColor(0, 0, 0, 10)));
                Assert.Throws<ArgumentOutOfRangeException>(() => p.DrawRectangle(double.MaxValue, 0, 1, 1, fillColor: HalfRed));
                Assert.Throws<ArgumentOutOfRangeException>(() => p.DrawImage(Pattern(2, 2, PixelFormat.Rgb24), double.MaxValue, 0, 10, 10));

                p.DrawLine(72, 650, 200, 650);
            })
            .ToArray();

        PdfDocument document = OpenStrict(pdf);
        PdfPage page = document.Pages[0];
        string content = Content(page);
        Assert.Equal(2, Occurrences(content, "(?m)^q$"));
        Assert.Equal(2, Occurrences(content, "(?m)^Q$"));
        Assert.Equal(1, Occurrences(content, "(?m)^BT "));
        Assert.Equal(1, Occurrences(content, "(?m)^ET$"));
        Assert.DoesNotContain(" gs", content, StringComparison.Ordinal);
        Assert.DoesNotContain(" Do", content, StringComparison.Ordinal);

        PdfDictionary fonts = Assert.IsType<PdfDictionary>(page.Resources.Get("Font", document));
        Assert.Equal(new[] { "F1" }, fonts.Keys);
        Assert.False(page.Resources.ContainsKey("ExtGState"));
        Assert.False(page.Resources.ContainsKey("XObject"));
        RenderStrict(page);
    }

    [Fact]
    public void Helvetica_Accented_I_And_Unused_WinAnsi_Codes_Have_Afm_Widths()
    {
        foreach (PdfStandardFont font in new[] { PdfStandardFont.Helvetica, PdfStandardFont.HelveticaOblique })
        {
            Assert.Equal(222, PdfStandardFontMetrics.GetCharWidth(font, 'i'));
            foreach (char c in "ìíîï")
            {
                Assert.Equal(278, PdfStandardFontMetrics.GetCharWidth(font, c));
            }

            Assert.Equal(278, PdfStandardFontMetrics.GetCharWidth(font, 'Ì'));
        }

        Assert.Equal(278, PdfStandardFontMetrics.GetCharWidth(PdfStandardFont.HelveticaBold, 'ì'));
        Assert.Equal(278, PdfStandardFontMetrics.GetCharWidth(PdfStandardFont.TimesRoman, 'ï'));
        Assert.Equal(
            (556 + 278 + 278 + 278 + 278) * 10 / 1000.0,
            PdfStandardFontMetrics.MeasureText("aìíîï", 10, PdfStandardFont.Helvetica),
            9);

        // ISO 32000-1 Annex D: the five unused codes display as bullets, so their /Widths match the bullet's.
        byte[] unused = [0x81, 0x8D, 0x8F, 0x90, 0x9D];
        foreach (PdfStandardFont font in Enum.GetValues<PdfStandardFont>().Where(PdfStandardFontMetrics.UsesWinAnsiEncoding))
        {
            ReadOnlySpan<short> table = PdfStandardFontMetrics.WidthTable(font);
            short bullet = table[0x95 - PdfStandardFontMetrics.FirstCode];
            Assert.True(bullet > 0);
            foreach (byte code in unused)
            {
                Assert.Equal(bullet, table[code - PdfStandardFontMetrics.FirstCode]);
            }

            Assert.Equal(new byte[] { 0x95 }, PdfStandardFontMetrics.Encode(font, "•"));
            Assert.Equal(bullet, PdfStandardFontMetrics.GetCharWidth(font, '•'));
        }

        Assert.Equal(350, PdfStandardFontMetrics.WidthTable(PdfStandardFont.Helvetica)[0x81 - 32]);
        Assert.Equal(600, PdfStandardFontMetrics.WidthTable(PdfStandardFont.Courier)[0x9D - 32]);

        PdfDocument document = OpenStrict(new PdfDocumentBuilder().AddTextPage("ìíîï").ToArray());
        PdfDictionary fonts = Assert.IsType<PdfDictionary>(document.Pages[0].Resources.Get("Font", document));
        PdfArray widths = Assert.IsType<PdfArray>(Assert.IsType<PdfDictionary>(fonts.Get("F1", document)).Get("Widths", document));
        Assert.True(widths.TryGetNumber(0xEC - 32, out double igrave));
        Assert.True(widths.TryGetNumber(0x8F - 32, out double reserved));
        Assert.Equal((278, 350), (igrave, reserved));
    }

    [Fact]
    public void Sizes_Too_Small_To_Be_Written_Are_Rejected_Eagerly()
    {
        const double tiny = 1e-8;
        Assert.Throws<ArgumentOutOfRangeException>(() => new PdfPageSize(tiny, 100));
        Assert.Throws<ArgumentOutOfRangeException>(() => PdfPageSize.FromInches(tiny, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => PdfPageSize.FromMillimeters(1, tiny));
        Assert.Throws<ArgumentOutOfRangeException>(() => PdfStandardFontMetrics.MeasureText("x", tiny));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PdfDocumentBuilder().AddTextPage("x", fontSize: tiny));

        var builder = new PdfDocumentBuilder();
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddPage(p => p.DrawText("x", 0, 0, fontSize: tiny)));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddPage(p => p.DrawParagraph("x", 0, 500, 100, fontSize: tiny)));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddPage(p => p.DrawParagraph("x", 0, 500, maxWidth: tiny)));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddPage(p => p.DrawImage(Pattern(2, 2, PixelFormat.Rgb24), 0, 0, tiny, 10)));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddPage(p => p.DrawImage(Pattern(2, 2, PixelFormat.Rgb24), 0, 0, 10, tiny)));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddPage(p => p.DrawLine(0, 0, 1, 1, lineWidth: tiny)));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddPage(p => p.DrawRectangle(0, 0, 10, 10, strokeWidth: tiny)));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddPage(p => p.DrawRectangle(0, 0, tiny, 10)));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddPage(p => p.DrawRectangle(0, 0, 10, tiny)));
        Assert.Equal(0, builder.PageCount);

        // An invalid page size is rejected before the callback runs.
        bool called = false;
        Assert.Throws<ArgumentException>(() => builder.AddPage(_ => called = true, default(PdfPageSize)));
        Assert.False(called);

        // Exactly the minimum, and 0 where 0 is meaningful, are accepted and written as non-zero / zero numbers.
        const double min = PdfPageSize.MinimumDimension;
        byte[] pdf = builder
            .AddPage(
                p => p.DrawText("x", 0, 0, fontSize: min)
                    .DrawLine(0, 0, 1, 1, lineWidth: 0)
                    .DrawLine(0, 0, 1, 1, lineWidth: min)
                    .DrawRectangle(0, 0, 0, 0, strokeWidth: 0)
                    .DrawImage(Pattern(2, 2, PixelFormat.Rgb24), 0, 0, min, min),
                new PdfPageSize(min, min))
            .ToArray();
        PdfDocument document = OpenStrict(pdf);
        Assert.Equal(min, document.Pages[0].MediaBox.Width, 9);
        string content = Content(document.Pages[0]);
        Assert.Contains("/F1 0.001 Tf", content, StringComparison.Ordinal);
        Assert.Contains("q 0.001 0 0 0.001 0 0 cm /Im1 Do Q", content, StringComparison.Ordinal);
    }

    [Fact]
    public void AddTextPage_Rejects_Pages_That_Cannot_Fit_One_Line()
    {
        var builder = new PdfDocumentBuilder();

        // 30 pt or 32 pt high with 10 pt margins leaves 10–12 pt: not enough for a 12 pt Helvetica line including descenders (~14.48 pt).
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddTextPage("x", new PdfPageSize(100, 30), fontSize: 12, margin: 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddTextPage("gyp", new PdfPageSize(100, 32), fontSize: 12, margin: 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddTextPage("x", new PdfPageSize(600, 100), fontSize: 60, margin: 25));
        Assert.Equal(0, builder.PageCount);

        // 35 pt high with 10 pt margins leaves 15 pt: fits one 12 pt Helvetica line (including descenders), not two.
        builder.AddTextPage("one\ntwo", new PdfPageSize(100, 35), fontSize: 12, margin: 10);
        Assert.Equal(2, builder.PageCount);
        PdfDocument document = OpenStrict(builder.ToArray());
        Assert.Contains("10 13 Td", Content(document.Pages[0]), StringComparison.Ordinal);
        Assert.Contains("(two) Tj", Content(document.Pages[1]), StringComparison.Ordinal);
    }

    [Fact]
    public void AddTextPage_Page_Capacity_Beyond_Int_Range_Does_Not_Overflow()
    {
        // (1e7 - 144 - 0.001) / 0.00125 + 1 ≈ 8e9 lines per page: more than int.MaxValue.
        var builder = new PdfDocumentBuilder().AddTextPage("a\nb\nc", new PdfPageSize(612, 1e7), fontSize: PdfPageSize.MinimumDimension);
        Assert.Equal(1, builder.PageCount);

        string content = Content(OpenStrict(builder.ToArray()).Pages[0]);
        Assert.Equal(3, Occurrences(content, @"\) Tj"));
        Assert.Equal(2, Occurrences(content, @"T\*"));
    }

    [Fact]
    public void GetCharWidth_Matches_Encode_For_Tabs_And_Control_Characters()
    {
        foreach (PdfStandardFont font in Enum.GetValues<PdfStandardFont>())
        {
            Assert.Equal(PdfStandardFontMetrics.GetCharWidth(font, ' '), PdfStandardFontMetrics.GetCharWidth(font, '\t'));
            foreach (char control in "\n\r\0\u0001\u001F\u007F\u0080\u0085\u009F")
            {
                Assert.Equal(0, PdfStandardFontMetrics.GetCharWidth(font, control));
                Assert.Empty(PdfStandardFontMetrics.Encode(font, control.ToString()));
            }

            const string text = "a\tb\r\nc\u0001d";
            double summed = text.Sum(c => PdfStandardFontMetrics.GetCharWidth(font, c)) * 10 / 1000.0;
            Assert.Equal(PdfStandardFontMetrics.MeasureText(text, 10, font), summed, 9);
        }
    }

    [Theory]
    [InlineData("de-DE")]
    [InlineData("fr-FR")]
    public void Output_Is_Locale_Independent(string cultureName)
    {
        static byte[] Build() => new PdfDocumentBuilder { Title = "Locale 1.5" }
            .AddTextPage("Decimal 1.5", PdfPageSize.A4, fontSize: 10.5, margin: 36.25)
            .AddPage(
                p =>
                {
                    p.DrawText("x", 72.125, 700.5, 11.75, color: new RgbaColor(51, 102, 153, 200))
                        .DrawLine(0.5, 0.25, 100.75, 200.125, 0.75)
                        .DrawRectangle(10.5, 20.5, 30.25, 40.75, HalfRed, Blue, 1.5)
                        .DrawImage(Pattern(3, 3, PixelFormat.Rgba32), 1.5, 2.5, 3.5, 4.5);
                    p.DrawParagraph("Wrapped paragraph text", 72.5, 600.75, 90.5, 9.5, lineHeightMultiplier: 1.5);
                },
                PdfPageSize.FromMillimeters(100.5, 150.25))
            .ToArray();

        byte[] invariant;
        byte[] localized;
        CultureInfo previous = CultureInfo.CurrentCulture;
        CultureInfo previousUi = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            invariant = Build();
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultureName);
            Assert.Equal(",", CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator);
            localized = Build();
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
            CultureInfo.CurrentUICulture = previousUi;
        }

        Assert.Equal(invariant, localized);

        PdfDocument document = OpenStrict(localized);
        string drawn = Content(document.Pages[1]);
        Assert.Contains("72.125 700.5 Td", drawn, StringComparison.Ordinal);
        Assert.Contains("0.2 0.4 0.6 rg", drawn, StringComparison.Ordinal);
        Assert.Contains("10.5 20.5 30.25 40.75 re B", drawn, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"\d,\d", drawn);
        Assert.Contains("/F1 10.5 Tf", Content(document.Pages[0]), StringComparison.Ordinal);
        Assert.Equal(284.88189, document.Pages[1].MediaBox.Width, 4);
        Assert.Contains("/ca 0.7843", Encoding.Latin1.GetString(localized), StringComparison.Ordinal);
        foreach (PdfPage page in document.Pages)
        {
            RenderStrict(page);
        }
    }
}
