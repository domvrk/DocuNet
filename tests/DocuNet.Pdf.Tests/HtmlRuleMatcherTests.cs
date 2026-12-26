using System.Text;
using DocuNet.Pdf.Html;
using Xunit;
using static DocuNet.Pdf.Tests.HtmlTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// Tests that <see cref="RuleMatcher"/> finds the rules, and charges the CSS work, of testing every rule on its own with
/// <see cref="CssSelector.Matches(HtmlElement, HtmlConversionBudget)"/>, which knows nothing of ancestor names or siblings.
/// </summary>
public sealed class HtmlRuleMatcherTests
{
    /// <summary>Every name of the selectors below on some ancestor, repeated names, and siblings that differ in all but their parent.</summary>
    private const string Body = """
        <div id=top class='a b'><p id=lone>x</p>
        <table class=t><tr class=r><td>1<td class=n>2<td id=cell>3<tr class='r a'><td class='n b'><table class=u><tr><td>4<td>5</table><td>6<td class=n>7</table>
        <ul class=a><li>1<li class=n>2<ul class=b><li>3<li>4</ul><li>5</ul>
        <p class=b><b>x</b><b class=n>y</b><i id=lone>z</i></p><p><b>x</b></p><p></p></div>
        <div><p class=n>x</p><p>y</p><b>z</b></div>
        """;

    /// <summary>Enough rules that depend on ancestors for these to be tracked, none of them for an element of the tests.</summary>
    private static readonly string[] OtherRules = [.. Enumerable.Repeat("div other", 32)];

    [Theory]
    [InlineData(".a td")]
    [InlineData(".b td")]
    [InlineData(".missing td")]
    [InlineData("#top td")]
    [InlineData("#missing td")]
    [InlineData("table td")]
    [InlineData("ol td")]
    [InlineData("body td")]
    [InlineData("html td")]
    [InlineData("table.t td")]
    [InlineData("table.a td")] // The tag and the class are on ancestors, but on different ones.
    [InlineData("table.missing td")]
    [InlineData("ol.a td")]
    [InlineData("div#top td")]
    [InlineData("div#top.a td")]
    [InlineData("div#top.missing td")]
    [InlineData("#top.missing td")]
    [InlineData("#top#missing td")]
    [InlineData("#missing.a td")]
    [InlineData(".a.b td")]
    [InlineData(".a.missing td")]
    [InlineData(".missing.a td")]
    [InlineData(".A td")] // Names are case-sensitive.
    [InlineData("* td")]
    [InlineData("[class] td")]
    [InlineData("[class=a] td")]
    [InlineData(":root td")]
    [InlineData("tr:first-child td")]
    [InlineData("tr:last-child td")]
    [InlineData("ul li")]
    [InlineData("ul ul li")]
    [InlineData("ul > li")]
    [InlineData(".r > td")]
    [InlineData(".missing > td")]
    [InlineData(".missing > tr > td")]
    [InlineData(".missing tr > td")]
    [InlineData(".t tr > td")]
    [InlineData(".t tbody td")]
    [InlineData(".missing tbody td")]
    [InlineData("table table td")]
    [InlineData(".t .r .u td")]
    [InlineData(".r + tr td")] // The class is on a sibling of an ancestor.
    [InlineData(".r ~ .r td")]
    [InlineData("p ~ table td")]
    [InlineData("#lone ~ table td")]
    [InlineData("#lone + table > tbody td")]
    [InlineData(".n + td")] // The class is on a sibling, not on an ancestor.
    [InlineData(".n ~ td")]
    [InlineData("td + td")]
    [InlineData("p ~ p b")]
    [InlineData(".a .n + td")]
    [InlineData(".missing .n + td")]
    [InlineData(".a .n")]
    [InlineData("table .n")]
    [InlineData(".missing .n")]
    [InlineData("tr > .n")]
    [InlineData(".a .n.b")]
    [InlineData(".a td.n")]
    [InlineData(".missing td.n")]
    [InlineData(".a td:first-child")]
    [InlineData(".a li:last-child")]
    [InlineData(".a td[class]")]
    [InlineData("p :only-child")]
    [InlineData("div p:empty")]
    [InlineData(".a #cell")]
    [InlineData(".missing #cell")]
    [InlineData("p #lone")]
    [InlineData("div > #lone")]
    [InlineData(".a td#cell")]
    [InlineData(".b *")]
    [InlineData(".missing *")]
    [InlineData("table > *")]
    [InlineData("div *")]
    [InlineData("* *")]
    [InlineData("* > *")]
    [InlineData("* html")]
    [InlineData(".missing html")]
    [InlineData("html > html")]
    [InlineData("html")]
    [InlineData("*")]
    [InlineData("td")]
    public void A_Rule_Matches_The_Same_Elements_At_The_Same_Work(string selector) =>
        AssertSameMatches(Parse(Body), [selector], () => selector);

    [Fact]
    public void Random_Style_Sheets_Match_The_Same_Elements_At_The_Same_Work()
    {
        int matches = 0;
        for (int seed = 0; seed < 1500; seed++)
        {
            var random = new Random(seed);
            List<string> selectors = [.. Enumerable.Range(0, random.Next(1, 30)).Select(_ => RandomSelector(random))];
            string html = RandomBody(random);
            matches += AssertSameMatches(Parse(html), selectors, () => $"seed {seed}: {string.Join(", ", selectors)}\n{html}");
        }

        Assert.True(matches > 20_000, $"Only {matches} matches were compared.");
    }

    [Theory]
    [InlineData(63)]
    [InlineData(64)]
    [InlineData(65)]
    [InlineData(600)]
    public void Any_Number_Of_Matching_Rules_Is_Found_For_Every_Sibling(int rules) =>
        AssertSameMatches(Parse(Body), [.. Enumerable.Repeat(".a td", rules), .. Enumerable.Repeat(".missing td", rules)], () => $"{rules} rules");

    [Fact]
    public void Deeply_Nested_Elements_Match_The_Same_Rules()
    {
        string html = string.Concat(Enumerable.Range(0, 120).Select(i => $"<div class='c{i % 7} d{i}'><p>x</p>")) + "<p>y</p><p>z</p>";

        AssertSameMatches(Parse(html), [".c0 p", ".d3 p", ".d119 p", ".d120 p", "div.d5 p", "div div p", ".c1 .c2 p", ".d9 > p", ".c3 div"], () => html);
    }

    [Fact]
    public void Two_Conversions_Do_Not_See_Each_Others_Ancestors()
    {
        CssStyleSheet sheet = Sheet([".a td", ".b td", .. OtherRules], out List<CssRule> rules);
        HtmlDocument first = Parse("<table class=a><tr><td id=x>1</table>");
        HtmlDocument second = Parse("<table class=b><tr><td id=x>1</table>");
        var firstMatcher = new RuleMatcher(sheet);
        var secondMatcher = new RuleMatcher(sheet);

        for (int i = 0; i < 2; i++)
        {
            Assert.Same(rules[0], Assert.Single(Matches(firstMatcher, ById(first, "x"))));
            Assert.Same(rules[1], Assert.Single(Matches(secondMatcher, ById(second, "x"))));
        }

        Assert.Same(rules[1], Assert.Single(Matches(firstMatcher, ById(second, "x")))); // Not a use case, but still right.

        static List<CssRule> Matches(RuleMatcher matcher, HtmlElement element)
        {
            var matches = new List<CssRule>();
            matcher.CollectMatches(element, matches, new HtmlConversionBudget(new HtmlToPdfOptions()));
            return matches;
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(32)]
    public void The_Strongest_Rule_Still_Wins(int otherRules)
    {
        // The rules that depend on ancestors and the others are collected apart from their order in the style sheet.
        string html = $"<style>{string.Concat(OtherRules.Take(otherRules).Select(r => r + "{top:0}"))}.a td{{color:#010101}}td.n{{color:#020202}}"
            + ".a .n{color:#030303}td:first-child{color:#040404}.b td{color:#050505}tr td{color:#060606}</style>"
            + "<table class='a b'><tr><td id=x>1<td id=y>2<td id=z class=n>3</table>";

        Assert.Equal(5, StyleOf(html, "x").Color.R); // As specific as :first-child, but later.
        Assert.Equal(5, StyleOf(html, "y").Color.R);
        Assert.Equal(3, StyleOf(html, "z").Color.R); // Two classes.
    }

    [Fact]
    public void MaxCssWork_Is_Exceeded_At_The_Work_It_Always_Was()
    {
        // What this document took when every rule was tested on its own for every element.
        const int Work = 137_501;
        string css = string.Concat(Enumerable.Range(0, 40).Select(i => $".t{i} td{{color:red}}.t{i} tbody td{{color:red}}table.t{i} .n{{color:red}}.t{i} tr > td{{color:red}}"));
        string html = $"<style>{css}</style><div class='t3 x'>" + string.Concat(Enumerable.Repeat(Body, 5)) + "</div>";

        Assert.NotEmpty(HtmlToPdfConverter.Convert(html, new HtmlToPdfOptions { MaxCssWork = Work }));
        Assert.Throws<HtmlToPdfException>(() => HtmlToPdfConverter.Convert(html, new HtmlToPdfOptions { MaxCssWork = Work - 1 }));
    }

    [Fact]
    public void General_Sibling_Selectors_With_Many_Preceding_Siblings_Match_Exact_Css_Work()
    {
        string siblings = string.Concat(Enumerable.Repeat("<span>x</span>", 20));
        HtmlDocument document = HtmlParser.Parse($"<body>{siblings}<div><p>1</p><p>2</p></div></body>", 64, 1000);
        AssertSameMatches(document, ["h1 ~ div > p", "span ~ div > p"], () => "general sibling > child");
    }

    /// <summary>
    /// Compares the matches of every element, with <paramref name="selectors"/> as the whole style sheet and in one with
    /// enough other rules for the ancestors to be tracked, and returns the number of matches.
    /// </summary>
    private static int AssertSameMatches(HtmlDocument document, IReadOnlyList<string> selectors, Func<string> describe)
    {
        CompareMatches(document, selectors, describe);
        return CompareMatches(document, [.. selectors, .. OtherRules], describe);
    }

    /// <summary>Compares every element, in document order and then in a random one, and returns the number of matches in document order.</summary>
    private static int CompareMatches(HtmlDocument document, IReadOnlyList<string> selectors, Func<string> describe)
    {
        CssStyleSheet sheet = Sheet(selectors, out List<CssRule> rules);
        var elements = new List<HtmlElement>();
        AddDescendants(document.Root, elements);
        HtmlElement[] shuffled = [.. elements];
        new Random(1).Shuffle(shuffled);
        int found = 0;
        foreach (IReadOnlyList<HtmlElement> order in (IReadOnlyList<HtmlElement>[])[elements, shuffled])
        {
            var matcher = new RuleMatcher(sheet);
            var options = new HtmlToPdfOptions();
            var budget = new HtmlConversionBudget(options);
            var expectedBudget = new HtmlConversionBudget(options);
            foreach (HtmlElement element in order)
            {
                var actual = new List<CssRule>();
                matcher.CollectMatches(element, actual, budget);
                List<int> expected = ExpectedMatches(rules, element, expectedBudget);

                Assert.True(
                    expected.SequenceEqual(actual.Select(r => r.Order).Order()) && expectedBudget.CssWork == budget.CssWork,
                    $"<{element.Name} {string.Join(' ', element.Attributes)}> matched [{string.Join(' ', actual.Select(r => r.Order).Order())}], not "
                    + $"[{string.Join(' ', expected)}]; work {budget.CssWork}, not {expectedBudget.CssWork}\n{describe()}");
                found += ReferenceEquals(order, elements) ? expected.Count : 0;
            }
        }

        return found;
    }

    /// <summary>The order numbers of the matching rules: every rule whose subject has an id, else first class, else tag of the element is tested.</summary>
    private static List<int> ExpectedMatches(List<CssRule> rules, HtmlElement element, HtmlConversionBudget budget)
    {
        budget.ChargeCss(element.Classes.Length);
        var expected = new List<int>();
        foreach (CssRule rule in rules)
        {
            CssCompound subject = rule.Selector.Subject;
            bool tested = subject switch
            {
                { Ids.Count: > 0 } => subject.Ids[0] == element.Id,
                { Classes.Count: > 0 } => element.Classes.Contains(subject.Classes[0]),
                _ => subject.Tag is null || subject.Tag == element.Name,
            };
            if (tested && rule.Selector.Matches(element, budget))
            {
                expected.Add(rule.Order);
            }
        }

        return expected;
    }

    private static CssStyleSheet Sheet(IReadOnlyList<string> selectors, out List<CssRule> rules)
    {
        var sheet = new CssStyleSheet();
        rules = [];
        foreach (string selector in selectors)
        {
            var rule = new CssRule(Assert.Single(CssSelector.ParseList(selector)!), [], rules.Count);
            rules.Add(rule);
            sheet.Add(rule);
        }

        return sheet;
    }

    private static void AddDescendants(HtmlElement element, List<HtmlElement> elements)
    {
        elements.Add(element);
        foreach (HtmlElement child in ChildElements(element))
        {
            AddDescendants(child, elements);
        }
    }

    private static string RandomSelector(Random random)
    {
        var text = new StringBuilder(RandomCompound(random));
        for (int i = random.Next(4); i > 0; i--)
        {
            text.Append(Pick(random, " ", " ", " ", " > ", " > ", " + ", " ~ ")).Append(RandomCompound(random));
        }

        return text.ToString();
    }

    private static string RandomCompound(Random random)
    {
        string text = Pick(random, "", "", "*", "div", "p", "span", "table", "tbody", "tr", "td", "td", "ul", "li", "b", "html", "body");
        for (int i = text.Length == 0 ? random.Next(1, 3) : random.Next(4) - 1; i > 0; i--)
        {
            text += random.Next(5) == 0 ? "#i" + random.Next(5) : "." + Pick(random, "a", "b", "c", "d", "never");
        }

        return random.Next(6) == 0
            ? text + Pick(random, "[title]", "[title=x1]", "[class~=a]", "[id^=i]", ":first-child", ":last-child", ":only-child", ":empty", ":link", ":root")
            : text;
    }

    private static string RandomBody(Random random)
    {
        var html = new StringBuilder();
        for (int i = random.Next(1, 5); i > 0; i--)
        {
            AddNode(3);
        }

        return html.ToString();

        void AddNode(int depth)
        {
            string tag = depth == 0 ? "b" : Pick(random, "div", "div", "p", "span", "table", "ul", "a href=q");
            html.Append('<').Append(tag).Append(Attributes()).Append('>');
            for (int i = depth == 0 ? 0 : random.Next(1, 4); i > 0; i--)
            {
                if (tag == "table")
                {
                    html.Append($"<tr{Attributes()}><td{Attributes()}>");
                    AddNode(depth - 1);
                    html.Append($"</td><td>x</td><td{Attributes()}>y</td></tr>");
                }
                else if (tag == "ul")
                {
                    html.Append($"<li{Attributes()}>");
                    AddNode(depth - 1);
                    html.Append("</li>");
                }
                else
                {
                    AddNode(depth - 1);
                }
            }

            html.Append("</").Append(tag.Split(' ')[0]).Append('>');
        }

        string Attributes() =>
            (random.Next(2) == 0 ? $" class='{Pick(random, "a", "b", "c", "d")}{Pick(random, "", "", " a", " b c")}'" : "")
            + (random.Next(6) == 0 ? " id=i" + random.Next(5) : "")
            + (random.Next(6) == 0 ? " title=x" + random.Next(3) : "");
    }

    private static string Pick(Random random, params string[] values) => values[random.Next(values.Length)];
}
