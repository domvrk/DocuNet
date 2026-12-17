using System.Diagnostics;
using System.Text;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Pdf.Html;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.HtmlTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>Regression tests for the code-review findings on the HTML-to-PDF converter (resource bounds and edge cases).</summary>
public sealed class HtmlReviewRegressionTests
{
    /// <summary>
    /// A hang guard for parsing steps that no work budget covers, so only elapsed time can reveal quadratic behavior. They take
    /// milliseconds; the limit is deliberately far above that.
    /// </summary>
    private static readonly TimeSpan Fast = TimeSpan.FromSeconds(10);

    // ---- Long words: linear wrapping, early MaxPages ----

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

    // ---- CSS work budget ----

    [Trait("Category", "Timing")] // GC- or scheduling-sensitive; filter with --filter "Category!=Timing" on noisy machines
    [Fact]
    public void Statement_At_Rules_Are_Parsed_In_Linear_Time()
    {
        string imports = string.Concat(Enumerable.Repeat("@import \"x.css\";", 60_000));
        var watch = Stopwatch.StartNew();
        ComputedStyle style = StyleOf("<style>" + imports + "#t{color:red}</style><p id=t>x", "t");
        watch.Stop();

        Assert.Equal(new RgbaColor(255, 0, 0), style.Color);
        Assert.True(watch.Elapsed < Fast, $"took {watch.Elapsed}");
    }

    [Fact]
    public void Too_Many_Accepted_Rules_Exceed_MaxCssWork()
    {
        string css = string.Concat(Enumerable.Repeat(".a{color:red}", 2_000));
        var options = new HtmlToPdfOptions { MaxCssWork = 1_000 };
        HtmlToPdfException ex = Assert.Throws<HtmlToPdfException>(() => HtmlToPdfConverter.Convert("<style>" + css + "</style><p>x", options));
        Assert.Contains("MaxCssWork", ex.Message, StringComparison.Ordinal);

        options.MaxCssWork = 100_000;
        HtmlToPdfConverter.Convert("<style>" + css + "</style><p>x", options);
    }

    [Fact]
    public void Rules_Matching_Every_Element_Exceed_MaxCssWork()
    {
        // Few rules (cheap to parse) times many elements: the selector matching and cascade work is what is bounded.
        string css = string.Concat(Enumerable.Repeat("*{color:red}", 50));
        string body = string.Concat(Enumerable.Repeat("<span>x</span>", 2_000));
        var options = new HtmlToPdfOptions { MaxCssWork = 50_000 };
        HtmlToPdfException ex = Assert.Throws<HtmlToPdfException>(() => HtmlToPdfConverter.Convert("<style>" + css + "</style>" + body, options));
        Assert.Contains("MaxCssWork", ex.Message, StringComparison.Ordinal);

        options.MaxCssWork = 1_000_000;
        HtmlToPdfConverter.Convert("<style>" + css + "</style>" + body, options);
    }

    [Fact]
    public void A_Declaration_Block_Is_Cascaded_Once_When_Several_Selectors_Of_Its_List_Match()
    {
        const int Count = 500;
        long WorkFor(string selectorList)
        {
            var options = new HtmlToPdfOptions();
            var budget = new HtmlConversionBudget(options);
            HtmlDocument document = Parse("<style>" + selectorList + "{color:red;margin:0}</style><p id=t>x");
            var resolver = new StyleResolver(document, options, budget);
            ComputedStyle style = resolver.Compute(ById(document, "t"), resolver.RootParent);

            Assert.Equal(new RgbaColor(255, 0, 0), style.Color);
            Assert.Equal(0, style.Margin.Top.Value);
            return budget.CssWork;
        }

        long single = WorkFor("p");
        long many = WorkFor(string.Join(",", Enumerable.Repeat("p", Count)));

        // Each extra selector costs one unit to accept and one matching step; its 5 declarations are not cascaded again.
        Assert.Equal(single + (2L * (Count - 1)), many);
    }

    [Fact]
    public void The_Strongest_Matching_Selector_Of_A_List_Decides_Its_Cascade_Position()
    {
        ComputedStyle style = StyleOf("<style>#t, p { color: red } p { color: blue }</style><p id=t>x", "t");
        Assert.Equal(new RgbaColor(255, 0, 0), style.Color);
    }

    // ---- Attributes ----

    [Trait("Category", "Timing")] // GC- or scheduling-sensitive; filter with --filter "Category!=Timing" on noisy machines
    [Fact]
    public void An_Element_With_Many_Attributes_Parses_In_Linear_Time_First_Wins()
    {
        const int Count = 60_000;
        var html = new StringBuilder("<p id=t");
        for (int i = 0; i < Count; i++)
        {
            html.Append(" a").Append(i).Append("=v").Append(i);
        }

        html.Append(" a0=dup a59999=dup>x");
        var watch = Stopwatch.StartNew();
        HtmlDocument document = HtmlParser.Parse(html.ToString(), 256, 1_000_000);
        watch.Stop();

        HtmlElement p = ById(document, "t");
        Assert.Equal(Count + 1, p.Attributes.Count);
        Assert.Equal("id", p.Attributes[0].Key);
        Assert.Equal("a1", p.Attributes[2].Key);
        Assert.Equal("v0", p.GetAttribute("a0"));
        Assert.Equal("v59999", p.GetAttribute("a59999"));
        Assert.Equal("v31234", p.GetAttribute("a31234"));
        Assert.Null(p.GetAttribute("a60000"));
        Assert.True(watch.Elapsed < Fast, $"took {watch.Elapsed}");
    }

    [Fact]
    public void Attributes_Count_Against_MaxDomNodes()
    {
        string attributes = string.Concat(Enumerable.Range(0, 200).Select(i => $" a{i}=1"));
        HtmlToPdfException ex = Assert.Throws<HtmlToPdfException>(() => HtmlParser.Parse("<p" + attributes + ">x", 256, 100));
        Assert.Contains("MaxDomNodes", ex.Message, StringComparison.Ordinal);
        HtmlParser.Parse("<p" + attributes + ">x", 256, 300);
    }

    // ---- Cumulative image budget ----

    [Fact]
    public void Decoded_Images_Share_A_Conversion_Wide_Pixel_Budget()
    {
        // 10 x 10 RGB(A) images decode to 300 or 400 pixel bytes each: two fit in 850 bytes, three do not.
        string[] uris =
        [
            PngDataUri(SolidImage(10, 10, new RgbaColor(255, 0, 0))),
            PngDataUri(SolidImage(10, 10, new RgbaColor(0, 255, 0))),
            PngDataUri(SolidImage(10, 10, new RgbaColor(0, 0, 255))),
        ];
        var options = new HtmlToPdfOptions { ImageDecodeLimits = new ImageDecodeLimits { MaxTotalPixelBytes = 850 } };

        // The same source many times is decoded (and charged) once.
        string repeated = string.Concat(Enumerable.Repeat($"<img src='{uris[0]}'>", 20)) + $"<img src='{uris[1]}'>";
        using (PdfDocument document = PdfDocument.Open(HtmlToPdfConverter.Convert(repeated, options), PdfOpenOptions.Strict))
        {
            Assert.Single(document.Pages);
        }

        string three = string.Concat(uris.Select(u => $"<img src='{u}' alt=fallback>"));
        HtmlToPdfException ex = Assert.Throws<HtmlToPdfException>(() => HtmlToPdfConverter.Convert(three, options));
        Assert.Contains("MaxTotalPixelBytes", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Malformed_Or_Unresolved_Images_Still_Fall_Back_To_Alt_Text()
    {
        var options = new HtmlToPdfOptions { ImageDecodeLimits = new ImageDecodeLimits { MaxTotalPixelBytes = 1 } };
        using PdfDocument document = Open("<img src='data:image/png;base64,AAAA' alt=one> <img src='missing.png' alt=two>", options);
        Assert.Equal("one two", AllText(document.Pages[0]));
    }

    // ---- Tables ----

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

    // ---- Pagination ----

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
    public void Template_End_Tags_And_Body_Tags_Inside_A_Template_Do_Not_Escape_It()
    {
        HtmlDocument parsed = Parse("<head><template><p>a</head></body><body class=x><br></br><title>T</title></template></head><body>B</body>");
        HtmlElement template = Find(parsed.Root, e => e.Name == "template")!;
        Assert.Equal("head", template.Parent!.Name);
        Assert.Null(parsed.Title);
        HtmlElement body = Find(parsed.Root, e => e.Name == "body")!;
        Assert.Null(body.GetAttribute("class"));
        Assert.Equal("B", TextOf(body));
    }

    // ---- Geometry bounds ----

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

    // ---- Stream input ----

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

    // ---- Charset sniffing ----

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

    // ---- Cascade ----

    [Fact]
    public void CurrentColor_Uses_The_Elements_Own_Color_Whatever_The_Declaration_Order()
    {
        var red = new RgbaColor(255, 0, 0);
        Assert.Equal(red, StyleOf("<p id=t style='color:red;background-color:currentColor'>x", "t").BackgroundColor);
        Assert.Equal(red, StyleOf("<p id=t style='background-color:currentColor;color:red'>x", "t").BackgroundColor);
        Assert.Equal(red, StyleOf("<style>p{background-color:currentcolor}</style><p id=t style='color:red'>x", "t").BackgroundColor);
        ComputedStyle bordered = StyleOf("<p id=t style='border:1px solid currentColor;color:red'>x", "t");
        Assert.Equal(red, bordered.BorderColor(0));
    }

    [Fact]
    public void Important_Page_Declarations_Win_Over_Later_Normal_Ones()
    {
        using (PdfDocument document = Open("<style>@page { size: A4 !important } @page { size: letter }</style><p>x"))
        {
            PdfPage page = document.Pages[0];
            Assert.Equal((595.0, 842.0), (Math.Round(page.MediaBox.Width), Math.Round(page.MediaBox.Height)));
        }

        using (PdfDocument document = Open("<style>@page { size: 200pt 300pt; margin: 10pt !important } @page { margin: 50pt }</style><p style='margin:0'>x"))
        {
            TextRun run = Run(document.Pages[0], "x");
            Assert.Equal(10, run.X, 3);
        }
    }

    // ---- MaxDomDepth on leaves ----

    [Theory]
    [InlineData("<img>")]
    [InlineData("<style></style>")]
    [InlineData("<span/>")]
    public void Leaf_Elements_Are_Held_To_MaxDomDepth(string leaf)
    {
        // body is depth 1, the div depth 2: a leaf inside the div is depth 3.
        HtmlParser.Parse(leaf, maxDepth: 2, maxNodes: 1_000);
        HtmlParser.Parse("<div>" + leaf + "</div>", maxDepth: 3, maxNodes: 1_000);
        HtmlToPdfException ex = Assert.Throws<HtmlToPdfException>(() => HtmlParser.Parse("<div>" + leaf + "</div>", maxDepth: 2, maxNodes: 1_000));
        Assert.Contains("MaxDomDepth", ex.Message, StringComparison.Ordinal);
    }

    // ---- Cancellation ----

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
    public void Parsing_Observes_Cancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => HtmlParser.Parse("<p>x", 256, 100, cts.Token));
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
}
