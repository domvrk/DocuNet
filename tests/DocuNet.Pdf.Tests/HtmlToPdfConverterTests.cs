using System.Diagnostics;
using System.Globalization;
using System.Text;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Pdf.Html;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.HtmlTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>End-to-end tests of HTML-to-PDF conversion: layout, tables, images, pagination, APIs and limits.</summary>
public sealed class HtmlToPdfConverterTests
{
    private static readonly RgbaColor Red = new(255, 0, 0);
    private static readonly RgbaColor Blue = new(0, 0, 255);
    private static readonly RgbaColor Green = new(0, 128, 0);

    private static bool IsRed(RgbaColor c) => Near(c, Red, 40);

    private static bool IsBlue(RgbaColor c) => Near(c, Blue, 40);

    private static bool IsDark(RgbaColor c) => c.R < 128 && c.G < 128 && c.B < 128;

    /// <summary>
    /// A hang guard for parsing steps that no work budget covers, so only elapsed time can reveal quadratic behavior. They take
    /// milliseconds; the limit is deliberately far above that.
    /// </summary>
    private static readonly TimeSpan Fast = TimeSpan.FromSeconds(10);

    // ---- Basic output ----

    [Fact]
    public void Simple_Document_Produces_A_Valid_Letter_Page_With_Text_At_The_Margins()
    {
        byte[] pdf = HtmlToPdfConverter.Convert("<!DOCTYPE html><html><body><p>Hello, world!</p></body></html>");
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(pdf, 0, 5), StringComparison.Ordinal);

        using PdfDocument document = PdfDocument.Open(pdf, PdfOpenOptions.Strict);
        PdfPage page = Assert.Single(document.Pages);
        Assert.Equal((612.0, 792.0), (page.MediaBox.Width, page.MediaBox.Height));
        TextRun run = Run(page, "Hello, world!");
        Assert.Equal("F1", run.Font);
        Assert.Equal(12, run.Size);
        Assert.Equal(72, run.X, 3);
        Assert.InRange(run.Y, 792 - 72 - 12 - 20, 792 - 72 - 12);

        RasterImage raster = Render(page);
        Assert.True(CountFromTop(raster, 72, 72, 200, 110, IsDark) > 30);
        Assert.Equal(0, CountFromTop(raster, 0, 0, 612, 60, IsDark));
    }

    [Fact]
    public void Empty_Or_Whitespace_Html_Produces_One_Blank_Page()
    {
        foreach (string html in new[] { string.Empty, "   \n ", "<html><head><title>t</title></head><body></body></html>", "<p style='display:none'>x" })
        {
            using PdfDocument document = Open(html);
            PdfPage page = Assert.Single(document.Pages);
            Assert.Empty(TextRuns(page));
        }
    }

    [Fact]
    public void Title_Comes_From_The_Title_Element_Unless_Set_In_Options()
    {
        static string Info(PdfDocument document, string key)
        {
            Assert.True(document.Trailer.TryGetDictionary("Info", out PdfDictionary info, document));
            Assert.True(info.TryGetString(key, out PdfString value, document));
            return value.GetText();
        }

        const string Html = "<head><title>  My\n  Report  </title></head><p>x";
        using (PdfDocument document = Open(Html))
        {
            Assert.Equal("My Report", Info(document, "Title"));
            Assert.Equal("DocuNet", Info(document, "Producer"));
        }

        var options = new HtmlToPdfOptions { Title = "Override", Author = "A. Author", Subject = "S", Creator = "C", Producer = "P" };
        using (PdfDocument document = Open(Html, options))
        {
            Assert.Equal("Override", Info(document, "Title"));
            Assert.Equal("A. Author", Info(document, "Author"));
            Assert.Equal("S", Info(document, "Subject"));
            Assert.Equal("C", Info(document, "Creator"));
            Assert.Equal("P", Info(document, "Producer"));
        }
    }

    [Fact]
    public void Options_Page_Size_And_Margins_Are_Used()
    {
        var options = new HtmlToPdfOptions { PageSize = PdfPageSize.A4, MarginLeft = 36, MarginTop = 18 };
        using PdfDocument document = Open("<p style='margin:0'>x", options);
        PdfPage page = Assert.Single(document.Pages);
        Assert.Equal(PdfPageSize.A4.Width, page.MediaBox.Width, 1);
        Assert.Equal(PdfPageSize.A4.Height, page.MediaBox.Height, 1);
        TextRun run = Run(page, "x");
        Assert.Equal(36, run.X, 3);
        Assert.InRange(PdfPageSize.A4.Height - 18 - run.Y, 8, 14);
    }

    // ---- Text and inline formatting ----

    [Fact]
    public void Headings_Use_Larger_Bold_Fonts()
    {
        using PdfDocument document = Open("<h1>One</h1><h2>Two</h2><h3>Three</h3><h6>Six</h6><p>Body</p>", SmallPage(500, 600));
        PdfPage page = document.Pages[0];
        Assert.Equal(("F2", 24.0), (Run(page, "One").Font, Run(page, "One").Size));
        Assert.Equal(18, Run(page, "Two").Size, 3);
        Assert.Equal(14.04, Run(page, "Three").Size, 3);
        Assert.Equal(8.04, Run(page, "Six").Size, 3);
        Assert.Equal("F1", Run(page, "Body").Font);
        Assert.True(Run(page, "One").Y > Run(page, "Two").Y);
        Assert.True(Run(page, "Two").Y > Run(page, "Three").Y);
        Assert.True(Run(page, "Six").Y > Run(page, "Body").Y);
    }

    [Fact]
    public void Inline_Elements_Change_Font_And_Color_On_The_Same_Baseline()
    {
        using PdfDocument document = Open(
            "<p>Plain <b>bold</b> <i>italic</i> <strong><em>both</em></strong> <code>mono</code> <span style='color:#ff0000'>red</span></p>",
            SmallPage(500, 300));
        PdfPage page = document.Pages[0];
        TextRun plain = Run(page, "Plain");
        TextRun bold = Run(page, "bold");
        TextRun italic = Run(page, "italic");
        TextRun both = Run(page, "both");
        TextRun mono = Run(page, "mono");
        TextRun red = Run(page, "red");
        Assert.Equal(["F1", "F2", "F3", "F4", "F9"], new[] { plain, bold, italic, both, mono }.Select(r => r.Font));
        Assert.Equal((1.0, 0.0, 0.0), (red.R, red.G, red.B));
        Assert.All(new[] { bold, italic, both, mono, red }, r => Assert.Equal(plain.Y, r.Y, 3));
        Assert.True(plain.X < bold.X && bold.X < italic.X && italic.X < both.X && both.X < mono.X && mono.X < red.X);
        Assert.Equal(PdfPageBuilder.MeasureText("Plain ", 12), bold.X - plain.X, 2);
    }

    [Fact]
    public void Whitespace_Is_Collapsed_Outside_Pre()
    {
        using PdfDocument document = Open("<p>  lots   of\n\t spaces  </p>", SmallPage());
        Assert.Equal("lots of spaces", AllText(document.Pages[0]).Trim());
    }

    [Fact]
    public void Pre_Preserves_Spaces_And_Newlines_In_A_Monospace_Font()
    {
        using PdfDocument document = Open("<pre>a  b\n  c</pre>", SmallPage());
        List<TextRun> runs = TextRuns(document.Pages[0]);
        Assert.Equal(2, runs.Count);
        Assert.Equal(("F9", "a  b"), (runs[0].Font, runs[0].Text));
        Assert.Equal("  c", runs[1].Text);
        Assert.Equal(runs[0].X, runs[1].X, 3);
        Assert.True(runs[0].Y > runs[1].Y);
    }

    [Fact]
    public void Br_Forces_Line_Breaks()
    {
        using PdfDocument document = Open("<p>one<br>two<br/>three</p>", SmallPage());
        List<TextRun> runs = TextRuns(document.Pages[0]);
        Assert.Equal(["one", "two", "three"], runs.Select(r => r.Text));
        Assert.Equal(12 * 1.3, runs[0].Y - runs[1].Y, 3);
        Assert.Equal(12 * 1.3, runs[1].Y - runs[2].Y, 3);
    }

    [Fact]
    public void Long_Text_Wraps_Within_The_Content_Width()
    {
        string words = string.Join(" ", Enumerable.Range(1, 80).Select(i => "word" + i));
        using PdfDocument document = Open("<p>" + words + "</p>", SmallPage(200, 2000, 10));
        List<TextRun> runs = TextRuns(document.Pages[0]);
        Assert.True(runs.Count > 10);
        foreach (TextRun run in runs)
        {
            Assert.Equal(10, run.X, 3);
            Assert.True(run.X + PdfPageBuilder.MeasureText(run.Text.TrimEnd(), run.Size) <= 190 + 0.01, run.Text);
        }

        Assert.Equal(words, string.Join(" ", runs.Select(r => r.Text.Trim())));
        Assert.Equal(runs.Count, runs.Select(r => r.Y).Distinct().Count());
    }

    [Fact]
    public void Overlong_Words_Are_Broken_To_Fit()
    {
        string word = new('W', 200);
        using PdfDocument document = Open("<p>" + word + "</p>", SmallPage(100, 2000));
        List<TextRun> runs = TextRuns(document.Pages[0]);
        Assert.True(runs.Count > 5);
        Assert.Equal(word, string.Concat(runs.Select(r => r.Text)));
        Assert.All(runs, r => Assert.True(PdfPageBuilder.MeasureText(r.Text, 12) <= 100.01));
    }

    [Fact]
    public void Long_Word_Is_Broken_Across_Lines_And_Pages_Without_Losing_Characters()
    {
        string word = string.Concat(Enumerable.Range(0, 120).Select(i => (char)('a' + (i % 26))));
        HtmlToPdfOptions options = SmallPage(width: 60, height: 60);
        using PdfDocument document = Open("<p style='margin:0'>x " + word + " y</p>", options);
        Assert.True(document.Pages.Count > 1);

        var runs = document.Pages.SelectMany(TextRuns).ToList();
        Assert.Equal("x" + word + "y", string.Concat(runs.Select(r => r.Text.Replace(" ", string.Empty, StringComparison.Ordinal))));
        Assert.All(runs, r => Assert.True(r.X + PdfStandardFontMetrics.MeasureText(r.Text.TrimEnd(), r.Size, PdfStandardFont.Helvetica) <= 60.5, r.Text));
        Assert.All(runs, r => Assert.InRange(r.Y, 0, 60));
    }

    [Theory]
    [InlineData("left", 0)]
    [InlineData("center", 0.5)]
    [InlineData("right", 1)]
    public void Text_Align_Positions_Lines(string align, double factor)
    {
        using PdfDocument document = Open($"<p style='text-align:{align}'>Aligned</p>", SmallPage(300, 200));
        TextRun run = Run(document.Pages[0], "Aligned");
        double expected = (300 - PdfPageBuilder.MeasureText("Aligned", 12)) * factor;
        Assert.Equal(expected, run.X, 2);
    }

    [Fact]
    public void Justified_Text_Fills_All_But_The_Last_Line()
    {
        string words = string.Join(" ", Enumerable.Range(1, 40).Select(i => "w" + new string('x', i % 5)));
        using PdfDocument document = Open("<p style='text-align:justify'>" + words + "</p>", SmallPage(200, 2000));
        List<TextRun> runs = [.. TextRuns(document.Pages[0]).Where(r => r.Text.Trim().Length > 0)];
        List<double> baselines = [.. runs.Select(r => r.Y).Distinct()];
        Assert.True(baselines.Count >= 3);
        foreach (double baseline in baselines.Take(baselines.Count - 1))
        {
            TextRun last = runs.Last(r => Math.Abs(r.Y - baseline) < 0.01);
            Assert.Equal(200, last.X + PdfPageBuilder.MeasureText(last.Text, 12), 1);
        }

        TextRun finalRun = runs[^1];
        Assert.True(finalRun.X + PdfPageBuilder.MeasureText(finalRun.Text, 12) < 199);
    }

    [Fact]
    public void Underline_And_Line_Through_Draw_Lines_At_The_Text()
    {
        using PdfDocument document = Open(
            "<p style='font-size:20pt;margin:0'><u>Under</u></p><p style='font-size:20pt;margin:0'><s>Strike</s></p>",
            SmallPage(300, 200));
        PdfPage page = document.Pages[0];
        TextRun under = Run(page, "Under");
        TextRun strike = Run(page, "Strike");
        RasterImage raster = Render(page);
        double underWidth = PdfPageBuilder.MeasureText("Under", 20);

        // The underline is a horizontal dark line just below the baseline, spanning the word.
        double underlineY = 200 - under.Y + 2;
        Assert.True(CountFromTop(raster, under.X, underlineY - 1, under.X + underWidth, underlineY + 2, IsDark) > underWidth * 0.8);

        // Line-through crosses the middle of the x-height where text alone has gaps (between letters).
        double strikeY = 200 - strike.Y - 6;
        double strikeWidth = PdfPageBuilder.MeasureText("Strike", 20);
        Assert.True(CountFromTop(raster, strike.X, strikeY - 1.5, strike.X + strikeWidth, strikeY + 1.5, IsDark) > strikeWidth * 0.9);
    }

    [Fact]
    public void Characters_Outside_WinAnsi_Become_Question_Marks_And_Latin1_Is_Kept()
    {
        using PdfDocument document = Open("<p>caf&eacute; &euro;5 &#x4E2D;</p>", SmallPage());
        Assert.Equal("caf\u00E9 \u00805 ?", AllText(document.Pages[0]));
    }

    [Fact]
    public void Display_None_And_Visibility_Hidden_Hide_Content_But_Hidden_Keeps_Space()
    {
        using PdfDocument document = Open(
            "<p style='margin:0'>A</p><p style='display:none;margin:0'>B</p><p style='visibility:hidden;margin:0'>C</p><p style='margin:0'>D</p>",
            SmallPage());
        PdfPage page = document.Pages[0];
        Assert.Equal("A D", AllText(page));
        Assert.Equal(2 * 12 * 1.3, Run(page, "A").Y - Run(page, "D").Y, 3);
    }

    // ---- Block layout ----

    [Fact]
    public void Margins_Collapse_Between_Siblings()
    {
        using PdfDocument document = Open(
            "<p style='margin:0 0 20pt;line-height:12pt'>A</p><p style='margin:30pt 0 0;line-height:12pt'>B</p>", SmallPage());
        PdfPage page = document.Pages[0];
        Assert.Equal(12 + 30, Run(page, "A").Y - Run(page, "B").Y, 3);
    }

    [Fact]
    public void Padding_Borders_And_Background_Are_Painted()
    {
        using PdfDocument document = Open(
            "<div style='margin:10pt;padding:20pt;border:5pt solid #0000ff;background:#ff0000;line-height:12pt'>Box</div>", SmallPage(300, 200));
        PdfPage page = document.Pages[0];
        TextRun run = Run(page, "Box");
        Assert.Equal(35, run.X, 3);
        RasterImage raster = Render(page);
        Assert.True(IsBlue(PixelFromTop(raster, 12, 30)));
        Assert.True(IsBlue(PixelFromTop(raster, 150, 12)));
        Assert.True(IsBlue(PixelFromTop(raster, 287, 30)));
        Assert.True(IsBlue(PixelFromTop(raster, 150, 10 + 5 + 20 + 12 + 20 + 2)));
        Assert.True(IsRed(PixelFromTop(raster, 20, 20)));
        Assert.True(IsRed(PixelFromTop(raster, 250, 60)));
        Assert.True(Near(PixelFromTop(raster, 5, 5), RgbaColor.White));
        Assert.True(Near(PixelFromTop(raster, 150, 10 + 72 + 5), RgbaColor.White));
    }

    [Fact]
    public void Width_And_Auto_Margins_Center_A_Block()
    {
        using PdfDocument document = Open(
            "<div style='width:100pt;margin:0 auto;background:#0000ff;height:40pt'></div>"
            + "<div style='max-width:50%;margin-left:auto;background:#ff0000;height:20pt'></div>",
            SmallPage(300, 200));
        RasterImage raster = Render(document.Pages[0]);
        Assert.True(IsBlue(PixelFromTop(raster, 102, 20)));
        Assert.True(IsBlue(PixelFromTop(raster, 198, 20)));
        Assert.True(Near(PixelFromTop(raster, 97, 20), RgbaColor.White));
        Assert.True(Near(PixelFromTop(raster, 203, 20), RgbaColor.White));
        Assert.True(IsRed(PixelFromTop(raster, 152, 50)));
        Assert.True(IsRed(PixelFromTop(raster, 298, 50)));
        Assert.True(Near(PixelFromTop(raster, 147, 50), RgbaColor.White));
    }

    [Fact]
    public void Percentage_Widths_Height_And_Box_Sizing_Are_Applied()
    {
        using PdfDocument document = Open(
            "<div style='width:50%;height:30pt;padding:0 10pt;border-left:10pt solid #00f;background:#f00'></div>"
            + "<div style='box-sizing:border-box;width:50%;height:30pt;padding:0 10pt;border-left:10pt solid #00f;background:#f00'></div>",
            SmallPage(200, 200));
        RasterImage raster = Render(document.Pages[0]);
        Assert.True(IsBlue(PixelFromTop(raster, 5, 15)));
        Assert.True(IsRed(PixelFromTop(raster, 128, 15)));
        Assert.True(Near(PixelFromTop(raster, 132, 15), RgbaColor.White));
        Assert.True(IsRed(PixelFromTop(raster, 98, 45)));
        Assert.True(Near(PixelFromTop(raster, 102, 45), RgbaColor.White));
    }

    [Fact]
    public void Blockquote_Is_Indented_And_Hr_Draws_A_Rule()
    {
        using PdfDocument document = Open("<p style='margin:0'>a</p><blockquote>Quoted</blockquote><hr style='border-top:2pt solid #000'>", SmallPage(300, 300));
        PdfPage page = document.Pages[0];
        Assert.Equal(30, Run(page, "Quoted").X, 3);
        RasterImage raster = Render(page);
        double quotedBottom = 300 - Run(page, "Quoted").Y;
        int rows = 0;
        for (int y = (int)quotedBottom + 4; y < 300; y++)
        {
            if (CountFromTop(raster, 0, y, 300, y + 1, IsDark) > 290)
            {
                rows++;
            }
        }

        Assert.InRange(rows, 1, 3);
    }

    [Fact]
    public void Inline_Block_Elements_Sit_On_The_Line()
    {
        using PdfDocument document = Open(
            "<p>before <span style='display:inline-block;width:50pt;border:1pt solid #000'>box</span> after</p>", SmallPage(400, 200));
        PdfPage page = document.Pages[0];
        TextRun before = Run(page, "before");
        TextRun box = Run(page, "box");
        TextRun after = Run(page, "after");
        Assert.Equal(before.Y, box.Y, 2);
        Assert.Equal(before.Y, after.Y, 2);
        Assert.Equal(PdfPageBuilder.MeasureText("before ", 12) + 1, box.X, 2);
        Assert.Equal(PdfPageBuilder.MeasureText("before ", 12) + 52, after.X, 2);
    }

    [Fact]
    public void Inline_Backgrounds_Cover_The_Text()
    {
        using PdfDocument document = Open("<p style='margin:0'>x <mark>marked</mark> y</p>", SmallPage(300, 100));
        PdfPage page = document.Pages[0];
        TextRun marked = Run(page, "marked");
        RasterImage raster = Render(page);
        int yellow = CountFromTop(raster, marked.X, 0, marked.X + PdfPageBuilder.MeasureText("marked", 12), 20, c => c.R > 200 && c.G > 200 && c.B < 60);
        Assert.True(yellow > 200, $"yellow={yellow}");
    }

    // ---- Lists ----

    [Fact]
    public void Ordered_Lists_Number_Items_From_Start()
    {
        using PdfDocument document = Open("<ol start=3><li>three<li>four<li value=10>ten<li>eleven</ol><ol type=a><li>x<li>y</ol><ol type=I><li>r<li>s<li>t<li>u</ol>", SmallPage(300, 400));
        PdfPage page = document.Pages[0];
        Assert.Equal(Run(page, "three").Y, Run(page, "3.").Y, 3);
        Assert.Equal(Run(page, "four").Y, Run(page, "4.").Y, 3);
        Assert.Equal(Run(page, "ten").Y, Run(page, "10.").Y, 3);
        Assert.Equal(Run(page, "eleven").Y, Run(page, "11.").Y, 3);
        Assert.Equal(Run(page, "y").Y, Run(page, "b.").Y, 3);
        Assert.Equal(Run(page, "u").Y, Run(page, "IV.").Y, 3);
        Assert.Equal(30, Run(page, "three").X, 3);
        Assert.True(Run(page, "3.").X + PdfPageBuilder.MeasureText("3.", 12) < 30);
    }

    [Fact]
    public void Unordered_Lists_Draw_Bullets_And_Nest()
    {
        using PdfDocument document = Open("<ul><li>outer<ul><li>inner<ul><li>deep</ul></ul></ul><ul style='list-style:none'><li>plain</ul>", SmallPage(300, 400));
        PdfPage page = document.Pages[0];
        Assert.Equal(30, Run(page, "outer").X, 3);
        Assert.Equal(60, Run(page, "inner").X, 3);
        Assert.Equal(90, Run(page, "deep").X, 3);
        Assert.Equal(30, Run(page, "plain").X, 3);
        string content = Content(page);
        Assert.Contains(" c\n", content, StringComparison.Ordinal);

        RasterImage raster = Render(page);
        TextRun outer = Run(page, "outer");
        Assert.True(CountFromTop(raster, 18, 400 - outer.Y - 8, 29, 400 - outer.Y, IsDark) > 4);
        TextRun plain = Run(page, "plain");
        Assert.Equal(0, CountFromTop(raster, 0, 400 - plain.Y - 10, 29, 400 - plain.Y + 2, IsDark));
    }

    // ---- Tables ----

    [Fact]
    public void Table_Cells_Are_Laid_Out_In_Columns_With_Colspan()
    {
        const string Html = """
            <table style="width:300pt;border-collapse:collapse" border="0">
              <tr><th>H1</th><th>H2</th><th>H3</th></tr>
              <tr><td>a</td><td>b</td><td>c</td></tr>
              <tr><td colspan="2">wide</td><td>z</td></tr>
            </table>
            """;
        using PdfDocument document = Open(Html, SmallPage(300, 300));
        PdfPage page = document.Pages[0];
        Assert.Equal("F2", Run(page, "H1").Font);
        Assert.Equal(Run(page, "a").Y, Run(page, "c").Y, 3);
        Assert.True(Run(page, "H1").Y > Run(page, "a").Y);
        Assert.True(Run(page, "a").X < Run(page, "b").X && Run(page, "b").X < Run(page, "c").X);
        Assert.Equal(Run(page, "a").X, Run(page, "wide").X, 3);
        Assert.Equal(Run(page, "c").X, Run(page, "z").X, 3);
        Assert.True(Run(page, "b").X > 90);
        Assert.True(Run(page, "c").X > 190);
    }

    [Fact]
    public void Table_Borders_Backgrounds_And_Padding_Are_Painted()
    {
        const string Html = """
            <table style="border-collapse:collapse;width:200pt">
              <tr><td style="border:2pt solid #0000ff;padding:10pt;background:#ff0000;line-height:12pt">A</td>
                  <td style="border:2pt solid #0000ff;padding:10pt;line-height:12pt">B</td></tr>
            </table>
            """;
        using PdfDocument document = Open(Html, SmallPage(300, 200));
        PdfPage page = document.Pages[0];
        TextRun a = Run(page, "A");
        Assert.Equal(12, a.X, 1); // half the collapsed 2pt border belongs to the table, half to the cell
        RasterImage raster = Render(page);
        Assert.True(IsRed(PixelFromTop(raster, 5, 5)));
        Assert.True(IsBlue(PixelFromTop(raster, 0.5, 15)));
        Assert.True(IsBlue(PixelFromTop(raster, 100, 0.5)));
        Assert.True(IsBlue(PixelFromTop(raster, 199.5, 15)));
        Assert.True(Near(PixelFromTop(raster, 150, 15), RgbaColor.White));
        Assert.True(Near(PixelFromTop(raster, 250, 15), RgbaColor.White));
        Assert.True(IsRed(PixelFromTop(raster, 50, 33)));
        Assert.True(IsBlue(PixelFromTop(raster, 50, 35)));
        Assert.True(Near(PixelFromTop(raster, 50, 38), RgbaColor.White));
    }

    [Fact]
    public void Table_Column_Widths_Follow_Declared_Widths_And_Content()
    {
        const string Html = """
            <table style="width:300pt;border-collapse:collapse"><tr>
              <td style="width:20%;padding:0">narrow</td><td style="width:150pt;padding:0">fixed</td><td style="padding:0">rest</td>
            </tr></table>
            """;
        using PdfDocument document = Open(Html, SmallPage(300, 200));
        PdfPage page = document.Pages[0];
        Assert.Equal(0, Run(page, "narrow").X, 1);
        Assert.Equal(60, Run(page, "fixed").X, 1);
        Assert.Equal(210, Run(page, "rest").X, 1);
    }

    [Fact]
    public void Long_Tables_Paginate_By_Row_And_Repeat_The_Header()
    {
        var html = new StringBuilder("<table style='width:100%;border-collapse:collapse'><thead><tr><th>Header</th><th>Value</th></tr></thead><tbody>");
        for (int i = 1; i <= 120; i++)
        {
            html.Append(CultureInfo.InvariantCulture, $"<tr><td style='border:1pt solid #000'>Row {i}</td><td>{i * 10}</td></tr>");
        }

        html.Append("</tbody></table><p>After</p>");
        using PdfDocument document = Open(html.ToString(), SmallPage(300, 400, 20));
        Assert.True(document.PageCount >= 5, $"pages={document.PageCount}");

        var seen = new List<int>();
        foreach (PdfPage page in document.Pages)
        {
            List<TextRun> runs = TextRuns(page);
            TextRun header = Assert.Single(runs, r => r.Text == "Header");
            List<TextRun> rows = [.. runs.Where(r => r.Text.StartsWith("Row ", StringComparison.Ordinal))];
            Assert.All(rows, r => Assert.True(r.Y < header.Y));
            Assert.All(rows, r => Assert.True(r.Y > 20 - 0.01));
            seen.AddRange(rows.Select(r => int.Parse(r.Text.AsSpan(4), CultureInfo.InvariantCulture)));
        }

        Assert.Equal(Enumerable.Range(1, 120), seen);
        Assert.Contains(TextRuns(document.Pages[^1]), r => r.Text == "After");
    }

    [Fact]
    public void Rowspan_Cells_Span_Rows()
    {
        const string Html = "<table style='border-collapse:collapse'><tr><td rowspan=2>tall</td><td>r1</td></tr><tr><td>r2</td></tr><tr><td>x</td><td>y</td></tr></table>";
        using PdfDocument document = Open(Html, SmallPage());
        PdfPage page = document.Pages[0];
        Assert.Equal(Run(page, "r1").X, Run(page, "r2").X, 3);
        Assert.Equal(Run(page, "r1").X, Run(page, "y").X, 3);
        Assert.Equal(Run(page, "tall").X, Run(page, "x").X, 3);
        Assert.True(Run(page, "r2").Y < Run(page, "r1").Y);
    }

    [Fact]
    public void An_Oversized_Table_Row_At_A_Page_Top_Is_Paginated_Without_Losing_Lines()
    {
        HtmlToPdfOptions options = SmallPage(width: 200, height: 100);
        string lines = string.Join("<br>", Enumerable.Range(1, 10).Select(i => "Line" + i));
        using PdfDocument document = Open($"<table style='border-spacing:0'><tr><td style='padding:0'>{lines}</td></tr></table>", options);

        Assert.True(document.Pages.Count >= 2);
        var runs = document.Pages.SelectMany(TextRuns).ToList();
        Assert.Equal(Enumerable.Range(1, 10).Select(i => "Line" + i), runs.Select(r => r.Text));
        Assert.All(runs, r => Assert.True(r.Y >= 0, $"{r.Text} has baseline {r.Y}"));
    }

    [Fact]
    public void A_Page_Tall_Row_After_Border_Spacing_Is_Paginated_Rather_Than_Pushed_Past_The_Next_Page()
    {
        HtmlToPdfOptions options = SmallPage(width: 200, height: 100);
        string html = "<p style='margin:0'>intro</p>"
            + "<table style='border-spacing:10pt'><tr><td style='height:100pt;padding:0;background-color:red'></td></tr></table>";
        using PdfDocument document = Open(html, options);

        // Moved to the next page the row would start 10pt down and end 10pt into a third page.
        Assert.Equal(2, document.Pages.Count);
    }

    // ---- Images ----

    [Fact]
    public void Png_Data_Uri_Images_Are_Embedded_And_Drawn()
    {
        RasterImage image = SolidImage(8, 4, Red);
        using PdfDocument document = Open($"<img style='display:block;width:80pt;height:40pt' src='{PngDataUri(image)}'>", SmallPage(200, 200));
        PdfPage page = document.Pages[0];
        RasterImage extracted = Assert.Single(page.ExtractImages());
        Assert.Equal((8, 4), (extracted.Width, extracted.Height));
        Assert.Equal(Red, extracted.GetPixel(3, 2) with { A = 255 });

        RasterImage raster = Render(page);
        Assert.True(IsRed(PixelFromTop(raster, 5, 5)));
        Assert.True(IsRed(PixelFromTop(raster, 75, 35)));
        Assert.True(Near(PixelFromTop(raster, 85, 20), RgbaColor.White));
        Assert.True(Near(PixelFromTop(raster, 40, 45), RgbaColor.White));
    }

    [Fact]
    public void Jpeg_Data_Uri_Images_Are_Embedded()
    {
        RasterImage image = SolidImage(16, 16, Blue);
        using PdfDocument document = Open($"<p><img src=\"{JpegDataUri(image)}\" width=32 height=32></p>", SmallPage(200, 200));
        RasterImage extracted = Assert.Single(document.Pages[0].ExtractImages());
        Assert.Equal((16, 16), (extracted.Width, extracted.Height));
        Assert.True(IsBlue(extracted.GetPixel(8, 8)));
    }

    [Fact]
    public void Images_Keep_Their_Aspect_Ratio_And_Are_Clamped_To_The_Content_Width()
    {
        RasterImage image = SolidImage(40, 20, Red);
        string uri = PngDataUri(image);
        using PdfDocument document = Open(
            $"<img style='display:block' width=100 src='{uri}'><img style='display:block;width:1000pt' src='{uri}'>", SmallPage(200, 400));
        RasterImage raster = Render(document.Pages[0]);

        // First: 100px = 75pt wide, so 37.5pt tall.
        Assert.True(IsRed(PixelFromTop(raster, 73, 35)));
        Assert.True(Near(PixelFromTop(raster, 78, 20), RgbaColor.White));
        Assert.True(Near(PixelFromTop(raster, 78, 36), RgbaColor.White));

        // Second: clamped to 200pt wide, 100pt tall, starting at 37.5pt (right below the first).
        Assert.True(IsRed(PixelFromTop(raster, 78, 38.5)));
        Assert.True(IsRed(PixelFromTop(raster, 198, 40)));
        Assert.True(IsRed(PixelFromTop(raster, 198, 135)));
        Assert.True(Near(PixelFromTop(raster, 100, 140), RgbaColor.White));
    }

    [Fact]
    public void Image_Resolver_Supplies_Non_Data_Sources_And_Repeated_Images_Are_Stored_Once()
    {
        RasterImage logo = SolidImage(4, 4, Green);
        var requested = new List<string>();
        var options = SmallPage(300, 300);
        options.ImageResolver = src =>
        {
            requested.Add(src);
            return src == "logo.png" ? logo : null;
        };

        using PdfDocument document = Open("<img src='logo.png' width=20><img src='logo.png' width=40><img src='missing.png' alt='[missing]'>", options);
        PdfPage page = document.Pages[0];
        Assert.Equal(["logo.png", "missing.png"], requested);
        Assert.Single(page.GetImageXObjects());
        Assert.Equal(2, Content(page).Split(" Do", StringSplitOptions.None).Length - 1);
        Assert.Equal("[missing]", Run(page, "[missing]").Text);
    }

    [Fact]
    public void Images_Without_A_Resolver_Or_With_Bad_Data_Fall_Back_To_Alt_Text()
    {
        const string Html = "<img src='http://example.com/x.png' alt='remote'><img src='data:image/png;base64,AAAA' alt='broken'>"
            + "<img src='data:text/plain,hello' alt='text'><img src='file:///etc/passwd'>";
        using PdfDocument document = Open(Html, SmallPage());
        PdfPage page = document.Pages[0];
        Assert.Empty(page.GetImageXObjects());
        Assert.Equal("remote broken text", AllText(page).Trim());
    }

    [Fact]
    public void Image_Encoding_Options_Are_Used()
    {
        var options = SmallPage();
        options.ImageEncodingOptions = new PdfImageEncodingOptions { Compression = PdfImageCompression.Jpeg, JpegQuality = 80 };
        using PdfDocument document = Open($"<img src='{PngDataUri(SolidImage(16, 16, Red))}'>", options);
        PdfImageXObject image = Assert.Single(document.Pages[0].GetImageXObjects());
        Assert.Equal("DCTDecode", image.ImageCodecFilter);
    }

    // ---- Pagination ----

    [Fact]
    public void Content_Flows_Onto_New_Pages()
    {
        string paragraphs = string.Concat(Enumerable.Range(1, 60).Select(i => $"<p>Paragraph {i}</p>"));
        using PdfDocument document = Open(paragraphs, SmallPage(300, 300, 20));
        Assert.True(document.PageCount > 3);
        var all = new List<string>();
        foreach (PdfPage page in document.Pages)
        {
            List<TextRun> runs = TextRuns(page);
            Assert.All(runs, r => Assert.InRange(r.Y, 20, 280));
            all.AddRange(runs.Select(r => r.Text));
        }

        Assert.Equal(Enumerable.Range(1, 60).Select(i => $"Paragraph {i}"), all);
    }

    [Fact]
    public void Forced_Page_Breaks_Start_New_Pages()
    {
        using PdfDocument document = Open(
            "<p>one</p><p style='page-break-before:always'>two</p><div style='break-after:page'>three</div><p>four</p><p style='break-before:page'>five</p>",
            SmallPage());
        Assert.Equal(4, document.PageCount);
        Assert.Equal(["one", "two three", "four", "five"], document.Pages.Select(AllText));
    }

    [Fact]
    public void A_Leading_Forced_Break_Does_Not_Produce_An_Empty_First_Page()
    {
        using PdfDocument document = Open("<h1 style='page-break-before:always'>Title</h1>", SmallPage());
        Assert.Single(document.Pages);

        // A break inside a block whose top margin collapses with the child's must not leave a blank page either.
        using PdfDocument nested = Open(
            "<p style='break-after:page'>a</p><section style='margin-top:20pt'><h2 style='break-before:page'>b</h2></section>", SmallPage());
        Assert.Equal(["a", "b"], nested.Pages.Select(AllText));
    }

    [Fact]
    public void Break_Inside_Avoid_Moves_A_Block_To_The_Next_Page()
    {
        string filler = "<div style='height:250pt'></div>";
        string block = "<div style='break-inside:avoid'>" + string.Concat(Enumerable.Range(1, 8).Select(i => $"<div>line {i}</div>")) + "</div>";
        using PdfDocument document = Open(filler + block, SmallPage(300, 300));
        Assert.Equal(2, document.PageCount);
        Assert.Empty(TextRuns(document.Pages[0]));
        Assert.Equal(8, TextRuns(document.Pages[1]).Count);

        using PdfDocument split = Open(filler + block.Replace("break-inside:avoid", string.Empty, StringComparison.Ordinal), SmallPage(300, 300));
        Assert.Equal(2, split.PageCount);
        Assert.NotEmpty(TextRuns(split.Pages[0]));
    }

    [Fact]
    public void Backgrounds_Spanning_Pages_Are_Split_Across_Them()
    {
        using PdfDocument document = Open("<div style='background:#ff0000;height:500pt'></div>", SmallPage(200, 300, 10));
        Assert.Equal(2, document.PageCount);
        RasterImage first = Render(document.Pages[0]);
        RasterImage second = Render(document.Pages[1]);
        Assert.True(IsRed(PixelFromTop(first, 100, 15)));
        Assert.True(IsRed(PixelFromTop(first, 100, 285)));
        Assert.True(Near(PixelFromTop(first, 100, 295), RgbaColor.White));
        Assert.True(IsRed(PixelFromTop(second, 100, 15)));
        Assert.True(IsRed(PixelFromTop(second, 100, 225)));
        Assert.True(Near(PixelFromTop(second, 100, 235), RgbaColor.White));
    }

    [Fact]
    public void Exceeding_MaxPages_Throws()
    {
        var options = SmallPage();
        options.MaxPages = 3;
        string html = string.Concat(Enumerable.Range(1, 5).Select(i => $"<p style='page-break-after:always'>{i}</p>"));
        var ex = Assert.Throws<HtmlToPdfException>(() => HtmlToPdfConverter.Convert(html, options));
        Assert.Contains("MaxPages", ex.Message, StringComparison.Ordinal);

        options.MaxPages = 5;
        using PdfDocument document = Open(html, options);
        Assert.Equal(5, document.PageCount);
    }

    [Fact]
    public void Content_Ending_Exactly_At_The_Page_Bottom_Fits_On_One_Page()
    {
        HtmlToPdfOptions options = SmallPage(width: 200, height: 100);
        options.MaxPages = 1;
        using (PdfDocument document = Open("<div style='height:100pt;background-color:red'></div>", options))
        {
            Assert.Single(document.Pages);
        }

        using (PdfDocument document = Open("<div style='height:50pt'>a</div><div style='height:50pt;background-color:blue'>b</div>", options))
        {
            Assert.Single(document.Pages);
        }

        options.MaxPages = 2;
        using (PdfDocument document = Open("<div style='height:100.5pt;background-color:red'></div>", options))
        {
            Assert.Equal(2, document.Pages.Count);
        }
    }

    [Fact]
    public void Break_After_On_The_Last_Child_Of_A_Block_Breaks_Before_The_Next_Box()
    {
        HtmlToPdfOptions options = SmallPage();
        using (PdfDocument document = Open("<div><p style='break-after:page'>A</p></div><p>B</p>", options))
        {
            Assert.Equal(2, document.Pages.Count);
            Assert.Equal("A", AllText(document.Pages[0]));
            Assert.Equal("B", AllText(document.Pages[1]));
        }

        using (PdfDocument document = Open("<section><div><p style='page-break-after:always'>A</p></div></section>text", options))
        {
            Assert.Equal(2, document.Pages.Count);
            Assert.Equal("text", AllText(document.Pages[1]));
        }

        // At the end of the document it adds no blank page.
        using (PdfDocument document = Open("<div><p style='break-after:page'>A</p></div>", options))
        {
            Assert.Single(document.Pages);
        }
    }

    [Fact]
    public void A_Break_After_At_The_End_Of_A_Cell_Does_Not_Break_Before_The_Next_Cell()
    {
        HtmlToPdfOptions options = SmallPage(width: 300, height: 100);
        // The intro keeps the cells off the page top, where a forced break would be a no-op anyway.
        string html = "<p style='margin:0'>intro</p><table style='border-spacing:0'><tr>"
            + "<td style='padding:0;vertical-align:top'><div style='height:150pt'></div><div style='break-after:page'>A</div></td>"
            + "<td style='padding:0;vertical-align:top'><div>B</div></td>"
            + "</tr></table>";
        using PdfDocument document = Open(html, options);

        int PageOf(string text) => Enumerable.Range(0, document.Pages.Count)
            .Single(i => TextRuns(document.Pages[i]).Any(r => r.Text.Trim() == text));
        Assert.Equal(0, PageOf("B"));
        Assert.Equal(1, PageOf("A"));
    }

    [Trait("Category", "Timing")] // GC- or scheduling-sensitive; filter with --filter "Category!=Timing" on noisy machines
    [Fact]
    public void Long_Unbroken_Word_On_A_Narrow_Page_Hits_MaxPages_Quickly()
    {
        HtmlToPdfOptions options = SmallPage(width: 20, height: 20);
        options.MaxPages = 1;
        string html = "<p style='margin:0'>" + new string('W', 2_000_000) + "</p>";

        var sw = Stopwatch.StartNew();
        HtmlToPdfException ex = Assert.Throws<HtmlToPdfException>(() => HtmlToPdfConverter.Convert(html, options));
        Assert.Contains("MaxPages", ex.Message, StringComparison.Ordinal);
        Assert.True(sw.Elapsed < Fast, $"Took {sw.Elapsed}");
    }

    [Trait("Category", "Timing")]
    [Fact]
    public void Long_Unbroken_Word_In_An_Unpaginated_Table_Cell_Hits_MaxPages_Quickly()
    {
        HtmlToPdfOptions options = SmallPage(width: 40, height: 40);
        options.MaxPages = 2;
        string html = "<table><tr><td>" + new string('W', 1_000_000) + "</td></tr></table>";

        var sw = Stopwatch.StartNew();
        HtmlToPdfException ex = Assert.Throws<HtmlToPdfException>(() => HtmlToPdfConverter.Convert(html, options));
        Assert.Contains("MaxPages", ex.Message, StringComparison.Ordinal);
        Assert.True(sw.Elapsed < Fast, $"Took {sw.Elapsed}");
    }

    [Fact]
    public void Zero_Line_Height_Wrapped_Text_Is_Bounded_By_The_Line_Limit()
    {
        // With line-height: 0 every wrapped line sits at the same y, so MaxPages alone would never stop it.
        HtmlToPdfOptions options = SmallPage(width: 20, height: 400);
        options.MaxPages = 1;
        string html = "<p style='margin:0;line-height:0'>" + new string('W', 200_000) + "</p>";

        HtmlToPdfException ex = Assert.Throws<HtmlToPdfException>(() => HtmlToPdfConverter.Convert(html, options));
        Assert.Contains("line boxes", ex.Message, StringComparison.Ordinal);
        Assert.Contains("MaxPages", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Ordinary_Zero_Line_Height_Text_Still_Converts()
    {
        using PdfDocument document = Open("<p style='margin:0;line-height:0'>one two three</p>", SmallPage());
        Assert.Contains("one", AllText(document.Pages[0]), StringComparison.Ordinal);
    }

    // ---- Templates ----

    [Fact]
    public void Template_Content_In_The_Head_Stays_Inert()
    {
        const string Html = "<head><template><div>TEMPLATE</div><style>body{color:red}</style><img src=\"x\"></template></head><body>BODY</body>";
        HtmlDocument parsed = Parse(Html);
        Assert.Empty(parsed.StyleSheets);
        HtmlElement template = Find(parsed.Root, e => e.Name == "template")!;
        Assert.Equal("head", template.Parent!.Name);
        Assert.Equal(["div", "style", "img"], ChildElements(template).Select(e => e.Name));
        HtmlElement body = Find(parsed.Root, e => e.Name == "body")!;
        Assert.Equal("BODY", TextOf(body));

        int resolverCalls = 0;
        var options = new HtmlToPdfOptions
        {
            ImageResolver = _ =>
            {
                resolverCalls++;
                return null;
            },
        };
        using PdfDocument document = Open(Html, options);
        TextRun run = Assert.Single(TextRuns(document.Pages[0]));
        Assert.Equal("BODY", run.Text);
        Assert.Equal((0.0, 0.0, 0.0), (run.R, run.G, run.B));
        Assert.Equal(0, resolverCalls);
    }

    [Fact]
    public void Template_Content_Is_Never_Rendered_Even_When_Author_Css_Displays_It()
    {
        var resolved = new List<string>();
        var options = new HtmlToPdfOptions { ImageResolver = source => { resolved.Add(source); return null; } };
        const string Html = "<style>head, template { display: block !important; }</style>"
            + "<head><template><div>HIDDEN</div><img src=\"secret.png\"></template></head><body>VISIBLE</body>";
        using PdfDocument document = Open(Html, options);

        string text = AllText(document.Pages[0]);
        Assert.Contains("VISIBLE", text, StringComparison.Ordinal);
        Assert.DoesNotContain("HIDDEN", text, StringComparison.Ordinal);
        Assert.Empty(resolved);
    }

    // ---- PdfDocumentBuilder.AddHtml ----

    [Fact]
    public void AddHtml_Appends_Pages_To_A_Builder()
    {
        byte[] pdf = new PdfDocumentBuilder { Title = "Mixed" }
            .AddTextPage("Cover")
            .AddHtml("<h1>Html page</h1><p style='page-break-before:always'>Second</p>", new HtmlToPdfOptions { PageSize = PdfPageSize.A5 })
            .AddHtml("<p>Defaults</p>")
            .ToArray();

        using PdfDocument document = PdfDocument.Open(pdf, PdfOpenOptions.Strict);
        Assert.Equal(4, document.PageCount);
        Assert.Contains("Cover", AllText(document.Pages[0]), StringComparison.Ordinal);
        Assert.Equal("Html page", AllText(document.Pages[1]));
        Assert.Equal(PdfPageSize.A5.Width, document.Pages[1].MediaBox.Width, 1);
        Assert.Equal("Second", AllText(document.Pages[2]));
        Assert.Equal(612, document.Pages[3].MediaBox.Width, 1);
        Assert.All(document.Pages, page => Render(page));
    }

    [Fact]
    public void AddHtml_Shares_Images_Across_Pages_And_Fails_Atomically()
    {
        string uri = PngDataUri(SolidImage(4, 4, Red));
        var builder = new PdfDocumentBuilder();
        builder.AddHtml($"<img src='{uri}'><p style='page-break-before:always'><img src='{uri}'>");
        Assert.Equal(2, builder.PageCount);

        Assert.Throws<HtmlToPdfException>(() => builder.AddHtml("<p style='page-break-after:always'>a<p>b", new HtmlToPdfOptions { MaxPages = 1 }));
        Assert.Equal(2, builder.PageCount);
        Assert.Throws<ArgumentNullException>(() => builder.AddHtml(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddHtml("x", new HtmlToPdfOptions { MarginLeft = -1 }));

        using PdfDocument document = PdfDocument.Open(builder.ToArray(), PdfOpenOptions.Strict);
        Assert.Equal(2, document.PageCount);
        string pdfText = Encoding.Latin1.GetString(builder.ToArray());
        Assert.Equal(1, pdfText.Split("/Subtype /Image", StringSplitOptions.None).Length - 1);
    }

    // ---- Stream and async APIs ----

    [Fact]
    public void Stream_Overloads_Produce_The_Same_Document()
    {
        const string Html = "<p>Streams &amp; tasks</p>";
        var options = new HtmlToPdfOptions { CreationDate = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero) };
        byte[] expected = HtmlToPdfConverter.Convert(Html, options);

        using var output = new MemoryStream();
        HtmlToPdfConverter.Convert(Html, output, options);
        Assert.Equal(expected, output.ToArray());

        using var input = new MemoryStream(Encoding.UTF8.GetBytes(Html));
        using var fromStream = new MemoryStream();
        HtmlToPdfConverter.Convert(input, fromStream, options);
        Assert.Equal(expected, fromStream.ToArray());
    }

    [Fact]
    public async Task Async_Overloads_Produce_The_Same_Document()
    {
        const string Html = "<p>Async</p>";
        var options = new HtmlToPdfOptions { CreationDate = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero) };
        byte[] expected = HtmlToPdfConverter.Convert(Html, options);

        using var output = new MemoryStream();
        await HtmlToPdfConverter.ConvertAsync(Html, output, options);
        Assert.Equal(expected, output.ToArray());

        using var input = new MemoryStream(Encoding.UTF8.GetBytes(Html));
        using var fromStream = new MemoryStream();
        await HtmlToPdfConverter.ConvertAsync(input, fromStream, options);
        Assert.Equal(expected, fromStream.ToArray());
    }

    [Fact]
    public async Task Async_Overloads_Honor_Cancellation()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        using var output = new MemoryStream();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => HtmlToPdfConverter.ConvertAsync("<p>x", output, null, cts.Token));
        using var input = new MemoryStream(Encoding.UTF8.GetBytes("<p>x"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => HtmlToPdfConverter.ConvertAsync(input, output, null, null, cts.Token));
    }

    [Fact]
    public async Task ConvertAsync_Observes_Cancellation_During_The_Conversion()
    {
        using var cts = new CancellationTokenSource();
        int calls = 0;
        var options = new HtmlToPdfOptions
        {
            ImageResolver = _ =>
            {
                calls++;
                cts.Cancel(); // cancelled while the conversion is running (box building), before layout and painting
                return null;
            },
        };
        string html = "<img src='a.png'>" + string.Concat(Enumerable.Repeat("<p>paragraph</p>", 200)) + "<img src='b.png'>";
        using var output = new MemoryStream();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => HtmlToPdfConverter.ConvertAsync(html, output, options, cts.Token));

        // The second image is never resolved: the conversion stopped right after the first, not only before saving.
        Assert.Equal(1, calls);
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public void Painting_Observes_Cancellation_Between_The_Items_Of_A_Page()
    {
        // Cancel deterministically after the first item on a single-page document is painted so the next item in the
        // same page's display list must observe cancellation without depending on wall-clock timers.
        using var cts = new CancellationTokenSource();
        int painted = 0;
        var options = new HtmlToPdfOptions();

        Assert.ThrowsAny<OperationCanceledException>(() =>
            HtmlRenderer.Render(
                "<p>First</p><p>Second</p><p>Third</p>",
                options,
                cts.Token,
                onItemPainted: () =>
                {
                    painted++;
                    cts.Cancel();
                }));

        Assert.Equal(1, painted);
    }

    [Theory]
    [InlineData("utf-8-bom")]
    [InlineData("utf-16le")]
    [InlineData("utf-16be")]
    [InlineData("windows-1252-meta")]
    [InlineData("explicit")]
    public void Stream_Input_Encoding_Is_Detected(string mode)
    {
        const string Text = "<p>caf\u00E9 \u20AC</p>";
        byte[] bytes;
        Encoding? explicitEncoding = null;
        switch (mode)
        {
            case "utf-8-bom":
                bytes = [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(Text)];
                break;
            case "utf-16le":
                bytes = [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes(Text)];
                break;
            case "utf-16be":
                bytes = [.. Encoding.BigEndianUnicode.GetPreamble(), .. Encoding.BigEndianUnicode.GetBytes(Text)];
                break;
            case "windows-1252-meta":
                bytes = Encoding.Latin1.GetBytes("<meta charset=\"windows-1252\"><p>caf\u00E9 \u0080</p>");
                break;
            default:
                explicitEncoding = Encoding.BigEndianUnicode;
                bytes = Encoding.BigEndianUnicode.GetBytes(Text);
                break;
        }

        using var input = new MemoryStream(bytes);
        using var output = new MemoryStream();
        HtmlToPdfConverter.Convert(input, output, SmallPage(), explicitEncoding);
        using PdfDocument document = PdfDocument.Open(output.ToArray(), PdfOpenOptions.Strict);
        Assert.Equal("caf\u00E9 \u0080", AllText(document.Pages[0]));
    }

    [Fact]
    public void A_Comment_Mentioning_A_Charset_Does_Not_Override_The_Meta_Declaration()
    {
        byte[] bytes = Encoding.UTF8.GetBytes("<!-- charset=windows-1252 --><meta charset=utf-8><p>café");
        Assert.Contains("café", HtmlTextDecoder.Decode(bytes, null), StringComparison.Ordinal);

        byte[] text = Encoding.UTF8.GetBytes("<p>charset=windows-1252</p><meta charset=utf-8>café");
        Assert.Contains("café", HtmlTextDecoder.Decode(text, null), StringComparison.Ordinal);

        byte[] latin1 = Encoding.Latin1.GetBytes("<!-- charset=utf-8 --><meta http-equiv=\"Content-Type\" content=\"text/html; charset=iso-8859-1\"><p>café");
        Assert.Contains("café", HtmlTextDecoder.Decode(latin1, null), StringComparison.Ordinal);
    }

    [Fact]
    public void A_Meta_Tag_Inside_An_Attribute_Value_Is_Not_A_Charset_Declaration()
    {
        byte[] bytes = Encoding.UTF8.GetBytes("<div title=\"<meta charset=windows-1252>\"><p>café</p></div>");
        Assert.Contains("café", HtmlTextDecoder.Decode(bytes, null), StringComparison.Ordinal);
    }

    [Fact]
    public void Only_A_Charset_Attribute_Declares_The_Charset()
    {
        byte[] bytes = Encoding.UTF8.GetBytes("<meta data-charset=\"windows-1252\"><meta charset=\"utf-8\"><p>café");
        Assert.Contains("café", HtmlTextDecoder.Decode(bytes, null), StringComparison.Ordinal);

        byte[] latin1 = Encoding.Latin1.GetBytes("<meta data-charset=\"utf-8\"><meta charset=\"windows-1252\"><p>café");
        Assert.Contains("café", HtmlTextDecoder.Decode(latin1, null), StringComparison.Ordinal);
    }

    /// <summary>HTML with an invalid UTF-8 sequence (0xC3 followed by an ASCII byte).</summary>
    private static readonly byte[] InvalidUtf8Html = [.. "<p>caf"u8, 0xC3, 0x28, .. " ok</p>"u8];

    /// <summary>
    /// An explicit encoding created to throw on invalid bytes (such as <c>new UTF8Encoding(false, true)</c>) made
    /// stream conversion fail with a <see cref="DecoderFallbackException"/>, an <see cref="ArgumentException"/>. Invalid
    /// bytes now decode to U+FFFD, as they do with detected encodings, and the caller's encoding is left unchanged.
    /// </summary>
    [Fact]
    public void A_Strict_Explicit_Encoding_Decodes_Invalid_Bytes_To_Replacement_Characters()
    {
        var strictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);
        Encoding strictAscii = Encoding.GetEncoding("us-ascii", EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

        Assert.Equal("a\uFFFDb", HtmlTextDecoder.Decode([0x61, 0xFF, 0x62], strictUtf8));
        Assert.Equal("a\uFFFDb", HtmlTextDecoder.Decode([0xEF, 0xBB, 0xBF, 0x61, 0xC3, 0x62], new UTF8Encoding(true, throwOnInvalidBytes: true)));
        Assert.Equal("a\uFFFDb", HtmlTextDecoder.Decode([0x61, 0x00, 0x00, 0xD8, 0x62, 0x00], new UnicodeEncoding(false, false, throwOnInvalidBytes: true)));
        Assert.Equal("a\uFFFDb", HtmlTextDecoder.Decode([0x61, 0x80, 0x62], strictAscii));
        Assert.IsType<DecoderExceptionFallback>(strictUtf8.DecoderFallback);
        Assert.IsType<DecoderExceptionFallback>(strictAscii.DecoderFallback);
    }

    [Fact]
    public void Converting_Invalid_Bytes_With_A_Strict_Encoding_Produces_A_Pdf()
    {
        using var input = new MemoryStream(InvalidUtf8Html);
        using var output = new MemoryStream();

        HtmlToPdfConverter.Convert(input, output, encoding: new UTF8Encoding(false, throwOnInvalidBytes: true));

        using PdfDocument doc = PdfDocument.Open(output.ToArray(), PdfOpenOptions.Strict);
        Assert.Single(doc.Pages);
    }

    [Fact]
    public async Task Converting_Invalid_Bytes_With_A_Strict_Encoding_Asynchronously_Produces_A_Pdf()
    {
        using AsyncOnlyStream input = AsyncOnlyStream.ForReading(InvalidUtf8Html);
        using var output = new MemoryStream();

        await HtmlToPdfConverter.ConvertAsync(input, output, encoding: new UTF8Encoding(false, throwOnInvalidBytes: true));

        using PdfDocument doc = PdfDocument.Open(output.ToArray(), PdfOpenOptions.Strict);
        Assert.Single(doc.Pages);
    }

    [Fact]
    public async Task MaxHtmlBytes_Is_Enforced_For_Strings_And_Streams()
    {
        var options = new HtmlToPdfOptions { MaxHtmlBytes = 100 };
        string small = "<p>" + new string('a', 50) + "</p>";
        string large = "<p>" + new string('a', 200) + "</p>";
        Assert.NotNull(HtmlToPdfConverter.Convert(small, options));
        Assert.Throws<HtmlToPdfException>(() => HtmlToPdfConverter.Convert(large, options));
        Assert.Throws<HtmlToPdfException>(() => HtmlToPdfConverter.Convert(new string('é', 60), options));

        using var output = new MemoryStream();
        using (var input = new NonSeekableStream(Encoding.UTF8.GetBytes(large)))
        {
            Assert.Throws<HtmlToPdfException>(() => HtmlToPdfConverter.Convert(input, output, options));
            Assert.Equal(options.MaxHtmlBytes + 1, input.BytesRead); // one byte past the limit is enough to reject
        }

        using (var input = new NonSeekableStream(Encoding.UTF8.GetBytes(large)))
        {
            await Assert.ThrowsAsync<HtmlToPdfException>(() => HtmlToPdfConverter.ConvertAsync(input, output, options));
            Assert.Equal(options.MaxHtmlBytes + 1, input.BytesRead);
        }

        using (var input = new NonSeekableStream(Encoding.UTF8.GetBytes(small)))
        {
            await HtmlToPdfConverter.ConvertAsync(input, output, options);
        }

        Assert.True(output.Length > 0);
    }

    [Fact]
    public void Stream_Input_Is_Limited_By_Its_Raw_Byte_Count()
    {
        byte[] latin1 = Encoding.Latin1.GetBytes("café");
        Assert.Equal(4, latin1.Length);
        var options = new HtmlToPdfOptions { MaxHtmlBytes = 4 };

        using (var input = new MemoryStream(latin1))
        using (var output = new MemoryStream())
        {
            HtmlToPdfConverter.Convert(input, output, options, Encoding.Latin1);
            using PdfDocument document = PdfDocument.Open(output.ToArray(), PdfOpenOptions.Strict);
            Assert.Equal("café", AllText(document.Pages[0]));
        }

        // String input is still measured in UTF-8 bytes (5 here).
        Assert.Throws<HtmlToPdfException>(() => HtmlToPdfConverter.Convert("café", options));
    }

    [Fact]
    public async Task Async_Stream_Input_Is_Limited_By_Its_Raw_Byte_Count()
    {
        var options = new HtmlToPdfOptions { MaxHtmlBytes = 4 };
        using var input = new MemoryStream(Encoding.Latin1.GetBytes("café"));
        using var output = new MemoryStream();
        await HtmlToPdfConverter.ConvertAsync(input, output, options, Encoding.Latin1);
        using PdfDocument document = PdfDocument.Open(output.ToArray(), PdfOpenOptions.Strict);
        Assert.Equal("café", AllText(document.Pages[0]));
    }

    [Fact]
    public void Stream_Input_Is_Never_Read_More_Than_One_Byte_Past_The_Limit()
    {
        byte[] data = Encoding.ASCII.GetBytes(new string('x', 1_000));
        var options = new HtmlToPdfOptions { MaxHtmlBytes = 4 };

        using var input = new RecordingStream(data);
        Assert.Throws<HtmlToPdfException>(() => HtmlToPdfConverter.Convert(input, Stream.Null, options));
        Assert.True(input.MaxRequested <= 5, $"requested {input.MaxRequested}");
        Assert.True(input.Position <= 5, $"read {input.Position}");

        // Input of exactly the limit is accepted after one extra (empty) read.
        using var exact = new RecordingStream(data.AsSpan(0, 4).ToArray());
        HtmlToPdfConverter.Convert(exact, Stream.Null, options);
        Assert.True(exact.MaxRequested <= 5, $"requested {exact.MaxRequested}");
    }

    [Fact]
    public async Task Async_Stream_Input_Is_Never_Read_More_Than_One_Byte_Past_The_Limit()
    {
        var options = new HtmlToPdfOptions { MaxHtmlBytes = 4 };
        using var input = new RecordingStream(Encoding.ASCII.GetBytes(new string('x', 1_000)));
        await Assert.ThrowsAsync<HtmlToPdfException>(() => HtmlToPdfConverter.ConvertAsync(input, Stream.Null, options));
        Assert.True(input.MaxRequested <= 5, $"requested {input.MaxRequested}");
        Assert.True(input.Position <= 5, $"read {input.Position}");
    }

    [Fact]
    public void Arguments_Are_Validated()
    {
        using var output = new MemoryStream();
        Assert.Throws<ArgumentNullException>(() => HtmlToPdfConverter.Convert((string)null!));
        Assert.Throws<ArgumentNullException>(() => HtmlToPdfConverter.Convert("x", (Stream)null!));
        Assert.Throws<ArgumentNullException>(() => HtmlToPdfConverter.Convert((Stream)null!, output));
        using var readOnly = new MemoryStream([], writable: false);
        Assert.Throws<ArgumentException>(() => HtmlToPdfConverter.Convert("x", readOnly));
    }

    public static TheoryData<string, Action<HtmlToPdfOptions>> InvalidOptions => new()
    {
        { "margin negative", o => o.MarginTop = -1 },
        { "margin NaN", o => o.MarginLeft = double.NaN },
        { "margins too large", o => { o.MarginLeft = 400; o.MarginRight = 400; } },
        { "font size zero", o => o.DefaultFontSize = 0 },
        { "font size huge", o => o.DefaultFontSize = 5000 },
        { "line height zero", o => o.DefaultLineHeight = 0 },
        { "font undefined", o => o.DefaultFont = (PdfStandardFont)99 },
        { "max html bytes", o => o.MaxHtmlBytes = 0 },
        { "max depth zero", o => o.MaxDomDepth = 0 },
        { "max depth huge", o => o.MaxDomDepth = HtmlToPdfOptions.MaxSupportedDomDepth + 1 },
        { "max nodes", o => o.MaxDomNodes = 0 },
        { "max pages", o => o.MaxPages = 0 },
        { "jpeg quality", o => o.ImageEncodingOptions = new PdfImageEncodingOptions { Compression = PdfImageCompression.Jpeg, JpegQuality = 0 } },
    };

    [Theory]
    [MemberData(nameof(InvalidOptions))]
    public void Invalid_Options_Are_Rejected(string name, Action<HtmlToPdfOptions> configure)
    {
        var options = new HtmlToPdfOptions();
        configure(options);
        var ex = Assert.Throws<ArgumentOutOfRangeException>(() => HtmlToPdfConverter.Convert("<p>x", options));
        Assert.Equal("options", ex.ParamName);
        Assert.NotNull(name);
        using var output = new MemoryStream();
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = HtmlToPdfConverter.ConvertAsync("<p>x", output, options); });
    }

    [Fact]
    public void Null_Image_Decode_Limits_Are_Rejected()
    {
        var options = new HtmlToPdfOptions { ImageDecodeLimits = null! };
        Assert.Throws<ArgumentException>(() => HtmlToPdfConverter.Convert("x", options));
    }

    // ---- Resource limits ----

    [Fact]
    public void Deep_Nesting_Within_The_Supported_Maximum_Renders_Without_Stack_Overflow()
    {
        const int Depth = 1000;
        string html = string.Concat(Enumerable.Repeat("<div style='padding-left:0.1pt'>", Depth)) + "deep" + string.Concat(Enumerable.Repeat("<span>", 20)) + "end";
        var options = SmallPage(400, 400);
        options.MaxDomDepth = HtmlToPdfOptions.MaxSupportedDomDepth;
        using PdfDocument document = Open(html, options);
        Assert.Equal("deepend", AllText(document.Pages[0]).Replace(" ", string.Empty, StringComparison.Ordinal));

        string table = string.Concat(Enumerable.Repeat("<table cellspacing=0 cellpadding=0><tr><td>", 200)) + "cell";
        options.MaxDomDepth = 1000;
        using PdfDocument nestedTables = Open(table, options);
        Assert.Single(nestedTables.Pages);
        Assert.Equal(0, Run(nestedTables.Pages[0], "cell").X, 3);
    }

    [Fact]
    public void Dom_Limits_Are_Enforced_By_The_Converter()
    {
        Assert.Throws<HtmlToPdfException>(() => HtmlToPdfConverter.Convert(string.Concat(Enumerable.Repeat("<div>", 300))));
        var options = new HtmlToPdfOptions { MaxDomNodes = 50 };
        var ex = Assert.Throws<HtmlToPdfException>(() => HtmlToPdfConverter.Convert(string.Concat(Enumerable.Repeat("<b>x</b>", 30)), options));
        Assert.Contains("MaxDomNodes", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Huge_Colspans_And_Sizes_Are_Clamped()
    {
        const string Html = "<table><tr><td colspan=999999999 rowspan=99999>x</td></tr></table>"
            + "<div style='width:99999999in;height:1e30pt;margin-left:-99999pt'>y</div>"
            + "<p style='font-size:99999pt'>z</p>";
        var options = SmallPage();
        options.MaxPages = 1_000;
        byte[] pdf = HtmlToPdfConverter.Convert(Html, options);
        using PdfDocument document = PdfDocument.Open(pdf, PdfOpenOptions.Strict);
        Assert.InRange(document.PageCount, 1, 1_000);
    }

    [Fact]
    public void Nested_Huge_Percentage_Widths_Stay_Finite()
    {
        string open = string.Concat(Enumerable.Repeat("<div style='width:100000%;margin-left:100000%;padding-left:100000%'>", 60));
        string html = open + "deep" + string.Concat(Enumerable.Repeat("</div>", 60));
        Exception? ex = Record.Exception(() => HtmlToPdfConverter.Convert(html));
        Assert.True(ex is null or HtmlToPdfException, ex?.ToString());

        string widthOnly = string.Concat(Enumerable.Repeat("<div style='width:100000%'>", 80)) + "deep";
        using PdfDocument document = Open(widthOnly);
        Assert.Equal("deep", AllText(document.Pages[0]));
    }

    [Fact]
    public void Pre_Line_Preserves_Boundary_Spaces_Between_Inline_Elements_And_Trims_Around_Newlines()
    {
        using PdfDocument inlineSpace = Open("<p style='white-space:pre-line'>hello <b>world</b></p>", SmallPage(300, 100));
        PdfPage inlinePage = inlineSpace.Pages[0];
        Assert.Equal("hello world", string.Concat(TextRuns(inlinePage).Select(r => r.Text)));
        Assert.Equal(PdfPageBuilder.MeasureText("hello ", 12), Run(inlinePage, "world").X, 2);

        using PdfDocument withNewline = Open("<p style='white-space:pre-line'>a  \n  b <b>c</b></p>", SmallPage(300, 100));
        PdfPage page = withNewline.Pages[0];
        Assert.Equal(["a", "b ", "c"], TextRuns(page).Select(r => r.Text));
        Assert.True(Run(page, "a").Y > Run(page, "b").Y);
        Assert.Equal(Run(page, "b").Y, Run(page, "c").Y, 2);
    }

    [Fact]
    public void Border_Box_Image_Max_Width_Includes_Padding_And_Border()
    {
        string png = PngDataUri(SolidImage(200, 100, Red));
        using PdfDocument document = Open(
            $"<img src='{png}' style='display:block;box-sizing:border-box;padding:10pt;border:5pt solid #0000ff;max-width:100pt'>",
            SmallPage(200, 200));
        RasterImage raster = Render(document.Pages[0]);

        // Border-box max-width is 100pt: right border sits around x=95..100, and x=105 must be outside (white).
        Assert.True(IsBlue(PixelFromTop(raster, 97, 25)));
        Assert.True(Near(PixelFromTop(raster, 105, 25), RgbaColor.White));
    }

    [Fact]
    public void Representative_Document_Renders_Without_Warnings()
    {
        string png = PngDataUri(SolidImage(10, 10, Green));
        string html = $$"""
            <!DOCTYPE html>
            <html><head><title>Invoice</title>
            <style>
              @page { size: letter; margin: 0.5in }
              body { font-family: Georgia, serif; color: #222 }
              h1 { color: #036; border-bottom: 2px solid #036 }
              .total td { font-weight: bold; background: #eef }
              table { width: 100%; border-collapse: collapse }
              th, td { border: 1px solid #999; padding: 4px 6px }
              th { background: #036; color: white }
              .note { font-size: 9pt; color: gray; break-inside: avoid }
            </style></head>
            <body>
              <h1>Invoice <small>#1234</small></h1>
              <p><img src="{{png}}" width="20" height="20" alt="logo"> Acme &mdash; <a href="https://example.com">example.com</a></p>
              <table><thead><tr><th>Item</th><th>Qty</th><th style="text-align:right">Price</th></tr></thead>
              <tbody><tr><td>Widget</td><td>2</td><td align=right>$10.00</td></tr>
              <tr class="total"><td colspan=2>Total</td><td align=right>$20.00</td></tr></tbody></table>
              <ul><li>One<li>Two</ul><ol><li>First</ol>
              <p class="note">Thank you!</p>
            </body></html>
            """;
        using PdfDocument document = Open(html);
        PdfPage page = Assert.Single(document.Pages);
        Assert.Equal(36, Run(page, "Invoice").X, 1);
        Assert.Equal("F5", Run(page, "Widget").Font);
        Assert.Equal((1.0, 1.0, 1.0), (Run(page, "Item").R, Run(page, "Item").G, Run(page, "Item").B));
        Assert.Single(page.ExtractImages());
        Render(page);
    }

    /// <summary>A read-only stream that records the largest read size requested.</summary>
    private sealed class RecordingStream(byte[] data) : MemoryStream(data, writable: false)
    {
        public int MaxRequested { get; private set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            MaxRequested = Math.Max(MaxRequested, count);
            return base.Read(buffer, offset, count);
        }

        public override int Read(Span<byte> buffer)
        {
            MaxRequested = Math.Max(MaxRequested, buffer.Length);
            return base.Read(buffer);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            MaxRequested = Math.Max(MaxRequested, count);
            return base.ReadAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            MaxRequested = Math.Max(MaxRequested, buffer.Length);
            return base.ReadAsync(buffer, cancellationToken);
        }
    }

    private sealed class NonSeekableStream(byte[] data) : Stream
    {
        private readonly MemoryStream _inner = new(data);

        public long BytesRead { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = _inner.Read(buffer, offset, count);
            BytesRead += read;
            return read;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
