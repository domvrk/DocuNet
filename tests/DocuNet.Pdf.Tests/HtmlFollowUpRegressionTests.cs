using System.Diagnostics;
using System.Text;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Imaging.Png;
using DocuNet.Imaging.Tiff;
using DocuNet.Pdf.Html;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.HtmlTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>Regression tests for the follow-up code-review findings on the HTML-to-PDF converter.</summary>
public sealed class HtmlFollowUpRegressionTests
{
    private static readonly TimeSpan Fast = TimeSpan.FromSeconds(10);

    // ---- 1. Lines that do not advance the flow ----

    [Fact]
    public void Zero_Line_Height_Wrapped_Text_Is_Bounded_By_The_Line_Limit()
    {
        // With line-height: 0 every wrapped line sits at the same y, so MaxPages alone would never stop it.
        HtmlToPdfOptions options = SmallPage(width: 20, height: 400);
        options.MaxPages = 1;
        string html = "<p style='margin:0;line-height:0'>" + new string('W', 200_000) + "</p>";

        var watch = Stopwatch.StartNew();
        HtmlToPdfException ex = Assert.Throws<HtmlToPdfException>(() => HtmlToPdfConverter.Convert(html, options));
        watch.Stop();
        Assert.Contains("line boxes", ex.Message, StringComparison.Ordinal);
        Assert.Contains("MaxPages", ex.Message, StringComparison.Ordinal);
        Assert.True(watch.Elapsed < Fast, $"took {watch.Elapsed}");
    }

    [Fact]
    public void Ordinary_Zero_Line_Height_Text_Still_Converts()
    {
        using PdfDocument document = Open("<p style='margin:0;line-height:0'>one two three</p>", SmallPage());
        Assert.Contains("one", AllText(document.Pages[0]), StringComparison.Ordinal);
    }

    // ---- 2. MaxCssWork charged during selector matching ----

    [Fact]
    public void MaxCssWork_Stops_Promptly_On_An_Element_With_Many_Classes()
    {
        const int Count = 5_000;
        string classes = string.Join(' ', Enumerable.Range(0, Count).Select(i => "c" + i));
        string css = string.Concat(Enumerable.Range(0, Count).Select(i => $".c{i}{{color:red}}"));
        var options = new HtmlToPdfOptions { MaxCssWork = 200_000 };

        long work = ComputeUntilBudgetExceeded($"<style>{css}</style><p id=t class='{classes}'>x", options);

        // Each class test is charged (a search of the class list) as it runs, so the budget trips within one test of the limit.
        Assert.InRange(work, options.MaxCssWork + 1, options.MaxCssWork + Count + 1);
    }

    [Fact]
    public void MaxCssWork_Stops_Promptly_On_An_Element_Matching_Many_Rules()
    {
        string css = string.Concat(Enumerable.Repeat(".a{color:red}", 100_000)); // 200 000 units to parse
        var options = new HtmlToPdfOptions { MaxCssWork = 300_000 };

        long work = ComputeUntilBudgetExceeded($"<style>{css}</style><p id=t class=a>x", options);

        // Before, matching ran over every rule and the whole element was charged afterwards (far past the limit).
        Assert.InRange(work, options.MaxCssWork + 1, options.MaxCssWork + 10);
    }

    // ---- 3. Statement at-rules with an unquoted url(...) ----

    [Fact]
    public void A_Semicolon_Or_Braces_Inside_An_Unquoted_Import_Url_Do_Not_End_The_At_Rule()
    {
        ComputedStyle style = StyleOf("<style>@import url(data:text/css;charset=utf-8,body{}); p { color: red; }</style><p id=t>x", "t");
        Assert.Equal(new RgbaColor(255, 0, 0), style.Color);

        ComputedStyle quoted = StyleOf("<style>@import url(\"a;b.css\"); @charset \"utf-8\"; p { color: blue; }</style><p id=t>x", "t");
        Assert.Equal(new RgbaColor(0, 0, 255), quoted.Color);
    }

    // ---- 4. Image pixel budget: decoded under the remaining budget, the same for every format ----

    [Theory]
    [InlineData("png")]
    [InlineData("tiff")]
    public void An_Image_Over_The_Whole_Pixel_Budget_Throws_Whatever_Its_Format(string format)
    {
        // 100 x 100 RGB decodes to 30 000 pixel bytes: more than the whole budget.
        var options = new HtmlToPdfOptions { ImageDecodeLimits = new ImageDecodeLimits { MaxTotalPixelBytes = 20_000 } };
        string uri = DataUri(Gradient(100, 100), format);

        HtmlToPdfException ex = Assert.Throws<HtmlToPdfException>(() => HtmlToPdfConverter.Convert($"<img src='{uri}' alt=fallback>", options));
        Assert.Contains("MaxTotalPixelBytes", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("png")]
    [InlineData("tiff")]
    public void An_Image_Over_The_Remaining_Pixel_Budget_Throws_Whatever_Its_Format(string format)
    {
        // A 10 x 10 RGB image (300 bytes) first; then 30 000 bytes no longer fit in the 30 100 byte budget.
        var options = new HtmlToPdfOptions { ImageDecodeLimits = new ImageDecodeLimits { MaxTotalPixelBytes = 30_100 } };
        string small = DataUri(Gradient(10, 10), format);
        string large = DataUri(Gradient(100, 100), format);

        using (PdfDocument document = Open($"<img src='{large}'>", options))
        {
            Assert.Single(document.Pages[0].GetImageXObjects()); // alone it fits
        }

        HtmlToPdfException ex = Assert.Throws<HtmlToPdfException>(
            () => HtmlToPdfConverter.Convert($"<img src='{small}'><img src='{large}' alt=fallback>", options));
        Assert.Contains("MaxTotalPixelBytes", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("png")]
    [InlineData("tiff")]
    public void An_Image_Over_A_Per_Image_Limit_Falls_Back_To_Alt_Text_Whatever_Its_Format(string format)
    {
        var options = new HtmlToPdfOptions { ImageDecodeLimits = new ImageDecodeLimits { MaxPixelBufferBytes = 1_000 } };
        using PdfDocument document = Open($"<img src='{DataUri(Gradient(100, 100), format)}' alt=fallback>", options);
        Assert.Empty(document.Pages[0].GetImageXObjects());
        Assert.Equal("fallback", AllText(document.Pages[0]));
    }

    // ---- 5. A row moved to a fresh page below the leading border-spacing ----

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

    // ---- 6. break-after inside a table cell ----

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

    // ---- 7. <template> stays inert ----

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

    // ---- 8. <meta charset> sniffing ----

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

    // ---- 9. The winning @page size ----

    [Fact]
    public void An_Important_Auto_Page_Size_Resolves_Against_The_Options_Not_An_Overridden_Size()
    {
        var options = new HtmlToPdfOptions { PageSize = PdfPageSize.Letter };
        using (PdfDocument document = Open("<style>@page { size: A4; } @page { size: auto !important; }</style><p>x", options))
        {
            PdfPage page = document.Pages[0];
            Assert.Equal((612.0, 792.0), (Math.Round(page.MediaBox.Width), Math.Round(page.MediaBox.Height)));
        }

        using (PdfDocument document = Open("<style>@page { size: A4; } @page { size: landscape !important; }</style><p>x", options))
        {
            PdfPage page = document.Pages[0];
            Assert.Equal((792.0, 612.0), (Math.Round(page.MediaBox.Width), Math.Round(page.MediaBox.Height)));
        }
    }

    // ---- 10. Cancellation while painting ----

    [Fact]
    public void Painting_Observes_Cancellation_Between_The_Items_Of_A_Page()
    {
        // One page of large, distinct images, each slow to encode; cancellation is requested once box building is
        // done, so it arrives while the page is painted (encoding the images), not only between pages.
        var random = new Random(1);
        RasterImage[] images = [.. Enumerable.Range(0, 12).Select(_ => Noise(random, 1_200, 1_200))];
        using var cts = new CancellationTokenSource();
        int next = 0;
        var options = new HtmlToPdfOptions
        {
            ImageResolver = _ =>
            {
                RasterImage image = images[next++];
                if (next == images.Length)
                {
                    cts.CancelAfter(TimeSpan.FromMilliseconds(100));
                }

                return image;
            },
        };
        string html = string.Concat(Enumerable.Range(0, images.Length).Select(i => $"<img src='i{i}.png' style='width:20pt;height:20pt'>"));

        Assert.ThrowsAny<OperationCanceledException>(() => HtmlRenderer.Render(html, options, cts.Token));
    }

    // ---- Helpers ----

    /// <summary>Computes the style of the element <c>t</c>, which must exceed the CSS budget; returns the work charged by then.</summary>
    private static long ComputeUntilBudgetExceeded(string html, HtmlToPdfOptions options)
    {
        HtmlDocument document = Parse(html);
        var budget = new HtmlConversionBudget(options);
        var resolver = new StyleResolver(document, options, budget);
        HtmlElement target = ById(document, "t");

        var watch = Stopwatch.StartNew();
        HtmlToPdfException ex = Assert.Throws<HtmlToPdfException>(() => resolver.Compute(target, resolver.RootParent));
        watch.Stop();
        Assert.Contains("MaxCssWork", ex.Message, StringComparison.Ordinal);
        Assert.True(watch.Elapsed < Fast, $"took {watch.Elapsed}");
        return budget.CssWork;
    }

    private static RasterImage Gradient(int width, int height)
    {
        var image = new RasterImage(width, height, PixelFormat.Rgb24);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                image.SetPixel(x, y, new RgbaColor((byte)(x * 2), (byte)(y * 2), (byte)(x + y)));
            }
        }

        return image;
    }

    private static RasterImage Noise(Random random, int width, int height)
    {
        var image = new RasterImage(width, height, PixelFormat.Rgb24);
        random.NextBytes(image.Data);
        return image;
    }

    private static string DataUri(RasterImage image, string format)
    {
        using var stream = new MemoryStream();
        IFormatCodec codec = format == "tiff" ? new TiffCodec() : new PngCodec();
        codec.Encode(Document.FromRaster(image), stream);
        return $"data:image/{format};base64," + Convert.ToBase64String(stream.ToArray());
    }
}
