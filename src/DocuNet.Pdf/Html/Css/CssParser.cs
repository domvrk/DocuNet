using System.Text;

namespace DocuNet.Pdf.Html;

/// <summary>One longhand declaration (shorthands are expanded when parsed). Property names are lower case.</summary>
internal sealed record CssDeclaration(string Property, string Value, bool Important);

/// <summary>A style rule with a single selector (selector lists are split into one rule each).</summary>
internal sealed record CssRule(CssSelector Selector, IReadOnlyList<CssDeclaration> Declarations, int Order);

/// <summary>What a name in a selector names.</summary>
internal enum CssNameKind
{
    Tag,
    Id,
    Class,
}

/// <summary>
/// A rule whose subject is a single name (or <c>*</c>) and stands to the right of a descendant or child combinator, so
/// everything else it tests is the element's parent or beyond. <see cref="Tag"/>, <see cref="Id"/> and <see cref="Class"/>
/// are the numbers (see <see cref="CssStyleSheet.AncestorNames"/>) of names without which no ancestor can match the next
/// compound of a descendant combinator, or else <see cref="CssStyleSheet.AnyName"/>.
/// </summary>
internal readonly record struct AncestorRule(CssRule Rule, int Tag, int Id, int Class);

/// <summary>The rules whose subject has the same id, class or tag.</summary>
internal sealed class CssRuleList
{
    /// <summary>The rules that match an element of that name or not depending on its ancestors only.</summary>
    public List<AncestorRule> ByAncestors { get; } = [];

    /// <summary>All other rules.</summary>
    public List<CssRule> Others { get; } = [];
}

/// <summary>The rules and <c>@page</c> declarations of one origin, indexed by the subject's id, class or tag.</summary>
internal sealed class CssStyleSheet
{
    /// <summary>The number that stands for a name every element has.</summary>
    public const int AnyName = 0;

    private readonly Dictionary<string, CssRuleList> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CssRuleList> _byClass = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CssRuleList> _byTag = new(StringComparer.Ordinal);
    private readonly Dictionary<(CssNameKind Kind, string Name), int> _ancestorNames = [];

    public List<CssDeclaration> PageDeclarations { get; } = [];

    public int RuleCount { get; private set; }

    /// <summary>The number of rules in all <see cref="CssRuleList.ByAncestors"/> lists.</summary>
    public int AncestorRuleCount { get; private set; }

    /// <summary>The rules whose subject has no id, class or tag.</summary>
    public CssRuleList Universal { get; } = new();

    /// <summary>The names in <see cref="AncestorRule"/>s, numbered from 1.</summary>
    public IReadOnlyDictionary<(CssNameKind Kind, string Name), int> AncestorNames => _ancestorNames;

    public void Add(CssRule rule)
    {
        RuleCount++;
        CssCompound subject = rule.Selector.Subject;
        if (subject.Ids.Count > 0)
        {
            AddTo(Bucket(_byId, subject.Ids[0]), rule);
        }
        else if (subject.Classes.Count > 0)
        {
            AddTo(Bucket(_byClass, subject.Classes[0]), rule);
        }
        else if (subject.Tag is not null)
        {
            AddTo(Bucket(_byTag, subject.Tag), rule);
        }
        else
        {
            AddTo(Universal, rule);
        }
    }

    /// <summary>The rules whose subject has <paramref name="id"/>, or null.</summary>
    public CssRuleList? RulesForId(string id) => _byId.GetValueOrDefault(id);

    /// <summary>The rules whose subject has no id but <paramref name="name"/> as its first class, or null.</summary>
    public CssRuleList? RulesForClass(string name) => _byClass.GetValueOrDefault(name);

    /// <summary>The rules whose subject has no id or class but the tag <paramref name="name"/>, or null.</summary>
    public CssRuleList? RulesForTag(string name) => _byTag.GetValueOrDefault(name);

    private void AddTo(CssRuleList list, CssRule rule)
    {
        CssSelector selector = rule.Selector;
        if (!selector.Subject.IsSingleName
            || selector.Combinators is not [CssCombinator.Descendant or CssCombinator.Child, ..]
            || selector.Combinators.Contains(CssCombinator.Sibling))
        {
            list.Others.Add(rule);
            return;
        }

        AncestorRuleCount++;

        // A child combinator is tested on the parent alone, so there is no walk to avoid.
        CssCompound? ancestor = selector.Combinators[0] == CssCombinator.Descendant ? selector.Compounds[1] : null;
        list.ByAncestors.Add(new AncestorRule(
            rule,
            Number(CssNameKind.Tag, ancestor?.Tag),
            Number(CssNameKind.Id, ancestor?.Ids.FirstOrDefault()),
            Number(CssNameKind.Class, ancestor is { Ids.Count: 0 } ? ancestor.Classes.FirstOrDefault() : null)));
    }

    private int Number(CssNameKind kind, string? name)
    {
        if (name is null)
        {
            return AnyName;
        }

        if (!_ancestorNames.TryGetValue((kind, name), out int number))
        {
            number = _ancestorNames.Count + 1;
            _ancestorNames.Add((kind, name), number);
        }

        return number;
    }

    private static CssRuleList Bucket(Dictionary<string, CssRuleList> index, string key)
    {
        if (!index.TryGetValue(key, out CssRuleList? list))
        {
            list = new CssRuleList();
            index[key] = list;
        }

        return list;
    }
}

/// <summary>A forgiving CSS parser: unknown at-rules, invalid selectors and malformed declarations are skipped.</summary>
internal static class CssParser
{
    private const int MaxNesting = 16;

    /// <summary>
    /// Parses <paramref name="css"/> into <paramref name="sheet"/>; <paramref name="order"/> numbers the rules in source
    /// order. Each accepted selector and declaration is charged to <paramref name="budget"/> (when given).
    /// </summary>
    /// <exception cref="HtmlToPdfException">The CSS work budget is exceeded.</exception>
    public static void ParseStyleSheet(string css, CssStyleSheet sheet, ref int order, HtmlConversionBudget? budget = null)
    {
        ParseRules(StripComments(css), sheet, ref order, 0, budget);
    }

    /// <summary>Parses a declaration block (or a <c>style</c> attribute) into expanded longhand declarations.</summary>
    public static List<CssDeclaration> ParseDeclarations(string block)
    {
        var declarations = new List<CssDeclaration>();
        foreach (string part in CssSelector.SplitTopLevel(StripComments(block), ';'))
        {
            int colon = part.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                continue;
            }

            string name = part[..colon].Trim().ToLowerInvariant();
            string value = part[(colon + 1)..].Trim();
            bool important = false;
            int bang = value.LastIndexOf('!');
            if (bang >= 0 && value[(bang + 1)..].Trim().Equals("important", StringComparison.OrdinalIgnoreCase))
            {
                important = true;
                value = value[..bang].TrimEnd();
            }

            if (name.Length == 0 || value.Length == 0)
            {
                continue;
            }

            CssShorthands.Expand(name, value, important, declarations);
        }

        return declarations;
    }

    private static void ParseRules(string css, CssStyleSheet sheet, ref int order, int nesting, HtmlConversionBudget? budget)
    {
        int position = 0;
        while (position < css.Length)
        {
            char c = css[position];
            if (char.IsWhiteSpace(c) || c == ';' || c == '}')
            {
                position++;
                continue;
            }

            if (c == '@')
            {
                position = ParseAtRule(css, position, sheet, ref order, nesting, budget);
                continue;
            }

            int open = IndexOfOutsideStrings(css, '{', '{', position);
            if (open < 0)
            {
                return;
            }

            int close = FindBlockEnd(css, open);
            string prelude = css[position..open];
            string block = css[(open + 1)..close];
            position = close + 1;
            List<CssSelector>? selectors = CssSelector.ParseList(prelude.Trim());
            if (selectors is null)
            {
                continue;
            }

            List<CssDeclaration> declarations = ParseDeclarations(block);
            if (declarations.Count == 0)
            {
                continue;
            }

            budget?.ThrowIfCancellationRequested();
            budget?.ChargeCss((long)selectors.Count + declarations.Count);
            foreach (CssSelector selector in selectors)
            {
                sheet.Add(new CssRule(selector, declarations, order++));
            }
        }
    }

    /// <summary>Handles the at-rule at <paramref name="start"/> and returns the position after it.</summary>
    private static int ParseAtRule(string css, int start, CssStyleSheet sheet, ref int order, int nesting, HtmlConversionBudget? budget)
    {
        int nameEnd = start + 1;
        while (nameEnd < css.Length && (char.IsAsciiLetterOrDigit(css[nameEnd]) || css[nameEnd] == '-'))
        {
            nameEnd++;
        }

        string name = css[(start + 1)..nameEnd].ToLowerInvariant();

        // One scan to whichever comes first, so a run of statement at-rules costs time linear in the style sheet. As in
        // CSS, a parenthesized part of the prelude (an unquoted url(data:text/css;charset=utf-8,p{})) is consumed whole.
        int open = IndexOfOutsideStrings(css, '{', ';', nameEnd, outsideParentheses: true);
        if (open < 0 || css[open] == ';')
        {
            // A statement at-rule such as @import or @charset.
            return open < 0 ? css.Length : open + 1;
        }

        int close = FindBlockEnd(css, open);
        string prelude = css[nameEnd..open].Trim().ToLowerInvariant();
        string block = css[(open + 1)..close];
        if (name == "media" && nesting < MaxNesting && MediaMatches(prelude))
        {
            ParseRules(block, sheet, ref order, nesting + 1, budget);
        }
        else if (name == "page" && prelude.Length == 0)
        {
            List<CssDeclaration> declarations = ParseDeclarations(block);
            budget?.ChargeCss(declarations.Count);
            sheet.PageDeclarations.AddRange(declarations);
        }

        return close + 1;
    }

    /// <summary>True when a media query list applies to printed output (<c>print</c> or <c>all</c>, or no media type).</summary>
    private static bool MediaMatches(string prelude)
    {
        foreach (string query in prelude.Split(','))
        {
            string q = query.Trim();
            if (q.StartsWith("not ", StringComparison.Ordinal))
            {
                continue;
            }

            if (q.StartsWith("only ", StringComparison.Ordinal))
            {
                q = q[5..].TrimStart();
            }

            if (q.Length == 0 || q.StartsWith("print", StringComparison.Ordinal) || q.StartsWith("all", StringComparison.Ordinal) || q.StartsWith('('))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The index of the <c>}</c> closing the block opened at <paramref name="open"/> (or the end of the text).</summary>
    private static int FindBlockEnd(string css, int open)
    {
        int depth = 0;
        char quote = '\0';
        int i = open - 1;
        while (++i < css.Length)
        {
            char c = css[i];
            if (quote != '\0')
            {
                if (c == '\\')
                {
                    i++;
                }
                else if (c == quote)
                {
                    quote = '\0';
                }

                continue;
            }

            switch (c)
            {
                case '"' or '\'':
                    quote = c;
                    break;
                case '{':
                    depth++;
                    break;
                case '}':
                    if (--depth == 0)
                    {
                        return i;
                    }

                    break;
            }
        }

        return css.Length;
    }

    /// <summary>
    /// The index of the first <paramref name="target"/> or <paramref name="other"/> outside quoted strings (and, with
    /// <paramref name="outsideParentheses"/>, outside parentheses) at or after <paramref name="start"/>, or -1.
    /// </summary>
    private static int IndexOfOutsideStrings(string css, char target, char other, int start, bool outsideParentheses = false)
    {
        char quote = '\0';
        int depth = 0;
        int i = start - 1;
        while (++i < css.Length)
        {
            char c = css[i];
            if (quote != '\0')
            {
                if (c == '\\')
                {
                    i++;
                }
                else if (c == quote)
                {
                    quote = '\0';
                }
            }
            else if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (outsideParentheses && c == '(')
            {
                depth++;
            }
            else if (outsideParentheses && c == ')')
            {
                depth = Math.Max(0, depth - 1);
            }
            else if (depth == 0 && (c == target || c == other))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Replaces <c>/* comments */</c> (outside strings) with a space.</summary>
    internal static string StripComments(string css)
    {
        if (!css.Contains("/*", StringComparison.Ordinal))
        {
            return css;
        }

        var builder = new StringBuilder(css.Length);
        char quote = '\0';
        int i = 0;
        while (i < css.Length)
        {
            char c = css[i];
            if (quote == '\0' && c == '/' && i + 1 < css.Length && css[i + 1] == '*')
            {
                int end = css.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? css.Length : end + 2;
                builder.Append(' ');
                continue;
            }

            if (quote != '\0')
            {
                if (c == '\\' && i + 1 < css.Length)
                {
                    builder.Append(c);
                    builder.Append(css[i + 1]);
                    i += 2;
                    continue;
                }

                if (c == quote)
                {
                    quote = '\0';
                }
            }
            else if (c is '"' or '\'')
            {
                quote = c;
            }

            builder.Append(c);
            i++;
        }

        return builder.ToString();
    }
}
