using DocuNet.Core.Imaging;
using DocuNet.Pdf.Writing;

namespace DocuNet.Pdf.Html;

/// <summary>
/// Computes element styles: the cascade of the user-agent style sheet, presentational attributes, the document's
/// <c>&lt;style&gt;</c> sheets and <c>style</c> attributes (by origin, <c>!important</c>, specificity and source order),
/// then inheritance and value computation.
/// </summary>
internal sealed class StyleResolver
{
    private const int TierUserAgent = 0;
    private const int TierHints = 1;
    private const int TierAuthor = 2;
    private const int TierInline = 3;
    private const int TierAuthorImportant = 4;
    private const int TierInlineImportant = 5;

    private const string FontSizeProperty = "font-size";
    private const string ColorProperty = "color";
    private const string Auto = "auto";
    private const string None = "none";
    private const string Normal = "normal";
    private const string Inherit = "inherit";
    private const string Initial = "initial";
    private const string Unset = "unset";

    /// <summary>The default style sheet (HTML's rendering section, adapted to print: no body margin, wrapping <c>pre</c>).</summary>
    private const string UserAgentCss = """
        html, address, blockquote, body, center, dd, details, dialog, dir, div, dl, dt, fieldset, figcaption, figure, footer, form,
        h1, h2, h3, h4, h5, h6, header, hgroup, hr, legend, main, menu, nav, ol, p, pre, section, summary, ul, article, aside,
        listing, xmp, plaintext, search, optgroup { display: block }
        head, script, style, title, meta, link, base, noscript, template, datalist, area, param, source, track, input, select,
        option, map, iframe, object, embed, video, audio, canvas, svg, math, frameset, frame, noframes, noembed, rp, col, colgroup,
        [hidden] { display: none }
        li { display: list-item }
        table { display: table; border-spacing: 2px; border-collapse: separate; box-sizing: border-box }
        caption { display: table-caption; text-align: center }
        thead { display: table-header-group; vertical-align: middle }
        tbody { display: table-row-group; vertical-align: middle }
        tfoot { display: table-footer-group; vertical-align: middle }
        tr { display: table-row; vertical-align: inherit }
        td, th { display: table-cell; padding: 1px; vertical-align: inherit }
        th { font-weight: bold; text-align: center }
        p, dl, multicol { margin-top: 1em; margin-bottom: 1em }
        blockquote, figure { margin: 1em 40px }
        dd { margin-left: 40px }
        h1 { font-size: 2em; margin-top: 0.67em; margin-bottom: 0.67em; font-weight: bold }
        h2 { font-size: 1.5em; margin-top: 0.83em; margin-bottom: 0.83em; font-weight: bold }
        h3 { font-size: 1.17em; margin-top: 1em; margin-bottom: 1em; font-weight: bold }
        h4 { margin-top: 1.33em; margin-bottom: 1.33em; font-weight: bold }
        h5 { font-size: 0.83em; margin-top: 1.67em; margin-bottom: 1.67em; font-weight: bold }
        h6 { font-size: 0.67em; margin-top: 2.33em; margin-bottom: 2.33em; font-weight: bold }
        pre, listing, xmp, plaintext { font-family: monospace; white-space: pre-wrap; margin-top: 1em; margin-bottom: 1em }
        code, kbd, samp, tt { font-family: monospace }
        textarea { display: inline-block; font-family: monospace; white-space: pre-wrap; border: 1px solid #767676; padding: 2px }
        button { display: inline-block; border: 1px solid #767676; padding: 1px 6px; background-color: #efefef }
        b, strong { font-weight: bold }
        i, em, cite, var, dfn, address { font-style: italic }
        u, ins { text-decoration: underline }
        s, strike, del { text-decoration: line-through }
        a:link { color: #0000ee; text-decoration: underline }
        small { font-size: smaller }
        big { font-size: larger }
        sub { vertical-align: sub; font-size: smaller }
        sup { vertical-align: super; font-size: smaller }
        mark { background-color: yellow; color: black }
        hr { border-top: 1px solid #9a9a9a; margin-top: 0.5em; margin-bottom: 0.5em }
        ul, ol, menu, dir { padding-left: 40px; margin-top: 1em; margin-bottom: 1em }
        ul, menu, dir { list-style-type: disc }
        ol { list-style-type: decimal }
        ul ul, ol ul, menu ul, ul menu { list-style-type: circle }
        ul ul ul, ul ol ul, ol ul ul, ol ol ul { list-style-type: square }
        ul ul, ul ol, ol ul, ol ol, ul menu, menu ul, menu ol, ol menu { margin-top: 0; margin-bottom: 0 }
        center { text-align: center }
        nobr { white-space: nowrap }
        fieldset { margin-left: 2px; margin-right: 2px; padding: 0.35em 0.75em 0.625em; border: 2px groove #c0c0c0 }
        legend { padding-left: 2px; padding-right: 2px }
        """;

    private static readonly Lazy<CssStyleSheet> UserAgentSheet = new(() =>
    {
        var sheet = new CssStyleSheet();
        int order = 0;
        CssParser.ParseStyleSheet(UserAgentCss, sheet, ref order);
        return sheet;
    });

    private static readonly Dictionary<string, FontFamilyKind> FontFamilies = new(StringComparer.Ordinal)
    {
        ["sans-serif"] = FontFamilyKind.Sans, ["helvetica"] = FontFamilyKind.Sans, ["arial"] = FontFamilyKind.Sans,
        ["helvetica neue"] = FontFamilyKind.Sans, ["verdana"] = FontFamilyKind.Sans, ["tahoma"] = FontFamilyKind.Sans,
        ["segoe ui"] = FontFamilyKind.Sans, ["roboto"] = FontFamilyKind.Sans, ["system-ui"] = FontFamilyKind.Sans,
        ["-apple-system"] = FontFamilyKind.Sans, ["blinkmacsystemfont"] = FontFamilyKind.Sans, ["open sans"] = FontFamilyKind.Sans,
        ["calibri"] = FontFamilyKind.Sans, ["liberation sans"] = FontFamilyKind.Sans, ["dejavu sans"] = FontFamilyKind.Sans,
        ["trebuchet ms"] = FontFamilyKind.Sans, ["lucida grande"] = FontFamilyKind.Sans, ["noto sans"] = FontFamilyKind.Sans,
        ["inter"] = FontFamilyKind.Sans, ["ui-sans-serif"] = FontFamilyKind.Sans, ["cursive"] = FontFamilyKind.Sans,
        ["fantasy"] = FontFamilyKind.Sans,
        ["serif"] = FontFamilyKind.Serif, ["times"] = FontFamilyKind.Serif, ["times new roman"] = FontFamilyKind.Serif,
        ["georgia"] = FontFamilyKind.Serif, ["garamond"] = FontFamilyKind.Serif, ["cambria"] = FontFamilyKind.Serif,
        ["book antiqua"] = FontFamilyKind.Serif, ["palatino"] = FontFamilyKind.Serif, ["palatino linotype"] = FontFamilyKind.Serif,
        ["liberation serif"] = FontFamilyKind.Serif, ["dejavu serif"] = FontFamilyKind.Serif, ["noto serif"] = FontFamilyKind.Serif,
        ["ui-serif"] = FontFamilyKind.Serif,
        ["monospace"] = FontFamilyKind.Mono, ["courier"] = FontFamilyKind.Mono, ["courier new"] = FontFamilyKind.Mono,
        ["consolas"] = FontFamilyKind.Mono, ["menlo"] = FontFamilyKind.Mono, ["monaco"] = FontFamilyKind.Mono,
        ["lucida console"] = FontFamilyKind.Mono, ["source code pro"] = FontFamilyKind.Mono, ["ui-monospace"] = FontFamilyKind.Mono,
        ["sfmono-regular"] = FontFamilyKind.Mono, ["dejavu sans mono"] = FontFamilyKind.Mono, ["liberation mono"] = FontFamilyKind.Mono,
        ["cascadia code"] = FontFamilyKind.Mono, ["fira code"] = FontFamilyKind.Mono, ["jetbrains mono"] = FontFamilyKind.Mono,
        ["symbol"] = FontFamilyKind.Symbol, ["zapfdingbats"] = FontFamilyKind.Dingbats, ["zapf dingbats"] = FontFamilyKind.Dingbats,
        ["dingbats"] = FontFamilyKind.Dingbats,
    };

    private static readonly HashSet<string> InheritedProperties = new(StringComparer.Ordinal)
    {
        ColorProperty, "font-family", FontSizeProperty, "font-weight", "font-style", "line-height", "text-align", "text-decoration",
        "white-space", "visibility", "list-style-type", "text-transform", "text-indent", "border-collapse", "border-spacing",
    };

    private readonly CssStyleSheet _author = new();

    /// <summary>
    /// The initial values, with the options' font, size, color and line height as they were on construction. The options
    /// are mutable (an <see cref="HtmlToPdfOptions.ImageResolver"/> can change them midway), so they are not read again:
    /// all styles of one resolver use the same defaults.
    /// </summary>
    private readonly ComputedStyle _initial;

    private readonly List<CssRule> _matches = [];
    private readonly List<Entry> _entries = [];
    private readonly HashSet<string> _applied = new(StringComparer.Ordinal);
    private readonly Dictionary<IReadOnlyList<CssDeclaration>, CssRule> _ruleBlocks = new(ReferenceEqualityComparer.Instance);
    private readonly HtmlConversionBudget _budget;
    private readonly RuleMatcher _userAgentMatcher = new(UserAgentSheet.Value);
    private readonly RuleMatcher _authorMatcher;
    private double _rootFontSize;

    /// <exception cref="HtmlToPdfException">The style sheets exceed <see cref="HtmlToPdfOptions.MaxCssWork"/>.</exception>
    public StyleResolver(HtmlDocument document, HtmlToPdfOptions options, HtmlConversionBudget? budget = null)
    {
        _budget = budget ?? new HtmlConversionBudget(options);
        int order = 0;
        foreach (string css in document.StyleSheets)
        {
            CssParser.ParseStyleSheet(css, _author, ref order, _budget);
        }

        _authorMatcher = new RuleMatcher(_author);
        _initial = CreateInitial(options);
        _rootFontSize = _initial.FontSize;
        RootParent = _initial.Clone();
        RootParent.Display = DisplayKind.Block;
    }

    /// <summary>The style the root element inherits from (the options' font, size, color and line height).</summary>
    public ComputedStyle RootParent { get; }

    /// <summary>The declarations of the author's <c>@page</c> rules, in source order.</summary>
    public IReadOnlyList<CssDeclaration> PageDeclarations => _author.PageDeclarations;

    /// <summary>Computes the style of <paramref name="element"/> whose parent has <paramref name="parent"/>.</summary>
    /// <exception cref="HtmlToPdfException">The CSS work exceeds <see cref="HtmlToPdfOptions.MaxCssWork"/>.</exception>
    public ComputedStyle Compute(HtmlElement element, ComputedStyle parent)
    {
        _budget.ThrowIfCancellationRequested();
        CollectEntries(element);
        var style = parent.CreateInherited();
        _applied.Clear();

        // font-size first: em lengths of every other property depend on it; then color, which currentColor in
        // background-color and the border colors refers to.
        ApplyFirst(style, parent, FontSizeProperty);
        if (element.Parent is null)
        {
            _rootFontSize = style.FontSize;
        }

        ApplyFirst(style, parent, ColorProperty);
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            CssDeclaration declaration = _entries[i].Declaration;
            if (!_applied.Contains(declaration.Property) && ApplyDeclaration(style, parent, declaration))
            {
                _applied.Add(declaration.Property);
            }
        }

        // Text decorations propagate to descendants and cannot be removed by them.
        style.Underline |= parent.Underline;
        style.LineThrough |= parent.LineThrough;
        return style;
    }

    /// <summary>Applies the winning valid declaration of <paramref name="property"/> (if any) and marks the property applied.</summary>
    private void ApplyFirst(ComputedStyle style, ComputedStyle parent, string property)
    {
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            CssDeclaration declaration = _entries[i].Declaration;
            if (declaration.Property == property && ApplyDeclaration(style, parent, declaration))
            {
                break;
            }
        }

        _applied.Add(property);
    }

    /// <summary>The style of an anonymous box inside an element with <paramref name="parent"/> style.</summary>
    public static ComputedStyle Anonymous(ComputedStyle parent, DisplayKind display)
    {
        ComputedStyle style = parent.CreateInherited();
        style.Display = display;
        return style;
    }

    private void CollectEntries(HtmlElement element)
    {
        _entries.Clear();
        _matches.Clear();
        _userAgentMatcher.CollectMatches(element, _matches, _budget);
        AddRuleEntries(TierUserAgent, TierUserAgent);
        _matches.Clear();
        _authorMatcher.CollectMatches(element, _matches, _budget);
        AddRuleEntries(TierAuthor, TierAuthorImportant);

        AddEntries(PresentationalHints.Collect(element), TierHints, TierHints, specificity: 0, order: 0);
        if (element.GetAttribute("style") is { Length: > 0 } inline)
        {
            AddEntries(CssParser.ParseDeclarations(inline), TierInline, TierInlineImportant, specificity: 0, order: 0);
        }

        _entries.Sort(static (a, b) =>
        {
            int c = a.Tier.CompareTo(b.Tier);
            if (c == 0)
            {
                c = a.Specificity.CompareTo(b.Specificity);
            }

            if (c == 0)
            {
                c = a.Order.CompareTo(b.Order);
            }

            return c == 0 ? a.Index.CompareTo(b.Index) : c;
        });
    }

    /// <summary>
    /// Adds the declarations of the matched rules. The selectors of one selector list share their declaration block;
    /// when several of them match, the block is added once, with the cascade position of the strongest of them
    /// (highest specificity, then latest), which is the one that would win anyway.
    /// </summary>
    private void AddRuleEntries(int normalTier, int importantTier)
    {
        _ruleBlocks.Clear();
        foreach (CssRule rule in _matches)
        {
            if (!_ruleBlocks.TryGetValue(rule.Declarations, out CssRule? strongest) || Stronger(rule, strongest))
            {
                _ruleBlocks[rule.Declarations] = rule;
            }
        }

        foreach (CssRule rule in _matches)
        {
            if (ReferenceEquals(_ruleBlocks[rule.Declarations], rule))
            {
                AddEntries(rule.Declarations, normalTier, importantTier, rule.Selector.Specificity, rule.Order);
            }
        }

        static bool Stronger(CssRule a, CssRule b) =>
            a.Selector.Specificity != b.Selector.Specificity ? a.Selector.Specificity > b.Selector.Specificity : a.Order > b.Order;
    }

    /// <summary>Adds cascade entries for <paramref name="declarations"/>, charging each to the CSS work budget as it is collected.</summary>
    private void AddEntries(IReadOnlyList<CssDeclaration> declarations, int normalTier, int importantTier, int specificity, int order)
    {
        _budget.ChargeCss(declarations.Count);
        for (int i = 0; i < declarations.Count; i++)
        {
            CssDeclaration declaration = declarations[i];
            _entries.Add(new Entry(declaration.Important ? importantTier : normalTier, specificity, order, _entries.Count, declaration));
        }
    }

    private bool ApplyDeclaration(ComputedStyle style, ComputedStyle parent, CssDeclaration declaration)
    {
        string name = declaration.Property;
        string value = declaration.Value.Trim().ToLowerInvariant();
        switch (value)
        {
            case Inherit:
                return CopyProperty(name, parent, style, inherit: true);
            case Initial:
                return CopyProperty(name, _initial, style, inherit: false);
            case Unset:
                bool inherited = InheritedProperties.Contains(name);
                return CopyProperty(name, inherited ? parent : _initial, style, inherited);
        }

        return name switch
        {
            "display" => ApplyDisplay(style, value),
            ColorProperty => ApplyColor(value, parent.Color, c => style.Color = c),
            "background-color" => ApplyColor(value, style.Color, c => style.BackgroundColor = c),
            "font-family" => ApplyFontFamily(style, value),
            FontSizeProperty => ApplyFontSize(style, parent, value),
            "font-weight" => ApplyFontWeight(style, value),
            "font-style" => ApplyKeyword(value, s => s switch { "italic" or "oblique" => true, Normal => false, _ => (bool?)null }, v => style.Italic = v),
            "line-height" => ApplyLineHeight(style, value),
            "text-align" => ApplyKeyword(value, ParseTextAlign, v => style.TextAlign = v),
            "text-decoration" => ApplyTextDecoration(style, value),
            "white-space" => ApplyKeyword(value, ParseWhiteSpace, v => style.WhiteSpace = v),
            "visibility" => ApplyKeyword(value, s => s switch { "visible" => false, "hidden" or "collapse" => true, _ => (bool?)null }, v => style.Hidden = v),
            "list-style-type" => ApplyKeyword(value, ParseListStyle, v => style.ListStyleType = v),
            "text-transform" => ApplyKeyword(value, ParseTextTransform, v => style.TextTransform = v),
            "text-indent" => ApplyLength(style, value, allowAuto: false, allowNone: false, allowNegative: true, v => style.TextIndent = v),
            "vertical-align" => ApplyVerticalAlign(style, value),
            "width" => ApplyLength(style, value, allowAuto: true, allowNone: false, allowNegative: false, v => style.Width = v),
            "height" => ApplyLength(style, value, allowAuto: true, allowNone: false, allowNegative: false, v => style.Height = v),
            "min-width" => ApplyLength(style, value, allowAuto: true, allowNone: false, allowNegative: false, v => style.MinWidth = v.IsAuto ? CssLength.Zero : v),
            "max-width" => ApplyLength(style, value, allowAuto: false, allowNone: true, allowNegative: false, v => style.MaxWidth = v),
            "min-height" => ApplyLength(style, value, allowAuto: true, allowNone: false, allowNegative: false, v => style.MinHeight = v.IsAuto ? CssLength.Zero : v),
            "max-height" => ApplyLength(style, value, allowAuto: false, allowNone: true, allowNegative: false, v => style.MaxHeight = v),
            "page-break-before" => ApplyKeyword(value, ParseBreak, v => style.BreakBefore = v),
            "page-break-after" => ApplyKeyword(value, ParseBreak, v => style.BreakAfter = v),
            "page-break-inside" => ApplyKeyword(value, ParseBreak, v => style.BreakInside = v == BreakKind.Page ? BreakKind.Auto : v),
            "border-collapse" => ApplyKeyword(value, s => s switch { "collapse" => true, "separate" => false, _ => (bool?)null }, v => style.BorderCollapse = v),
            "border-spacing" => ApplyBorderSpacing(style, value),
            "box-sizing" => ApplyKeyword(value, s => s switch { "border-box" => true, "content-box" => false, _ => (bool?)null }, v => style.BorderBox = v),
            _ => ApplyBoxProperty(style, name, value),
        };
    }

    /// <summary>Margins, paddings and border longhands (<c>margin-top</c>, <c>border-left-color</c>, ...).</summary>
    private bool ApplyBoxProperty(ComputedStyle style, string name, string value)
    {
        if (name.StartsWith("margin-", StringComparison.Ordinal) && SideIndex(name[7..]) is { } marginSide)
        {
            return ApplyLength(style, value, allowAuto: true, allowNone: false, allowNegative: true, v => style.Margin = style.Margin.With(marginSide, v));
        }

        if (name.StartsWith("padding-", StringComparison.Ordinal) && SideIndex(name[8..]) is { } paddingSide)
        {
            return ApplyLength(style, value, allowAuto: false, allowNone: false, allowNegative: false, v => style.Padding = style.Padding.With(paddingSide, v));
        }

        if (!name.StartsWith("border-", StringComparison.Ordinal))
        {
            return false;
        }

        int dash = name.IndexOf('-', 7);
        if (dash < 0 || SideIndex(name[7..dash]) is not { } side)
        {
            return false;
        }

        switch (name[(dash + 1)..])
        {
            case "width":
                double? width = ParseBorderWidth(style, value);
                if (width is { } w)
                {
                    style.DeclaredBorderWidth = style.DeclaredBorderWidth.With(side, w);
                }

                return width is not null;
            case "style":
                return ApplyKeyword(value, ParseBorderStyle, visible => style.BorderVisible = style.BorderVisible.With(side, visible));
            case "color":
                if (value == "currentcolor")
                {
                    style.BorderColorDeclared = style.BorderColorDeclared.With(side, null);
                    return true;
                }

                return ApplyColor(value, style.Color, c => style.BorderColorDeclared = style.BorderColorDeclared.With(side, c));
            default:
                return false;
        }
    }

    private static int? SideIndex(string side) => side switch
    {
        "top" => 0,
        "right" => 1,
        "bottom" => 2,
        "left" => 3,
        _ => null,
    };

    private static bool? ParseBorderStyle(string value) => value switch
    {
        None or "hidden" => false,
        "dotted" or "dashed" or "solid" or "double" or "groove" or "ridge" or "inset" or "outset" => true,
        _ => null,
    };

    private double? ParseBorderWidth(ComputedStyle style, string value)
    {
        switch (value)
        {
            case "thin":
                return 0.75;
            case "medium":
                return 2.25;
            case "thick":
                return 3.75;
        }

        return CssValues.TryParseLength(value, style.FontSize, _rootFontSize, out CssLength length)
            && length.Kind == CssLengthKind.Points && length.Value >= 0
            ? length.Value
            : null;
    }

    private bool ApplyLength(ComputedStyle style, string value, bool allowAuto, bool allowNone, bool allowNegative, Action<CssLength> set)
    {
        if (value == Auto)
        {
            if (allowAuto)
            {
                set(CssLength.Auto);
            }

            return allowAuto;
        }

        if (value == None)
        {
            if (allowNone)
            {
                set(CssLength.None);
            }

            return allowNone;
        }

        if (!CssValues.TryParseLength(value, style.FontSize, _rootFontSize, out CssLength length) || (!allowNegative && length.Value < 0))
        {
            return false;
        }

        set(length);
        return true;
    }

    private static bool ApplyColor(string value, RgbaColor current, Action<RgbaColor> set)
    {
        if (!CssValues.TryParseColor(value, current, out RgbaColor color))
        {
            return false;
        }

        set(color);
        return true;
    }

    private static bool ApplyKeyword<T>(string value, Func<string, T?> parse, Action<T> set)
        where T : struct
    {
        if (parse(value) is not { } parsed)
        {
            return false;
        }

        set(parsed);
        return true;
    }

    private static bool ApplyDisplay(ComputedStyle style, string value)
    {
        DisplayKind? display = value switch
        {
            None or "table-column" or "table-column-group" => DisplayKind.None,
            "inline" or "contents" or "ruby" => DisplayKind.Inline,
            "block" or "flex" or "grid" or "flow-root" or "run-in" or "block flow" or "block flex" or "block grid" => DisplayKind.Block,
            "inline-block" or "inline-flex" or "inline-grid" or "inline-table" or "inline flow-root" => DisplayKind.InlineBlock,
            "list-item" or "block list-item" => DisplayKind.ListItem,
            "table" or "block table" => DisplayKind.Table,
            "table-row" => DisplayKind.TableRow,
            "table-cell" => DisplayKind.TableCell,
            "table-row-group" => DisplayKind.TableRowGroup,
            "table-header-group" => DisplayKind.TableHeaderGroup,
            "table-footer-group" => DisplayKind.TableFooterGroup,
            "table-caption" => DisplayKind.TableCaption,
            _ => null,
        };

        if (display is not { } d)
        {
            return false;
        }

        style.Display = d;
        return true;
    }

    private static bool ApplyFontFamily(ComputedStyle style, string value)
    {
        foreach (string candidate in CssSelector.SplitTopLevel(value, ','))
        {
            string name = candidate.Trim().Trim('"', '\'').Trim();
            name = string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (FontFamilies.TryGetValue(name, out FontFamilyKind family))
            {
                style.FontFamily = family;
                return true;
            }
        }

        return false;
    }

    private bool ApplyFontSize(ComputedStyle style, ComputedStyle parent, string value)
    {
        double medium = _initial.FontSize;
        double? size = value switch
        {
            "xx-small" => medium * 3 / 5,
            "x-small" => medium * 3 / 4,
            "small" => medium * 8 / 9,
            "medium" => medium,
            "large" => medium * 6 / 5,
            "x-large" => medium * 3 / 2,
            "xx-large" => medium * 2,
            "xxx-large" => medium * 3,
            "smaller" => parent.FontSize / 1.2,
            "larger" => parent.FontSize * 1.2,
            _ => null,
        };

        if (size is null)
        {
            if (!CssValues.TryParseLength(value, parent.FontSize, _rootFontSize, out CssLength length) || length.Value < 0)
            {
                return false;
            }

            size = length.Resolve(parent.FontSize);
        }

        style.FontSize = Math.Clamp(size.Value, 0.01, 1000);
        return true;
    }

    private static bool ApplyFontWeight(ComputedStyle style, string value)
    {
        bool? bold = value switch
        {
            "bold" => true,
            Normal => false,
            "bolder" => true,
            "lighter" => false,
            _ => CssValues.TryParseNumber(value, out double weight) && weight is >= 1 and <= 1000 ? weight >= 600 : null,
        };

        if (bold is not { } b)
        {
            return false;
        }

        style.Bold = b;
        return true;
    }

    private bool ApplyLineHeight(ComputedStyle style, string value)
    {
        if (value == Normal)
        {
            style.LineHeightMultiplier = _initial.LineHeightMultiplier;
            return true;
        }

        if (CssValues.TryParseNumber(value, out double number))
        {
            if (number < 0)
            {
                return false;
            }

            style.LineHeightMultiplier = Math.Min(number, 100);
            return true;
        }

        if (!CssValues.TryParseLength(value, style.FontSize, _rootFontSize, out CssLength length) || length.Value < 0)
        {
            return false;
        }

        style.LineHeightMultiplier = null;
        style.LineHeightPoints = Math.Min(length.Resolve(style.FontSize), CssValues.MaxLength);
        return true;
    }

    private static bool ApplyTextDecoration(ComputedStyle style, string value)
    {
        bool underline = false;
        bool lineThrough = false;
        foreach (string token in CssValues.SplitTokens(value))
        {
            if (token == "underline")
            {
                underline = true;
            }
            else if (token == "line-through")
            {
                lineThrough = true;
            }
        }

        style.Underline = underline;
        style.LineThrough = lineThrough;
        return true;
    }

    private static bool ApplyVerticalAlign(ComputedStyle style, string value)
    {
        VerticalAlignKind? align = value switch
        {
            "baseline" => VerticalAlignKind.Baseline,
            "sub" => VerticalAlignKind.Sub,
            "super" => VerticalAlignKind.Super,
            "top" or "text-top" => VerticalAlignKind.Top,
            "middle" => VerticalAlignKind.Middle,
            "bottom" or "text-bottom" => VerticalAlignKind.Bottom,
            _ => CssValues.TryParseLength(value, style.FontSize, style.FontSize, out _) ? VerticalAlignKind.Baseline : null,
        };

        if (align is not { } a)
        {
            return false;
        }

        style.VerticalAlign = a;
        return true;
    }

    private bool ApplyBorderSpacing(ComputedStyle style, string value)
    {
        List<string> tokens = CssValues.SplitTokens(value);
        if (tokens.Count is < 1 or > 2
            || !CssValues.TryParseLength(tokens[0], style.FontSize, _rootFontSize, out CssLength length)
            || length.Kind != CssLengthKind.Points || length.Value < 0)
        {
            return false;
        }

        if (tokens.Count == 2
            && (!CssValues.TryParseLength(tokens[1], style.FontSize, _rootFontSize, out CssLength vertical)
                || vertical.Kind != CssLengthKind.Points || vertical.Value < 0))
        {
            return false;
        }

        style.BorderSpacing = length.Value;
        return true;
    }

    private static TextAlignKind? ParseTextAlign(string value) => value switch
    {
        "left" or "start" or "-webkit-left" => TextAlignKind.Left,
        "right" or "end" or "-webkit-right" => TextAlignKind.Right,
        "center" or "-webkit-center" or "-moz-center" => TextAlignKind.Center,
        "justify" => TextAlignKind.Justify,
        _ => null,
    };

    private static WhiteSpaceKind? ParseWhiteSpace(string value) => value switch
    {
        Normal => WhiteSpaceKind.Normal,
        "pre" => WhiteSpaceKind.Pre,
        "pre-wrap" or "break-spaces" => WhiteSpaceKind.PreWrap,
        "nowrap" => WhiteSpaceKind.NoWrap,
        "pre-line" => WhiteSpaceKind.PreLine,
        _ => null,
    };

    private static ListStyleKind? ParseListStyle(string value) => value switch
    {
        None => ListStyleKind.None,
        "disc" => ListStyleKind.Disc,
        "circle" => ListStyleKind.Circle,
        "square" => ListStyleKind.Square,
        "decimal" => ListStyleKind.Decimal,
        "decimal-leading-zero" => ListStyleKind.DecimalLeadingZero,
        "lower-alpha" or "lower-latin" => ListStyleKind.LowerAlpha,
        "upper-alpha" or "upper-latin" => ListStyleKind.UpperAlpha,
        "lower-roman" => ListStyleKind.LowerRoman,
        "upper-roman" => ListStyleKind.UpperRoman,
        _ => null,
    };

    private static TextTransformKind? ParseTextTransform(string value) => value switch
    {
        None => TextTransformKind.None,
        "uppercase" => TextTransformKind.Uppercase,
        "lowercase" => TextTransformKind.Lowercase,
        "capitalize" => TextTransformKind.Capitalize,
        _ => null,
    };

    private static BreakKind? ParseBreak(string value) => value switch
    {
        Auto => BreakKind.Auto,
        "always" or "page" or "left" or "right" or "recto" or "verso" => BreakKind.Page,
        "avoid" or "avoid-page" => BreakKind.Avoid,
        _ => null,
    };

    /// <summary>Copies the computed value of <paramref name="name"/> (for <c>inherit</c>, <c>initial</c> and <c>unset</c>).</summary>
    private static bool CopyProperty(string name, ComputedStyle from, ComputedStyle to, bool inherit)
    {
        switch (name)
        {
            case "display": to.Display = from.Display; break;
            case ColorProperty: to.Color = from.Color; break;
            case "background-color": to.BackgroundColor = from.BackgroundColor; break;
            case "font-family": to.FontFamily = from.FontFamily; break;
            case FontSizeProperty: to.FontSize = from.FontSize; break;
            case "font-weight": to.Bold = from.Bold; break;
            case "font-style": to.Italic = from.Italic; break;
            case "line-height":
                to.LineHeightMultiplier = from.LineHeightMultiplier;
                to.LineHeightPoints = from.LineHeightPoints;
                break;
            case "text-align": to.TextAlign = from.TextAlign; break;
            case "text-decoration":
                to.Underline = from.Underline;
                to.LineThrough = from.LineThrough;
                break;
            case "white-space": to.WhiteSpace = from.WhiteSpace; break;
            case "visibility": to.Hidden = from.Hidden; break;
            case "list-style-type": to.ListStyleType = from.ListStyleType; break;
            case "text-transform": to.TextTransform = from.TextTransform; break;
            case "text-indent": to.TextIndent = from.TextIndent; break;
            case "vertical-align": to.VerticalAlign = from.VerticalAlign; break;
            case "width": to.Width = from.Width; break;
            case "height": to.Height = from.Height; break;
            case "min-width": to.MinWidth = from.MinWidth; break;
            case "max-width": to.MaxWidth = from.MaxWidth; break;
            case "min-height": to.MinHeight = from.MinHeight; break;
            case "max-height": to.MaxHeight = from.MaxHeight; break;
            case "page-break-before": to.BreakBefore = from.BreakBefore; break;
            case "page-break-after": to.BreakAfter = from.BreakAfter; break;
            case "page-break-inside": to.BreakInside = from.BreakInside; break;
            case "border-collapse": to.BorderCollapse = from.BorderCollapse; break;
            case "border-spacing": to.BorderSpacing = from.BorderSpacing; break;
            case "box-sizing": to.BorderBox = from.BorderBox; break;
            default: return CopyBoxProperty(name, from, to, inherit);
        }

        return true;
    }

    private static bool CopyBoxProperty(string name, ComputedStyle from, ComputedStyle to, bool inherit)
    {
        string[] parts = name.Split('-');
        if (parts.Length < 2 || SideIndex(parts[1]) is not { } side)
        {
            return false;
        }

        switch (parts[0])
        {
            case "margin" when parts.Length == 2:
                to.Margin = to.Margin.With(side, from.Margin[side]);
                return true;
            case "padding" when parts.Length == 2:
                to.Padding = to.Padding.With(side, from.Padding[side]);
                return true;
            case "border" when parts.Length == 3:
                return CopyBorderProperty(parts[2], side, from, to, inherit);
            default:
                return false;
        }
    }

    /// <summary>
    /// Copies only the named longhand of one border side: <c>border-color: inherit</c> must not touch the width and style
    /// declared next to it. An undeclared color stays <c>currentcolor</c>, resolved against the element's own color.
    /// <c>border-width: inherit</c> takes the parent's computed width, which is 0 when its style is <c>none</c> or
    /// <c>hidden</c>; the initial width is <c>medium</c>, whatever the (initial) style.
    /// </summary>
    private static bool CopyBorderProperty(string property, int side, ComputedStyle from, ComputedStyle to, bool inherit)
    {
        switch (property)
        {
            case "width":
                to.DeclaredBorderWidth = to.DeclaredBorderWidth.With(side, inherit ? from.BorderWidth(side) : from.DeclaredBorderWidth[side]);
                return true;
            case "style":
                to.BorderVisible = to.BorderVisible.With(side, from.BorderVisible[side]);
                return true;
            case ColorProperty:
                to.BorderColorDeclared = to.BorderColorDeclared.With(side, from.BorderColorDeclared[side]);
                return true;
            default:
                return false;
        }
    }

    private static ComputedStyle CreateInitial(HtmlToPdfOptions options)
    {
        PdfStandardFont font = options.DefaultFont;
        (FontFamilyKind family, bool bold, bool italic) = font switch
        {
            PdfStandardFont.Symbol => (FontFamilyKind.Symbol, false, false),
            PdfStandardFont.ZapfDingbats => (FontFamilyKind.Dingbats, false, false),
            >= PdfStandardFont.Courier => (FontFamilyKind.Mono, ((int)font - (int)PdfStandardFont.Courier) % 2 == 1, font >= PdfStandardFont.CourierOblique),
            >= PdfStandardFont.TimesRoman => (FontFamilyKind.Serif, ((int)font - (int)PdfStandardFont.TimesRoman) % 2 == 1, font >= PdfStandardFont.TimesItalic),
            _ => (FontFamilyKind.Sans, (int)font % 2 == 1, font >= PdfStandardFont.HelveticaOblique),
        };

        return new ComputedStyle
        {
            FontFamily = family,
            Bold = bold,
            Italic = italic,
            FontSize = options.DefaultFontSize,
            Color = options.DefaultTextColor,
            LineHeightMultiplier = options.DefaultLineHeight,
        };
    }

    private readonly record struct Entry(int Tier, int Specificity, int Order, int Index, CssDeclaration Declaration);
}
