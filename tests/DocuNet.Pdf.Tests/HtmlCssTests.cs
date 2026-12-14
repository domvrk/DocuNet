using DocuNet.Core.Imaging;
using DocuNet.Pdf.Html;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.HtmlTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>Tests for CSS value parsing, selectors and the cascade.</summary>
public sealed class HtmlCssTests
{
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
    public void Broken_Css_Does_Not_Throw_And_Valid_Rules_Still_Apply()
    {
        ComputedStyle style = StyleOf("<style>p { color: ; } }}} { ;; #t { color: blue } p[ { x } #t { font-size: 18pt </style><p id=t>x", "t");
        Assert.NotNull(style);
        Assert.NotNull(HtmlToPdfConverter.Convert("<style>@media { { { p { color: red </style><p>x"));
    }

    [Fact]
    public void Presentational_Attributes_Are_Mapped_With_Lowest_Author_Priority()
    {
        Assert.Equal(new RgbaColor(255, 0, 0), StyleOf("<font id=t color=red>x</font>", "t").Color);
        Assert.Equal(TextAlignKind.Center, StyleOf("<p id=t align=center>x", "t").TextAlign);
        Assert.Equal(75, StyleOf("<table id=t width=100><tr><td>x</table>", "t").Width.Value, 6);
        Assert.Equal(new RgbaColor(0, 0, 255), StyleOf("<style>p { color: blue }</style><p><font id=t color=red style='color: blue'>x", "t").Color);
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
}
