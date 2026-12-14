using System.Text;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Pdf.Filters;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;
using DocuNet.Pdf.Writing;
using Xunit;

namespace DocuNet.Pdf.Tests;

/// <summary>Regression tests for the v0.1.0 mutation-fuzzing audit findings.</summary>
public sealed class FuzzAuditRegressionTests
{
    /// <summary>
    /// A zlib header with FDICT set (0x78 0xBB: valid FCHECK) and a DICTID: inflate returns Z_NEED_DICT, which .NET
    /// surfaces as System.IO.Compression.ZLibException (an IOException), not InvalidDataException.
    /// </summary>
    private static readonly byte[] PresetDictionaryZlib = [0x78, 0xBB, 0x00, 0x00, 0x00, 0x01, 0x63, 0x00, 0x00, 0x00, 0x01, 0x00, 0x01];

    private const string Page = "/Type /Page /Parent 2 0 R /MediaBox [0 0 100 100]";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FlateDecode_Reports_A_Preset_Dictionary_Stream_As_PdfFilterException(bool strict)
    {
        Assert.Throws<PdfFilterException>(() => FlateDecodeFilter.Inflate(PresetDictionaryZlib, new PdfFilterContext(1 << 20, strict)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Rendering_Preset_Dictionary_Content_Uses_Documented_Exceptions(bool lenient)
    {
        using PdfDocument doc = PdfDocument.Open(
            Pdf(
                "<< /Type /Catalog /Pages 2 0 R >>",
                "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
                $"<< {Page} /Contents 4 0 R >>",
                Stream("/Filter /FlateDecode", PresetDictionaryZlib)),
            new PdfOpenOptions { Lenient = lenient });

        if (lenient)
        {
            // Lenient rendering skips the undecodable content stream, with a warning, like any other corrupt Flate data.
            PdfRenderResult result = doc.Pages[0].RenderWithDiagnostics(new PdfRenderOptions { Dpi = 36 });
            Assert.NotEmpty(result.Warnings);
        }
        else
        {
            Assert.Throws<ImageCodecException>(() => doc.Pages[0].Render(36));
        }

        Assert.Throws<PdfFilterException>(() => doc.Pages[0].GetDecodedContentBytes());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Preset_Dictionary_Images_Are_Reported_With_Documented_Exceptions(bool lenient)
    {
        using PdfDocument doc = PdfDocument.Open(
            Pdf(
                "<< /Type /Catalog /Pages 2 0 R >>",
                "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
                $"<< {Page} /Contents 4 0 R /Resources << /XObject << /Im0 5 0 R >> >> >>",
                Stream("", Encoding.Latin1.GetBytes("q 50 0 0 50 0 0 cm /Im0 Do Q")),
                Stream("/Type /XObject /Subtype /Image /Width 1 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 8 /Filter /FlateDecode", PresetDictionaryZlib)),
            new PdfOpenOptions { Lenient = lenient });

        Exception? render = Record.Exception(() => doc.Pages[0].Render(36));
        Assert.True(render is null or ImageCodecException, render?.ToString());
        Assert.Throws<PdfParseException>(() => doc.Pages[0].ExtractImages());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_Preset_Dictionary_Xref_Stream_Does_Not_Leak_An_IOException(bool lenient)
    {
        var file = new MemoryStream();
        void W(string s) => file.Write(Encoding.Latin1.GetBytes(s));
        W("%PDF-1.5\n1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        W("2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n");
        W($"3 0 obj\n<< {Page} >>\nendobj\n");
        long xref = file.Position;
        W($"4 0 obj\n<< /Type /XRef /Size 5 /W [1 2 1] /Root 1 0 R /Filter /FlateDecode /Length {PresetDictionaryZlib.Length} >>\nstream\n");
        file.Write(PresetDictionaryZlib);
        W($"\nendstream\nendobj\nstartxref\n{xref}\n%%EOF\n");

        Exception? open = Record.Exception(() => PdfDocument.Open(file.ToArray(), new PdfOpenOptions { Lenient = lenient }).Dispose());
        Assert.True(open is null or PdfParseException, open?.ToString());

        Exception? merge = Record.Exception(() => PdfMerger.Merge([new MemoryStream(file.ToArray())], new MemoryStream()));
        Assert.True(merge is null or PdfParseException, merge?.ToString());
    }

    [Theory]
    [InlineData("/Filter 5")]
    [InlineData("/Filter [8]")]
    public void A_Malformed_Image_Filter_Is_A_PdfParseException(string filter)
    {
        using PdfDocument doc = PdfDocument.Open(Pdf(
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            $"<< {Page} /Contents 4 0 R /Resources << /XObject << /Im0 5 0 R >> >> >>",
            Stream("", Encoding.Latin1.GetBytes("q 50 0 0 50 0 0 cm /Im0 Do Q")),
            Stream($"/Type /XObject /Subtype /Image /Width 1 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 8 {filter}", [0x80])));

        Assert.Throws<PdfParseException>(() => doc.Pages[0].GetImageXObjects());
        Assert.Throws<PdfParseException>(() => doc.Pages[0].ExtractImages());
    }

    [Fact]
    public void The_Lexer_Rejects_The_Hash00_Name_Escape()
    {
        // NUL is forbidden in names (§7.3.5). Keeping "#00" literally would decode /A#00B to the same key as the
        // valid /A#2300B, letting a malformed key overwrite a valid dictionary entry.
        Assert.Throws<PdfParseException>(() => new PdfLexer(Encoding.Latin1.GetBytes("/A#00B")).NextToken());
        Assert.Equal("A#00B", PdfName.DecodeValue(new PdfLexer(Encoding.Latin1.GetBytes("/A#2300B")).NextToken().Bytes));
    }

    [Fact]
    public void An_Object_With_A_Hash00_Name_Is_Unparsable_Not_A_Colliding_Key()
    {
        // Before the fix /A#00B decoded to "A#00B", overwriting the valid /A#2300B entry before it with 1. Now the
        // object fails to parse, so (like any other unparsable object) it resolves to null in both modes.
        byte[] pdf = Pdf(
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            $"<< {Page} /Contents 4 0 R /PieceInfo 5 0 R >>",
            Stream("", Encoding.Latin1.GetBytes("0 0 10 10 re f")),
            "<< /A#2300B 2 /A#00B 1 >>");

        foreach (PdfOpenOptions options in new[] { PdfOpenOptions.Strict, new PdfOpenOptions { Lenient = true } })
        {
            using PdfDocument doc = PdfDocument.Open(pdf, options);
            Assert.False(doc.Pages[0].Dictionary.TryGetDictionary("PieceInfo", out _, doc));
        }

        // Merging never reaches PdfWriter with a NUL in a name (an InvalidOperationException before the fix).
        using var output = new MemoryStream();
        PdfMerger.Merge([new MemoryStream(pdf)], output);
        using PdfDocument merged = PdfDocument.Open(output.ToArray(), PdfOpenOptions.Strict);
        Assert.False(merged.Pages[0].Dictionary.TryGetDictionary("PieceInfo", out _, merged));
    }

    [Theory]
    [InlineData("/PieceInfo /A#00B")]
    [InlineData("/A#00B 1 /A#2300B 2")]
    public void A_Page_With_A_Hash00_Name_Fails_With_Documented_Exceptions(string entries)
    {
        byte[] pdf = Pdf(
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            $"<< {Page} /Contents 4 0 R {entries} >>",
            Stream("", Encoding.Latin1.GetBytes("0 0 10 10 re f")));

        // The page object cannot be parsed: it is dropped like any other unparsable object, never decoded with a
        // colliding key.
        using (PdfDocument strict = PdfDocument.Open(pdf, PdfOpenOptions.Strict))
        {
            Assert.Empty(strict.Pages);
        }

        // Merging then fails with the documented "no pages" ArgumentException, never with an
        // InvalidOperationException from PdfWriter (a NUL in a name cannot be written).
        ArgumentException merge = Assert.Throws<ArgumentException>(() => PdfMerger.Merge([new MemoryStream(pdf)], new MemoryStream()));
        Assert.Contains("no pages", merge.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Hash23_Escaped_Name_Decodes_And_Round_Trips_Through_Merge()
    {
        byte[] pdf = Pdf(
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            $"<< {Page} /Contents 4 0 R /PieceInfo /A#2300B /A#2300B 7 >>",
            Stream("", Encoding.Latin1.GetBytes("0 0 10 10 re f")));

        static void AssertNames(PdfDocument doc)
        {
            PdfDictionary page = doc.Pages[0].Dictionary;
            Assert.True(page.TryGetName("PieceInfo", out PdfName value));
            Assert.Equal("A#00B", value.Value);
            Assert.Contains("A#00B", page.Keys);
        }

        using (PdfDocument strict = PdfDocument.Open(pdf, PdfOpenOptions.Strict))
        {
            AssertNames(strict);
        }

        using var output = new MemoryStream();
        PdfMerger.Merge([new MemoryStream(pdf)], output);
        using PdfDocument merged = PdfDocument.Open(output.ToArray(), PdfOpenOptions.Strict);
        AssertNames(merged);
    }

    [Fact]
    public void A_Wide_Round_Capped_Finely_Dashed_Stroke_Fails_Fast()
    {
        // From fuzzing: ~180k edge crossings per sub-scanline, whose per-sub-scanline sort must be charged to the
        // work budget (this 1 KB content stream took 9-11 s before the fix).
        const string Content =
            "1000 w 2 J 1 j 1 M [0.01 0 0.01 3] 0 d\n"
            + "438 380 m 620 -159 l 173 470 551 273 493 -62 c 320 338 l -180 3 l 660 776 l 670 306 480 638 -1 154 c 562 273 137 -40 599 558 c 614 293 l -53 602 621 394 277 -85 c 245 22 l -120 -102 520 -56 267 214 c 421 600 307 -163 573 263 c 688 183 l 410 218 79 976 536 911 c -92 699 667 844 624 841 c 591 597 23 86 277 377 c 771 85 l 182 827 l 596 676 611 811 493 881 c -66 61 791 727 330 359 c -41 760 -66 659 611 390 c 715 758 l 535 503 l 94 99 134 -114 355 380 c 745 37 l 377 -164 l 577 498 l -196 849 708 750 260 676 c 562 293 l 661 932 592 7 728 15 c 417 761 l -172 440 l 674 351 542 378 -128 622 c 613 904 l 223 641 l 774 593 -20 135 -130 786 c 766 -141 174 49 -71 253 c 548 472 l -158 691 -117 -184 636 120 c 614 253 l 79 293 l -72 111 l 122 67 -18 5 -11 0 c 389 -144 283 890 -144 -41 c -28 279 523 271 -27 22 c 778 955 517 592 34 -125 c -125 249 l 260 121 l 798 428 649 569 687 79 c -76 296 57 456 112 138 c 272 980 -69 455 709 917 c S";
        AssertWorkBudgetExceeded(RenderVector(Content, dpi: 72));
    }

    [Fact]
    public void Discarded_Stroke_Geometry_Is_Charged_To_The_Work_Budget()
    {
        // Under a 10^6 CTM the 1-pixel-wide pen is stroked in user space, where each 5e-7 dash is a quad of area
        // 5e-13: below the degenerate threshold, so every polygon is discarded and nothing reaches the rasterizer.
        // Each stroke still splits ~90k dashes; only charging that work (not just surviving points) bounds it.
        string content = "1000000 0 0 1000000 0 0 cm 0.000001 w [0.0000005 0.0000005] 0 d\n"
            + string.Concat(Enumerable.Repeat("0 0 m 0.09 0 l S\n", 100));
        AssertWorkBudgetExceeded(RenderVector(content, dpi: 72));
    }

    [Fact]
    public void A_Fan_Out_Of_Tiny_Forms_Fails_Fast()
    {
        // Ten levels of forms that each draw the next level eight times: 8^9 leaves if unbounded.
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /XObject << /F 5 0 R >> >> >>",
            Stream("", Encoding.Latin1.GetBytes("/F Do")),
        };
        objects.AddRange(FormFanOut(levels: 10, leaf: "0 0 1 1(re f"));

        // Each leaf hits a lenient parse error (an unterminated string) right away: every counted operator is a form
        // invocation, so only the per-invocation work charge (not the 4M operator cap) stops this early.
        using PdfDocument doc = PdfDocument.Open(Pdf([.. objects]), new PdfOpenOptions { Lenient = true });
        AssertWorkBudgetExceeded(Record.Exception(() => doc.Pages[0].Render(72)));
    }

    [Fact]
    public void A_High_Dpi_Page_Whose_Probe_Fits_The_Scaled_Budget_Renders()
    {
        // 8^0 + ... + 8^6 = 299,593 form invocations at 1024 work units each: over the 268M base floor, but within the
        // budget of a 200 pt page at 1440 DPI (4000^2 pixels x 64; whole-pixel form BBoxes keep the clip cheap). The optional native-image probe must get the
        // same scaled budget as the composite pass, or it fails before compositing starts.
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Resources << /XObject << /F 5 0 R >> >> >>",
            Stream("", Encoding.Latin1.GetBytes("/F Do")),
        };
        objects.AddRange(FormFanOut(levels: 7, leaf: "q Q", bbox: "[0 0 200 200]"));

        using PdfDocument doc = PdfDocument.Open(Pdf([.. objects]));
        RasterImage image = doc.Pages[0].Render(1440);
        Assert.Equal(4000, image.Width);

        // At 72 DPI the same content exceeds the (unscaled) base floor: the R3 protection still holds.
        AssertWorkBudgetExceeded(Record.Exception(() => doc.Pages[0].Render(72)));

        // When the requested target exceeds the caller's dimension limits, the probe gets only the base floor and
        // still fails the work budget rather than spending an oversized scaled allowance.
        var tightLimits = ImageDecodeLimits.Default with { MaxWidth = 2000, MaxHeight = 2000 };
        AssertWorkBudgetExceeded(Record.Exception(() => doc.Pages[0].Render(new PdfRenderOptions { Dpi = 1440, Limits = tightLimits })));
    }

    [Fact]
    public void Dense_Legitimate_Vector_Artwork_Renders_Within_The_Budget()
    {
        // A CAD-like sheet: a 0.25 pt grid every 2 pt, a dashed 45° hatch and round-joined polylines.
        var content = new StringBuilder("0.25 w 0 0 0 RG\n");
        for (int x = 0; x <= 612; x += 2)
        {
            content.Append($"{x} 0 m {x} 792 l\n");
        }

        for (int y = 0; y <= 792; y += 2)
        {
            content.Append($"0 {y} m 612 {y} l\n");
        }

        content.Append("S\n0.5 w [3 2] 0 d 1 0 0 RG\n");
        for (int c = -792; c <= 612; c += 4)
        {
            content.Append($"{c} 0 m {c + 792} 792 l\n");
        }

        content.Append("S\n[] 0 d 2 w 1 j 1 J 0 0 1 RG\n");
        for (int row = 0; row < 40; row++)
        {
            content.Append($"10 {(row * 19) + 10} m");
            for (int i = 1; i < 120; i++)
            {
                content.Append($" {10 + (i * 5)} {(row * 19) + 10 + (i % 2 * 8)} l");
            }

            content.Append(" S\n");
        }

        foreach (double dpi in new[] { 72.0, 150.0, 300.0 })
        {
            using PdfDocument doc = OpenVector(content.ToString());
            RasterImage image = doc.Pages[0].Render(dpi);
            Assert.Contains(image.ReadOnlyData.ToArray(), b => b < 128); // something was painted
        }
    }

    private static IEnumerable<string> FormFanOut(int levels, string leaf, string bbox = "[0 0 612 792]")
    {
        for (int level = 0; level < levels; level++)
        {
            int self = 5 + level;
            bool last = level == levels - 1;
            string body = last ? leaf : string.Concat(Enumerable.Repeat("/F Do ", 8));
            string resources = last ? string.Empty : $"/Resources << /XObject << /F {self + 1} 0 R >> >>";
            yield return Stream($"/Type /XObject /Subtype /Form /BBox {bbox} {resources}", Encoding.Latin1.GetBytes(body));
        }
    }

    private static PdfDocument OpenVector(string content) => PdfDocument.Open(Pdf(
        "<< /Type /Catalog /Pages 2 0 R >>",
        "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
        "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << >> >>",
        Stream("", Encoding.Latin1.GetBytes(content))));

    private static Exception? RenderVector(string content, double dpi)
    {
        using PdfDocument doc = OpenVector(content);
        return Record.Exception(() => doc.Pages[0].Render(dpi));
    }

    /// <summary>Asserts the render failed on the cumulative work budget (not on another cap, and not silently passed).</summary>
    private static void AssertWorkBudgetExceeded(Exception? exception)
    {
        ImageCodecException ex = Assert.IsType<ImageCodecException>(exception);
        Assert.True(ex.IsLimitExceeded, ex.ToString());
        Assert.Contains("cumulative page render work", ex.Message, StringComparison.Ordinal);
    }

    private static string Stream(string dictionary, byte[] data) =>
        $"<< {dictionary} /Length {data.Length} >>\nstream\n{Encoding.Latin1.GetString(data)}\nendstream";

    private static byte[] Pdf(params string[] objects)
    {
        var file = new MemoryStream();
        void W(string s) => file.Write(Encoding.Latin1.GetBytes(s));
        W("%PDF-1.7\n");
        var offsets = new List<long>();
        for (int i = 0; i < objects.Length; i++)
        {
            offsets.Add(file.Position);
            W($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }

        long xref = file.Position;
        W($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (long offset in offsets)
        {
            W($"{offset:D10} 00000 n \n");
        }

        W($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return file.ToArray();
    }
}
