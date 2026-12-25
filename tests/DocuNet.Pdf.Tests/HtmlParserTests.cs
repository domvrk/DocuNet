using System.Diagnostics;
using System.Text;
using DocuNet.Pdf.Html;
using Xunit;
using static DocuNet.Pdf.Tests.HtmlTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>Tests for the lenient HTML parser and entity decoding.</summary>
public sealed class HtmlParserTests
{
    /// <summary>
    /// A hang guard for parsing steps that no work budget covers, so only elapsed time can reveal quadratic behavior. They take
    /// milliseconds; the limit is deliberately far above that.
    /// </summary>
    private static readonly TimeSpan Fast = TimeSpan.FromSeconds(10);

    private static HtmlElement Body(HtmlDocument document) => Assert.Single(ChildElements(document.Root), e => e.Name == "body");

    [Fact]
    public void Implicit_Html_Head_And_Body_Are_Created_For_A_Fragment()
    {
        HtmlDocument document = Parse("Hello <b>world</b>");
        Assert.Equal("html", document.Root.Name);
        HtmlElement body = Body(document);
        Assert.Equal("Hello world", TextOf(body));
    }

    [Theory]
    [InlineData("&amp;&lt;&gt;&quot;&apos;", "&<>\"'")]
    [InlineData("&nbsp;&copy;&reg;&trade;", " ©®™")]
    [InlineData("&mdash;&ndash;&hellip;&bull;&euro;&pound;&yen;&sect;&deg;", "—–…•€£¥§°")]
    [InlineData("&plusmn;&times;&divide;&lsquo;&rsquo;&ldquo;&rdquo;&laquo;&raquo;", "±×÷‘’“”«»")]
    [InlineData("&eacute;&Uuml;&szlig;&alpha;&Omega;&rarr;&le;&infin;", "éÜßαΩ→≤∞")]
    [InlineData("&#123;&#x7B;&#X7b;&#65&#x42;", "{{{AB")]
    [InlineData("&#128;&#x97;&#0;&#xD800;&#x110000;", "€—���")]
    [InlineData("&#x1F600;", "\U0001F600")]
    [InlineData("AT&T &unknown; & alone &amp", "AT&T &unknown; & alone &")]
    [InlineData("&copy2026 &lt3", "©2026 <3")]
    public void Character_References_Are_Decoded_In_Text(string source, string expected)
    {
        Assert.Equal(expected, TextOf(Body(Parse("<p>" + source + "</p>"))));
    }

    [Fact]
    public void Legacy_Entities_In_Attributes_Are_Not_Decoded_Before_Letters_Or_Equals()
    {
        HtmlElement link = ById(Parse("<a id=l href=\"?a=1&copy=2&amp;b=3&lt;\" title='&copy;'>x</a>"), "l");
        Assert.Equal("?a=1&copy=2&b=3<", link.GetAttribute("href"));
        Assert.Equal("©", link.GetAttribute("title"));
    }

    [Fact]
    public void Void_Elements_Have_No_Children_And_Do_Not_Swallow_Following_Content()
    {
        HtmlElement p = ById(Parse("<p id=p>a<br>b<img src=x.png>c<hr>"), "p");
        Assert.Equal(["br", "img"], ChildElements(p).Select(e => e.Name));
        Assert.Equal("abc", TextOf(p));
        foreach (string name in new[] { "br", "img", "meta", "link", "input", "col", "area", "base", "embed", "param", "source", "track", "wbr" })
        {
            HtmlElement body = Body(Parse($"<div id=d><{name}>after</div>"));
            HtmlElement div = ById(Parse($"<div id=d><{name}>after</div>"), "d");
            Assert.Empty(Find(body, e => e.Name == name)!.Children);
            Assert.Contains("after", TextOf(div), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Paragraphs_And_List_Items_Close_Implicitly()
    {
        HtmlDocument document = Parse("<p>one<p>two<div>three</div><ul id=u><li>a<li>b<li>c</ul><dl id=d><dt>t<dd>d1<dd>d2</dl>");
        HtmlElement body = Body(document);
        Assert.Equal(["p", "p", "div", "ul", "dl"], ChildElements(body).Select(e => e.Name));
        Assert.Equal(["a", "b", "c"], ChildElements(ById(document, "u")).Select(TextOf));
        Assert.Equal(["dt", "dd", "dd"], ChildElements(ById(document, "d")).Select(e => e.Name));
    }

    [Fact]
    public void Nested_Lists_Keep_Their_Items()
    {
        HtmlElement outer = ById(Parse("<ul id=o><li>a<ul><li>a1<li>a2</ul><li>b</ul>"), "o");
        List<HtmlElement> items = ChildElements(outer);
        Assert.Equal(2, items.Count);
        Assert.Equal(2, ChildElements(Assert.Single(ChildElements(items[0]))).Count);
    }

    [Fact]
    public void Table_Parts_Close_Implicitly()
    {
        HtmlElement table = ById(Parse("<table id=t><thead><tr><th>h1<th>h2<tbody><tr><td>1<td>2<tr><td>3</table><p>after"), "t");
        List<HtmlElement> groups = ChildElements(table);
        Assert.Equal(["thead", "tbody"], groups.Select(e => e.Name));
        Assert.Equal(2, ChildElements(Assert.Single(ChildElements(groups[0]))).Count);
        List<HtmlElement> rows = ChildElements(groups[1]);
        Assert.Equal(2, rows.Count);
        Assert.Equal(["1", "2"], ChildElements(rows[0]).Select(TextOf));
        Assert.Equal(["3"], ChildElements(rows[1]).Select(TextOf));
    }

    [Fact]
    public void Comments_Doctype_And_Processing_Instructions_Are_Ignored()
    {
        HtmlDocument document = Parse("<!DOCTYPE html><?xml version='1.0'?><!-- a <b>comment</b> --><p>x<!---->y<!-->z<!-- unterminated");
        Assert.Equal("xyz", TextOf(Body(document)));
        Assert.Null(Find(document.Root, e => e.Name == "b"));
    }

    [Fact]
    public void Script_Style_Title_And_Textarea_Are_Raw_Text()
    {
        HtmlDocument document = Parse(
            "<head><title>A &amp; B</title><style>p > b { color: red }</style><script>if (a<b) { x = '</div>' }</script></head>"
            + "<body><textarea id=t><b>&lt;</b></textarea><script>document.write('<p>')</script><p id=p>ok</p>");
        Assert.Equal("A & B", document.Title);
        Assert.Equal(["p > b { color: red }"], document.StyleSheets);
        Assert.Null(Find(document.Root, e => e.Name == "b"));
        Assert.Equal("<b><</b>", TextOf(ById(document, "t")));
        Assert.Equal("ok", TextOf(ById(document, "p")));
    }

    [Fact]
    public void Style_Elements_In_The_Body_Are_Collected_In_Document_Order()
    {
        HtmlDocument document = Parse("<style>a{}</style><p>x</p><style>b{}</style><template><style>c{}</style></template>");
        Assert.Equal(["a{}", "b{}"], document.StyleSheets);
    }

    [Fact]
    public void Tag_And_Attribute_Names_Are_Case_Insensitive_And_Values_May_Be_Quoted_Or_Not()
    {
        HtmlElement div = ById(Parse("<DIV ID=main Class='a b' DATA-X=\"1 2\" data-y=plain data-z hidden>x</Div>"), "main");
        Assert.Equal("div", div.Name);
        Assert.Equal(["a", "b"], div.Classes);
        Assert.Equal("1 2", div.GetAttribute("data-x"));
        Assert.Equal("plain", div.GetAttribute("data-y"));
        Assert.Equal(string.Empty, div.GetAttribute("data-z"));
        Assert.NotNull(div.GetAttribute("hidden"));
    }

    [Fact]
    public void The_First_Of_Duplicate_Attributes_Wins()
    {
        Assert.Equal("1", ById(Parse("<p id=p title=1 title=2>"), "p").GetAttribute("title"));
    }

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
    public void Self_Closing_Syntax_Creates_Empty_Elements()
    {
        HtmlElement body = Body(Parse("<div id=\"a\"/><span>after</span>"));
        HtmlElement div = Assert.Single(ChildElements(body), e => e.Name == "div");
        Assert.Empty(div.Children);
        Assert.Contains(ChildElements(body), e => e.Name == "span");
    }

    [Fact]
    public void A_Leading_Newline_In_Pre_Is_Dropped()
    {
        Assert.Equal("  code\n", TextOf(ById(Parse("<pre id=p>\n  code\n</pre>"), "p")));
    }

    [Fact]
    public void A_Leading_Newline_In_Textarea_Is_Dropped_For_All_Line_Endings()
    {
        Assert.Equal("hello", TextOf(ById(Parse("<textarea id=t>\nhello</textarea>"), "t")));
        Assert.Equal("hello", TextOf(ById(Parse("<textarea id=t>\r\nhello</textarea>"), "t")));
        Assert.Equal("hello", TextOf(ById(Parse("<textarea id=t>\rhello</textarea>"), "t")));
        Assert.Equal("\r\nhello", TextOf(ById(Parse("<textarea id=t>\r\n\r\nhello</textarea>"), "t")));
    }

    [Fact]
    public void Pre_Leading_Newline_Skip_Does_Not_Leak_Past_Tags_Or_Comments()
    {
        Assert.Equal("\nhello", TextOf(ById(Parse("<pre id=p><br>\nhello</pre>"), "p")));
        Assert.Equal("\nhello", TextOf(ById(Parse("<pre id=p><!-- c -->\nhello</pre>"), "p")));
        Assert.Equal("\nhello", TextOf(ById(Parse("<pre></pre><p id=p>\nhello</p>"), "p")));
        Assert.Equal("\nhello", TextOf(ById(Parse("<listing id=p><span></span>\nhello</listing>"), "p")));
    }

    [Theory]
    [InlineData("<p>unclosed <b>bold <i>both")]
    [InlineData("</div></p></span>stray end tags")]
    [InlineData("a < b > c <<>> <3 </ >")]
    [InlineData("<div class=\"unterminated attribute>text")]
    [InlineData("<b><i>misnested</b></i>")]
    [InlineData("<table><td>cell without row<tr>text in row<td>x</table>")]
    [InlineData("<p")]
    [InlineData("<")]
    [InlineData("<!")]
    [InlineData("<script>never closed")]
    [InlineData("")]
    public void Malformed_Html_Never_Throws(string html)
    {
        HtmlDocument document = Parse(html);
        Assert.Equal("html", document.Root.Name);
        Assert.NotNull(HtmlToPdfConverter.Convert(html));
    }

    [Fact]
    public void Misnested_Formatting_Closes_At_The_Matching_Element()
    {
        HtmlElement p = ById(Parse("<p id=p><b>1<i>2</b>3</i>4</p>"), "p");
        Assert.Equal("1234", TextOf(p));
    }

    [Fact]
    public void Nesting_Deeper_Than_MaxDomDepth_Is_Rejected()
    {
        string html = string.Concat(Enumerable.Repeat("<div>", 300)) + "deep";
        Assert.Throws<HtmlToPdfException>(() => HtmlParser.Parse(html, maxDepth: 256, maxNodes: 100_000));
        HtmlDocument ok = HtmlParser.Parse(html, maxDepth: 301, maxNodes: 100_000);
        Assert.Equal("deep", TextOf(ok.Root));
    }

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

    [Fact]
    public void Hostile_Nesting_Fails_Fast_Without_Stack_Overflow()
    {
        string html = string.Concat(Enumerable.Repeat("<span><div>", 200_000));
        var ex = Assert.Throws<HtmlToPdfException>(() => HtmlToPdfConverter.Convert(html));
        Assert.Contains("MaxDomDepth", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void More_Nodes_Than_MaxDomNodes_Is_Rejected()
    {
        string html = string.Concat(Enumerable.Repeat("<p>x</p>", 600));
        Assert.Throws<HtmlToPdfException>(() => HtmlParser.Parse(html, maxDepth: 256, maxNodes: 1000));
        Assert.NotNull(HtmlParser.Parse(html, maxDepth: 256, maxNodes: 1300));
    }

    [Fact]
    public void Attributes_Count_Against_MaxDomNodes()
    {
        string attributes = string.Concat(Enumerable.Range(0, 200).Select(i => $" a{i}=1"));
        HtmlToPdfException ex = Assert.Throws<HtmlToPdfException>(() => HtmlParser.Parse("<p" + attributes + ">x", 256, 100));
        Assert.Contains("MaxDomNodes", ex.Message, StringComparison.Ordinal);
        HtmlParser.Parse("<p" + attributes + ">x", 256, 300);
    }

    [Fact]
    public void Parsing_Observes_Cancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => HtmlParser.Parse("<p>x", 256, 100, cts.Token));
    }

    [Fact]
    public void Head_Content_Stays_In_Head_And_Body_Text_Goes_To_Body()
    {
        HtmlDocument document = Parse("<html><head><meta charset=utf-8><link rel=stylesheet href=x.css></head>Text</html>");
        HtmlElement head = Assert.Single(ChildElements(document.Root), e => e.Name == "head");
        Assert.Equal(["meta", "link"], ChildElements(head).Select(e => e.Name));
        Assert.Equal("Text", TextOf(Body(document)));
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

    [Fact]
    public void Attributes_Of_Html_And_Body_Tags_Are_Merged()
    {
        HtmlDocument document = Parse("<html lang=en><body class=main><p>x</p><body id=late>");
        Assert.Equal("en", document.Root.GetAttribute("lang"));
        HtmlElement body = Body(document);
        Assert.Equal("main", body.GetAttribute("class"));
        Assert.Equal("late", body.GetAttribute("id"));
    }
}
