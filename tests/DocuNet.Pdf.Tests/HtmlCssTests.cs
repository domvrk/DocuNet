using System.Diagnostics;
using DocuNet.Core.Imaging;
using DocuNet.Pdf.Html;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.HtmlTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>Tests for CSS value parsing, selectors and the cascade.</summary>
public sealed class HtmlCssTests
{
    /// <summary>
    /// A hang guard for parsing steps that no work budget covers, so only elapsed time can reveal quadratic behavior. They take
    /// milliseconds; the limit is deliberately far above that.
    /// </summary>
    private static readonly TimeSpan Fast = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData("12pt", 12)]
    [InlineData("16px", 12)]
    [InlineData("1in", 72)]
    [InlineData("2.54cm", 72)]
    [InlineData("25.4mm", 72)]
    [InlineData("1pc", 12)]
    [InlineData("2em", 20)]
    [InlineData("1.5rem", 24)]
    [InlineData("0", 0)]
    [InlineData("-4pt", -4)]
    [InlineData(".5in", 36)]
    [InlineData("+3PX", 2.25)]
    public void Lengths_Are_Converted_To_Points(string text, double expected)
    {
        Assert.True(CssValues.TryParseLength(text, fontSize: 10, rootFontSize: 16, out CssLength length));
        Assert.Equal(CssLengthKind.Points, length.Kind);
        Assert.Equal(expected, length.Value, 6);
    }

    [Fact]
    public void Percentages_Resolve_Against_Their_Basis()
    {
        Assert.True(CssValues.TryParseLength("25%", 12, 12, out CssLength length));
        Assert.Equal(CssLengthKind.Percent, length.Kind);
        Assert.Equal(50, length.Resolve(200), 6);
    }

    [Theory]
    [InlineData("12")]
    [InlineData("px")]
    [InlineData("12 px")]
    [InlineData("1e999px")]
    [InlineData("abc")]
    [InlineData("")]
    public void Invalid_Lengths_Are_Rejected(string text)
    {
        Assert.False(CssValues.TryParseLength(text, 12, 12, out _));
    }

    [Fact]
    public void Unitless_Pixels_Are_Allowed_For_Presentational_Attributes()
    {
        Assert.True(CssValues.TryParseLength("100", 12, 12, out CssLength length, unitlessPixels: true));
        Assert.Equal(75, length.Value, 6);
    }

    [Theory]
    [InlineData("#f00", 255, 0, 0, 255)]
    [InlineData("#F008", 255, 0, 0, 136)]
    [InlineData("#336699", 0x33, 0x66, 0x99, 255)]
    [InlineData("#33669980", 0x33, 0x66, 0x99, 0x80)]
    [InlineData("rgb(10, 20, 30)", 10, 20, 30, 255)]
    [InlineData("rgba(10,20,30,0.5)", 10, 20, 30, 128)]
    [InlineData("rgb(100%, 0%, 50%)", 255, 0, 128, 255)]
    [InlineData("rgb(10 20 30 / 25%)", 10, 20, 30, 64)]
    [InlineData("hsl(120, 100%, 50%)", 0, 255, 0, 255)]
    [InlineData("transparent", 0, 0, 0, 0)]
    [InlineData("Navy", 0, 0, 128, 255)]
    [InlineData("rebeccapurple", 102, 51, 153, 255)]
    [InlineData("currentColor", 1, 2, 3, 255)]
    public void Colors_Are_Parsed(string text, int r, int g, int b, int a)
    {
        Assert.True(CssValues.TryParseColor(text, new RgbaColor(1, 2, 3), out RgbaColor color));
        Assert.Equal(new RgbaColor((byte)r, (byte)g, (byte)b, (byte)a), color);
    }

    [Theory]
    [InlineData("#12")]
    [InlineData("#ggg")]
    [InlineData("rgb(1,2)")]
    [InlineData("notacolor")]
    [InlineData("")]
    public void Invalid_Colors_Are_Rejected(string text)
    {
        Assert.False(CssValues.TryParseColor(text, RgbaColor.Black, out _));
    }

    [Theory]
    [InlineData("p", 1)]
    [InlineData("*", 0)]
    [InlineData(".a", 256)]
    [InlineData("#x", 65536)]
    [InlineData("div p.a.b", 2 + 512)]
    [InlineData("#x > ul li:first-child", 65536 + 2 + 256)]
    [InlineData("a[href]", 1 + 256)]
    public void Specificity_Is_Ids_Then_Classes_Then_Tags(string selector, int expected)
    {
        Assert.Equal(expected, Assert.Single(CssSelector.ParseList(selector)!).Specificity);
    }

    [Theory]
    [InlineData("p::before")]
    [InlineData("a:hover")]
    [InlineData("p:nth-child(2)")]
    [InlineData("p,")]
    [InlineData(">p")]
    [InlineData("p >")]
    [InlineData("")]
    public void Unsupported_Or_Invalid_Selectors_Invalidate_The_Whole_List(string selector)
    {
        Assert.Null(CssSelector.ParseList("div, " + selector));
    }

    [Fact]
    public void Selectors_Match_Combinators_And_Compounds()
    {
        HtmlDocument document = Parse(
            "<div id=outer class='box main'><ul><li id=first class=item>a</li><li id=second class='item last'>b</li></ul>"
            + "<p id=direct>c</p><span><p id=nested>d</p></span><a id=link href=x>e</a><a id=anchor>f</a></div>");
        static bool Matches(HtmlDocument doc, string selector, string id) =>
            Assert.Single(CssSelector.ParseList(selector)!).Matches(ById(doc, id));

        Assert.True(Matches(document, "li", "first"));
        Assert.True(Matches(document, "*", "first"));
        Assert.True(Matches(document, ".item.last", "second"));
        Assert.False(Matches(document, ".item.last", "first"));
        Assert.True(Matches(document, "#outer li", "first"));
        Assert.True(Matches(document, "div.box.main > p", "direct"));
        Assert.False(Matches(document, "div > p", "nested"));
        Assert.True(Matches(document, "div p", "nested"));
        Assert.True(Matches(document, "li + li", "second"));
        Assert.False(Matches(document, "li + li", "first"));
        Assert.True(Matches(document, "ul ~ span p", "nested"));
        Assert.True(Matches(document, "li:first-child", "first"));
        Assert.True(Matches(document, "li:last-child", "second"));
        Assert.True(Matches(document, "a[href]", "link"));
        Assert.False(Matches(document, "a[href]", "anchor"));
        Assert.True(Matches(document, "a[href=x]", "link"));
        Assert.True(Matches(document, "[class~=last]", "second"));
        Assert.True(Matches(document, "a:link", "link"));
        Assert.False(Matches(document, "a:link", "anchor"));
        Assert.False(Matches(document, "LI#FIRST", "first")); // ids are case-sensitive
    }

    [Fact]
    public void Higher_Specificity_Wins_Regardless_Of_Order()
    {
        ComputedStyle style = StyleOf("<style>#t { color: red } p.c { color: blue } p { color: green }</style><p id=t class=c>x", "t");
        Assert.Equal(new RgbaColor(255, 0, 0), style.Color);
    }

    [Fact]
    public void Later_Rules_Win_At_Equal_Specificity()
    {
        ComputedStyle style = StyleOf("<style>.a { color: red } .b { color: blue }</style><p id=t class='b a'>x", "t");
        Assert.Equal(new RgbaColor(0, 0, 255), style.Color);
    }

    [Fact]
    public void The_Strongest_Matching_Selector_Of_A_List_Decides_Its_Cascade_Position()
    {
        ComputedStyle style = StyleOf("<style>#t, p { color: red } p { color: blue }</style><p id=t>x", "t");
        Assert.Equal(new RgbaColor(255, 0, 0), style.Color);
    }

    [Fact]
    public void Inline_Style_Beats_Author_Rules_And_Important_Beats_Inline()
    {
        Assert.Equal(new RgbaColor(0, 128, 0), StyleOf("<style>#t { color: red }</style><p id=t style='color: green'>x", "t").Color);
        Assert.Equal(new RgbaColor(255, 0, 0), StyleOf("<style>#t { color: red !important }</style><p id=t style='color: green'>x", "t").Color);
        Assert.Equal(new RgbaColor(0, 128, 0), StyleOf("<style>#t { color: red !important }</style><p id=t style='color: green !important'>x", "t").Color);
        Assert.Equal(new RgbaColor(255, 0, 0), StyleOf("<style>p { color: red !important } #t { color: blue }</style><p id=t>x", "t").Color);
    }

    [Fact]
    public void Author_Rules_Override_The_User_Agent_Sheet()
    {
        ComputedStyle style = StyleOf("<style>h1 { font-size: 10pt; font-weight: normal } b { font-weight: 400 }</style><h1 id=t>x", "t");
        Assert.Equal(10, style.FontSize, 6);
        Assert.False(style.Bold);
    }

    [Fact]
    public void Invalid_Declarations_Fall_Back_To_Earlier_Valid_Ones()
    {
        ComputedStyle style = StyleOf("<p id=t style='color: blue; color: nonsense; width: 10px; width: -; margin-left: 5pt'>x", "t");
        Assert.Equal(new RgbaColor(0, 0, 255), style.Color);
        Assert.Equal(7.5, style.Width.Value, 6);
        Assert.Equal(5, style.Margin.Left.Value, 6);
    }

    [Fact]
    public void Inherited_Properties_Flow_To_Descendants_But_Box_Properties_Do_Not()
    {
        const string Html = "<div style='color: #123456; font-size: 20pt; font-family: Times; text-align: center; line-height: 2; "
            + "background: yellow; border: 1px solid red; margin: 7pt; padding: 3pt; width: 50pt'><span id=t>x</span></div>";
        ComputedStyle style = StyleOf(Html, "t");
        Assert.Equal(new RgbaColor(0x12, 0x34, 0x56), style.Color);
        Assert.Equal(20, style.FontSize, 6);
        Assert.Equal(FontFamilyKind.Serif, style.FontFamily);
        Assert.Equal(PdfStandardFont.TimesRoman, style.Font);
        Assert.Equal(TextAlignKind.Center, style.TextAlign);
        Assert.Equal(40, style.LineHeight, 6);
        Assert.Equal(RgbaColor.Transparent, style.BackgroundColor);
        Assert.False(style.HasBorder);
        Assert.Equal(0, style.Margin.Top.Value);
        Assert.True(style.Width.IsAuto);
    }

    [Fact]
    public void Inherit_Initial_And_Unset_Keywords_Are_Supported()
    {
        Assert.Equal(new RgbaColor(0, 0, 255, 255), StyleOf("<div style='background-color: blue'><p id=t style='background-color: inherit'>x", "t").BackgroundColor);
        Assert.Equal(RgbaColor.Black, StyleOf("<div style='color: red'><p id=t style='color: initial'>x", "t").Color);
        Assert.Equal(new RgbaColor(255, 0, 0), StyleOf("<div style='color: red'><p id=t style='color: unset'>x", "t").Color);
    }

    [Fact]
    public void Relative_Font_Sizes_Resolve_Against_The_Parent()
    {
        Assert.Equal(15, StyleOf("<div style='font-size: 10pt'><p id=t style='font-size: 150%'>x", "t").FontSize, 6);
        Assert.Equal(20, StyleOf("<div style='font-size: 10pt'><p id=t style='font-size: 2em'>x", "t").FontSize, 6);
        Assert.Equal(24, StyleOf("<div style='font-size: 10pt'><p id=t style='font-size: 2rem'>x", "t").FontSize, 6);
        Assert.Equal(24, StyleOf("<h1 id=t>x", "t").FontSize, 6);
        Assert.Equal(18, StyleOf("<p id=t style='font-size: x-large'>x", "t").FontSize, 6);
        Assert.Equal(12, StyleOf("<p id=t style='margin-top: 1em; font-size: 12pt'>x", "t").Margin.Top.Value, 6);
    }

    [Fact]
    public void Options_Set_The_Root_Font_Color_And_Line_Height()
    {
        var options = new HtmlToPdfOptions
        {
            DefaultFont = PdfStandardFont.Courier,
            DefaultFontSize = 9,
            DefaultTextColor = new RgbaColor(10, 20, 30),
            DefaultLineHeight = 2,
        };
        ComputedStyle style = StyleOf("<p id=t>x", "t", options);
        Assert.Equal(PdfStandardFont.Courier, style.Font);
        Assert.Equal(9, style.FontSize, 6);
        Assert.Equal(new RgbaColor(10, 20, 30), style.Color);
        Assert.Equal(18, style.LineHeight, 6);
        Assert.Equal(PdfStandardFont.TimesBoldItalic, StyleOf("<p id=t style='font: italic bold 10pt Georgia, serif'>x", "t").Font);
    }

    [Fact]
    public void Shorthands_Expand_To_Longhands()
    {
        ComputedStyle style = StyleOf(
            "<div id=t style='margin: 1pt 2pt 3pt; padding: 4pt 5pt; border: 2pt dashed #00ff00; border-left: none; background: #abcdef url(x.png) no-repeat'>x",
            "t");
        Assert.Equal(new Sides<CssLength>(CssLength.Points(1), CssLength.Points(2), CssLength.Points(3), CssLength.Points(2)), style.Margin);
        Assert.Equal(new Sides<CssLength>(CssLength.Points(4), CssLength.Points(5), CssLength.Points(4), CssLength.Points(5)), style.Padding);
        Assert.Equal(2, style.BorderWidth(0), 6);
        Assert.Equal(new RgbaColor(0, 255, 0), style.BorderColor(1));
        Assert.Equal(0, style.BorderWidth(3));
        Assert.Equal(new RgbaColor(0xab, 0xcd, 0xef), style.BackgroundColor);
    }

    [Fact]
    public void Border_Width_Is_Zero_Without_A_Style_And_Keywords_Are_Supported()
    {
        Assert.False(StyleOf("<div id=t style='border-width: 5pt'>x", "t").HasBorder);
        Assert.Equal(0.75, StyleOf("<div id=t style='border: thin solid'>x", "t").BorderWidth(0), 6);
        Assert.Equal(new RgbaColor(255, 0, 0), StyleOf("<div id=t style='color: red; border: thick solid'>x", "t").BorderColor(0));
    }

    [Fact]
    public void Display_Visibility_And_Break_Properties_Are_Computed()
    {
        Assert.Equal(DisplayKind.None, StyleOf("<p id=t style='display: none'>x", "t").Display);
        Assert.Equal(DisplayKind.InlineBlock, StyleOf("<span id=t style='display: inline-block'>x", "t").Display);
        Assert.Equal(DisplayKind.ListItem, StyleOf("<ul><li id=t>x", "t").Display);
        Assert.Equal(DisplayKind.None, StyleOf("<p id=t hidden>x", "t").Display);
        Assert.True(StyleOf("<div style='visibility: hidden'><p id=t>x", "t").Hidden);
        ComputedStyle breaks = StyleOf("<p id=t style='break-before: page; page-break-after: always; break-inside: avoid'>x", "t");
        Assert.Equal(BreakKind.Page, breaks.BreakBefore);
        Assert.Equal(BreakKind.Page, breaks.BreakAfter);
        Assert.Equal(BreakKind.Avoid, breaks.BreakInside);
    }

    [Fact]
    public void Text_Decorations_Accumulate_Through_Descendants()
    {
        ComputedStyle style = StyleOf("<u><s><span id=t style='text-decoration: none'>x</span></s></u>", "t");
        Assert.True(style.Underline);
        Assert.True(style.LineThrough);
    }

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
    public void Comments_Unknown_At_Rules_And_Screen_Media_Are_Ignored_But_Print_Media_Applies()
    {
        const string Css = """
            /* comment { color: red } */
            @import url(x.css);
            @font-face { font-family: X; src: url(x.woff) }
            @media screen { #t { color: red } }
            @media print { #t { font-size: 20pt } }
            @media all and (min-width: 1px) { #t { font-weight: bold } }
            @keyframes spin { from { color: red } to { color: blue } }
            #t { text-align: right }
            """;
        ComputedStyle style = StyleOf("<style>" + Css + "</style><p id=t>x", "t");
        Assert.Equal(RgbaColor.Black, style.Color);
        Assert.Equal(20, style.FontSize, 6);
        Assert.True(style.Bold);
        Assert.Equal(TextAlignKind.Right, style.TextAlign);
    }

    [Fact]
    public void A_Semicolon_Or_Braces_Inside_An_Unquoted_Import_Url_Do_Not_End_The_At_Rule()
    {
        ComputedStyle style = StyleOf("<style>@import url(data:text/css;charset=utf-8,body{}); p { color: red; }</style><p id=t>x", "t");
        Assert.Equal(new RgbaColor(255, 0, 0), style.Color);

        ComputedStyle quoted = StyleOf("<style>@import url(\"a;b.css\"); @charset \"utf-8\"; p { color: blue; }</style><p id=t>x", "t");
        Assert.Equal(new RgbaColor(0, 0, 255), quoted.Color);
    }

    [Fact]
    public void Broken_Css_Does_Not_Throw_And_Valid_Rules_Still_Apply()
    {
        ComputedStyle style = StyleOf("<style>p { color: ; } }}} { ;; } #t { color: blue } p[ { x } #t { font-size: 18pt </style><p id=t>x", "t");
        Assert.Equal(new RgbaColor(0, 0, 255), style.Color);
        Assert.Equal(18, style.FontSize, 4);
        Assert.NotEmpty(HtmlToPdfConverter.Convert("<style>@media { { { p { color: red </style><p>x"));
    }

    [Fact]
    public void Presentational_Attributes_Are_Mapped_With_Lowest_Author_Priority()
    {
        Assert.Equal(new RgbaColor(255, 0, 0), StyleOf("<font id=t color=red>x</font>", "t").Color);
        Assert.Equal(TextAlignKind.Center, StyleOf("<p id=t align=center>x", "t").TextAlign);
        Assert.Equal(75, StyleOf("<table id=t width=100><tr><td>x</table>", "t").Width.Value, 6);
        Assert.Equal(new RgbaColor(0, 0, 255), StyleOf("<style>font { color: blue }</style><p><font id=t color=red>x", "t").Color);
    }

    /// <summary><c>&lt;font size="+2147483647"&gt;</c> wrapped around in <c>3 + size</c> and became the smallest size instead of the largest.</summary>
    [Theory]
    [InlineData("+2147483647", "xxx-large")]
    [InlineData("-2147483648", "x-small")]
    [InlineData("2147483647", "xxx-large")]
    [InlineData("+1", "large")]
    [InlineData("-9", "x-small")]
    public void Font_Size_Attribute_Clamps_Without_Overflow(string size, string expected)
    {
        var font = new HtmlElement("font");
        font.SetAttributeIfAbsent("size", size);

        CssDeclaration hint = Assert.Single(PresentationalHints.Collect(font), d => d.Property == "font-size");

        Assert.Equal(expected, hint.Value);
    }

    [Fact]
    public void Page_Rule_Sets_Size_And_Margins()
    {
        using PdfDocument pdf = Open("<style>@page { size: A5 landscape; margin: 1in 2cm }</style><p style='margin:0'>x");
        PdfPage page = Assert.Single(pdf.Pages);
        Assert.Equal(PdfPageSize.A5.Height, page.MediaBox.Width, 1);
        Assert.Equal(PdfPageSize.A5.Width, page.MediaBox.Height, 1);
        TextRun run = Run(page, "x");
        Assert.Equal(2 / 2.54 * 72, run.X, 1);
        Assert.True(run.Y < page.MediaBox.Height - 72 && run.Y > page.MediaBox.Height - 72 - 20, $"Baseline {run.Y}");

        using PdfDocument custom = Open("<style>@page { size: 200pt 300pt; margin: 0 }</style><p>x");
        Assert.Equal(200, custom.Pages[0].MediaBox.Width, 1);
        Assert.Equal(300, custom.Pages[0].MediaBox.Height, 1);
        Assert.Equal(0, Run(custom.Pages[0], "x").X, 1);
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

    // ---- CSS work limits ----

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

    [Fact]
    public void StripComments_Respects_Escaped_Quotes_Inside_Strings()
    {
        string stripped = CssParser.StripComments("p { content: \"a\\\" /* keep */\"; } /* drop */");
        Assert.Contains("/* keep */", stripped, StringComparison.Ordinal);
        Assert.DoesNotContain("/* drop */", stripped, StringComparison.Ordinal);

        string escapedBackslash = CssParser.StripComments("p { content: \"a\\\\\"; /* drop */ color: red; }");
        Assert.DoesNotContain("/* drop */", escapedBackslash, StringComparison.Ordinal);
        Assert.Contains("color: red;", escapedBackslash, StringComparison.Ordinal);

        ComputedStyle style = StyleOf("<style>a { content: \"x\\\" /* keep */\"; } #t { color: #ff0000; }</style><p id=t>x</p>", "t");
        Assert.Equal(new RgbaColor(255, 0, 0), style.Color);
    }

    [Fact]
    public void Only_Child_Has_Single_Pseudo_Class_Specificity()
    {
        CssSelector onlyChild = Assert.Single(CssSelector.ParseList(":only-child")!);
        CssSelector doubleOnlyChild = Assert.Single(CssSelector.ParseList(":only-child:only-child")!);
        CssSelector singleClass = Assert.Single(CssSelector.ParseList(".foo")!);
        CssSelector firstAndLast = Assert.Single(CssSelector.ParseList(":first-child:last-child")!);

        Assert.Equal(singleClass.Specificity, onlyChild.Specificity);
        Assert.Equal(firstAndLast.Specificity, doubleOnlyChild.Specificity);
        Assert.True(firstAndLast.Specificity > onlyChild.Specificity);

        // Same specificity: later .foo must beat earlier :only-child.
        ComputedStyle winsByOrder = StyleOf(
            "<style>:only-child { color: #ff0000 } .foo { color: #0000ff }</style><div><p id=t class=foo>x</p></div>",
            "t");
        Assert.Equal(new RgbaColor(0, 0, 255), winsByOrder.Color);

        // Matching behavior: matches only when there are no element siblings.
        ComputedStyle matched = StyleOf("<style>p:only-child { color: #ff0000 }</style><div><p id=t>x</p></div>", "t");
        ComputedStyle notMatched = StyleOf("<style>p:only-child { color: #ff0000 }</style><div><p id=t>x</p><p>y</p></div>", "t");
        Assert.Equal(new RgbaColor(255, 0, 0), matched.Color);
        Assert.Equal(RgbaColor.Black, notMatched.Color);
    }

    [Fact]
    public void Attribute_Selector_Allows_Brackets_And_Escaped_Quotes_Inside_Quoted_Value()
    {
        ComputedStyle style = StyleOf(
            "<style>[name=\"items[0]\"] { color: #ff0000 } [data-x='a]b'] { font-weight: bold }</style>"
            + "<p id=t name=\"items[0]\" data-x=\"a]b\">x</p>",
            "t");
        Assert.Equal(new RgbaColor(255, 0, 0), style.Color);
        Assert.True(style.Bold);

        ComputedStyle escapedMatch = StyleOf(
            "<style>[data-q=\"a\\\"b]c\"] { color: #00ff00 }</style><p id=t data-q='a\"b]c'>x</p>",
            "t");
        Assert.Equal(new RgbaColor(0, 255, 0), escapedMatch.Color);
    }

    [Fact]
    public void Root_Element_Rem_Lengths_Use_Its_Own_Computed_Font_Size()
    {
        HtmlDocument document = Parse("<style>html { font-size: 20pt; padding-top: 1rem; margin-left: 2rem; }</style><p>x</p>");
        var options = new HtmlToPdfOptions();
        var resolver = new StyleResolver(document, options, new HtmlConversionBudget(options));
        ComputedStyle rootStyle = resolver.Compute(document.Root, resolver.RootParent);

        Assert.Equal(20, rootStyle.FontSize, 6);
        Assert.Equal(20, rootStyle.Padding.Top.Value, 6);
        Assert.Equal(40, rootStyle.Margin.Left.Value, 6);
    }

    private const string DefaultsHtml =
        "<style>#t{font-size:medium;line-height:normal;text-indent:2em}#u{font-size:initial;line-height:initial;color:initial;font-family:initial}</style><p id=t>x</p><p id=u>y</p>";

    [Fact]
    public void Changed_Default_Options_Apply_To_The_Next_Resolver()
    {
        var options = new HtmlToPdfOptions();
        Assert.Equal(12, StyleOf(DefaultsHtml, "t", options).FontSize, 6);

        ChangeDefaults(options);

        ComputedStyle keywords = StyleOf(DefaultsHtml, "t", options);
        Assert.Equal(20, keywords.FontSize, 6);
        Assert.Equal(40, keywords.TextIndent.Value, 6);
        Assert.Equal(2.0, keywords.LineHeightMultiplier);
        ComputedStyle initial = StyleOf(DefaultsHtml, "u", options);
        Assert.Equal(20, initial.FontSize, 6);
        Assert.Equal(2.0, initial.LineHeightMultiplier);
        Assert.Equal(new RgbaColor(1, 2, 3), initial.Color);
        Assert.Equal(FontFamilyKind.Serif, initial.FontFamily);
    }

    [Fact]
    public void Changing_Default_Options_Does_Not_Mix_Defaults_Within_One_Resolver()
    {
        HtmlDocument document = Parse(DefaultsHtml);
        var options = new HtmlToPdfOptions();
        var resolver = new StyleResolver(document, options);

        ChangeDefaults(options);

        // Keywords and 'initial' take the defaults by different paths; both keep those of the construction.
        foreach (string id in (string[])["t", "u"])
        {
            ComputedStyle style = resolver.Compute(ById(document, id), resolver.RootParent);
            Assert.Equal(12, style.FontSize, 6);
            Assert.Equal(1.3, style.LineHeightMultiplier);
            Assert.Equal(RgbaColor.Black, style.Color);
            Assert.Equal(FontFamilyKind.Sans, style.FontFamily);
        }
    }

    private static void ChangeDefaults(HtmlToPdfOptions options)
    {
        options.DefaultFontSize = 20;
        options.DefaultLineHeight = 2;
        options.DefaultTextColor = new RgbaColor(1, 2, 3);
        options.DefaultFont = PdfStandardFont.TimesRoman;
    }

    /// <summary>Computes the style of the element <c>t</c>, which must exceed the CSS budget; returns the work charged by then.</summary>
    private static long ComputeUntilBudgetExceeded(string html, HtmlToPdfOptions options)
    {
        HtmlDocument document = Parse(html);
        var budget = new HtmlConversionBudget(options);
        var resolver = new StyleResolver(document, options, budget);
        HtmlElement target = ById(document, "t");

        HtmlToPdfException ex = Assert.Throws<HtmlToPdfException>(() => resolver.Compute(target, resolver.RootParent));
        Assert.Contains("MaxCssWork", ex.Message, StringComparison.Ordinal);
        return budget.CssWork;
    }
}
