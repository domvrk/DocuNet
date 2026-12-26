using System.Text;

namespace DocuNet.Pdf.Html;

internal enum CssCombinator
{
    Descendant,
    Child,
    Adjacent,
    Sibling,
}

internal enum CssAttributeOperator
{
    Exists,
    Equals,
    Includes,
    DashMatch,
    Prefix,
    Suffix,
    Substring,
}

internal sealed record CssAttributeSelector(string Name, CssAttributeOperator Operator, string Value, bool IgnoreCase)
{
    public bool Matches(HtmlElement element, HtmlConversionBudget? budget = null)
    {
        string? actual = element.GetAttribute(Name);
        if (actual is null)
        {
            return false;
        }

        // Value tests scan the attribute value: charge its length (in 64-character units) as it is examined.
        budget?.ChargeCss(1 + (actual.Length >> 6));

        StringComparison comparison = IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return Operator switch
        {
            CssAttributeOperator.Exists => true,
            CssAttributeOperator.Equals => string.Equals(actual, Value, comparison),
            CssAttributeOperator.Includes => Value.Length > 0 && actual.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Any(p => string.Equals(p, Value, comparison)),
            CssAttributeOperator.DashMatch => string.Equals(actual, Value, comparison) || actual.StartsWith(Value + "-", comparison),
            CssAttributeOperator.Prefix => Value.Length > 0 && actual.StartsWith(Value, comparison),
            CssAttributeOperator.Suffix => Value.Length > 0 && actual.EndsWith(Value, comparison),
            _ => Value.Length > 0 && actual.Contains(Value, comparison),
        };
    }
}

/// <summary>A compound selector: an optional type plus ids, classes, attribute tests and structural pseudo-classes.</summary>
internal sealed class CssCompound
{
    public string? Tag { get; set; }

    public List<string> Ids { get; } = [];

    public List<string> Classes { get; } = [];

    public List<CssAttributeSelector> Attributes { get; } = [];

    public bool FirstChild { get; set; }

    public bool LastChild { get; set; }

    public bool OnlyChild { get; set; }

    public bool Root { get; set; }

    public bool Link { get; set; }

    public bool Empty { get; set; }

    /// <summary>True when the compound was written with <c>*</c>.</summary>
    public bool Universal { get; set; }

    public bool IsEmpty => !Universal && Tag is null && Ids.Count == 0 && Classes.Count == 0 && Attributes.Count == 0 && !FirstChild && !LastChild && !OnlyChild && !Root && !Link && !Empty;

    public int PseudoCount { get; set; }

    public int Specificity =>
        (Math.Min(Ids.Count, 255) << 16)
        + (Math.Min(Classes.Count + Attributes.Count + PseudoCount, 255) << 8)
        + (Tag is null ? 0 : 1);

    /// <summary>
    /// Whether the compound matches <paramref name="element"/>. Class and attribute tests are charged to
    /// <paramref name="budget"/> (when given) as they run, so an element with many classes or long attribute values
    /// exhausts <see cref="HtmlToPdfOptions.MaxCssWork"/> promptly.
    /// </summary>
    public bool Matches(HtmlElement element, HtmlConversionBudget? budget = null)
    {
        if (Tag is not null && !string.Equals(Tag, element.Name, StringComparison.Ordinal))
        {
            return false;
        }

        foreach (string id in Ids)
        {
            if (!string.Equals(element.Id, id, StringComparison.Ordinal))
            {
                return false;
            }
        }

        if (Classes.Count > 0)
        {
            string[] classes = element.Classes;
            foreach (string name in Classes)
            {
                budget?.ChargeCss(ClassTestWork(element));
                if (Array.IndexOf(classes, name) < 0)
                {
                    return false;
                }
            }
        }

        foreach (CssAttributeSelector attribute in Attributes)
        {
            if (!attribute.Matches(element, budget))
            {
                return false;
            }
        }

        return MatchesPseudoClasses(element);
    }

    /// <summary>True for a lone tag, id or class, or <c>*</c>.</summary>
    public bool IsSingleName => Ids.Count + Classes.Count + (Tag is null ? 0 : 1) <= 1 && Attributes.Count == 0 && PseudoCount == 0;

    /// <summary>The CSS work of testing one class on <paramref name="element"/>: a linear search of its class list.</summary>
    public static int ClassTestWork(HtmlElement element) => 1 + element.Classes.Length;

    private bool MatchesPseudoClasses(HtmlElement element)
    {
        if ((FirstChild || OnlyChild) && (element.Parent is null || element.PreviousElementSibling is not null))
        {
            return false;
        }

        if ((LastChild || OnlyChild) && (element.Parent is null || element.NextElementSibling is not null))
        {
            return false;
        }

        if (Root && element.Parent is not null)
        {
            return false;
        }

        if (Link && !(element.Name is "a" or "area" && element.GetAttribute("href") is not null))
        {
            return false;
        }

        return !Empty || element.Children.Count == 0;
    }
}

/// <summary>
/// The outcome of a walk over earlier siblings for a <c>~</c>: those from <see cref="First"/> back to, but not including,
/// <see cref="Next"/> do not match, and finding that out takes <see cref="Steps"/> matching steps. <see cref="Next"/> is
/// null when no siblings are left.
/// </summary>
internal readonly record struct SiblingWalk(HtmlElement? First, int Steps, HtmlElement? Next);

/// <summary>
/// A complex selector stored right to left: <see cref="Compounds"/>[0] is the subject and
/// <see cref="Combinators"/>[i] relates compound i to compound i + 1 (to its left in the source).
/// </summary>
internal sealed class CssSelector
{
    /// <summary>The most compound selectors accepted in one complex selector.</summary>
    public const int MaxCompounds = 32;

    /// <summary>Bounds the backtracking work of one match so adversarial selectors cannot be exponential.</summary>
    private const int MatchBudget = 4096;

    /// <summary>How many siblings a <c>~</c> tests before it looks up the last walk; short lists never need the lookup.</summary>
    private const int NearSiblings = 16;

    public CssSelector(List<CssCompound> compounds, List<CssCombinator> combinators)
    {
        Compounds = compounds;
        Combinators = combinators;
        Specificity = compounds.Sum(c => c.Specificity);
    }

    public List<CssCompound> Compounds { get; }

    public List<CssCombinator> Combinators { get; }

    public int Specificity { get; }

    public CssCompound Subject => Compounds[0];

    /// <summary>
    /// Whether the selector matches <paramref name="element"/>; each matching step (and the class and attribute tests
    /// within it) is charged to <paramref name="cssBudget"/> as it is taken.
    /// </summary>
    /// <exception cref="HtmlToPdfException">The CSS work exceeds <see cref="HtmlToPdfOptions.MaxCssWork"/>.</exception>
    public bool Matches(HtmlElement element, HtmlConversionBudget? cssBudget = null)
    {
        int budget = MatchBudget;
        return MatchFrom(0, element, ref budget, cssBudget);
    }

    private bool MatchFrom(int index, HtmlElement element, ref int budget, HtmlConversionBudget? cssBudget = null)
    {
        if (--budget < 0)
        {
            return false;
        }

        cssBudget?.ChargeCss(1);
        if (!Compounds[index].Matches(element, cssBudget))
        {
            return false;
        }

        if (index == Compounds.Count - 1)
        {
            return true;
        }

        switch (Combinators[index])
        {
            case CssCombinator.Child:
                return element.Parent is { } parent && MatchFrom(index + 1, parent, ref budget, cssBudget);
            case CssCombinator.Adjacent:
                return element.PreviousElementSibling is { } previous && MatchFrom(index + 1, previous, ref budget, cssBudget);
            case CssCombinator.Sibling:
                return MatchEarlierSibling(index, element, ref budget, cssBudget);
            default:
                for (HtmlElement? ancestor = element.Parent; ancestor is not null && budget > 0; ancestor = ancestor.Parent)
                {
                    if (MatchFrom(index + 1, ancestor, ref budget, cssBudget))
                    {
                        return true;
                    }
                }

                return false;
        }
    }

    /// <summary>Whether some earlier sibling of <paramref name="element"/>, nearest first, matches from compound <paramref name="index"/> + 1 on.</summary>
    private bool MatchEarlierSibling(int index, HtmlElement element, ref int budget, HtmlConversionBudget? cssBudget)
    {
        HtmlElement? sibling = element.PreviousElementSibling;
        int tested = 0;
        while (sibling is not null && budget > 0)
        {
            if (tested++ == NearSiblings && cssBudget is not null)
            {
                return MatchFarSibling(index, sibling, ref budget, cssBudget);
            }

            if (MatchFrom(index + 1, sibling, ref budget, cssBudget))
            {
                return true;
            }

            sibling = sibling.PreviousElementSibling;
        }

        return false;
    }

    /// <summary>
    /// Continues <see cref="MatchEarlierSibling"/> at <paramref name="first"/>. Once the walk meets the siblings that the
    /// last such walk found not to match, it skips them: it takes the steps they cost from <paramref name="budget"/>, so
    /// the result is that of the full walk, but only the steps really taken are charged to <paramref name="cssBudget"/>.
    /// </summary>
    private bool MatchFarSibling(int index, HtmlElement first, ref int budget, HtmlConversionBudget cssBudget)
    {
        cssBudget.SiblingWalks.TryGetValue((this, index), out SiblingWalk known);
        HtmlElement? sibling = first;
        int steps = 0;
        bool matches = false;
        while (sibling is not null && budget > 0)
        {
            if (ReferenceEquals(sibling, known.First))
            {
                steps += known.Steps;
                budget -= known.Steps;
                sibling = known.Next;
                known = default;
                continue;
            }

            int before = budget;
            matches = MatchFrom(index + 1, sibling, ref budget, cssBudget);
            if (matches || budget <= 0)
            {
                break; // Without budget left the test may have been cut short, so it does not show that the sibling fails.
            }

            steps += before - budget;
            sibling = sibling.PreviousElementSibling;
        }

        // No match has more than MatchBudget steps to spend, so a larger count need not be kept.
        cssBudget.SiblingWalks[(this, index)] = new SiblingWalk(first, Math.Min(steps, MatchBudget), sibling);
        return matches;
    }

    /// <summary>Parses a comma-separated selector list; null if any selector is invalid or unsupported (the rule is dropped, as in CSS).</summary>
    public static List<CssSelector>? ParseList(string text)
    {
        var selectors = new List<CssSelector>();
        foreach (string part in SplitTopLevel(text, ','))
        {
            CssSelector? selector = Parse(part.Trim());
            if (selector is null)
            {
                return null;
            }

            selectors.Add(selector);
        }

        return selectors.Count == 0 ? null : selectors;
    }

    /// <summary>Splits on <paramref name="separator"/> outside brackets, parentheses and quotes.</summary>
    public static List<string> SplitTopLevel(string text, char separator)
    {
        var parts = new List<string>();
        int depth = 0;
        int start = 0;
        char quote = '\0';
        int i = -1;
        while (++i < text.Length)
        {
            char c = text[i];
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
            else if (c is '(' or '[')
            {
                depth++;
            }
            else if (c is ')' or ']')
            {
                depth = Math.Max(0, depth - 1);
            }
            else if (c == separator && depth == 0)
            {
                parts.Add(text[start..i]);
                start = i + 1;
            }
        }

        parts.Add(text[start..]);
        return parts;
    }

    private static CssSelector? Parse(string text)
    {
        if (text.Length == 0)
        {
            return null;
        }

        var reader = new SelectorReader(text);
        var compounds = new List<CssCompound>();
        var combinators = new List<CssCombinator>();
        while (true)
        {
            CssCompound? compound = reader.ReadCompound();
            if (compound is null || compound.IsEmpty)
            {
                return null;
            }

            compounds.Add(compound);
            bool sawSpace = reader.SkipWhitespace();
            if (reader.AtEnd)
            {
                break;
            }

            char c = reader.Peek;
            CssCombinator combinator;
            if (c is '>' or '+' or '~')
            {
                reader.Advance();
                reader.SkipWhitespace();
                combinator = c switch
                {
                    '>' => CssCombinator.Child,
                    '+' => CssCombinator.Adjacent,
                    _ => CssCombinator.Sibling,
                };
            }
            else if (sawSpace)
            {
                combinator = CssCombinator.Descendant;
            }
            else
            {
                return null;
            }

            combinators.Add(combinator);
            if (compounds.Count >= MaxCompounds)
            {
                return null;
            }
        }

        compounds.Reverse();
        combinators.Reverse();
        return new CssSelector(compounds, combinators);
    }

    /// <summary>A cursor over one selector's text.</summary>
    private sealed class SelectorReader(string text)
    {
        private int _position;

        public bool AtEnd => _position >= text.Length;

        public char Peek => text[_position];

        public void Advance() => _position++;

        public bool SkipWhitespace()
        {
            int start = _position;
            while (!AtEnd && char.IsWhiteSpace(Peek))
            {
                _position++;
            }

            return _position > start;
        }

        public CssCompound? ReadCompound()
        {
            var compound = new CssCompound();
            if (!AtEnd && Peek == '*')
            {
                compound.Universal = true;
                _position++;
            }
            else if (!AtEnd && IsIdentStart(Peek))
            {
                compound.Tag = ReadIdentifier().ToLowerInvariant();
            }

            while (!AtEnd && Peek is '.' or '#' or '[' or ':')
            {
                bool ok = Peek switch
                {
                    '.' => ReadClass(compound),
                    '#' => ReadId(compound),
                    '[' => ReadAttribute(compound),
                    _ => ReadPseudo(compound),
                };

                if (!ok)
                {
                    return null;
                }
            }

            return compound;
        }

        private bool ReadClass(CssCompound compound)
        {
            _position++;
            string name = ReadIdentifier();
            compound.Classes.Add(name);
            return name.Length > 0;
        }

        private bool ReadId(CssCompound compound)
        {
            _position++;
            string name = ReadIdentifier();
            compound.Ids.Add(name);
            return name.Length > 0;
        }

        private bool ReadPseudo(CssCompound compound)
        {
            _position++;
            if (!AtEnd && Peek == ':')
            {
                return false; // Pseudo-elements are not supported.
            }

            string name = ReadIdentifier().ToLowerInvariant();
            switch (name)
            {
                case "first-child":
                    compound.FirstChild = true;
                    break;
                case "last-child":
                    compound.LastChild = true;
                    break;
                case "only-child":
                    compound.OnlyChild = true;
                    break;
                case "root":
                    compound.Root = true;
                    break;
                case "link" or "any-link":
                    compound.Link = true;
                    break;
                case "empty":
                    compound.Empty = true;
                    break;
                default:
                    return false;
            }

            compound.PseudoCount++;
            return true;
        }

        private bool ReadAttribute(CssCompound compound)
        {
            int close = FindAttributeClose();
            if (close < 0)
            {
                return false;
            }

            string inner = text[(_position + 1)..close].Trim();
            _position = close + 1;
            int operatorIndex = inner.IndexOfAny(['=', '~', '|', '^', '$', '*']);
            if (operatorIndex < 0)
            {
                compound.Attributes.Add(new CssAttributeSelector(inner.ToLowerInvariant(), CssAttributeOperator.Exists, string.Empty, IgnoreCase: false));
                return inner.Length > 0;
            }

            string name = inner[..operatorIndex].Trim().ToLowerInvariant();
            CssAttributeOperator op;
            int valueStart;
            if (inner[operatorIndex] == '=')
            {
                op = CssAttributeOperator.Equals;
                valueStart = operatorIndex + 1;
            }
            else if (operatorIndex + 1 < inner.Length && inner[operatorIndex + 1] == '=')
            {
                op = inner[operatorIndex] switch
                {
                    '~' => CssAttributeOperator.Includes,
                    '|' => CssAttributeOperator.DashMatch,
                    '^' => CssAttributeOperator.Prefix,
                    '$' => CssAttributeOperator.Suffix,
                    _ => CssAttributeOperator.Substring,
                };
                valueStart = operatorIndex + 2;
            }
            else
            {
                return false;
            }

            string value = inner[valueStart..].Trim();
            bool ignoreCase = false;
            if (value.EndsWith(" i", StringComparison.OrdinalIgnoreCase))
            {
                ignoreCase = true;
                value = value[..^2].TrimEnd();
            }

            if (value.Length >= 2 && (value[0] is '"' or '\'') && value[^1] == value[0])
            {
                value = UnescapeQuotedValue(value[1..^1]);
            }

            compound.Attributes.Add(new CssAttributeSelector(name, op, value, ignoreCase));
            return name.Length > 0;
        }

        private static string UnescapeQuotedValue(string raw)
        {
            if (!raw.Contains('\\'))
            {
                return raw;
            }

            var sb = new System.Text.StringBuilder(raw.Length);
            int i = 0;
            while (i < raw.Length)
            {
                if (raw[i] == '\\' && i + 1 < raw.Length)
                {
                    sb.Append(raw[i + 1]);
                    i += 2;
                }
                else
                {
                    sb.Append(raw[i]);
                    i++;
                }
            }

            return sb.ToString();
        }

        private int FindAttributeClose()
        {
            char quote = '\0';
            int i = _position + 1;
            while (i < text.Length)
            {
                char c = text[i];
                if (quote != '\0')
                {
                    if (c == '\\')
                    {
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
                else if (c == ']')
                {
                    return i;
                }

                i++;
            }

            return -1;
        }

        private string ReadIdentifier()
        {
            var builder = new StringBuilder();
            while (!AtEnd)
            {
                char c = Peek;
                if (c == '\\' && _position + 1 < text.Length)
                {
                    builder.Append(text[_position + 1]);
                    _position += 2;
                }
                else if (IsIdentChar(c))
                {
                    builder.Append(c);
                    _position++;
                }
                else
                {
                    break;
                }
            }

            return builder.ToString();
        }

        private static bool IsIdentStart(char c) => char.IsAsciiLetter(c) || c == '_' || c == '-' || c == '\\' || c > 0x7F;

        private static bool IsIdentChar(char c) => char.IsAsciiLetterOrDigit(c) || c == '_' || c == '-' || c > 0x7F;
    }
}
