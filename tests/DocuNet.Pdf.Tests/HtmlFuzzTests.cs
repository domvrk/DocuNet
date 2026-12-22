using System.Globalization;
using System.Text;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Imaging.Bmp;
using DocuNet.Imaging.Jpeg;
using DocuNet.Imaging.Png;
using DocuNet.Imaging.Tests;
using DocuNet.Imaging.Tiff;
using DocuNet.Pdf.Html;
using DocuNet.Pdf.Parsing;
using DocuNet.Pdf.Writing;
using Xunit;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// Deterministic, seed-reproducible mutation and generative fuzz tests for the HTML-to-PDF converter: byte and
/// encoding mutation (BOMs, invalid UTF-8, <c>&lt;meta charset&gt;</c>, non-seekable and async-only streams), mutation
/// of a corpus of realistic HTML+CSS documents, generated HTML tag soup, generated CSS and layout-stress soup, mutated
/// <c>data:</c> URI images under tight decode limits, cancellation and nesting at the supported depth limit.
/// </summary>
/// <remarks>
/// Every case must either convert to a PDF that opens in strict mode with a well-formed content stream (balanced
/// <c>q</c>/<c>Q</c> and <c>BT</c>/<c>ET</c>, finite operands; a sample is also rendered) or throw a documented
/// exception: <see cref="HtmlToPdfException"/>, or <see cref="OperationCanceledException"/> once cancelled. Any other
/// exception fails the test with the case label (category, seed and index), so a failure is reproduced with
/// <see cref="HtmlFuzz.Create"/>. Iteration counts are tuned to keep the suite fast in CI; the heavy exploratory
/// sweep runs the same generators with far more iterations.
/// </remarks>
public sealed class HtmlFuzzTests
{
    private const int Seed = 20261214;

    /// <summary>The most elements that nest inside <c>body</c> (depth 1) at <see cref="HtmlToPdfOptions.MaxSupportedDomDepth"/>.</summary>
    private const int MaxNestedElements = HtmlToPdfOptions.MaxSupportedDomDepth - 1;

    [Fact]
    public Task Fuzz_Mutated_Corpus_Documents_Convert_Or_Throw_Only_Documented_Exceptions() =>
        HtmlFuzz.AssertNoFindingsAsync(HtmlFuzzCategory.MutatedCorpus, Seed, 100);

    [Fact]
    public Task Fuzz_Mutated_Encoded_Bytes_Through_Streams_And_The_Decoder_Never_Crash() =>
        HtmlFuzz.AssertNoFindingsAsync(HtmlFuzzCategory.EncodedBytes, Seed, 100);

    [Fact]
    public Task Fuzz_Generated_Html_Tag_Soup_Never_Crashes() =>
        HtmlFuzz.AssertNoFindingsAsync(HtmlFuzzCategory.HtmlSoup, Seed, 100);

    [Fact]
    public Task Fuzz_Generated_Css_Soup_Never_Crashes() =>
        HtmlFuzz.AssertNoFindingsAsync(HtmlFuzzCategory.CssSoup, Seed, 80);

    [Fact]
    public Task Fuzz_Extreme_Layout_Geometry_Never_Crashes_Or_Writes_Invalid_Coordinates() =>
        HtmlFuzz.AssertNoFindingsAsync(HtmlFuzzCategory.LayoutStress, Seed, 40);

    [Fact]
    public Task Fuzz_Mutated_Data_Uri_Images_Under_Tight_Limits_Never_Crash() =>
        HtmlFuzz.AssertNoFindingsAsync(HtmlFuzzCategory.Images, Seed, 100);

    [Fact]
    public Task Fuzz_Cancellation_Mid_Conversion_Surfaces_Only_OperationCanceledException() =>
        HtmlFuzz.AssertNoFindingsAsync(HtmlFuzzCategory.Cancellation, Seed, 40);

    [Fact]
    public void Fuzz_Nesting_At_The_Supported_Depth_Limit_Never_Overflows_The_Stack()
    {
        // Every recursive stage (box building, intrinsic widths, block, inline-block and table layout) at the deepest
        // supported nesting, on threads with a small and a typical (Windows main thread) stack: either the document
        // converts or the conversion fails with HtmlToPdfException, never with a stack overflow, which would kill the
        // test host, or an InsufficientExecutionStackException.
        var findings = new List<string>();
        foreach (int stackSize in new[] { 256 * 1024, 1024 * 1024 })
        {
            Exception? failure = RunOnThread(stackSize, () => findings.AddRange(HtmlFuzz.DeepNestingFindings(stackSize)));
            Assert.Null(failure);
        }

        Assert.True(findings.Count == 0, string.Join(Environment.NewLine, findings.Take(5)));
    }

    /// <summary>
    /// Nesting deeper than the stack of the calling thread can lay out used to surface as an undocumented
    /// <see cref="InsufficientExecutionStackException"/> (from the block, table and intrinsic-width stack checks); it is
    /// now an <see cref="HtmlToPdfException"/> that names the remedy, with the stack exception as its inner exception.
    /// </summary>
    [Theory]
    [InlineData("<div>", 256)]
    [InlineData("<span>", 256)]
    [InlineData("<span style=\"display:inline-block\">", 256)]
    [InlineData("<span style=\"display:inline-block;width:50%\">x", 256)]
    [InlineData("<div style=\"display:table-cell\">", 256)]
    // Inline-blocks recurse through InlineLayout and LayoutBlockBox only; they once overflowed a 1 MiB stack past every check.
    [InlineData("<span style=\"display:inline-block;border:1px solid;width:50%\">x", 1024)]
    public void Nesting_Too_Deep_For_The_Thread_Stack_Either_Succeeds_Or_Throws_HtmlToPdfException(string open, int stackKiB)
    {
        string html = Nest(open, MaxNestedElements);
        var options = new HtmlToPdfOptions { MaxDomDepth = HtmlToPdfOptions.MaxSupportedDomDepth };

        byte[]? pdf = null;
        Exception? failure = RunOnThread(stackKiB * 1024, () => pdf = HtmlToPdfConverter.Convert(html, options));

        if (failure is null)
        {
            Assert.NotNull(pdf);
            using PdfDocument doc = PdfDocument.Open(pdf, PdfOpenOptions.Strict);
            Assert.True(doc.PageCount >= 1);
            return;
        }

        HtmlToPdfException ex = Assert.IsType<HtmlToPdfException>(failure);
        Assert.IsType<InsufficientExecutionStackException>(ex.InnerException);
        Assert.Contains("MaxDomDepth", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Exhausting_A_Tiny_Thread_Stack_Wraps_InsufficientExecutionStackException_As_HtmlToPdfException()
    {
        string html = Nest("<span style=\"display:inline-block;width:50%\">x", MaxNestedElements);
        var options = new HtmlToPdfOptions { MaxDomDepth = HtmlToPdfOptions.MaxSupportedDomDepth };

        Exception? failure = RunOnThread(128 * 1024, () => HtmlToPdfConverter.Convert(html, options));

        HtmlToPdfException ex = Assert.IsType<HtmlToPdfException>(failure);
        Assert.IsType<InsufficientExecutionStackException>(ex.InnerException);
        Assert.Contains("MaxDomDepth", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>The stack checks fire only when the stack is really short: with room to spare, the default depth converts every construct.</summary>
    [Fact]
    public void The_Default_Depth_Limit_Converts_Every_Nesting_Pattern_Given_Enough_Stack()
    {
        var options = new HtmlToPdfOptions();
        var failures = new List<string>();
        Exception? failure = RunOnThread(8 * 1024 * 1024, () =>
        {
            foreach ((string label, string html) in HtmlFuzz.DeepNestingDocuments(seed: 1, maxDomDepth: options.MaxDomDepth))
            {
                try
                {
                    using PdfDocument doc = PdfDocument.Open(HtmlToPdfConverter.Convert(html, options), PdfOpenOptions.Strict);
                }
                catch (HtmlToPdfException ex)
                {
                    failures.Add($"{label}: {ex.Message}");
                }
            }
        });

        Assert.Null(failure);
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private static string Nest(string open, int count)
    {
        var builder = new StringBuilder(open.Length * count);
        for (int i = 0; i < count; i++)
        {
            builder.Append(open);
        }

        return builder.ToString();
    }

    /// <summary>Runs <paramref name="action"/> on a new thread with the given stack size and returns the exception it threw, if any.</summary>
    private static Exception? RunOnThread(int stackSize, Action action)
    {
        Exception? failure = null;
        var thread = new Thread(
            () =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            },
            stackSize);
        thread.Start();
        thread.Join();
        return failure;
    }
}

/// <summary>The kinds of generated fuzz input.</summary>
internal enum HtmlFuzzCategory
{
    MutatedCorpus,
    EncodedBytes,
    HtmlSoup,
    CssSoup,
    LayoutStress,
    Images,
    Cancellation,
}

/// <summary>The public entry point a fuzz case converts through.</summary>
internal enum HtmlFuzzEntry
{
    String,
    StringToStream,
    SeekableStream,
    NonSeekableStream,
    AsyncString,
    AsyncStream,
    Builder,
}

/// <summary>One fuzz input: HTML text or raw bytes (with an optional encoding), options and the entry point.</summary>
internal sealed class HtmlFuzzCase
{
    public required string Label { get; init; }

    public string? Html { get; init; }

    public byte[]? Bytes { get; init; }

    public Encoding? Encoding { get; init; }

    public required HtmlToPdfOptions Options { get; init; }

    public HtmlFuzzEntry Entry { get; init; }

    /// <summary>Whether to render the first page of a successful conversion as well.</summary>
    public bool Render { get; init; }

    /// <summary>For cancellation cases: the source the image resolver cancels mid-conversion.</summary>
    public CancellationTokenSource? Cancellation { get; init; }

    public byte[] InputBytes => Bytes ?? Encoding.UTF8.GetBytes(Html ?? string.Empty);
}

/// <summary>Generators, mutators and the checking harness shared by <see cref="HtmlFuzzTests"/> and the exploratory sweep.</summary>
internal static class HtmlFuzz
{
    /// <summary>The source an <c>&lt;img&gt;</c> uses to make the image resolver cancel the conversion.</summary>
    private const string CancelSource = "cancel:now";

    private static readonly char[] InterestingChars =
    [
        '<', '>', '/', '"', '\'', '=', '&', '#', ';', '{', '}', '(', ')', '[', ']', ':', '!', '*', '-', '\0', '\n', '\r', '\t', '\f', ' ',
        '\u00A0', '\u00AD', '\u200B', '\u2028', '\u2029', '\u0085', '\uD800', '\uDBFF', '\uDC00', '\uFFFD', '\uFEFF', '\uFFFF', '\u20AC', '\u00E9',
        '\u4E2D', '\\', '%', '.', ',', '+', '~', '|', '^', '$', '@', 'e', 'E', '9', '0', 'x', '\u0001', '\u001F', '\u007F', '\u0080', '\u009F',
    ];

    private static readonly string[] Tokens =
    [
        "<div>", "</div>", "<p>", "</p>", "<table>", "</table>", "<tr>", "</tr>", "<td>", "</td>", "<th>", "<thead>", "</thead>", "<tbody>",
        "<tfoot>", "<caption>", "<ul>", "</ul>", "<ol>", "<li>", "</li>", "<dl><dt>", "<dd>", "<span>", "</span>", "<b>", "</b>", "<i>",
        "<br>", "<br/>", "</br>", "</p>", "<hr>", "<img src=\"{IMG0}\">", "<img>", "<img src=\"data:,\" alt=\"alt\">", "<pre>", "</pre>",
        "<script>", "</script>", "<style>", "</style>", "<title>", "</title>", "<textarea>", "</textarea>", "<template>", "</template>",
        "<!--", "-->", "<!DOCTYPE html>", "<?xml version=\"1.0\"?>", "<![CDATA[", "]]>", "&amp;", "&#999999999999;", "&#xFFFFFFFF;",
        "&#0;", "&;", "&#x;", "&#;", "&notanentity;", "&copy", "&#xD800;", "&#128;", "&#x1F600;", "&#x85;", "&nbsp", "&ampamp;", "<html>",
        "<body>", "<head>", "</head>", "</body>", "</html>", "<", ">", "</", "/>", "=", "\"", "'", " style=\"", "display:inline-block;",
        "break-before:page;", "@page{size:1pt}", "@media print{", "}", "{", " colspan=\"999999\"", " rowspan=\"0\"", "<font size=\"+2147483647\">",
        "<ol start=\"-2147483648\">", "<li value=\"2147483647\">", "<center>", "<button>", "<wbr>", "\u00AD", "<td colspan=1000>",
        "<div style=\"break-inside:avoid\">", "<span style=\"display:inline-block\">", "<div style=\"display:table\">",
        "<div style=\"display:table-cell\">", "<div style=\"display:table-row\">", "<p style=\"font-size:1e30pt\">",
        "<p style=\"line-height:0\">", "<div style=\"margin:-5000pt\">", "<div style=\"padding:50000pt\">", "<div style=\"border:10000pt solid\">",
        "<div style=\"width:1e10%\">", "<table border=1 cellpadding=1e9>", "<meta charset=\"latin1\">",
    ];

    private static readonly string[] SoupTags =
    [
        "div", "p", "span", "b", "i", "u", "s", "em", "strong", "a", "table", "thead", "tbody", "tfoot", "tr", "td", "th", "caption", "ul", "ol",
        "li", "dl", "dt", "dd", "h1", "h2", "h3", "h4", "h5", "h6", "pre", "blockquote", "center", "font", "small", "big", "sub", "sup", "code",
        "hr", "br", "img", "wbr", "script", "style", "title", "textarea", "template", "noscript", "xmp", "iframe", "html", "head", "body", "meta",
        "link", "button", "select", "option", "optgroup", "input", "form", "fieldset", "legend", "section", "article", "header", "footer", "nav",
        "main", "aside", "figure", "figcaption", "mark", "del", "ins", "nobr", "col", "colgroup", "listing", "plaintext", "svg", "math", "x-custom",
        "DIV", "Td", "TABLE", "base", "noembed", "noframes", "address", "menu", "dir", "details", "summary", "label", "q", "abbr", "var", "kbd",
        "applet", "basefont", "bgsound", "embed", "frame", "frameset", "keygen", "marquee", "object", "param", "hgroup", "search", "tt",
    ];

    private static readonly string[] AttributeNames =
    [
        "style", "class", "id", "colspan", "rowspan", "width", "height", "align", "valign", "bgcolor", "border", "cellpadding", "cellspacing",
        "src", "alt", "type", "start", "value", "size", "color", "face", "nowrap", "hidden", "href", "charset", "content", "http-equiv", "lang",
        "text", "data-x", "STYLE", "Class", "=weird", "a\"b", "x:y", "on-click",
    ];

    private static readonly string[] Numbers =
    [
        "0", "-0", "1", "-1", "0.5", ".5", "1.", "1e30", "-1e30", "1e-30", "1e308", "1e309", "-1e309", "NaN", "Infinity", "-5000", "50000", "100000",
        "999999999", "2147483647", "2147483648", "-2147483649", "1E3", "+3", "3.000000001", "0000012", "1e", "e1", "--1", "1.2.3", "0x10", "12",
        "72", "100", "3", "7",
    ];

    private static readonly string[] Units =
    [
        "pt", "px", "em", "rem", "ex", "ch", "%", "in", "cm", "mm", "q", "pc", "", "vh", "vw", "foo", "PT", "Px", "%%", " pt",
    ];

    private static readonly string[] Colors =
    [
        "#fff", "#ffffff", "#ffffffff", "#1234", "#12", "#ggg", "red", "Transparent", "currentcolor", "rgb(1,2,3)", "rgba(300,-5,1e9,2)",
        "rgb(10% 20% 30% / 50%)", "hsl(720deg, 200%, -5%)", "hsla(1e30,1,1,1)", "rgb(", ")(", "rgb()", "hsl(1 2)", "rebeccapurple", "#", "inherit",
        "initial", "unset", "rgba(0,0,0,0)", "rgb(NaN,1,1)",
    ];

    private static readonly string[] Properties =
    [
        "display", "color", "background", "background-color", "font", "font-family", "font-size", "font-weight", "font-style", "line-height",
        "text-align", "text-decoration", "text-decoration-line", "white-space", "visibility", "list-style", "list-style-type", "text-transform",
        "text-indent", "vertical-align", "width", "height", "min-width", "max-width", "min-height", "max-height", "margin", "margin-top",
        "margin-left", "margin-right", "margin-bottom", "padding", "padding-top", "padding-left", "padding-right", "padding-bottom", "border",
        "border-top", "border-left", "border-width", "border-style", "border-color", "border-bottom-width", "border-right-color",
        "border-collapse", "border-spacing", "box-sizing", "break-before", "break-after", "break-inside", "page-break-before",
        "page-break-after", "page-break-inside", "size", "float", "position", "unknown-prop", "DISPLAY", "-webkit-x", "", "border-right",
        "border-top-color", "border-left-style", "border-bottom", "font-variant", "list-style-position", "margin-inline", "text-decoration-color",
    ];

    private static readonly string[] Keywords =
    [
        "none", "block", "inline", "inline-block", "list-item", "table", "table-row", "table-cell", "table-row-group", "table-header-group",
        "table-footer-group", "table-caption", "table-column", "contents", "flex", "grid", "inline-table", "auto", "normal", "bold", "bolder",
        "lighter", "italic", "oblique", "center", "left", "right", "justify", "underline", "line-through", "pre", "pre-wrap", "pre-line",
        "nowrap", "break-spaces", "hidden", "visible", "collapse", "separate", "disc", "circle", "square", "decimal", "decimal-leading-zero",
        "lower-alpha", "upper-roman", "lower-roman", "uppercase", "lowercase", "capitalize", "sub", "super", "middle", "top", "bottom",
        "border-box", "content-box", "page", "always", "avoid", "avoid-page", "thin", "medium", "thick", "solid", "dashed", "double", "inherit",
        "initial", "unset", "serif", "monospace", "\"Times New Roman\"", "symbol", "zapfdingbats", "a4", "letter", "landscape", "portrait",
        "small", "xx-large", "smaller", "larger", "!important", "! important", ";", "url(data:,x)", "\"unclosed", "'q'", "\\", "(", ")",
        "baseline", "text-top", "text-bottom", "dotted", "groove", "ridge", "inset", "outset", "flow-root", "inline-flex", "inline-grid",
        "run-in", "table-column-group", "lower-latin", "upper-latin", "small-caps", "inside", "outside", "x-large", "xx-small", "xxx-large",
        "a3", "a5", "b4", "b5", "ledger", "legal", "tabloid", "recto", "verso", "transparent", "cursive", "fantasy", "system-ui", "courier",
    ];

    private static readonly string[] SelectorPieces =
    [
        "*", "div", "p", "span", "td", "th", "tr", "table", "li", "ul", "ol", "body", "html", "img", ".a", ".b", "#x", "#y", "[style]",
        "[class~=a]", "[id|=x]", "[colspan^='1']", "[src$=\"png\"]", "[title*=x i]", ":first-child", ":last-child", ":only-child", ":root",
        ":link", ":any-link", ":empty", ":hover", "::before", ":not(p)", "[", "]", "((", "\\", ".", "#", ":", "[a=", "a\\:b", "*|*", "-x", "_y", "\u00E9",
    ];

    private static readonly string[] Combinators = [" ", " > ", " + ", " ~ ", ">", "+", "~", "  ", " >> ", ",", ", ", " , "];

    private static readonly string[] Entities =
    [
        "&amp;", "&lt;", "&gt;", "&quot;", "&apos;", "&nbsp;", "&copy;", "&euro;", "&mdash;", "&hellip;", "&alpha;", "&Omega;", "&#65;",
        "&#x41;", "&#128;", "&#x80;", "&#159;", "&#0;", "&#xD800;", "&#xDFFF;", "&#x10FFFF;", "&#x110000;", "&#999999999999;",
        "&#xFFFFFFFF;", "&#-1;", "&#;", "&#x;", "&;", "&", "&&", "&copy2026", "&ampx", "&nbspx", "&unknown;", "&AMP", "&LT;", "&#65",
        "&#x1F600;", "&#9;", "&#10;", "&#13;", "&#12;", "&#x2028;", "&#133;", "&#xA0;",
    ];

    private static readonly string[] Words =
    [
        "lorem", "ipsum", "dolor", "sit", "amet", "consectetur", "adipiscing", "elit", "sed", "do", "eiusmod", "tempor", "WWWWWWWWWWWWWWWWWW",
        "self-contained", "\u00E9t\u00E9", "\u4E2D\u6587", "\u20AC100", "a\u00ADb\u00ADc", "x\u200By", "1,234.56", "\t", "  ", "\n", "&",
    ];

    // Initialized before the corpus, whose {IMGn} placeholders expand to these images.
    private static readonly List<byte[]> ImageFiles = BuildImageFiles();

    private static readonly string[] Corpus = BuildCorpus();

    private static readonly (Encoding Encoding, byte[] Preamble)[] TextEncodings =
    [
        (new UTF8Encoding(false), []),
        (new UTF8Encoding(false), [0xEF, 0xBB, 0xBF]),
        (new UnicodeEncoding(false, false), [0xFF, 0xFE]),
        (new UnicodeEncoding(false, false), []),
        (new UnicodeEncoding(true, false), [0xFE, 0xFF]),
        (Encoding.Latin1, []),
        (new UTF8Encoding(false), [0xEF, 0xBB, 0xBF, 0xFF, 0xFE]),
        (new UnicodeEncoding(false, false), [0xFF, 0xFE, 0xEF, 0xBB, 0xBF]),
        (new UTF32Encoding(false, false), [0xFF, 0xFE, 0x00, 0x00]),
    ];

    private static readonly Encoding?[] ExplicitEncodings =
    [
        null, null, null, Encoding.UTF8, Encoding.Latin1, Encoding.Unicode, Encoding.BigEndianUnicode, Encoding.UTF32, Encoding.ASCII,
        new UTF8Encoding(true),

        // Strict encodings throw DecoderFallbackException on invalid bytes unless the decoder replaces them.
        new UTF8Encoding(false, true), new UTF8Encoding(true, true), new UnicodeEncoding(false, true, true),
        new UnicodeEncoding(true, false, true), new UTF32Encoding(false, true, true),
        Encoding.GetEncoding("us-ascii", EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback),
    ];

    private static readonly string[] MetaDeclarations =
    [
        "<meta charset=\"utf-8\">", "<meta charset=\"iso-8859-1\">", "<meta charset=windows-1252>", "<meta charset='latin1'>",
        "<meta http-equiv=\"Content-Type\" content=\"text/html; charset=ISO-8859-1\">", "<meta charset=\"\">", "<meta charset=\"x-unknown\">",
        "<meta charset=\"utf-16\">", "<meta charset", "<meta charset=", "<meta data-charset=\"latin1\">", "<!-- <meta charset=\"latin1\"> -->",
        "<meta content=\"charset=latin1\"", "<meta charset=\"latin1", "<META CHARSET=LATIN1>", "<meta/charset=latin1>", "<p title='<meta charset=latin1>'>",
        "<meta charset=\"us-ascii\">", "<meta\fcharset=latin1>",
    ];

    /// <summary>Creates fuzz case <paramref name="index"/> of <paramref name="category"/> for <paramref name="seed"/> (deterministic).</summary>
    public static HtmlFuzzCase Create(HtmlFuzzCategory category, int seed, int index)
    {
        var rng = new Random(unchecked((seed * 7919) + ((int)category * 1_000_003) + index));
        string label = string.Create(CultureInfo.InvariantCulture, $"{category}#{seed}/{index}");
        return category switch
        {
            HtmlFuzzCategory.MutatedCorpus => StringCase(label, rng, Mutate(Pick(rng, Corpus), rng, rng.Next(1, 5)), RandomOptions(rng)),
            HtmlFuzzCategory.EncodedBytes => BytesCase(label, rng),
            HtmlFuzzCategory.HtmlSoup => StringCase(label, rng, HtmlSoup(rng), RandomOptions(rng)),
            HtmlFuzzCategory.CssSoup => StringCase(label, rng, CssDocument(rng), RandomOptions(rng)),
            HtmlFuzzCategory.LayoutStress => StringCase(label, rng, LayoutStress(rng), StressOptions(rng)),
            HtmlFuzzCategory.Images => StringCase(label, rng, ImageDocument(rng), ImageOptions(rng)),
            _ => CancellationCase(label, rng),
        };
    }

    /// <summary>Runs <paramref name="count"/> cases of <paramref name="category"/> and fails with the first findings.</summary>
    public static async Task AssertNoFindingsAsync(HtmlFuzzCategory category, int seed, int count)
    {
        var findings = new List<string>();
        for (int index = 0; index < count; index++)
        {
            HtmlFuzzCase fuzzCase = Create(category, seed, index);
            if (await ExerciseAsync(fuzzCase).ConfigureAwait(false) is { } finding)
            {
                findings.Add(finding);
            }
        }

        Assert.True(findings.Count == 0, $"{findings.Count} finding(s):{Environment.NewLine}{string.Join(Environment.NewLine, findings.Take(5))}");
    }

    /// <summary>Converts the case and checks the outcome; returns a description of a contract violation, or null.</summary>
    public static async Task<string?> ExerciseAsync(HtmlFuzzCase fuzzCase) => (await RunAsync(fuzzCase).ConfigureAwait(false)).Finding;

    /// <summary>
    /// Converts the case and checks the outcome: the contract violation (or null) and a short description of how the
    /// conversion ended (for the statistics of the exploratory sweep).
    /// </summary>
    public static async Task<(string? Finding, string Outcome)> RunAsync(HtmlFuzzCase fuzzCase)
    {
        if (fuzzCase.Bytes is { } raw)
        {
            try
            {
                _ = HtmlTextDecoder.Decode(raw, fuzzCase.Encoding);
            }
            catch (Exception ex) when (ex is not HtmlToPdfException)
            {
                return (Describe(fuzzCase, "HtmlTextDecoder threw", ex), "decoder crash");
            }
        }

        byte[] pdf;
        try
        {
            pdf = await ConvertAsync(fuzzCase).ConfigureAwait(false);
        }
        catch (HtmlToPdfException ex)
        {
            return (null, "limit: " + LimitName(ex.Message));
        }
        catch (OperationCanceledException) when (fuzzCase.Cancellation is { IsCancellationRequested: true })
        {
            return (null, "cancelled");
        }
        catch (Exception ex)
        {
            return (Describe(fuzzCase, "unexpected exception", ex), "crash");
        }

        if (fuzzCase.Cancellation is { IsCancellationRequested: true })
        {
            return ($"{fuzzCase.Label}: the conversion completed although it was cancelled", "cancellation ignored");
        }

        try
        {
            (string? problem, string outcome) = VerifyPdf(fuzzCase, pdf);
            return problem is null ? (null, outcome) : (problem, "invalid pdf");
        }
        catch (Exception ex)
        {
            return (Describe(fuzzCase, "invalid PDF output", ex), "invalid pdf");
        }
    }

    /// <summary>The option named by a limit message (<c>HtmlToPdfOptions.X</c>), or its first words.</summary>
    private static string LimitName(string message)
    {
        int option = message.IndexOf("HtmlToPdfOptions.", StringComparison.Ordinal);
        if (option < 0)
        {
            return message.Length > 48 ? message[..48] : message;
        }

        int end = option + 17;
        while (end < message.Length && (char.IsAsciiLetterOrDigit(message[end]) || message[end] == '.'))
        {
            end++;
        }

        return message[option..end].TrimEnd('.');
    }

    /// <summary>Converts documents nested to <see cref="HtmlToPdfOptions.MaxSupportedDomDepth"/> in every recursive construct.</summary>
    public static IEnumerable<string> DeepNestingFindings(int stackSize)
    {
        var options = new HtmlToPdfOptions { MaxDomDepth = HtmlToPdfOptions.MaxSupportedDomDepth, MaxPages = 50 };
        string prefix = string.Create(CultureInfo.InvariantCulture, $"deep nesting (stack {stackSize / 1024} KB) ");
        foreach ((string label, string html) in DeepNestingDocuments(seed: 20261214))
        {
            string? finding;
            try
            {
                byte[] pdf = HtmlToPdfConverter.Convert(html, options);
                using PdfDocument doc = PdfDocument.Open(pdf, PdfOpenOptions.Strict);
                finding = null;
            }
            catch (HtmlToPdfException)
            {
                finding = null;
            }
            catch (Exception ex)
            {
                finding = $"{prefix}{label}: {ex.GetType().Name}: {ex.Message}{Environment.NewLine}{ex.StackTrace}";
            }

            if (finding is not null)
            {
                yield return finding;
            }
        }
    }

    /// <summary>
    /// Documents that nest each recursive construct (and random mixes of them) as deep as a <see cref="HtmlToPdfOptions.MaxDomDepth"/>
    /// of <paramref name="maxDomDepth"/> allows, counting the <c>tbody</c> implied by a <c>tr</c> directly in a <c>table</c> (<c>body</c> is depth 1, so <paramref name="maxDomDepth"/> - 1 elements nest inside it).
    /// </summary>
    public static IEnumerable<(string Label, string Html)> DeepNestingDocuments(int seed, int maxDomDepth = HtmlToPdfOptions.MaxSupportedDomDepth)
    {
        int maxNested = maxDomDepth - 1;
        (string Open, string Close)[] patterns =
        [
            ("<div>", "</div>"),
            ("<span>", "</span>"),
            ("<div style=\"break-inside:avoid;margin-top:1pt\">", "</div>"),
            ("<span style=\"display:inline-block\">", "</span>"),
            ("<span style=\"display:inline-block;border:1px solid;width:50%\">x ", "</span>"),
            ("<table><tr><td>", "</td></tr></table>"),
            ("<table border=1 style=\"break-inside:avoid\"><tbody><tr><td>", "</td></tr></tbody></table>"),
            ("<table><caption>", "</caption></table>"),
            ("<ul><li>", "</li></ul>"),
            ("<ol><li>", "</li></ol>"),
            ("<blockquote>", "</blockquote>"),
            ("<dl><dd>", "</dd></dl>"),
            ("<div style=\"display:table\">", "</div>"),
            ("<div style=\"display:table-cell\">", "</div>"),
            ("<div style=\"display:table-row\">", "</div>"),
            ("<div style=\"display:list-item\">", "</div>"),
            ("<font size=+1>", "</font>"),
            ("<template>", "</template>"),
            ("<pre>", "</pre>"),
            ("<a href=x>", "</a>"),
            ("<td>", string.Empty),
            ("<div style=\"display:inline-table\">", "</div>"),
            ("<span style=\"display:inline-block\"><table><tr><td>", "</td></tr></table></span>"),
        ];

        foreach ((string open, string close) in patterns)
        {
            int levels = maxNested / CountTags(open);
            yield return (open, string.Concat(Enumerable.Repeat(open, levels)) + "deep text" + string.Concat(Enumerable.Repeat(close, levels)));
        }

        // Mixed nesting, one random construct per level.
        var rng = new Random(seed);
        for (int round = 0; round < 3; round++)
        {
            var open = new StringBuilder();
            var close = new Stack<string>();
            int depth = 0;
            while (true)
            {
                (string o, string c) = patterns[rng.Next(patterns.Length)];
                if (depth + CountTags(o) > maxNested)
                {
                    break;
                }

                depth += CountTags(o);
                open.Append(o);
                close.Push(c);
            }

            yield return ("mixed round " + round.ToString(CultureInfo.InvariantCulture), open + "mixed" + string.Concat(close));
        }

        static int CountTags(string open) =>
            open.Count(c => c == '<') + (open.Contains("<table><tr>", StringComparison.Ordinal) ? 1 : 0);
    }

    // ---- Conversion and verification ------------------------------------------------------------------------------

    private static async Task<byte[]> ConvertAsync(HtmlFuzzCase fuzzCase)
    {
        CancellationToken token = fuzzCase.Cancellation?.Token ?? CancellationToken.None;
        switch (fuzzCase.Entry)
        {
            case HtmlFuzzEntry.AsyncString:
            {
                await using AsyncOnlyStream output = AsyncOnlyStream.ForWriting();
                await HtmlToPdfConverter.ConvertAsync(fuzzCase.Html!, output, fuzzCase.Options, token).ConfigureAwait(false);
                return output.ToArray();
            }

            case HtmlFuzzEntry.AsyncStream:
            {
                await using AsyncOnlyStream input = AsyncOnlyStream.ForReading(fuzzCase.InputBytes);
                await using AsyncOnlyStream output = AsyncOnlyStream.ForWriting();
                await HtmlToPdfConverter.ConvertAsync(input, output, fuzzCase.Options, fuzzCase.Encoding, token).ConfigureAwait(false);
                return output.ToArray();
            }

            default:
                return Convert(fuzzCase);
        }
    }

    /// <summary>Converts through one of the synchronous entry points.</summary>
    private static byte[] Convert(HtmlFuzzCase fuzzCase)
    {
        switch (fuzzCase.Entry)
        {
            case HtmlFuzzEntry.String:
                return HtmlToPdfConverter.Convert(fuzzCase.Html!, fuzzCase.Options);
            case HtmlFuzzEntry.StringToStream:
            {
                using var output = new MemoryStream();
                HtmlToPdfConverter.Convert(fuzzCase.Html!, output, fuzzCase.Options);
                return output.ToArray();
            }

            case HtmlFuzzEntry.SeekableStream:
            {
                using var input = new MemoryStream(fuzzCase.InputBytes, writable: false);
                using var output = new MemoryStream();
                HtmlToPdfConverter.Convert(input, output, fuzzCase.Options, fuzzCase.Encoding);
                return output.ToArray();
            }

            case HtmlFuzzEntry.NonSeekableStream:
            {
                using var input = new NonSeekableReadStream(fuzzCase.InputBytes, (fuzzCase.InputBytes.Length % 97) + 1);
                using var output = new NonSeekableWriteStream();
                HtmlToPdfConverter.Convert(input, output, fuzzCase.Options, fuzzCase.Encoding);
                return output.ToArray();
            }

            default:
                return new PdfDocumentBuilder { Title = "fuzz" }.AddHtml(fuzzCase.Html!, fuzzCase.Options).ToArray();
        }
    }

    /// <summary>
    /// Opens the PDF strictly, checks the media boxes and content streams of its first pages and, for cases marked
    /// <see cref="HtmlFuzzCase.Render"/>, renders the first page. Returns the problem found (or null) and the outcome.
    /// </summary>
    private static (string? Problem, string Outcome) VerifyPdf(HtmlFuzzCase fuzzCase, byte[] pdf)
    {
        using PdfDocument doc = PdfDocument.Open(pdf, PdfOpenOptions.Strict);
        if (doc.Pages.Count == 0)
        {
            return ($"{fuzzCase.Label}: the PDF has no pages", string.Empty);
        }

        for (int p = 0; p < Math.Min(doc.Pages.Count, 40); p++)
        {
            PdfPage page = doc.Pages[p];
            PdfRectangle box = page.MediaBox;
            if (!double.IsFinite(box.Width) || !double.IsFinite(box.Height) || box.Width < 1 || box.Height < 1 || box.Width > 14_400 || box.Height > 14_400)
            {
                return ($"{fuzzCase.Label}: page {p} has an invalid media box {box}", string.Empty);
            }

            if (CheckContent(page.GetDecodedContentBytes()) is { } problem)
            {
                return ($"{fuzzCase.Label}: page {p} content stream: {problem}", string.Empty);
            }
        }

        if (!fuzzCase.Render)
        {
            return (null, "converted");
        }

        PdfPage first = doc.Pages[0];
        double area = first.MediaBox.Width * first.MediaBox.Height / (72.0 * 72.0);
        double dpi = Math.Clamp(Math.Sqrt(1_000_000 / Math.Max(area, 1e-6)), 1, 36);
        PdfRenderResult result;
        try
        {
            result = first.RenderWithDiagnostics(new PdfRenderOptions { Dpi = dpi, Lenient = false });
        }
        catch (ImageCodecException ex) when (ex.IsLimitExceeded)
        {
            // A valid page can be denser than the renderer's work budget (for example, hundreds of thousands of glyphs
            // stacked by a tiny line-height); that is the renderer's denial-of-service guard, not a conversion defect.
            return (null, "converted, render budget exceeded");
        }

        return result.Warnings.Count > 0
            ? ($"{fuzzCase.Label}: rendering warned: {result.Warnings[0]}", string.Empty)
            : (null, "converted+rendered");
    }

    /// <summary>Checks that a content stream lexes, keeps <c>q</c>/<c>Q</c> and <c>BT</c>/<c>ET</c> balanced and has only finite, moderate operands.</summary>
    private static string? CheckContent(byte[] content)
    {
        var lexer = new PdfLexer(content);
        int saves = 0;
        bool inText = false;
        while (true)
        {
            PdfToken token = lexer.NextToken();
            switch (token.Kind)
            {
                case PdfTokenKind.EndOfInput:
                    return saves != 0 || inText ? $"unbalanced graphics state (q depth {saves}, in text {inText})" : null;
                case PdfTokenKind.Real when !double.IsFinite(token.RealValue) || Math.Abs(token.RealValue) > 1e10:
                    return "operand out of range: " + token;
                case PdfTokenKind.Integer when Math.Abs(token.IntegerValue) > 10_000_000_000L:
                    return "operand out of range: " + token;
                case PdfTokenKind.Keyword when token.IsKeyword("q"u8):
                    saves++;
                    break;
                case PdfTokenKind.Keyword when token.IsKeyword("Q"u8):
                    if (--saves < 0)
                    {
                        return "Q without q";
                    }

                    break;
                case PdfTokenKind.Keyword when token.IsKeyword("BT"u8):
                    if (inText)
                    {
                        return "nested BT";
                    }

                    inText = true;
                    break;
                case PdfTokenKind.Keyword when token.IsKeyword("ET"u8):
                    if (!inText)
                    {
                        return "ET without BT";
                    }

                    inText = false;
                    break;
            }
        }
    }

    private static string Describe(HtmlFuzzCase fuzzCase, string what, Exception ex) =>
        $"{fuzzCase.Label} ({fuzzCase.Entry}): {what}: {ex.GetType().Name}: {ex.Message}{Environment.NewLine}{ex.StackTrace}";

    // ---- Cases ----------------------------------------------------------------------------------------------------

    private static HtmlFuzzCase StringCase(string label, Random rng, string html, HtmlToPdfOptions options)
    {
        HtmlFuzzEntry[] entries =
        [
            HtmlFuzzEntry.String, HtmlFuzzEntry.String, HtmlFuzzEntry.String, HtmlFuzzEntry.StringToStream, HtmlFuzzEntry.Builder,
            HtmlFuzzEntry.AsyncString, HtmlFuzzEntry.SeekableStream, HtmlFuzzEntry.NonSeekableStream, HtmlFuzzEntry.AsyncStream,
        ];
        return new HtmlFuzzCase
        {
            Label = label,
            Html = html,
            Options = options,
            Entry = Pick(rng, entries),
            Render = rng.Next(4) == 0,
        };
    }

    private static HtmlFuzzCase BytesCase(string label, Random rng)
    {
        string html = Pick(rng, Corpus);
        if (rng.Next(3) == 0)
        {
            html = Mutate(html, rng, 1);
        }

        if (rng.Next(4) != 0)
        {
            string meta = Pick(rng, MetaDeclarations);
            int at = rng.Next(3) == 0 ? rng.Next(html.Length + 1) : 0;
            html = html.Insert(at, meta);
        }

        (Encoding encoding, byte[] preamble) = Pick(rng, TextEncodings);
        byte[] bytes = [.. preamble, .. encoding.GetBytes(html)];
        int mutations = rng.Next(0, 4);
        for (int i = 0; i < mutations; i++)
        {
            bytes = MutateBytes(bytes, rng);
        }

        HtmlFuzzEntry[] entries = [HtmlFuzzEntry.SeekableStream, HtmlFuzzEntry.NonSeekableStream, HtmlFuzzEntry.AsyncStream];
        return new HtmlFuzzCase
        {
            Label = label,
            Bytes = bytes,
            Encoding = Pick(rng, ExplicitEncodings),
            Options = RandomOptions(rng),
            Entry = Pick(rng, entries),
            Render = rng.Next(4) == 0,
        };
    }

    private static HtmlFuzzCase CancellationCase(string label, Random rng)
    {
        string html = rng.Next(3) switch
        {
            0 => Pick(rng, Corpus),
            1 => HtmlSoup(rng),
            _ => CssDocument(rng),
        };
        string image = $"<img src=\"{CancelSource}\" alt=\"c\">";
        html = html.Insert(rng.Next(html.Length + 1), image) + image;

        var source = new CancellationTokenSource();
        if (rng.Next(5) == 0)
        {
            source.Cancel(); // already cancelled when the conversion starts
        }

        HtmlToPdfOptions options = RandomOptions(rng);
        options.MaxDomNodes = 100_000;
        options.MaxDomDepth = 1024;
        options.MaxHtmlBytes = 16 * 1024 * 1024;
        options.ImageResolver = src =>
        {
            if (src == CancelSource)
            {
                source.Cancel();
            }

            return null;
        };

        HtmlFuzzEntry[] entries = [HtmlFuzzEntry.AsyncString, HtmlFuzzEntry.AsyncStream];
        return new HtmlFuzzCase
        {
            Label = label,
            Html = html,
            Options = options,
            Entry = Pick(rng, entries),
            Cancellation = source,
        };
    }

    // ---- Options ----------------------------------------------------------------------------------------------------

    private static HtmlToPdfOptions RandomOptions(Random rng)
    {
        // Mostly permissive limits (so the later stages are reached), occasionally tight ones.
        var options = new HtmlToPdfOptions
        {
            MaxPages = Pick(rng, [1, 3, 30, 100, 200, 200]),
            DefaultFont = (PdfStandardFont)rng.Next(14),
            DefaultFontSize = Pick(rng, [0.01, 1, 12, 12, 12, 12, 36, 1000]),
            DefaultLineHeight = Pick(rng, [0.001, 0.5, 1.3, 1.3, 1.3, 2, 100]),
            DefaultTextColor = Pick(rng, [RgbaColor.Black, RgbaColor.Black, RgbaColor.Transparent, new RgbaColor(200, 10, 10, 128)]),
            MaxDomDepth = rng.Next(8) == 0 ? Pick(rng, [1, 2, 3, 32]) : Pick(rng, [256, 1024]),
            MaxDomNodes = rng.Next(8) == 0 ? Pick(rng, [1, 2, 10, 500]) : 100_000,
            MaxCssWork = rng.Next(8) == 0 ? Pick(rng, [1, 100, 5_000, 50_000]) : 100_000_000,
            ImageEncodingOptions = RandomEncoding(rng),
            Title = rng.Next(6) == 0 ? RandomText(rng, 20) : null,
            Author = rng.Next(8) == 0 ? "(Author) \\ \uD800 \u4E2D" : null,
            Subject = rng.Next(8) == 0 ? RandomText(rng, 10) : null,
            CreationDate = rng.Next(8) == 0 ? new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.FromHours(rng.Next(-12, 14))) : null,
        };

        if (rng.Next(12) == 0)
        {
            options.MaxHtmlBytes = rng.Next(1, 4096);
        }

        SetRandomPage(options, rng);
        if (rng.Next(4) == 0)
        {
            options.ImageDecodeLimits = TightLimits(rng);
        }

        return options;
    }

    private static HtmlToPdfOptions StressOptions(Random rng)
    {
        HtmlToPdfOptions options = RandomOptions(rng);
        options.MaxPages = Pick(rng, [5, 50, 300, 1000]);
        options.MaxDomDepth = 1024;
        options.MaxDomNodes = 100_000;
        options.MaxCssWork = 100_000_000;
        options.MaxHtmlBytes = 16 * 1024 * 1024;
        if (rng.Next(3) == 0)
        {
            double width = 1.01 + (rng.NextDouble() * Pick(rng, [2.0, 20, 200]));
            double height = 1.01 + (rng.NextDouble() * Pick(rng, [2.0, 20, 200]));
            options.PageSize = new PdfPageSize(width, height);
            options.MarginTop = options.MarginBottom = (height - 1.001) * rng.NextDouble() / 2;
            options.MarginLeft = options.MarginRight = (width - 1.001) * rng.NextDouble() / 2;
        }

        return options;
    }

    private static HtmlToPdfOptions ImageOptions(Random rng)
    {
        HtmlToPdfOptions options = RandomOptions(rng);
        options.MaxDomNodes = 100_000;
        options.MaxDomDepth = 256;
        options.MaxHtmlBytes = 16 * 1024 * 1024;
        options.ImageDecodeLimits = rng.Next(3) == 0 ? ImageDecodeLimits.Default : TightLimits(rng);
        options.ImageResolver = rng.Next(3) == 0 ? src => src.Length % 3 == 0 ? TestImage((src.Length % 7) + 1, PixelFormat.Rgba32) : null : null;
        return options;
    }

    private static void SetRandomPage(HtmlToPdfOptions options, Random rng)
    {
        switch (rng.Next(8))
        {
            case 0:
                options.PageSize = PdfPageSize.A4;
                break;
            case 1:
                options.PageSize = new PdfPageSize(1.5 + (rng.NextDouble() * 10), 1.5 + (rng.NextDouble() * 10));
                break;
            case 2:
                options.PageSize = new PdfPageSize(50 + rng.Next(400), 50 + rng.Next(400));
                break;
            case 3:
                options.PageSize = new PdfPageSize(14_400, 40 + rng.Next(200));
                break;
            case 4:
                options.PageSize = new PdfPageSize(30 + rng.Next(100), 14_400);
                break;
        }

        double width = options.PageSize.Width;
        double height = options.PageSize.Height;
        if (options.MarginLeft + options.MarginRight >= width - 1 || options.MarginTop + options.MarginBottom >= height - 1 || rng.Next(3) == 0)
        {
            options.MarginLeft = (width - 1.001) * rng.NextDouble() * 0.49;
            options.MarginRight = (width - 1.001) * rng.NextDouble() * 0.49;
            options.MarginTop = (height - 1.001) * rng.NextDouble() * 0.49;
            options.MarginBottom = (height - 1.001) * rng.NextDouble() * 0.49;
        }
    }

    private static ImageDecodeLimits TightLimits(Random rng) => new()
    {
        MaxWidth = Pick(rng, [1, 3, 8, 64, 65_535]),
        MaxHeight = Pick(rng, [1, 3, 8, 64, 65_535]),
        MaxPixelBufferBytes = Pick(rng, [1L, 16, 64, 4096, 1L << 20]),
        MaxTotalPixelBytes = Pick(rng, [1L, 32, 100, 10_000, 1L << 22]),
        MaxInputBytes = Pick(rng, [0L, 10, 100, 1000, 1L << 20]),
        MaxIccProfileBytes = Pick(rng, [1, 128, 1 << 20]),
    };

    private static PdfImageEncodingOptions? RandomEncoding(Random rng) => rng.Next(5) switch
    {
        0 => new PdfImageEncodingOptions { Compression = PdfImageCompression.Jpeg, JpegQuality = rng.Next(1, 101) },
        1 => new PdfImageEncodingOptions { FlateLevel = System.IO.Compression.CompressionLevel.NoCompression, UsePngPredictor = false },
        2 => new PdfImageEncodingOptions { FlateLevel = System.IO.Compression.CompressionLevel.Fastest },
        _ => null,
    };

    // ---- Mutation -----------------------------------------------------------------------------------------------------

    /// <summary>Applies <paramref name="rounds"/> random text mutations (truncations, flips, splices, duplications, ...).</summary>
    public static string Mutate(string text, Random rng, int rounds)
    {
        for (int round = 0; round < rounds; round++)
        {
            text = MutateOnce(text, rng);
        }

        return text;
    }

    private static string MutateOnce(string text, Random rng)
    {
        int length = text.Length;
        switch (rng.Next(9))
        {
            case 0: // truncate
                return text[..rng.Next(length + 1)];
            case 1: // replace characters with interesting ones
            {
                char[] chars = text.ToCharArray();
                int flips = rng.Next(1, 9);
                for (int i = 0; i < flips && chars.Length > 0; i++)
                {
                    chars[rng.Next(chars.Length)] = Pick(rng, InterestingChars);
                }

                return new string(chars);
            }

            case 2: // delete a slice
            {
                if (length == 0)
                {
                    return text;
                }

                int start = rng.Next(length);
                return text.Remove(start, rng.Next(1, Math.Min(64, length - start) + 1));
            }

            case 3: // insert tokens
            {
                var builder = new StringBuilder(text);
                int inserts = rng.Next(1, 5);
                for (int i = 0; i < inserts; i++)
                {
                    builder.Insert(rng.Next(builder.Length + 1), Expand(Pick(rng, Tokens)));
                }

                return builder.ToString();
            }

            case 4: // duplicate a slice, possibly many times (amplifies nesting and repetition)
            {
                if (length == 0)
                {
                    return text;
                }

                int start = rng.Next(length);
                string slice = text.Substring(start, rng.Next(1, Math.Min(200, length - start) + 1));
                int copies = rng.Next(4) == 0 ? rng.Next(2, 60) : 1;
                return text.Insert(rng.Next(length + 1), string.Concat(Enumerable.Repeat(slice, copies)));
            }

            case 5: // splice with another corpus document
            {
                string other = Pick(rng, Corpus);
                return text[..rng.Next(length + 1)] + other[rng.Next(other.Length + 1)..];
            }

            case 6: // replace a number with an extreme one
            {
                int digit = IndexOfDigit(text, rng.Next(length + 1));
                if (digit < 0)
                {
                    return text + Pick(rng, Numbers);
                }

                int end = digit;
                while (end < length && (char.IsAsciiDigit(text[end]) || text[end] == '.'))
                {
                    end++;
                }

                return string.Concat(text.AsSpan(0, digit), Pick(rng, Numbers), text.AsSpan(end));
            }

            case 7: // rename a tag
            {
                int lt = text.IndexOf('<', rng.Next(length + 1));
                if (lt < 0 || lt + 1 >= length)
                {
                    return text;
                }

                int nameStart = text[lt + 1] == '/' ? lt + 2 : lt + 1;
                int nameEnd = nameStart;
                while (nameEnd < length && char.IsAsciiLetterOrDigit(text[nameEnd]))
                {
                    nameEnd++;
                }

                return string.Concat(text.AsSpan(0, nameStart), Pick(rng, SoupTags), text.AsSpan(nameEnd));
            }

            default: // insert a random CSS declaration into a style attribute or sheet
            {
                int at = text.IndexOf("style", rng.Next(length + 1), StringComparison.Ordinal);
                int quote = at < 0 ? -1 : text.IndexOfAny(['"', '{'], at);
                return quote < 0 ? text + "<p style=\"" + Declaration(rng) + "\">x</p>" : text.Insert(quote + 1, Declaration(rng) + ";");
            }
        }
    }

    private static int IndexOfDigit(string text, int from)
    {
        for (int i = from; i < text.Length; i++)
        {
            if (char.IsAsciiDigit(text[i]))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Truncates, flips, deletes or inserts bytes (including invalid UTF-8 and stray BOMs).</summary>
    public static byte[] MutateBytes(byte[] source, Random rng)
    {
        byte[][] inserts =
        [
            [0xC0, 0x80], [0xED, 0xA0, 0x80], [0xF4, 0x90, 0x80, 0x80], [0x80], [0xBF, 0xBF], [0xFF, 0xFE], [0xFE, 0xFF], [0xEF, 0xBB, 0xBF],
            [0x00], [0x00, 0x00], [0xE2, 0x82], [0xF0, 0x9F, 0x98], [0xC3], [0xFF], [0x85], [0xE2, 0x80, 0xA8], [0x3C, 0x00],
        ];
        switch (rng.Next(5))
        {
            case 0:
                return source[..rng.Next(source.Length + 1)];
            case 1:
            {
                byte[] copy = [.. source];
                int flips = rng.Next(1, 9);
                for (int i = 0; i < flips && copy.Length > 0; i++)
                {
                    copy[rng.Next(copy.Length)] = (byte)rng.Next(256);
                }

                return copy;
            }

            case 2:
            {
                if (source.Length == 0)
                {
                    return source;
                }

                int start = rng.Next(source.Length);
                int removeLength = rng.Next(1, Math.Min(64, source.Length - start) + 1);
                return [.. source.AsSpan(0, start), .. source.AsSpan(start + removeLength)];
            }

            default:
            {
                int at = rng.Next(source.Length + 1);
                byte[] insert = rng.Next(3) == 0 ? RandomBytes(rng, rng.Next(1, 32)) : Pick(rng, inserts);
                return [.. source.AsSpan(0, at), .. insert, .. source.AsSpan(at)];
            }
        }
    }

    private static byte[] RandomBytes(Random rng, int length)
    {
        byte[] bytes = new byte[length];
        rng.NextBytes(bytes);
        return bytes;
    }

    // ---- Generators -------------------------------------------------------------------------------------------------

    /// <summary>Random open/close/void/raw-text tags, attributes, comments, declarations, entities and broken markup.</summary>
    public static string HtmlSoup(Random rng)
    {
        var builder = new StringBuilder();
        if (rng.Next(3) == 0)
        {
            builder.Append(Pick(rng, ["<!DOCTYPE html>", "<!doctype>", "<!DOCTYPE html PUBLIC \"x\" 'y'>", "<!DOCTYPE", "<?xml version='1.0'?>"]));
        }

        int parts = rng.Next(5, 160);
        for (int part = 0; part < parts; part++)
        {
            switch (rng.Next(14))
            {
                case 0 or 1 or 2 or 3:
                    builder.Append('<').Append(Pick(rng, SoupTags));
                    int attributes = rng.Next(0, 4);
                    for (int a = 0; a < attributes; a++)
                    {
                        builder.Append(Attribute(rng));
                    }

                    builder.Append(rng.Next(6) == 0 ? "/>" : ">");
                    break;
                case 4 or 5:
                    builder.Append(Pick(rng, ["</", "</", "</", "</ ", "</\t"])).Append(Pick(rng, SoupTags)).Append(Pick(rng, [">", ">", " junk>", "", "/>"]));
                    break;
                case 6 or 7:
                    builder.Append(RandomText(rng, rng.Next(1, 12)));
                    break;
                case 8:
                    builder.Append(Pick(rng, Entities));
                    break;
                case 9:
                    builder.Append(Pick(rng,
                    [
                        "<!-- comment -->", "<!-->", "<!--->", "<!-- unclosed", "<!--- -- -->", "<! bogus>", "<?pi?>", "<![CDATA[x<y]]>",
                        "<!---->", "<!-- <!-- nested --> -->", "--!>", "<!-- --!>",
                    ]));
                    break;
                case 10:
                {
                    string raw = Pick(rng, ["script", "style", "title", "textarea", "xmp", "noscript", "iframe", "template", "plaintext"]);
                    builder.Append('<').Append(raw).Append('>')
                        .Append(Pick(rng, ["x < y && z", "</scr", "</" + raw + "x", "p{color:red}", "&amp;&lt;", "", "<b>bold</b>", "</" + raw.ToUpperInvariant() + " "]))
                        .Append(rng.Next(4) == 0 ? string.Empty : "</" + raw + ">");
                    break;
                }

                case 11:
                    builder.Append(Pick(rng,
                    [
                        "<", "<<", "< div>", "</>", "<3", "a<b", "&", "<a b='unclosed", "<a b=\"x", "<a =x>", "<a/b/c>", "<a b c d e=1 f='2' g=\"3\" h=>",
                        "<!DOCTYPE", "<td colspan=\"999999\" rowspan=\"999999\">", "<table><td>orphan</td>", "<tr><td>row</td></tr>", "</table>",
                        "<thead><tr><th>h</th></tr></thead>", "<li>", "</ul></ol>", "<img src=\"{IMG1}\" width=\"1e9\" height=\"-5\">", "\0", "\uD800",
                    ]));
                    break;
                case 12:
                {
                    string tag = Pick(rng, ["div", "span", "b", "table", "ul", "td", "blockquote", "p"]);
                    int repeat = rng.Next(1, 300);
                    for (int r = 0; r < repeat; r++)
                    {
                        builder.Append('<').Append(tag).Append('>');
                    }

                    break;
                }

                default:
                    builder.Append(Expand(Pick(rng, Tokens)));
                    break;
            }
        }

        return Expand(builder.ToString());
    }

    /// <summary>A document with random style sheets (rules, selectors, at-rules, broken syntax) and elements they style.</summary>
    public static string CssDocument(Random rng)
    {
        var builder = new StringBuilder();
        builder.Append("<html><head>");
        int sheets = rng.Next(1, 3);
        for (int s = 0; s < sheets; s++)
        {
            builder.Append("<style>").Append(StyleSheet(rng, rng.Next(1, 40), 0)).Append(rng.Next(8) == 0 ? string.Empty : "</style>");
        }

        builder.Append("</head><body>");
        builder.Append(StyledTree(rng, rng.Next(1, 5), rng.Next(2, 7)));
        if (rng.Next(3) == 0)
        {
            builder.Append(Pick(rng, Corpus));
        }

        builder.Append("</body></html>");
        return Expand(builder.ToString());
    }

    /// <summary>Documents built to stress the layout: extreme lengths, spans, borders, nested inline-blocks and tables.</summary>
    public static string LayoutStress(Random rng)
    {
        var builder = new StringBuilder();
        if (rng.Next(2) == 0)
        {
            builder.Append("<style>@page { size: ").Append(Pick(rng, ["1pt", "2pt 3pt", "14400pt 1pt", "1.0001pt 14400pt", "a4 landscape", "0", "-5pt", "1e30pt", "auto"]))
                .Append("; margin: ").Append(RandomLength(rng)).Append(" } ")
                .Append(StyleSheet(rng, rng.Next(0, 6), 0)).Append("</style>");
        }

        int blocks = rng.Next(1, 8);
        for (int b = 0; b < blocks; b++)
        {
            switch (rng.Next(7))
            {
                case 0:
                    builder.Append(StyledTree(rng, rng.Next(1, 7), rng.Next(1, 4)));
                    break;
                case 1:
                    builder.Append(StressTable(rng, 0));
                    break;
                case 2:
                {
                    int depth = rng.Next(1, 40);
                    for (int d = 0; d < depth; d++)
                    {
                        builder.Append("<span style=\"display:inline-block;").Append(Declaration(rng)).Append("\">").Append(Pick(rng, Words)).Append(' ');
                    }

                    builder.Append(new string('W', rng.Next(1, 400)));
                    break;
                }

                case 3:
                    builder.Append("<p style=\"").Append(Declaration(rng)).Append(';').Append(Declaration(rng)).Append("\">")
                        .Append(string.Join(' ', Enumerable.Range(0, rng.Next(1, 200)).Select(_ => Pick(rng, Words)))).Append("</p>");
                    break;
                case 4:
                    builder.Append("<pre style=\"").Append(Declaration(rng)).Append("\">")
                        .Append(string.Concat(Enumerable.Range(0, rng.Next(1, 40)).Select(_ => Pick(rng, ["\t", "x\ty", "\n", "\r\n", "  ", "\u2028", "\f", "long-line-" + new string('m', 50)]))))
                        .Append("</pre>");
                    break;
                case 5:
                    builder.Append("<ol style=\"").Append(Declaration(rng)).Append("\" start=\"").Append(Pick(rng, Numbers)).Append("\">");
                    for (int i = 0; i < rng.Next(1, 30); i++)
                    {
                        builder.Append("<li style=\"").Append(Declaration(rng)).Append("\" value=\"").Append(Pick(rng, Numbers)).Append("\">").Append(Pick(rng, Words));
                    }

                    builder.Append("</ol>");
                    break;
                default:
                    builder.Append("<div style=\"break-").Append(Pick(rng, ["before", "after", "inside"])).Append(':').Append(Pick(rng, ["page", "avoid", "always", "auto"]))
                        .Append(';').Append(Declaration(rng)).Append("\">").Append(StyledTree(rng, 2, 3)).Append("</div>");
                    break;
            }
        }

        return Expand(builder.ToString());
    }

    /// <summary>A document with valid, corrupt, truncated, oversized and malformed <c>data:</c> URI images.</summary>
    public static string ImageDocument(Random rng)
    {
        var builder = new StringBuilder("<p>Images:</p>");
        int images = rng.Next(1, 8);
        for (int i = 0; i < images; i++)
        {
            string attributes = rng.Next(2) == 0 ? string.Empty : $" width=\"{Pick(rng, Numbers)}\" height=\"{Pick(rng, Numbers)}{Pick(rng, ["", "%", "px"])}\"";
            string style = rng.Next(2) == 0 ? string.Empty : $" style=\"{Declaration(rng)};{Declaration(rng)}\"";
            string img = $"<img src=\"{ImageSource(rng)}\" alt=\"{Pick(rng, ["", "alt text", "&amp;\uD800"])}\"{attributes}{style}>";
            builder.Append(Pick(rng,
            [
                img, "<p>" + img + " text</p>", "<table border=1><tr><td>" + img + "</td><td>x</td></tr></table>",
                "<span style=\"display:inline-block\">" + img + "</span>", "<div style=\"display:block\">" + img + "</div>", img + img,
                "<ul><li>" + img + "</li></ul>", "<a href=x>" + img + "</a>",
            ]));
        }

        return builder.ToString();
    }

    private static string ImageSource(Random rng)
    {
        byte[] file = Pick(rng, ImageFiles);
        switch (rng.Next(10))
        {
            case 0 or 1 or 2:
                return DataUri(file, rng);
            case 3 or 4 or 5:
            {
                byte[] corrupt = file;
                int rounds = rng.Next(1, 4);
                for (int r = 0; r < rounds; r++)
                {
                    corrupt = MutateBytes(corrupt, rng);
                }

                return DataUri(corrupt, rng);
            }

            case 6:
                return Mutate(DataUri(file, rng), rng, rng.Next(1, 3));
            case 7:
                return Pick(rng,
                [
                    "data:", "data:,", "data:image/png,rawbytes", "data:image/png;base64", "data:image/png;base64,", "data:;base64,AAAA",
                    "data:image/png;base64,====", "data:image/png;base64,!!!!", "DATA:IMAGE/PNG;BASE64,iVBORw0KGgo=", "data:image/png;charset=x;base64,AA==",
                    "data:image/png;base64," + new string('A', 4001), "  data:image/gif;base64,R0lGODlhAQABAAAAACw=  ", "relative/path.png", "http://x/y.png",
                    "cid:abc", "", " ", "data:image/png;base64,iVBORw0KGgo\nAAAA\tAAAA",
                ]);
            case 8:
                return "data:image/png;base64," + System.Convert.ToBase64String(RandomBytes(rng, rng.Next(0, 200)));
            default:
                return "x" + rng.Next(1000).ToString(CultureInfo.InvariantCulture);
        }
    }

    private static string DataUri(byte[] data, Random rng)
    {
        string base64 = System.Convert.ToBase64String(data);
        if (rng.Next(4) == 0 && base64.Length > 8)
        {
            base64 = base64.Insert(rng.Next(base64.Length), Pick(rng, ["\n", " ", "\r\n ", "\t"]));
        }

        return Pick(rng, ["data:image/png;base64,", "data:image/jpeg;base64,", "data:application/octet-stream;base64,", "data:image/bmp ; base64,", "DATA:image/tiff;BASE64,"]) + base64;
    }

    private static string StressTable(Random rng, int nesting)
    {
        var builder = new StringBuilder();
        builder.Append("<table").Append(Attribute(rng)).Append(Attribute(rng)).Append(" style=\"").Append(Declaration(rng)).Append(';').Append(Declaration(rng)).Append("\">");
        if (rng.Next(3) == 0)
        {
            builder.Append("<caption style=\"").Append(Declaration(rng)).Append("\">cap ").Append(Pick(rng, Words)).Append("</caption>");
        }

        if (rng.Next(2) == 0)
        {
            builder.Append("<thead><tr><th>H1</th><th colspan=\"").Append(Pick(rng, Numbers)).Append("\">H2</th></tr></thead>");
        }

        int rows = rng.Next(1, 30);
        for (int r = 0; r < rows; r++)
        {
            builder.Append(Pick(rng, ["<tr>", "<tr>", "", "<tbody><tr>", "<tfoot><tr>"])).Append(rng.Next(4) == 0 ? "<tr style=\"" + Declaration(rng) + "\">" : string.Empty);
            int cells = rng.Next(1, 8);
            for (int c = 0; c < cells; c++)
            {
                builder.Append('<').Append(Pick(rng, ["td", "td", "th"])).Append(Attribute(rng));
                if (rng.Next(3) == 0)
                {
                    builder.Append(" colspan=\"").Append(Pick(rng, Numbers)).Append('"');
                }

                if (rng.Next(3) == 0)
                {
                    builder.Append(" rowspan=\"").Append(Pick(rng, Numbers)).Append('"');
                }

                builder.Append(" style=\"").Append(Declaration(rng)).Append("\">");
                builder.Append(nesting < 3 && rng.Next(15) == 0 ? StressTable(rng, nesting + 1) : Pick(rng, Words));
            }
        }

        return builder.Append("</table>").ToString();
    }

    private static string StyledTree(Random rng, int depth, int breadth)
    {
        if (depth <= 0)
        {
            return string.Join(' ', Enumerable.Range(0, rng.Next(0, 6)).Select(_ => rng.Next(4) == 0 ? Pick(rng, Entities) : Pick(rng, Words)));
        }

        var builder = new StringBuilder();
        int children = rng.Next(1, breadth + 1);
        for (int i = 0; i < children; i++)
        {
            string tag = Pick(rng, SoupTags);
            builder.Append('<').Append(tag)
                .Append(" class=\"").Append(Pick(rng, ["a", "b", "a b", "c"])).Append('"')
                .Append(rng.Next(3) == 0 ? " id=\"x\"" : string.Empty)
                .Append(rng.Next(2) == 0 ? " style=\"" + Declaration(rng) + ";" + Declaration(rng) + "\"" : string.Empty)
                .Append('>')
                .Append(StyledTree(rng, depth - 1, breadth))
                .Append(rng.Next(5) == 0 ? string.Empty : "</" + tag + ">");
        }

        return builder.ToString();
    }

    private static string StyleSheet(Random rng, int rules, int nesting)
    {
        var builder = new StringBuilder();
        for (int r = 0; r < rules; r++)
        {
            switch (rng.Next(12))
            {
                case 0:
                    builder.Append("@page ").Append(rng.Next(4) == 0 ? ":first " : string.Empty).Append("{ ")
                        .Append(Pick(rng, ["size", "margin", "margin-top", "margin-left", "size"])).Append(": ")
                        .Append(Pick(rng, ["a4", "A5 landscape", "letter portrait", "auto", "1pt", "14401pt", "10cm 5in", "1pt 2pt 3pt", RandomLength(rng), RandomLength(rng) + " " + RandomLength(rng), "landscape"]))
                        .Append(rng.Next(3) == 0 ? " !important" : string.Empty).Append(" } ");
                    break;
                case 1:
                    builder.Append("@media ").Append(Pick(rng, ["print", "screen", "all", "not print", "only print", "(min-width: 1px)", "print, screen", "", "speech"]))
                        .Append(" { ").Append(nesting < 20 ? StyleSheet(rng, rng.Next(1, 4), nesting + 1) : string.Empty).Append(rng.Next(6) == 0 ? string.Empty : " } ");
                    break;
                case 2:
                    builder.Append(Pick(rng,
                    [
                        "@import url(x.css);", "@import url(data:text/css;charset=utf-8,p{color:red});", "@charset \"utf-8\";", "@font-face { font-family: x }",
                        "@supports (display:grid) { p { color: red } }", "@namespace x url(y);", "@", "@;", "@{}", "@media", "@page", "@page {", "@keyframes k { from { x: 1 } }",
                    ])).Append(' ');
                    break;
                case 3:
                    builder.Append(Pick(rng, ["/* comment */", "/* unclosed", "*/", "\"string { } \"", "'q\\'uote'", "}", "{", ";;", "<!--", "-->", "\\", "url(\"a}b\")"]));
                    break;
                default:
                {
                    int selectors = rng.Next(1, 4);
                    for (int s = 0; s < selectors; s++)
                    {
                        builder.Append(s > 0 ? ", " : string.Empty).Append(Selector(rng));
                    }

                    builder.Append(" { ");
                    int declarations = rng.Next(0, 6);
                    for (int d = 0; d < declarations; d++)
                    {
                        builder.Append(Declaration(rng)).Append(rng.Next(8) == 0 ? string.Empty : "; ");
                    }

                    builder.Append(rng.Next(10) == 0 ? string.Empty : "} ");
                    break;
                }
            }
        }

        return builder.ToString();
    }

    private static string Selector(Random rng)
    {
        var builder = new StringBuilder();
        int compounds = rng.Next(1, rng.Next(10) == 0 ? 40 : 5);
        for (int c = 0; c < compounds; c++)
        {
            if (c > 0)
            {
                builder.Append(Pick(rng, Combinators));
            }

            int pieces = rng.Next(1, 4);
            for (int p = 0; p < pieces; p++)
            {
                builder.Append(Pick(rng, SelectorPieces));
            }
        }

        return builder.ToString();
    }

    private static string Declaration(Random rng)
    {
        string property = Pick(rng, Properties);
        int values = rng.Next(1, 5);
        var value = new StringBuilder();
        for (int v = 0; v < values; v++)
        {
            value.Append(v > 0 ? " " : string.Empty).Append(rng.Next(5) switch
            {
                0 or 1 => RandomLength(rng),
                2 => Pick(rng, Colors),
                _ => Pick(rng, Keywords),
            });
        }

        if (rng.Next(8) == 0)
        {
            value.Append(" !important");
        }

        return rng.Next(20) == 0 ? property + value : property + ":" + value;
    }

    private static string RandomLength(Random rng) => Pick(rng, Numbers) + Pick(rng, Units);

    private static string Attribute(Random rng)
    {
        string name = Pick(rng, AttributeNames);
        string value = name switch
        {
            "style" or "STYLE" => Declaration(rng) + ";" + Declaration(rng),
            "colspan" or "rowspan" or "width" or "height" or "border" or "cellpadding" or "cellspacing" or "start" or "value" or "size" =>
                Pick(rng, Numbers) + Pick(rng, ["", "", "%", "px", "pt", " "]),
            "bgcolor" or "color" or "text" => Pick(rng, Colors),
            "src" => ImageSource(rng),
            "type" => Pick(rng, ["1", "a", "A", "i", "I", "disc", "circle", "square", "none", "x"]),
            "align" or "valign" => Pick(rng, ["left", "right", "center", "justify", "middle", "top", "bottom", "x"]),
            _ => RandomText(rng, rng.Next(0, 4)),
        };

        return rng.Next(8) switch
        {
            0 => " " + name,
            1 => " " + name + "=" + value.Replace(' ', '_'),
            2 => " " + name + "='" + value + "'",
            3 => " " + name + "=\"" + value, // unclosed quote
            _ => " " + name + "=\"" + value.Replace("\"", "&quot;", StringComparison.Ordinal) + "\"",
        };
    }

    private static string RandomText(Random rng, int words)
    {
        var builder = new StringBuilder();
        for (int w = 0; w < words; w++)
        {
            builder.Append(w > 0 ? " " : string.Empty).Append(rng.Next(6) switch
            {
                0 => Pick(rng, Entities),
                1 => new string(Pick(rng, InterestingChars), rng.Next(1, 4)),
                _ => Pick(rng, Words),
            });
        }

        return builder.ToString();
    }

    /// <summary>Replaces <c>{IMGn}</c> placeholders with <c>data:</c> URIs of the generated image files.</summary>
    private static string Expand(string text)
    {
        if (!text.Contains("{IMG", StringComparison.Ordinal))
        {
            return text;
        }

        var builder = new StringBuilder(text);
        for (int i = 0; i < ImageFiles.Count; i++)
        {
            builder.Replace("{IMG" + i.ToString(CultureInfo.InvariantCulture) + "}", "data:image/png;base64," + System.Convert.ToBase64String(ImageFiles[i]));
        }

        return builder.ToString();
    }

    private static T Pick<T>(Random rng, IReadOnlyList<T> items) => items[rng.Next(items.Count)];

    // ---- Seed corpus ------------------------------------------------------------------------------------------------

    private static string[] BuildCorpus()
    {
        string rows = string.Concat(Enumerable.Range(1, 45).Select(i =>
            string.Create(CultureInfo.InvariantCulture, $"<tr{(i % 7 == 0 ? " style=\"break-inside:avoid;background:#eef\"" : string.Empty)}><td>{i}</td><td>Item &amp; detail {i} with some wrapping text</td><td class=num>{i * 3.25:0.00}</td></tr>")));
        string paragraphs = string.Concat(Enumerable.Range(1, 30).Select(i =>
            string.Create(CultureInfo.InvariantCulture, $"<p style=\"text-indent:{i % 4}em\">Paragraph {i}: Lorem ipsum dolor sit amet, consectetur adipiscing elit, sed do eiusmod tempor incididunt ut labore et dolore magna aliqua. Ut&nbsp;enim ad minim veniam.</p>")));

        string[] corpus =
        [
            """
            <!DOCTYPE html>
            <html lang="en"><head><meta charset="utf-8"><title>Invoice &amp; Receipt #42</title>
            <style>
            @page { size: A4; margin: 2cm 1.5cm }
            @media print { .noprint { display: none } }
            @media screen { body { color: red } }
            body { font-family: Helvetica, Arial, sans-serif; font-size: 10pt; color: #333 }
            h1 { color: rgb(10, 20, 200); border-bottom: 2px solid #ccc; padding-bottom: 4pt }
            table.items { width: 100%; border-collapse: collapse; margin-top: 12pt }
            table.items th, table.items td { border: 1px solid #999; padding: 4px 6px }
            table.items thead th { background: #eee; text-align: left }
            td.num, th.num { text-align: right; font-family: Courier }
            tfoot td { font-weight: bold; border-top: 2px solid black }
            .note { font-style: italic; color: hsl(210, 50%, 40%); margin: 1em 0 }
            </style></head>
            <body>
            <h1>Invoice <small>#2026-0042</small></h1>
            <p class="note">Thank you for your business &mdash; payment is due within <b>30&nbsp;days</b>.</p>
            <table class="items">
            <thead><tr><th>Item</th><th>Description</th><th class="num">Qty</th><th class="num">Price</th></tr></thead>
            <tbody>
            <tr><td>1</td><td>Widget &lt;large&gt;</td><td class="num">3</td><td class="num">&euro;12.50</td></tr>
            <tr><td>2</td><td colspan="2">Gadget with a very long description that wraps across several lines in the narrow column</td><td class="num">&#8364;7.00</td></tr>
            <tr><td rowspan="2">3</td><td>Service</td><td class="num">1</td><td class="num">100.00</td></tr>
            <tr><td>Follow-up</td><td class="num">2</td><td class="num">50.00</td></tr>
            </tbody>
            <tfoot><tr><td colspan="3">Total</td><td class="num">219.50</td></tr></tfoot>
            </table>
            <div class="noprint">Hidden on print</div>
            </body></html>
            """,
            """
            <html><head><title>Article</title><style>
            body { font-family: Georgia, serif; line-height: 1.5 }
            h1, h2, h3 { font-family: Helvetica } h2 { break-before: page } h3 { break-after: avoid }
            blockquote { border-left: 4pt solid #888; padding-left: 8pt; color: #555 }
            pre { background: #f4f4f4; border: 1px solid #ddd; padding: 6pt; white-space: pre }
            code { font-size: 90% } .c { text-align: center } .j { text-align: justify } .r { text-align: right }
            mark { background-color: yellow } a { color: blue }
            </style></head><body>
            <h1>The <i>Title</i> of the Article</h1>
            <p class="j">Text with <b>bold</b>, <i>italic</i>, <u>underline</u>, <s>strike</s>, <sub>sub</sub> and <sup>sup</sup>, <code>code()</code>,
            <a href="https://example.com">a link</a>, <mark>marked</mark>, <small>small</small> and <big>big</big> text; entities &amp; &lt; &gt; &quot; &copy; &reg;
            &#8212; &#x2014; &hellip; &euro; &alpha;&beta;&gamma; &#x1F600; &nbsp;soft&shy;hyphen and zero&#8203;width.<br>After a break.<wbr>Done.</p>
            <h2>Second section</h2>
            <blockquote><p>A quotation that spans<br/>two lines.</p></blockquote>
            <pre>
            line 1	tab	stops
              indented line 2
            &lt;tag&gt; &amp; entity
            </pre>
            <hr>
            <h3>Third</h3><h4>Fourth</h4><h5>Fifth</h5><h6>Sixth</h6>
            <p class="c">Centered</p><p class="r">Right</p>
            </body></html>
            """,
            """
            <ul><li>One<li>Two<ul><li>Nested <b>bold</b><li>Nested two<ul><li>Deeper</ul></ul><li>Three</ul>
            <ol type="a"><li>alpha<li>beta<ol type="I" start="3"><li>three<li value="10">ten<li>eleven</ol></ol>
            <ol type="i" start="3999"><li>max roman<li>past roman</ol>
            <ol style="list-style-type: decimal-leading-zero"><li>first<li>second</ol>
            <ul style="list-style: square inside"><li>square</ul><ul style="list-style-type:none"><li>none</ul>
            <ul style="list-style-type:circle"><li><table border=1><tr><td>table in item</td></tr></table></li><li><img src="{IMG0}"></li></ul>
            <dl><dt>Term<dd>Definition<dt>Term 2<dd>Definition 2</dl>
            <menu><li>menu item</menu>
            """,
            "<style>table { border-collapse: separate; border-spacing: 4px 2px } th { background: #ccc } td.num { text-align: right }</style>"
                + "<table border=\"1\" cellpadding=\"3\" cellspacing=\"0\" width=\"80%\" align=\"center\"><caption>Long table with repeated header</caption>"
                + "<thead><tr><th>#</th><th>Description</th><th>Amount</th></tr></thead><tbody>" + rows + "</tbody>"
                + "<tfoot><tr><td colspan=\"2\">Sum</td><td class=num>9999.99</td></tr></tfoot></table>",
            """
            <table border=1 style="width:100%"><tr><td rowspan=3 valign=bottom bgcolor="#ffeecc">tall</td><td colspan=2 align=center>wide</td></tr>
            <tr><td width="30%">a</td><td>b<table border=2><tr><td>nested 1</td><td>nested 2</td></tr><tr><td colspan=2>nested wide</td></tr></table></td></tr>
            <tr><td nowrap>no wrap text that is fairly long</td><td style="vertical-align:middle;height:50pt">mid</td></tr>
            <tr><th>header cell</th><td></td><td>   </td></tr></table>
            <table style="border-collapse:collapse;border:3pt solid red"><tr><td style="border:1pt dashed blue">c1</td><td style="border-width:5pt;border-style:double">c2</td></tr></table>
            <div style="display:table"><div style="display:table-row"><div style="display:table-cell;border:1px solid">css table cell</div></div></div>
            <table><td>orphan cell</td><tr><th>row</th></tr><caption>late caption</caption></table>
            """,
            """
            <html><head><style>
            @page { size: letter landscape; margin: 0.5in }
            .page { page-break-after: always } .avoid { page-break-inside: avoid; border: 1px solid #aaa; padding: 10pt }
            .tall { height: 300pt; background: #def } .before { break-before: page }
            @media print { .print-only { color: green } } @media screen { .print-only { display: none } }
            </style></head><body>
            <div class="page"><h1>Page one</h1><p class="print-only">Printed</p></div>
            <div class="avoid"><p>Kept together</p><div class="tall">Tall block</div></div>
            <div class="before">Starts a page</div><div class="tall"></div><div class="tall"></div>
            <p style="page-break-before: left">left</p><p style="break-after: right">right</p><p>end</p>
            </body></html>
            """,
            """
            <p>Images: <img src="{IMG0}" alt="png"> <img src="{IMG1}" width="40" height="20"> <img src="{IMG2}" style="width:50%">
            <img src="{IMG3}" style="display:block;margin:auto;border:2px solid red;padding:3px"> <img src="{IMG4}" alt="broken?">
            <img src="data:image/png;base64,AAAA" alt="corrupt"> <img src="missing.png" alt="missing"> <img alt="no source">
            <img src="{IMG5}" style="max-width:10pt;height:5pt"> <img src="{IMG6}" width="0" height="0"> <img src="{IMG7}" style="vertical-align:middle"></p>
            <table><tr><td><img src="{IMG8}" width="200%"></td><td style="width:1pt"><img src="{IMG9}"></td></tr></table>
            """,
            """
            <p>Before <span style="display:inline-block;border:1px solid;padding:4pt;width:80pt">inline block with text that wraps</span> after
            <button>Button</button> <textarea rows=3>text
            area</textarea> <span style="display:inline-block;vertical-align:middle;background:#eee">mid</span>
            <span style="display:inline-block"><span style="display:inline-block">nested <b>inline</b> blocks</span></span></p>
            <form><fieldset><legend>Legend</legend><label>Name <input type=text value=x></label><select><option>a<option>b</select></fieldset></form>
            <p style="white-space:nowrap">no wrap no wrap no wrap no wrap no wrap no wrap no wrap no wrap no wrap no wrap</p>
            <p style="white-space:pre-line">pre   line
              keeps newlines</p><p style="white-space:pre-wrap">pre  wrap	tabs</p>
            """,
            """
            <!DOCTYPE html><!-- leading comment --><html><head>
            <title>Raw &amp; text <b>title</b></title>
            <script>if (a < b && c > d) { document.write("</div>"); } // </scr ipt></script>
            <style>/* comment { } */ p { color: navy } </style>
            <noscript><p>noscript</p></noscript>
            <template><p>inert template</p><style>p { color: red }</style><img src="{IMG0}"></template>
            </head><body>
            <xmp><b>xmp is raw</b></xmp><textarea>&lt;decoded&gt; </textarea></textarea>
            <![CDATA[ cdata ]]> <?php echo 1; ?> <!--> <!---> <!-- -- --> text
            <p>A < B and C > D, 5 &lt; 6</p><plaintext><p>plaintext swallows</p>
            """,
            """
            <style>
            * { box-sizing: border-box } html { font-size: 11pt } body > div:first-child { margin-top: 0 }
            div > p + p { text-indent: 2em } p ~ ul li:last-child { color: maroon } [data-k="v"] { font-weight: 700 }
            [lang|=en] { font-style: italic } a[href^="http"]:link { text-decoration: none } a[href$=".pdf" i] { color: red }
            .a.b#x { border: thin solid currentColor } :root { color: #222 } p:empty { padding: 5pt; background: lime }
            li:only-child { list-style-type: upper-alpha } .u { text-transform: uppercase } .l { text-transform: lowercase } .cap { text-transform: capitalize }
            .rem { font-size: 1.5rem; line-height: 2 } .ex { margin-left: 3ex; padding: 2ch } .w { width: 50%; margin: 0 auto; max-width: 200pt; min-width: 10pt }
            .imp { color: green !important } #x { color: red } .inh { color: inherit; font-size: initial; margin: unset }
            .hsl { color: hsla(120, 100%, 25%, 0.5); background-color: rgba(0, 0, 255, .1) } .vis { visibility: hidden }
            </style>
            <div><p>first</p><p>second indented</p><ul><li>only child</li></ul></div>
            <p data-k="v" lang="en-US">data attr</p><p><a href="http://x">ext</a> <a href="doc.PDF">pdf</a></p>
            <div class="a b" id="x">compound</div><p></p><p class="u">upper</p><p class="l">LOWER</p><p class="cap">capital ize me</p>
            <p class="rem">rem</p><p class="ex">ex</p><div class="w">centered</div><p class="imp" id="x">important</p>
            <p class="inh">inherit</p><p class="hsl">hsl</p><p class="vis">hidden text</p><p style="color:red;color:blue">blue</p>
            """,
            """
            <body bgcolor="#ffffee" text="#330000"><center><font face="Times New Roman" size="+2" color="navy">Legacy</font>
            <font size="1">tiny</font><font size="7">huge</font><font size="-9">clamped</font></center>
            <table border="2" cellspacing="5" cellpadding="4" bgcolor="silver" width="300" height="50" align="right">
            <tr bgcolor="white" valign="top" align="left"><td>left</td><td align="right">right</td></tr></table>
            <hr width="50%" color="red"><hr><p align="justify">justified legacy paragraph with enough words to wrap across lines in the page width.</p>
            <div align="center">centered div</div><h3 align="right">right heading</h3><nobr>no break here at all please</nobr>
            <ol type="A"><li>A<li>B</ol><ul type="square"><li>sq</ul></body>
            """,
            "<style>body { text-align: justify } p:nth-child(2n) { color: gray }</style>" + paragraphs,
            "Just text with a <b>fragment</b> &amp; no html element",
            string.Empty,
        ];

        return [.. corpus.Select(Expand)];
    }

    private static List<byte[]> BuildImageFiles()
    {
        var files = new List<byte[]>();
        RasterImage[] rasters =
        [
            TestImage(3, PixelFormat.Rgb24),
            TestImage(4, PixelFormat.Rgba32),
            TestImage(5, PixelFormat.Gray8),
            TestImage(9, PixelFormat.Mono1),
            TestImage(2, PixelFormat.Rgb24).WithIccProfile(IccTestProfiles.Srgb()),
            TestImage(1, PixelFormat.Rgba32),
        ];

        DocuNet.Core.Codecs.IFormatCodec[] codecs = [new PngCodec(), new JpegCodec(), new BmpCodec(), new TiffCodec(), new DocuNet.Imaging.Gif.GifCodec()];
        foreach (RasterImage raster in rasters)
        {
            foreach (DocuNet.Core.Codecs.IFormatCodec codec in codecs)
            {
                try
                {
                    using var stream = new MemoryStream();
                    codec.Encode(Document.FromRaster(raster), stream);
                    files.Add(stream.ToArray());
                }
                catch (Exception ex) when (ex is ImageCodecException or NotSupportedException or ArgumentException)
                {
                    // This codec cannot encode this pixel format: skip the combination.
                }
            }
        }

        files.Add(CraftedPng(60_000, 60_000, colorType: 2, bitDepth: 8));
        files.Add(CraftedPng(1, 1, colorType: 3, bitDepth: 8));
        files.Add(CraftedPng(2, 2, colorType: 6, bitDepth: 16));
        files.Add(CraftedBmp(50_000, -50_000));
        files.Add([0x49, 0x49, 0x2A, 0x00, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00]);
        files.Add([0xFF, 0xD8, 0xFF, 0xC0, 0x00, 0x11, 0x08, 0xFF, 0xFF, 0xFF, 0xFF, 0x03, 0x01, 0x22, 0x00, 0x02, 0x11, 0x01, 0x03, 0x11, 0x01, 0xFF, 0xD9]);
        return files;
    }

    /// <summary>A small test image of <paramref name="size"/> × <paramref name="size"/> pixels with varying colors.</summary>
    private static RasterImage TestImage(int size, PixelFormat format)
    {
        var image = new RasterImage(size, size, format);
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                image.SetPixel(x, y, new RgbaColor((byte)(x * 40), (byte)(y * 60), (byte)((x + y) * 20), (byte)(255 - (x * 30))));
            }
        }

        return image;
    }

    /// <summary>A PNG with only an IHDR (with a valid CRC) and IEND: it declares an image but has no pixel data.</summary>
    private static byte[] CraftedPng(int width, int height, byte colorType, byte bitDepth)
    {
        using var stream = new MemoryStream();
        stream.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        byte[] header = new byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header, width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = bitDepth;
        header[9] = colorType;
        WriteChunk(stream, "IHDR", header);
        WriteChunk(stream, "IEND", []);
        return stream.ToArray();

        static void WriteChunk(MemoryStream stream, string type, byte[] data)
        {
            byte[] length = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
            byte[] typed = [.. Encoding.ASCII.GetBytes(type), .. data];
            byte[] crc = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32(typed));
            stream.Write(length);
            stream.Write(typed);
            stream.Write(crc);
        }

        static uint Crc32(byte[] data)
        {
            uint crc = 0xFFFFFFFF;
            foreach (byte b in data)
            {
                crc ^= b;
                for (int k = 0; k < 8; k++)
                {
                    crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
                }
            }

            return ~crc;
        }
    }

    /// <summary>A BMP header declaring a huge 24-bit image with no pixel data.</summary>
    private static byte[] CraftedBmp(int width, int height)
    {
        byte[] bmp = new byte[54];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2), bmp.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10), 54);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14), 40);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18), width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22), height);
        System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(26), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(28), 24);
        return bmp;
    }

    /// <summary>A synchronous, non-seekable input that serves at most <paramref name="chunk"/> bytes per read.</summary>
    private sealed class NonSeekableReadStream(byte[] data, int chunk) : Stream
    {
        private int _position;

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
            int read = Math.Min(Math.Min(count, chunk), data.Length - _position);
            Array.Copy(data, _position, buffer, offset, read);
            _position += read;
            return read;
        }

        public override void Flush()
        {
            // Nothing is buffered.
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A synchronous, non-seekable output.</summary>
    private sealed class NonSeekableWriteStream : Stream
    {
        private readonly MemoryStream _inner = new();

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public byte[] ToArray() => _inner.ToArray();

        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);

        public override void Flush()
        {
            // Nothing is buffered.
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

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
