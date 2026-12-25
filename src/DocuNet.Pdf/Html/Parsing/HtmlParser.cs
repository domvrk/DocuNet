using System.Globalization;
using System.Text;

namespace DocuNet.Pdf.Html;

/// <summary>
/// A lenient, iterative HTML parser producing an <see cref="HtmlDocument"/>. It follows the main HTML tree-building
/// rules that matter for rendering (implicit <c>html</c>/<c>head</c>/<c>body</c>, void and raw-text elements, implicit
/// end tags of <c>p</c>, <c>li</c>, <c>dt</c>/<c>dd</c> and table parts, entity decoding) and never throws on malformed
/// markup; it only throws <see cref="HtmlToPdfException"/> when a resource limit is exceeded.
/// </summary>
internal sealed class HtmlParser
{
    private const string Html = "html";
    private const string Head = "head";
    private const string Body = "body";
    private const string Table = "table";
    private const string Title = "title";
    private const string Style = "style";
    private const string Template = "template";

    private static readonly HashSet<string> VoidElements = new(StringComparer.Ordinal)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr", "keygen", "basefont", "bgsound", "frame",
    };

    /// <summary>Elements whose content is raw text (no tags inside); the bool says whether entities are decoded (RCDATA).</summary>
    private static readonly Dictionary<string, bool> RawTextElements = new(StringComparer.Ordinal)
    {
        ["script"] = false, [Style] = false, ["xmp"] = false, ["iframe"] = false, ["noembed"] = false, ["noframes"] = false,
        ["noscript"] = false, [Title] = true, ["textarea"] = true,
    };

    /// <summary>Elements allowed in <c>head</c>; any other start tag opens the body.</summary>
    private static readonly HashSet<string> HeadElements = new(StringComparer.Ordinal)
    {
        Title, Style, "meta", "link", "base", "script", "noscript", Template, "basefont", "bgsound",
    };

    /// <summary>Start tags that close an open <c>p</c> element.</summary>
    private static readonly HashSet<string> ClosesParagraph = new(StringComparer.Ordinal)
    {
        "address", "article", "aside", "blockquote", "center", "details", "dialog", "dir", "div", "dl", "fieldset", "figcaption", "figure",
        "footer", "form", "h1", "h2", "h3", "h4", "h5", "h6", "header", "hgroup", "hr", "main", "menu", "nav", "ol", "p", "pre", "section",
        Table, "ul", "li", "dd", "dt", "listing", "summary", "search",
    };

    /// <summary>Elements that stop the search for a <c>p</c> to close (the "button scope" boundaries).</summary>
    private static readonly HashSet<string> ParagraphScope = new(StringComparer.Ordinal)
    {
        Html, Body, Table, "td", "th", "caption", "button", "marquee", "object", "applet", Template,
    };

    /// <summary>The HTML "special" elements: they stop the search for an <c>li</c>/<c>dd</c>/<c>dt</c> to close.</summary>
    private static readonly HashSet<string> Special = new(StringComparer.Ordinal)
    {
        "applet", "area", "article", "aside", "base", "blockquote", Body, "br", "button", "caption", "center", "col", "colgroup", "dd",
        "details", "dir", "dl", "dt", "embed", "fieldset", "figcaption", "figure", "footer", "form", "h1", "h2", "h3", "h4", "h5", "h6",
        Head, "header", "hgroup", "hr", Html, "iframe", "img", "input", "li", "link", "listing", "main", "marquee", "menu", "meta", "nav",
        "noembed", "noframes", "noscript", "object", "ol", "param", "pre", "script", "section", "select", Style, "summary", Table,
        "tbody", "td", Template, "textarea", "tfoot", "th", "thead", Title, "tr", "ul", "xmp",
    };

    private static readonly HashSet<string> Headings = new(StringComparer.Ordinal) { "h1", "h2", "h3", "h4", "h5", "h6" };

    /// <summary>The elements whose end tags only look for a start tag in the innermost open table.</summary>
    private static readonly HashSet<string> TableParts = new(StringComparer.Ordinal)
    {
        "thead", "tbody", "tfoot", "tr", "td", "th", "caption", "colgroup",
    };

    private static readonly HashSet<string> RowGroups = new(StringComparer.Ordinal) { "thead", "tbody", "tfoot" };

    private readonly string _html;
    private readonly int _maxDepth;
    private readonly int _maxNodes;
    private readonly CancellationToken _cancellationToken;
    private readonly List<HtmlElement> _stack = [];
    private readonly StringBuilder _text = new();
    private readonly List<string> _styles = [];
    private readonly HtmlElement _root = new(Html);
    private HtmlElement? _head;
    private HtmlElement? _body;
    private string? _title;
    private int _position;
    private int _nodeCount = 1;
    private bool _skipLeadingNewline;

    /// <summary>The number of <c>template</c> elements on the stack of open elements.</summary>
    private int _openTemplates;

    private HtmlParser(string html, int maxDepth, int maxNodes, CancellationToken cancellationToken)
    {
        _html = html;
        _maxDepth = maxDepth;
        _maxNodes = maxNodes;
        _cancellationToken = cancellationToken;
        _stack.Add(_root);
    }

    /// <summary>
    /// Inside a <c>template</c>: its content is inert, so start tags, text and end tags never move the insertion point
    /// out of it (to the head or body) until its own end tag.
    /// </summary>
    private bool InTemplate => _openTemplates > 0;

    private HtmlElement Current => _stack[^1];

    /// <summary>Parses <paramref name="html"/>.</summary>
    /// <exception cref="HtmlToPdfException">The nesting depth or node count exceeds the limits.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static HtmlDocument Parse(string html, int maxDepth, int maxNodes, CancellationToken cancellationToken = default)
    {
        var parser = new HtmlParser(html, maxDepth, maxNodes, cancellationToken);
        parser.Run();
        return new HtmlDocument(parser._root, parser._title, parser._styles);
    }

    private void Run()
    {
        while (_position < _html.Length)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            int lt = _html.IndexOf('<', _position);
            if (lt < 0)
            {
                _text.Append(_html, _position, _html.Length - _position);
                _position = _html.Length;
                break;
            }

            _text.Append(_html, _position, lt - _position);
            _position = lt;
            if (!TryParseMarkup())
            {
                _text.Append('<');
                _position++;
            }
        }

        FlushText();
        EnsureBody();
    }

    /// <summary>Parses the markup at <see cref="_position"/> (a <c>&lt;</c>); returns false if it is just a literal <c>&lt;</c>.</summary>
    private bool TryParseMarkup()
    {
        int next = _position + 1;
        if (next >= _html.Length)
        {
            return false;
        }

        char c = _html[next];
        if (c == '!')
        {
            FlushText();
            SkipCommentOrDeclaration();
            return true;
        }

        if (c == '?')
        {
            FlushText();
            SkipPast(">");
            return true;
        }

        if (c == '/' && next + 1 < _html.Length && char.IsAsciiLetter(_html[next + 1]))
        {
            FlushText();
            _position = next + 1;
            string name = ReadTagName();
            SkipPast(">");
            HandleEndTag(name);
            return true;
        }

        if (c == '/' && next + 1 < _html.Length && _html[next + 1] == '>')
        {
            _position = next + 2; // "</>" is ignored.
            return true;
        }

        if (!char.IsAsciiLetter(c))
        {
            return false;
        }

        FlushText();
        _position = next;
        string tagName = ReadTagName();
        var element = new HtmlElement(tagName);
        bool selfClosing = ReadAttributes(element);
        HandleStartTag(element, selfClosing);
        return true;
    }

    private void SkipCommentOrDeclaration()
    {
        if (string.CompareOrdinal(_html, _position, "<!--", 0, 4) == 0)
        {
            int contentStart = _position + 4;

            // "<!-->" and "<!--->" are complete (empty) comments.
            if (string.CompareOrdinal(_html, contentStart, ">", 0, 1) == 0)
            {
                _position = contentStart + 1;
                return;
            }

            if (string.CompareOrdinal(_html, contentStart, "->", 0, 2) == 0)
            {
                _position = contentStart + 2;
                return;
            }

            int end = _html.IndexOf("-->", contentStart, StringComparison.Ordinal);
            _position = end < 0 ? _html.Length : end + 3;
            return;
        }

        SkipPast(">");
    }

    private void SkipPast(string terminator)
    {
        int end = _html.IndexOf(terminator, _position, StringComparison.Ordinal);
        _position = end < 0 ? _html.Length : end + terminator.Length;
    }

    private string ReadTagName()
    {
        int start = _position;
        while (_position < _html.Length && !IsTagNameEnd(_html[_position]))
        {
            _position++;
        }

        return _html[start.._position].ToLowerInvariant();
    }

    private static bool IsTagNameEnd(char c) => char.IsWhiteSpace(c) || c == '/' || c == '>';

    /// <summary>Reads attributes up to and including the closing <c>&gt;</c>; returns whether the tag ended with <c>/&gt;</c>.</summary>
    private bool ReadAttributes(HtmlElement element)
    {
        while (_position < _html.Length)
        {
            SkipWhitespace();
            if (_position >= _html.Length)
            {
                break;
            }

            char c = _html[_position];
            if (c == '>')
            {
                _position++;
                return false;
            }

            if (c == '/')
            {
                _position++;
                if (_position < _html.Length && _html[_position] == '>')
                {
                    _position++;
                    return true;
                }

                continue;
            }

            ReadAttribute(element);
        }

        return false;
    }

    private void ReadAttribute(HtmlElement element)
    {
        int nameStart = _position;
        _position++; // The first character is part of the name even if it is '='.
        while (_position < _html.Length && !IsAttributeNameEnd(_html[_position]))
        {
            _position++;
        }

        string name = _html[nameStart.._position].ToLowerInvariant();
        ChargeNode(); // Attributes count against MaxDomNodes, so one tag cannot carry an unbounded number of them.
        SkipWhitespace();
        string value = string.Empty;
        if (_position < _html.Length && _html[_position] == '=')
        {
            _position++;
            SkipWhitespace();
            value = HtmlEntities.Decode(ReadAttributeValue(), inAttribute: true);
        }

        element.SetAttributeIfAbsent(name, value);
    }

    private static bool IsAttributeNameEnd(char c) => char.IsWhiteSpace(c) || c == '/' || c == '>' || c == '=';

    private string ReadAttributeValue()
    {
        if (_position >= _html.Length)
        {
            return string.Empty;
        }

        char quote = _html[_position];
        if (quote is '"' or '\'')
        {
            int end = _html.IndexOf(quote, _position + 1);
            if (end < 0)
            {
                end = _html.Length;
            }

            string quoted = _html[(_position + 1)..end];
            _position = Math.Min(end + 1, _html.Length);
            return quoted;
        }

        int start = _position;
        while (_position < _html.Length && !char.IsWhiteSpace(_html[_position]) && _html[_position] != '>')
        {
            _position++;
        }

        return _html[start.._position];
    }

    private void SkipWhitespace()
    {
        while (_position < _html.Length && char.IsWhiteSpace(_html[_position]))
        {
            _position++;
        }
    }

    private void HandleStartTag(HtmlElement element, bool selfClosing)
    {
        string name = element.Name;
        if (InTemplate && name is Html or Head or Body)
        {
            return; // Ignored inside template content.
        }

        switch (name)
        {
            case Html:
                MergeAttributes(_root, element);
                return;
            case Head:
                if (_head is null && _body is null)
                {
                    _head = element;
                    InsertAndPush(element);
                }

                return;
            case Body:
                if (_body is null)
                {
                    PopTo(_root);
                    _body = element;
                    InsertAndPush(element);
                }
                else
                {
                    MergeAttributes(_body, element);
                }

                return;
        }

        if (InTemplate)
        {
            CloseImplicitly(name);
        }
        else if (_body is null && HeadElements.Contains(name))
        {
            EnsureHead();
        }
        else
        {
            EnsureBody();
            CloseImplicitly(name);
        }

        if (string.Equals(name, "br", StringComparison.Ordinal) || VoidElements.Contains(name))
        {
            Insert(element);
            return;
        }

        if (RawTextElements.TryGetValue(name, out bool decode))
        {
            Insert(element);
            if (!selfClosing)
            {
                ReadRawText(element, decode);
            }

            return;
        }

        if (selfClosing)
        {
            // Lenient: "<div/>" is treated as an empty element, as XHTML authors expect.
            Insert(element);
            return;
        }

        InsertAndPush(element);
        if (name is "pre" or "listing")
        {
            _skipLeadingNewline = true;
        }
    }

    private void HandleEndTag(string name)
    {
        switch (name)
        {
            case Html or Body:
                return;
            case Head:
                if (!InTemplate && _head is not null && _stack.Contains(_head))
                {
                    PopTo(_root);
                }

                return;
            case "br":
                if (!InTemplate)
                {
                    EnsureBody();
                }

                Insert(new HtmlElement("br"));
                return;
        }

        bool tablePart = TableParts.Contains(name);
        for (int i = _stack.Count - 1; i > 0; i--)
        {
            HtmlElement open = _stack[i];
            if (string.Equals(open.Name, name, StringComparison.Ordinal))
            {
                TruncateStack(i);
                return;
            }

            if (tablePart && open.Name == Table)
            {
                return; // "In table scope": a stray </tbody> in a nested table must not close the row group around it.
            }

            if (open == _body || open == _head || open.Name == Template)
            {
                return; // An end tag never closes elements outside the current template.
            }
        }
    }

    /// <summary>Applies the implicit end tags a start tag <paramref name="name"/> causes.</summary>
    private void CloseImplicitly(string name)
    {
        if (ClosesParagraph.Contains(name))
        {
            CloseInScope("p", ParagraphScope);
        }

        switch (name)
        {
            case "li":
                CloseListItem("li", null);
                break;
            case "dd" or "dt":
                CloseListItem("dd", "dt");
                break;
            case "tr":
                CloseBefore(n => n is "tr" or "caption" or "colgroup", n => n == Table || RowGroups.Contains(n));
                if (Current.Name == Table)
                {
                    // As in HTML5 tree construction, a row directly inside a table gets an implied row group, so that
                    // selectors such as "table > tbody > tr" match markup that omits the <tbody> tag.
                    InsertAndPush(new HtmlElement("tbody"));
                }

                break;
            case "td" or "th":
                CloseBefore(n => n is "td" or "th", n => n is Table or "tr");
                break;
            case "thead" or "tbody" or "tfoot":
                CloseBefore(n => n is "caption" or "colgroup" || RowGroups.Contains(n), n => n == Table);
                break;
            case "option":
                CloseCurrentIf("option");
                break;
            case "optgroup":
                CloseCurrentIf("option");
                CloseCurrentIf("optgroup");
                break;
            default:
                if (Headings.Contains(name) && Headings.Contains(Current.Name))
                {
                    TruncateStack(_stack.Count - 1);
                }

                break;
        }
    }

    private void CloseInScope(string target, HashSet<string> scope)
    {
        for (int i = _stack.Count - 1; i > 0; i--)
        {
            string open = _stack[i].Name;
            if (string.Equals(open, target, StringComparison.Ordinal))
            {
                TruncateStack(i);
                return;
            }

            if (scope.Contains(open))
            {
                return;
            }
        }
    }

    private void CloseListItem(string first, string? second)
    {
        for (int i = _stack.Count - 1; i > 0; i--)
        {
            string open = _stack[i].Name;
            if (open == first || open == second)
            {
                TruncateStack(i);
                return;
            }

            if (Special.Contains(open) && open is not ("address" or "div" or "p"))
            {
                return;
            }
        }
    }

    private void CloseBefore(Func<string, bool> target, Func<string, bool> boundary)
    {
        for (int i = _stack.Count - 1; i > 0; i--)
        {
            string open = _stack[i].Name;
            if (target(open))
            {
                TruncateStack(i);
                return;
            }

            if (boundary(open) || _stack[i] == _body || open == Template)
            {
                return;
            }
        }
    }

    private void CloseCurrentIf(string name)
    {
        if (_stack.Count > 1 && string.Equals(Current.Name, name, StringComparison.Ordinal))
        {
            TruncateStack(_stack.Count - 1);
        }
    }

    private void ReadRawText(HtmlElement element, bool decode)
    {
        int end = FindRawTextEnd(element.Name);
        string raw = _html[_position..end];
        _position = end;
        if (_position < _html.Length)
        {
            SkipPast(">");
        }

        if (element.Name == "textarea")
        {
            raw = StripLeadingNewline(raw);
        }

        string text = decode ? HtmlEntities.Decode(raw, inAttribute: false) : raw;
        if (text.Length > 0)
        {
            AddNode(element, new HtmlTextNode(text));
        }

        if (InTemplate)
        {
            return; // Inert: template content defines no style sheets and no title.
        }

        if (element.Name == Style)
        {
            _styles.Add(text);
        }
        else if (element.Name == Title && _title is null)
        {
            _title = text;
        }
    }

    private int FindRawTextEnd(string name)
    {
        int search = _position;
        while (true)
        {
            int candidate = _html.IndexOf("</", search, StringComparison.Ordinal);
            if (candidate < 0)
            {
                return _html.Length;
            }

            int after = candidate + 2 + name.Length;
            if (string.Compare(_html, candidate + 2, name, 0, name.Length, StringComparison.OrdinalIgnoreCase) == 0
                && (after >= _html.Length || IsTagNameEnd(_html[after])))
            {
                return candidate;
            }

            search = candidate + 2;
        }
    }

    private void FlushText()
    {
        bool skipLeadingNewline = _skipLeadingNewline;
        _skipLeadingNewline = false;
        if (_text.Length == 0)
        {
            return;
        }

        string raw = _text.ToString();
        _text.Clear();
        if (skipLeadingNewline)
        {
            raw = StripLeadingNewline(raw);
        }

        string text = HtmlEntities.Decode(raw, inAttribute: false);
        if (text.Length == 0)
        {
            return;
        }

        if (!InTemplate && (_body is null || Current == _head || Current == _root))
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return; // Inter-element whitespace outside the body is dropped.
            }

            EnsureBody();
        }

        AddNode(Current, new HtmlTextNode(text));
    }

    private static string StripLeadingNewline(string raw)
    {
        if (raw.StartsWith("\r\n", StringComparison.Ordinal))
        {
            return raw[2..];
        }

        if (raw.StartsWith('\n') || raw.StartsWith('\r'))
        {
            return raw[1..];
        }

        return raw;
    }

    private void EnsureHead()
    {
        if (_head is null)
        {
            _head = new HtmlElement(Head);
            AddNode(_root, _head);
        }

        if (Current == _root)
        {
            _stack.Add(_head);
        }
    }

    private void EnsureBody()
    {
        if (_body is not null)
        {
            if (Current == _root || Current == _head)
            {
                PopTo(_root);
                _stack.Add(_body);
            }

            return;
        }

        PopTo(_root);
        _body = new HtmlElement(Body);
        InsertAndPush(_body);
    }

    private void PopTo(HtmlElement element)
    {
        int index = _stack.LastIndexOf(element);
        if (index >= 0)
        {
            TruncateStack(index + 1);
        }
    }

    /// <summary>Pops the open elements from index <paramref name="count"/> on, keeping the open template count.</summary>
    private void TruncateStack(int count)
    {
        for (int i = count; i < _stack.Count; i++)
        {
            if (_stack[i].Name == Template)
            {
                _openTemplates--;
            }
        }

        _stack.RemoveRange(count, _stack.Count - count);
    }

    /// <summary>Inserts an element as a child of the current node (void, raw-text and self-closing elements stay leaves).</summary>
    private void Insert(HtmlElement element)
    {
        // The element's depth is the stack size: the implicit html root does not count, so body is depth 1.
        if (_stack.Count > _maxDepth)
        {
            throw new HtmlToPdfException(string.Create(
                CultureInfo.InvariantCulture, $"The HTML nests elements deeper than the limit of {_maxDepth} (HtmlToPdfOptions.MaxDomDepth)."));
        }

        AddNode(Current, element);
    }

    private void InsertAndPush(HtmlElement element)
    {
        Insert(element);
        _stack.Add(element);
        if (element.Name == Template)
        {
            _openTemplates++;
        }
    }

    private void AddNode(HtmlElement parent, HtmlNode node)
    {
        ChargeNode();
        parent.AppendChild(node);
    }

    private void ChargeNode()
    {
        if (++_nodeCount > _maxNodes)
        {
            throw new HtmlToPdfException(string.Create(
                CultureInfo.InvariantCulture, $"The HTML has more nodes than the limit of {_maxNodes} (HtmlToPdfOptions.MaxDomNodes)."));
        }
    }

    private static void MergeAttributes(HtmlElement target, HtmlElement source)
    {
        foreach (KeyValuePair<string, string> attribute in source.Attributes)
        {
            target.SetAttributeIfAbsent(attribute.Key, attribute.Value);
        }
    }
}
