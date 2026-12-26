using System.Runtime.InteropServices;

namespace DocuNet.Pdf.Html;

/// <summary>
/// Finds the rules of one style sheet that match the elements of one conversion. Rules that depend only on an element's
/// ancestors (<see cref="CssRuleList.ByAncestors"/>), if there are many, are matched without repeating what cannot turn out
/// differently:
/// <list type="bullet">
/// <item>Siblings have the same ancestors, so these rules are matched once per parent.</item>
/// <item>A rule such as <c>.wide td</c> cannot match when no ancestor has the class <c>wide</c>, so nothing is walked.</item>
/// </list>
/// The CSS work charged is what matching every rule on its own takes.
/// </summary>
internal sealed class RuleMatcher(CssStyleSheet sheet)
{
    /// <summary>With fewer rules that depend on ancestors, keeping track of the ancestors costs more than it saves.</summary>
    private const int MinAncestorRules = 32;

    /// <summary>The most matching rules remembered per parent and rule list, to bound the memory of hostile style sheets.</summary>
    private const int MaxRemembered = 64;

    private readonly bool _tracksAncestors = sheet.AncestorRuleCount >= MinAncestorRules;

    /// <summary>The ancestors of the element being matched, from the root down.</summary>
    private readonly List<Ancestor> _path = [];

    /// <summary>The numbers (see <see cref="CssStyleSheet.AncestorNames"/>) of the names on the path, from the root down.</summary>
    private readonly List<int> _names = [];

    /// <summary>For the number of each name: how many ancestors have it, and the CSS work of testing one class on each of them.</summary>
    private readonly (int Ancestors, long ClassWork)[] _tallies = new (int, long)[sheet.AncestorNames.Count + 1];

    /// <summary>
    /// Adds the rules matching <paramref name="element"/> to <paramref name="matches"/>, charging the work (index
    /// lookups and selector-matching steps) to <paramref name="budget"/> as it is done.
    /// </summary>
    /// <exception cref="HtmlToPdfException">The CSS work exceeds <see cref="HtmlToPdfOptions.MaxCssWork"/>.</exception>
    public void CollectMatches(HtmlElement element, List<CssRule> matches, HtmlConversionBudget budget)
    {
        if (_tracksAncestors)
        {
            MoveTo(element.Parent);
        }

        if (element.Id is { } id)
        {
            AddMatching(sheet.RulesForId(id), element, 1, matches, budget);
        }

        foreach (string name in element.Classes)
        {
            budget.ChargeCss(1);
            AddMatching(sheet.RulesForClass(name), element, 1 + CssCompound.ClassTestWork(element), matches, budget);
        }

        AddMatching(sheet.RulesForTag(element.Name), element, 1, matches, budget);
        AddMatching(sheet.Universal, element, 1, matches, budget);
    }

    /// <summary>
    /// Adds the matching rules of <paramref name="list"/>, whose subjects have a name of <paramref name="element"/>. If the
    /// subject is nothing but that name, testing it takes <paramref name="subjectWork"/>.
    /// </summary>
    private void AddMatching(CssRuleList? list, HtmlElement element, int subjectWork, List<CssRule> matches, HtmlConversionBudget budget)
    {
        if (list is null)
        {
            return;
        }

        if (_tracksAncestors && list.ByAncestors.Count > 0)
        {
            AddMatchingByAncestors(list, element, subjectWork, matches, budget);
        }
        else
        {
            foreach (AncestorRule rule in list.ByAncestors)
            {
                if (rule.Rule.Selector.Matches(element, budget))
                {
                    matches.Add(rule.Rule);
                }
            }
        }

        foreach (CssRule rule in list.Others)
        {
            if (rule.Selector.Matches(element, budget))
            {
                matches.Add(rule);
            }
        }
    }

    private void AddMatchingByAncestors(CssRuleList list, HtmlElement element, int subjectWork, List<CssRule> matches, HtmlConversionBudget budget)
    {
        Ancestor? parent = _path.Count == 0 ? null : _path[^1];
        long allSubjects = (long)list.ByAncestors.Count * subjectWork;
        if (parent?.Known is { } known && known.TryGetValue(list, out (CssRule[] Matches, long Work) result))
        {
            budget.ChargeCss(allSubjects + result.Work);
            matches.AddRange(result.Matches);
            return;
        }

        long workBefore = budget.CssWork;
        int first = matches.Count;
        foreach (AncestorRule rule in list.ByAncestors)
        {
            if (IsMissing(rule, out long walkWork))
            {
                budget.ChargeCss(subjectWork + walkWork);
            }
            else if (rule.Rule.Selector.Matches(element, budget))
            {
                matches.Add(rule.Rule);
            }
        }

        if (parent is not null && element.NextElementSibling is not null && matches.Count - first <= MaxRemembered)
        {
            parent.Known ??= [];
            parent.Known.Add(list, ([.. CollectionsMarshal.AsSpan(matches)[first..]], budget.CssWork - workBefore - allSubjects));
        }
    }

    /// <summary>
    /// Whether no ancestor has a name that the rule needs one to have. The walk up from the element would then fail at
    /// every ancestor, with <paramref name="walkWork"/> as its CSS work: one step for each, and the test of the class for
    /// those that pass the tests of the tag and the id, which come first.
    /// </summary>
    private bool IsMissing(AncestorRule rule, out long walkWork)
    {
        walkWork = _tallies[CssStyleSheet.AnyName].Ancestors;
        if (_tallies[rule.Tag].Ancestors == 0 || _tallies[rule.Id].Ancestors == 0)
        {
            return true;
        }

        walkWork += _tallies[rule.Tag].ClassWork;
        return _tallies[rule.Class].Ancestors == 0;
    }

    /// <summary>Makes <paramref name="parent"/> the end of the path.</summary>
    private void MoveTo(HtmlElement? parent)
    {
        while (_path.Count > 0 && !ReferenceEquals(_path[^1].Element, parent) && !ReferenceEquals(_path[^1].Element, parent?.Parent))
        {
            RemoveLast();
        }

        if (parent is null || (_path.Count > 0 && ReferenceEquals(_path[^1].Element, parent)))
        {
            return;
        }

        if (_path.Count == 0)
        {
            var above = new Stack<HtmlElement>();
            for (HtmlElement? element = parent.Parent; element is not null; element = element.Parent)
            {
                above.Push(element);
            }

            foreach (HtmlElement element in above)
            {
                Add(element);
            }
        }

        Add(parent);
    }

    private void Add(HtmlElement element)
    {
        _path.Add(new Ancestor(element, _names.Count));
        _names.Add(CssStyleSheet.AnyName);
        AddName(CssNameKind.Tag, element.Name);
        if (element.Id is { } id)
        {
            AddName(CssNameKind.Id, id);
        }

        foreach (string name in element.Classes)
        {
            AddName(CssNameKind.Class, name);
        }

        Tally(_path[^1], 1);
    }

    private void AddName(CssNameKind kind, string name)
    {
        if (sheet.AncestorNames.TryGetValue((kind, name), out int number))
        {
            _names.Add(number);
        }
    }

    private void RemoveLast()
    {
        Ancestor last = _path[^1];
        Tally(last, -1);
        _names.RemoveRange(last.FirstName, _names.Count - last.FirstName);
        _path.RemoveAt(_path.Count - 1);
    }

    /// <summary>Counts the last element of the path in (<paramref name="sign"/> 1) or out (-1).</summary>
    private void Tally(Ancestor last, int sign)
    {
        foreach (int number in CollectionsMarshal.AsSpan(_names)[last.FirstName..])
        {
            _tallies[number].Ancestors += sign;
            _tallies[number].ClassWork += sign * CssCompound.ClassTestWork(last.Element);
        }
    }

    /// <summary>An element of the path; its names are those from <paramref name="firstName"/> on.</summary>
    private sealed class Ancestor(HtmlElement element, int firstName)
    {
        public HtmlElement Element { get; } = element;

        public int FirstName { get; } = firstName;

        /// <summary>For the rule lists matched on a child: the matching rules, and the CSS work besides testing the subject.</summary>
        public Dictionary<CssRuleList, (CssRule[] Matches, long Work)>? Known { get; set; }
    }
}
