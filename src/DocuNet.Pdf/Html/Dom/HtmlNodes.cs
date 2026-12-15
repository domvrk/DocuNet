namespace DocuNet.Pdf.Html;

/// <summary>A node of the parsed HTML tree.</summary>
internal abstract class HtmlNode
{
    /// <summary>The parent element; null for the root.</summary>
    public HtmlElement? Parent { get; set; }
}

/// <summary>A run of character data (entities already decoded).</summary>
internal sealed class HtmlTextNode(string text) : HtmlNode
{
    public string Text { get; } = text;
}

/// <summary>An element with a lower-case name, attributes in source order and child nodes.</summary>
internal sealed class HtmlElement(string name) : HtmlNode
{
    private static readonly string[] NoClasses = [];

    /// <summary>Above this many attributes, lookups go through <see cref="_index"/> instead of a linear scan.</summary>
    private const int IndexThreshold = 8;

    private List<KeyValuePair<string, string>>? _attributes;

    /// <summary>Attribute name to position in <see cref="_attributes"/>; built once an element has many attributes.</summary>
    private Dictionary<string, int>? _index;
    private string[]? _classes;

    /// <summary>The lower-case tag name.</summary>
    public string Name { get; } = name;

    public List<HtmlNode> Children { get; } = [];

    public HtmlElement? PreviousElementSibling { get; private set; }

    public HtmlElement? NextElementSibling { get; private set; }

    public HtmlElement? LastElementChild { get; private set; }

    public IReadOnlyList<KeyValuePair<string, string>> Attributes =>
        _attributes is null ? [] : _attributes;

    public string? Id => GetAttribute("id");

    /// <summary>The distinct class names of the <c>class</c> attribute.</summary>
    public string[] Classes => _classes ??= ParseClasses(GetAttribute("class"));

    public string? GetAttribute(string attributeName)
    {
        if (_attributes is null)
        {
            return null;
        }

        if (_index is not null)
        {
            return _index.TryGetValue(attributeName, out int position) ? _attributes[position].Value : null;
        }

        foreach (KeyValuePair<string, string> attribute in _attributes)
        {
            if (string.Equals(attribute.Key, attributeName, StringComparison.Ordinal))
            {
                return attribute.Value;
            }
        }

        return null;
    }

    /// <summary>Adds an attribute unless one of that name exists (the first occurrence wins, as in HTML).</summary>
    public void SetAttributeIfAbsent(string attributeName, string value)
    {
        _attributes ??= [];
        if (_index is not null)
        {
            if (!_index.TryAdd(attributeName, _attributes.Count))
            {
                return;
            }
        }
        else
        {
            if (GetAttribute(attributeName) is not null)
            {
                return;
            }

            if (_attributes.Count >= IndexThreshold)
            {
                _index = new Dictionary<string, int>(StringComparer.Ordinal);
                for (int i = 0; i < _attributes.Count; i++)
                {
                    _index.Add(_attributes[i].Key, i);
                }

                _index.Add(attributeName, _attributes.Count);
            }
        }

        _attributes.Add(new(attributeName, value));
        _classes = null;
    }

    public void AppendChild(HtmlNode child)
    {
        child.Parent = this;
        Children.Add(child);
        if (child is HtmlElement element)
        {
            element.PreviousElementSibling = LastElementChild;
            if (LastElementChild is not null)
            {
                LastElementChild.NextElementSibling = element;
            }

            LastElementChild = element;
        }
    }

    private static string[] ParseClasses(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return NoClasses;
        }

        string[] parts = value.Split([' ', '\t', '\n', '\r', '\f'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 1 ? parts : [.. parts.Distinct(StringComparer.Ordinal)];
    }
}

/// <summary>The result of parsing: the <c>html</c> root element, the title and the style sheets in document order.</summary>
internal sealed class HtmlDocument(HtmlElement root, string? title, IReadOnlyList<string> styleSheets)
{
    public HtmlElement Root { get; } = root;

    public string? Title { get; } = title;

    public IReadOnlyList<string> StyleSheets { get; } = styleSheets;
}
