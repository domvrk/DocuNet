using System.Runtime.InteropServices;
using System.Text;
using DocuNet.Pdf.Html;
using Xunit;
using static DocuNet.Pdf.Tests.HtmlTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// The <c>~</c> combinator over long sibling lists, where matching remembers the last walk. Matching without a budget
/// (<see cref="CssSelector.Matches(HtmlElement)"/>) always walks every sibling, so it gives the expected results.
/// </summary>
public class HtmlSiblingSelectorTests
{
    /// <summary>The steps of one match, less the one spent on the subject itself.</summary>
    private const int FarthestSibling = 4095;

    [Theory]
    [InlineData(4094)]
    [InlineData(4095)]
    [InlineData(4096)]
    [InlineData(4097)]
    public void A_Match_Counts_Only_Within_The_Matching_Steps(int distance)
    {
        const int Followers = 40;
        HtmlDocument document = Parse("<div id=t><h1></h1>" + Repeat("<h2></h2>", distance - 1) + Repeat("<p></p>", Followers) + "</div>");
        List<HtmlElement> children = ChildElements(ById(document, "t"));
        CssSelector selector = Selector("h1 ~ p");
        HtmlConversionBudget budget = NewBudget();
        for (int i = distance; i < children.Count; i++)
        {
            Assert.Equal(i <= FarthestSibling, selector.Matches(children[i], budget));
            Assert.Equal(i <= FarthestSibling, selector.Matches(children[i]));
        }
    }

    [Theory]
    [InlineData("h1 ~ p b", 4094)] // The b takes a step too.
    [InlineData("h1 ~ h2 ~ p", 4094)]
    [InlineData("h1 + h2 ~ p", 4094)]
    [InlineData("div > h1 ~ p", 4094)]
    public void Steps_Spent_On_Other_Compounds_Shorten_The_Reach(string text, int farthest)
    {
        CssSelector selector = Selector(text);
        for (int distance = farthest - 2; distance <= farthest + 2; distance++)
        {
            HtmlDocument document = Parse("<div id=t><h1></h1>" + Repeat("<h2></h2>", distance - 1) + Repeat("<p><b></b></p>", 20) + "</div>");
            HtmlConversionBudget budget = NewBudget();
            foreach (HtmlElement element in Descendants(document.Root))
            {
                Assert.Equal(selector.Matches(element), selector.Matches(element, budget));
            }
        }
    }

    [Fact]
    public void A_Sibling_Test_Cut_Short_By_The_Step_Limit_Is_Repeated_With_More_Steps()
    {
        // The deep b has one step left for the h1, one too few to reach its parent too; the shallow b has enough.
        HtmlDocument document = Parse(
            "<div><h1></h1>" + Repeat("<h2></h2>", 4_088) + "<p><i><i><i><i><i><b id=deep></b></i></i></i></i></i><b id=shallow></b></p></div>");
        CssSelector selector = Selector("div > h1 ~ p b");
        HtmlConversionBudget budget = NewBudget();

        Assert.False(selector.Matches(ById(document, "deep"), budget));
        Assert.True(selector.Matches(ById(document, "shallow"), budget));
        Assert.False(selector.Matches(ById(document, "deep")));
        Assert.True(selector.Matches(ById(document, "shallow")));
    }

    [Theory]
    [InlineData(0)] // document order, as in a conversion
    [InlineData(1)] // reverse order
    [InlineData(2)] // random order
    public void Remembered_Walks_Give_The_Same_Matches_As_Full_Walks_And_Never_Cost_More(int order)
    {
        for (int seed = 0; seed < 60; seed++)
        {
            var random = new Random(seed);
            List<HtmlElement> elements = Descendants(Parse(RandomBody(random)).Root);
            if (order == 1)
            {
                elements.Reverse();
            }
            else if (order == 2)
            {
                random.Shuffle(CollectionsMarshal.AsSpan(elements));
            }

            CssSelector[] selectors = [.. Enumerable.Range(0, 8).Select(_ => Selector(RandomSelector(random)))];
            HtmlConversionBudget shared = NewBudget();
            long separateWork = 0;
            foreach (HtmlElement element in elements)
            {
                foreach (CssSelector selector in selectors)
                {
                    HtmlConversionBudget separate = NewBudget();
                    bool expected = selector.Matches(element);
                    Assert.Equal(expected, selector.Matches(element, separate));
                    Assert.Equal(expected, selector.Matches(element, shared));
                    separateWork += separate.CssWork;
                }
            }

            Assert.InRange(shared.CssWork, 1, separateWork);
        }
    }

    [Theory]
    [InlineData("h1 ~ p")]
    [InlineData(".absent h2 ~ p")]
    [InlineData("h1 ~ p, .a ~ .b, tr.x ~ p")]
    public void The_Work_Of_A_Sibling_Selector_Grows_Linearly(string selector)
    {
        const int Count = 8_000;
        string html = "<style>" + selector + "{color:red}</style>" + Repeat("<h2></h2><p>x</p>", Count / 2);

        // Walking back over every sibling takes over 10,000,000 steps.
        byte[] pdf = HtmlToPdfConverter.Convert(html, new HtmlToPdfOptions { MaxCssWork = 100 * Count });
        Assert.NotEmpty(pdf);
    }

    [Fact]
    public void Many_Sibling_Rules_Still_Exceed_MaxCssWork()
    {
        string css = string.Concat(Enumerable.Range(0, 200).Select(i => $".c{i} ~ p{{color:red}}"));
        var options = new HtmlToPdfOptions { MaxCssWork = 500_000 };
        HtmlToPdfException ex = Assert.Throws<HtmlToPdfException>(() => HtmlToPdfConverter.Convert("<style>" + css + "</style>" + Repeat("<p>x</p>", 1_000), options));
        Assert.Contains("MaxCssWork", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void One_Walk_Is_Remembered_Per_Sibling_Combinator()
    {
        CssSelector[] selectors = [Selector("h1 ~ p"), Selector(".a ~ .b ~ p"), Selector("div > p")];
        HtmlConversionBudget shortLists = NewBudget();
        HtmlConversionBudget longLists = NewBudget();
        MatchAll(Repeat("<div>" + Repeat("<p></p>", 10) + "</div>", 100), shortLists);
        MatchAll(Repeat("<div>" + Repeat("<p class=b></p>", 40) + "</div>", 100), longLists);

        Assert.Empty(shortLists.SiblingWalks);
        Assert.Equal(3, longLists.SiblingWalks.Count);

        void MatchAll(string html, HtmlConversionBudget budget)
        {
            foreach (HtmlElement element in Descendants(Parse(html).Root))
            {
                foreach (CssSelector selector in selectors)
                {
                    Assert.Equal(selector.Matches(element), selector.Matches(element, budget));
                }
            }
        }
    }

    private static HtmlConversionBudget NewBudget() => new(new HtmlToPdfOptions());

    private static CssSelector Selector(string text) => Assert.Single(CssSelector.ParseList(text)!);

    private static string Repeat(string text, int count) => string.Concat(Enumerable.Repeat(text, count));

    private static List<HtmlElement> Descendants(HtmlElement root)
    {
        var elements = new List<HtmlElement> { root };
        for (int i = 0; i < elements.Count; i++)
        {
            elements.InsertRange(i + 1, ChildElements(elements[i]));
        }

        return elements;
    }

    private static string RandomSelector(Random random)
    {
        var builder = new StringBuilder(RandomCompound(random)).Append(" ~ ").Append(RandomCompound(random));
        for (int i = random.Next(3); i > 0; i--)
        {
            string combinator = random.GetItems<string>([" ", " > ", " + ", " ~ "], 1)[0];
            builder.Insert(0, RandomCompound(random) + combinator);
        }

        return builder.ToString();
    }

    private static string RandomCompound(Random random) =>
        random.GetItems<string>(["*", "p", "p", "b", "div", ".a", ".b", "p.a", "#i", "[title]", "b:first-child", ".absent", "p:empty"], 1)[0];

    private static string RandomBody(Random random)
    {
        var builder = new StringBuilder();
        AppendChildren(3);
        return builder.ToString();

        void AppendChildren(int depth)
        {
            for (int i = random.Next(3) == 0 ? random.Next(5) : random.Next(15, 50); i > 0; i--)
            {
                string tag = random.GetItems<string>(["p", "p", "p", "b", "div"], 1)[0];
                string attribute = random.GetItems<string>(["", "", "", "", "", " class=a", " class=b", " class='a b'", " id=i", " title=x"], 1)[0];
                builder.Append('<').Append(tag).Append(attribute).Append('>');
                if (tag == "div" && depth > 0 && random.Next(4) == 0)
                {
                    AppendChildren(depth - 1);
                }

                builder.Append("</").Append(tag).Append('>');
            }
        }
    }
}
