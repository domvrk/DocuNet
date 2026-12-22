using DocuNet.Core.Imaging;
using DocuNet.Pdf.Html;
using Xunit;
using static DocuNet.Pdf.Tests.HtmlTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>CSS-wide keywords on border longhands and the implied <c>tbody</c>.</summary>
public sealed class HtmlTableAndBorderTests
{
    private static readonly RgbaColor Red = new(255, 0, 0);
    private static readonly RgbaColor Blue = new(0, 0, 255);

    private static ComputedStyle Child(string declarations) => StyleOf(
        $"<div style=\"border:7px dashed #f00\"><p id=p style=\"border:3px solid #00f;{declarations}\">x</p></div>", "p");

    [Theory]
    [InlineData("inherit")]
    [InlineData("initial")]
    [InlineData("unset")]
    public void Css_Wide_Keywords_On_A_Border_Longhand_Change_Only_That_Property(string keyword)
    {
        bool inherit = keyword == "inherit";
        for (int side = 0; side < 4; side++)
        {
            ComputedStyle color = Child($"border-color:{keyword}");
            Assert.Equal((2.25, inherit ? Red : color.Color), (color.BorderWidth(side), color.BorderColor(side)));

            ComputedStyle width = Child($"border-width:{keyword}");
            Assert.Equal((inherit ? 5.25 : 2.25, true, Blue), (width.DeclaredBorderWidth[side], width.BorderVisible[side], width.BorderColor(side)));

            ComputedStyle style = Child($"border-style:{keyword}");
            Assert.Equal((2.25, inherit, Blue), (style.DeclaredBorderWidth[side], style.BorderVisible[side], style.BorderColor(side)));
        }
    }

    [Fact]
    public void A_Side_Longhand_Leaves_The_Other_Sides_And_Properties_Alone()
    {
        ComputedStyle style = Child("border-left-color:inherit;border-top-width:inherit");

        Assert.Equal((Blue, Blue, Blue, Red), (style.BorderColor(0), style.BorderColor(1), style.BorderColor(2), style.BorderColor(3)));
        Assert.Equal((5.25, 2.25, 2.25, 2.25), (style.BorderWidth(0), style.BorderWidth(1), style.BorderWidth(2), style.BorderWidth(3)));
    }

    [Fact]
    public void Bootstrap_Table_Cells_Have_All_Four_Borders()
    {
        const string Html = """
            <style>
            body { margin: 0 }
            table { border-collapse: separate; border-spacing: 10px }
            table, tbody, tr { border-color: #ff0000 }
            thead, tbody, tfoot, tr, td, th { border-color: inherit; border-style: solid; border-width: 0 }
            .t > tbody > tr > td { border-width: 4px; width: 60px; height: 40px }
            </style>
            <table class="t"><tr><td></td></table>
            """;
        using PdfDocument document = Open(Html, SmallPage(150, 100));
        RasterImage page = document.Pages[0].Render(96);

        (int left, int right, int top, int bottom) = (page.Width, -1, page.Height, -1);
        for (int y = 0; y < page.Height; y++)
        {
            for (int x = 0; x < page.Width; x++)
            {
                if (Near(page.GetPixel(x, y), Red))
                {
                    (left, right, top, bottom) = (Math.Min(left, x), Math.Max(right, x), Math.Min(top, y), Math.Max(bottom, y));
                }
            }
        }

        Assert.True(right - left > 50 && bottom - top > 30, $"{left},{top} - {right},{bottom}");
        (int midX, int midY) = ((left + right) / 2, (top + bottom) / 2);
        foreach ((int x, int y) in new[] { (left + 1, midY), (right - 1, midY), (midX, top + 1), (midX, bottom - 1) })
        {
            Assert.True(Near(page.GetPixel(x, y), Red), $"no border at {x},{y}");
        }

        Assert.False(Near(page.GetPixel(midX, midY), Red));
    }

    [Fact]
    public void A_Row_Directly_In_A_Table_Gets_An_Implied_Tbody()
    {
        HtmlDocument document = Parse(
            "<table id=a><tr id=r1><td>1<tr id=r2><td>2</table>" +
            "<table id=b><caption>c<tr id=r3><td>3<tfoot><tr id=r4><td>4</table>" +
            "<table id=c><thead><tr id=r5><td><table id=d><tr id=r6><td>6</table></table>");

        HtmlElement body = Assert.Single(ChildElements(ById(document, "a")));
        Assert.Equal("tbody", body.Name);
        Assert.Equal(["r1", "r2"], ChildElements(body).Select(e => e.Id));
        Assert.Equal(["caption", "tbody", "tfoot"], ChildElements(ById(document, "b")).Select(e => e.Name));
        Assert.Equal(["tbody", "tfoot", "thead", "tbody"], new[] { "r3", "r4", "r5", "r6" }.Select(id => ById(document, id).Parent!.Name));
    }

    [Fact]
    public void Tbody_Child_Selectors_Match_Rows_Without_A_Written_Tbody()
    {
        ComputedStyle style = StyleOf("<style>.t > tbody > tr > td { color: #00f }</style><table class=t><tr><td id=c>x</table>", "c");
        Assert.Equal(Blue, style.Color);
    }

    [Theory]
    [InlineData("tbody")]
    [InlineData("thead")]
    [InlineData("tfoot")]
    [InlineData("tr")]
    [InlineData("td")]
    [InlineData("th")]
    public void A_Stray_End_Tag_In_A_Nested_Table_Leaves_The_Outer_Table_Open(string tag)
    {
        // The outer table is made of the elements the stray end tag names (an implied tbody for that one).
        string group = tag is "thead" or "tfoot" ? $"<{tag}>" : string.Empty;
        string cell = tag == "th" ? "th" : "td";
        HtmlDocument document = Parse(
            $"<table id=outer>{group}<tr id=r1><{cell} id=c1><table id=inner></{tag}><tr id=r2><td>x</table><p id=after>y</p></{cell}><td id=c2>z</table>");

        Assert.Equal("c1", ById(document, "inner").Parent!.Id);
        Assert.Equal("inner", ById(document, "r2").Parent!.Parent!.Id);
        Assert.Equal("c1", ById(document, "after").Parent!.Id);
        Assert.Equal("r1", ById(document, "c2").Parent!.Id);
        Assert.Single(ChildElements(ById(document, "outer")));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("hidden")]
    public void Inherited_Border_Width_Is_The_Computed_Width_Of_The_Parent(string parentStyle)
    {
        ComputedStyle Child(string declarations) => StyleOf(
            $"<div style=\"border:7px {parentStyle} red\"><p id=p style=\"border:solid;{declarations}\">X</p></div>", "p");

        ComputedStyle all = Child("border-width:inherit");
        ComputedStyle left = Child("border-left-width:inherit");
        for (int side = 0; side < 4; side++)
        {
            Assert.Equal((0.0, true), (all.BorderWidth(side), all.BorderVisible[side]));
            Assert.Equal(side == 3 ? 0 : 2.25, left.BorderWidth(side));
            Assert.Equal(2.25, Child("border-width:initial").BorderWidth(side));
            Assert.Equal(2.25, Child("border-width:unset").BorderWidth(side));
        }
    }
}
