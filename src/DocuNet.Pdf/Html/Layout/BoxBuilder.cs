using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using DocuNet.Core.Imaging;

namespace DocuNet.Pdf.Html;

/// <summary>
/// Builds the layout tree from the parsed document: computes styles, drops <c>display: none</c> subtrees, wraps
/// inline runs next to blocks in anonymous blocks, splits blocks out of inline elements, numbers list items and
/// collects table structure.
/// </summary>
internal sealed class BoxBuilder(StyleResolver resolver, HtmlImageLoader images)
{
    private const int MaxSpan = 1000;

    /// <summary>Builds the root block box for <paramref name="document"/>.</summary>
    public BlockBox Build(HtmlDocument document)
    {
        ComputedStyle style = resolver.Compute(document.Root, resolver.RootParent);
        style.Display = DisplayKind.Block;
        return BuildBlock(document.Root, style, ordinal: null);
    }

    private BlockBox BuildBlock(HtmlElement element, ComputedStyle style, int? ordinal)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        var box = new BlockBox(style, element);
        if (style.Display == DisplayKind.ListItem && style.ListStyleType != ListStyleKind.None)
        {
            box.HasMarker = true;
            box.MarkerText = MarkerText(style.ListStyleType, ordinal ?? 1);
        }

        var state = new FlowState(box);
        AddChildNodes(state, element, style, background: null);
        state.Finish();
        return box;
    }

    private void AddChildNodes(FlowState state, HtmlElement parent, ComputedStyle parentStyle, RgbaColor? background)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack(); // inline elements recurse here without BuildBlock
        int ordinal = ListStart(parent);
        foreach (HtmlNode node in parent.Children)
        {
            if (node is HtmlTextNode text)
            {
                state.Inline.AddText(text.Text, parentStyle, background);
                continue;
            }

            var element = (HtmlElement)node;
            if (IsInert(element))
            {
                continue;
            }

            ComputedStyle style = resolver.Compute(element, parentStyle);
            if (style.Display == DisplayKind.None)
            {
                continue;
            }

            int? itemOrdinal = null;
            if (style.Display == DisplayKind.ListItem)
            {
                if (element.GetAttribute("value") is { } value && int.TryParse(value.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int explicitValue))
                {
                    ordinal = explicitValue;
                }

                itemOrdinal = ordinal;
                ordinal = ordinal == int.MaxValue ? ordinal : ordinal + 1;
            }

            AddElement(state, element, style, background, itemOrdinal);
        }
    }

    private void AddElement(FlowState state, HtmlElement element, ComputedStyle style, RgbaColor? background, int? ordinal)
    {
        switch (element.Name)
        {
            case "br":
                state.Inline.AddBreak(style);
                return;
            case "wbr":
                state.Inline.AddText("\u200B", style, background);
                return;
            case "img":
                AddImage(state, element, style, background);
                return;
        }

        switch (style.Display)
        {
            case DisplayKind.Inline:
                RgbaColor? inner = style.BackgroundColor.A > 0 ? style.BackgroundColor : background;
                AddChildNodes(state, element, style, inner);
                break;
            case DisplayKind.InlineBlock:
                state.Inline.AddAtomic(BuildBlock(element, style, ordinal));
                break;
            case DisplayKind.Table:
                state.AddBlock(BuildTable(element, style));
                break;
            default:
                state.AddBlock(BuildBlock(element, style, ordinal));
                break;
        }
    }

    private void AddImage(FlowState state, HtmlElement element, ComputedStyle style, RgbaColor? background)
    {
        RasterImage? image = images.Load(element.GetAttribute("src"));
        if (image is null || image.Width == 0 || image.Height == 0)
        {
            if (element.GetAttribute("alt") is { Length: > 0 } alt)
            {
                state.Inline.AddText(alt, style, background);
            }

            return;
        }

        var box = new ImageBox(style, element, image);
        if (style.IsBlockLevel)
        {
            state.AddBlock(box);
        }
        else
        {
            state.Inline.AddAtomic(box);
        }
    }

    /// <summary>
    /// A <c>&lt;template&gt;</c> holds inert content: it never produces boxes, text or image loads, whatever the author
    /// CSS says about its <c>display</c>.
    /// </summary>
    private static bool IsInert(HtmlElement element) => element.Name == "template";

    private TableBox BuildTable(HtmlElement element, ComputedStyle style)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        var table = new TableBox(style, element);
        var header = new List<TableRowBox>();
        var body = new List<TableRowBox>();
        var footer = new List<TableRowBox>();
        foreach (HtmlElement child in element.Children.OfType<HtmlElement>().Where(c => !IsInert(c)))
        {
            ComputedStyle childStyle = resolver.Compute(child, style);
            switch (childStyle.Display)
            {
                case DisplayKind.None:
                    break;
                case DisplayKind.TableCaption:
                    table.Captions.Add(BuildBlock(child, childStyle, ordinal: null));
                    break;
                case DisplayKind.TableHeaderGroup:
                    AddRowGroup(child, childStyle, header);
                    break;
                case DisplayKind.TableFooterGroup:
                    AddRowGroup(child, childStyle, footer);
                    break;
                case DisplayKind.TableRowGroup:
                    AddRowGroup(child, childStyle, body);
                    break;
                case DisplayKind.TableRow:
                    body.Add(BuildRow(child, childStyle));
                    break;
                case DisplayKind.TableCell:
                    AddCellToAnonymousRow(body, style, child, childStyle);
                    break;
                case DisplayKind.Table:
                    table.Fostered.Add(BuildTable(child, childStyle));
                    break;
                default:
                    table.Fostered.Add(BuildBlock(child, childStyle, ordinal: null));
                    break;
            }
        }

        table.HeaderRowCount = header.Count;
        table.Rows.AddRange(header);
        table.Rows.AddRange(body);
        table.Rows.AddRange(footer);
        return table;
    }

    private void AddRowGroup(HtmlElement group, ComputedStyle groupStyle, List<TableRowBox> rows)
    {
        foreach (HtmlElement child in group.Children.OfType<HtmlElement>().Where(c => !IsInert(c)))
        {
            ComputedStyle childStyle = resolver.Compute(child, groupStyle);
            if (childStyle.Display == DisplayKind.TableRow)
            {
                // Row group backgrounds are painted behind each of their rows that has none of its own.
                if (childStyle.BackgroundColor.A == 0)
                {
                    childStyle.BackgroundColor = groupStyle.BackgroundColor;
                }

                rows.Add(BuildRow(child, childStyle));
            }
            else if (childStyle.Display != DisplayKind.None)
            {
                AddCellToAnonymousRow(rows, groupStyle, child, childStyle);
            }
        }
    }

    private void AddCellToAnonymousRow(List<TableRowBox> rows, ComputedStyle parentStyle, HtmlElement cell, ComputedStyle cellStyle)
    {
        if (rows.Count == 0 || rows[^1].Element is not null)
        {
            rows.Add(new TableRowBox(StyleResolver.Anonymous(parentStyle, DisplayKind.TableRow), element: null));
        }

        rows[^1].Cells.Add(BuildCell(cell, cellStyle));
    }

    private TableRowBox BuildRow(HtmlElement element, ComputedStyle style)
    {
        var row = new TableRowBox(style, element);
        foreach (HtmlElement child in element.Children.OfType<HtmlElement>().Where(c => !IsInert(c)))
        {
            ComputedStyle childStyle = resolver.Compute(child, style);
            if (childStyle.Display != DisplayKind.None)
            {
                row.Cells.Add(BuildCell(child, childStyle));
            }
        }

        return row;
    }

    private TableCell BuildCell(HtmlElement element, ComputedStyle style)
    {
        style.Display = DisplayKind.TableCell;
        BlockBox box = BuildBlock(element, style, ordinal: null);
        return new TableCell(box, Span(element.GetAttribute("colspan")), Span(element.GetAttribute("rowspan")));
    }

    private static int Span(string? value) =>
        int.TryParse(value?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int span) && span >= 1 ? Math.Min(span, MaxSpan) : 1;

    private static int ListStart(HtmlElement list)
    {
        if (list.Name == "ol" && list.GetAttribute("start") is { } start
            && int.TryParse(start.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int value))
        {
            return value;
        }

        return 1;
    }

    /// <summary>The marker text of an ordered list item (with its trailing period), or null for bullet styles.</summary>
    internal static string? MarkerText(ListStyleKind kind, int ordinal) => kind switch
    {
        ListStyleKind.Decimal => ordinal.ToString(CultureInfo.InvariantCulture) + ".",
        ListStyleKind.DecimalLeadingZero => ordinal.ToString("00", CultureInfo.InvariantCulture) + ".",
        ListStyleKind.LowerAlpha when ordinal > 0 => Alphabetic(ordinal).ToLowerInvariant() + ".",
        ListStyleKind.UpperAlpha when ordinal > 0 => Alphabetic(ordinal) + ".",
        ListStyleKind.LowerRoman when ordinal is > 0 and < 4000 => Roman(ordinal).ToLowerInvariant() + ".",
        ListStyleKind.UpperRoman when ordinal is > 0 and < 4000 => Roman(ordinal) + ".",
        ListStyleKind.LowerAlpha or ListStyleKind.UpperAlpha or ListStyleKind.LowerRoman or ListStyleKind.UpperRoman =>
            ordinal.ToString(CultureInfo.InvariantCulture) + ".",
        _ => null,
    };

    private static string Alphabetic(int ordinal)
    {
        var builder = new StringBuilder();
        while (ordinal > 0)
        {
            ordinal--;
            builder.Insert(0, (char)('A' + (ordinal % 26)));
            ordinal /= 26;
        }

        return builder.ToString();
    }

    private static string Roman(int ordinal)
    {
        (int Value, string Numeral)[] numerals =
        [
            (1000, "M"), (900, "CM"), (500, "D"), (400, "CD"), (100, "C"), (90, "XC"), (50, "L"), (40, "XL"), (10, "X"), (9, "IX"), (5, "V"), (4, "IV"), (1, "I"),
        ];
        var builder = new StringBuilder();
        foreach ((int value, string numeral) in numerals)
        {
            while (ordinal >= value)
            {
                builder.Append(numeral);
                ordinal -= value;
            }
        }

        return builder.ToString();
    }

    /// <summary>Collects a container's children: block boxes, and inline content wrapped in anonymous blocks when mixed.</summary>
    private sealed class FlowState(BlockBox container)
    {
        public InlineBuilder Inline { get; private set; } = new();

        public void AddBlock(LayoutBox block)
        {
            FlushInline();
            container.Children.Add(block);
        }

        public void Finish()
        {
            if (container.Children.Count == 0)
            {
                if (Inline.HasContent)
                {
                    container.Inline = Inline.Content;
                }

                return;
            }

            FlushInline();
        }

        private void FlushInline()
        {
            if (Inline.HasContent)
            {
                var anonymous = new BlockBox(StyleResolver.Anonymous(container.Style, DisplayKind.Block), element: null)
                {
                    Inline = Inline.Content,
                };
                container.Children.Add(anonymous);
            }

            Inline = new InlineBuilder();
        }
    }
}

/// <summary>Accumulates inline items, applying CSS white-space processing and <c>text-transform</c>.</summary>
internal sealed class InlineBuilder
{
    private const int TabSize = 8;

    private bool _afterCollapsibleSpace = true;
    private int _column;

    public InlineContent Content { get; } = new();

    /// <summary>True once anything other than collapsible white space was added.</summary>
    public bool HasContent { get; private set; }

    public void AddText(string text, ComputedStyle style, RgbaColor? background)
    {
        string normalized = text.Contains('\r', StringComparison.Ordinal) ? text.ReplaceLineEndings("\n") : text;
        switch (style.WhiteSpace)
        {
            case WhiteSpaceKind.Pre or WhiteSpaceKind.PreWrap:
                AddPreserved(normalized, style, background);
                break;
            case WhiteSpaceKind.PreLine:
                string[] lines = normalized.Split('\n');
                for (int i = 0; i < lines.Length; i++)
                {
                    if (i > 0)
                    {
                        AddBreak(style);
                    }

                    string segment = lines[i];
                    if (i > 0)
                    {
                        segment = segment.TrimStart(' ', '\t', '\f');
                    }

                    if (i < lines.Length - 1)
                    {
                        segment = segment.TrimEnd(' ', '\t', '\f');
                    }

                    AddCollapsed(segment, style, background);
                }

                break;
            default:
                AddCollapsed(normalized, style, background);
                break;
        }
    }

    public void AddBreak(ComputedStyle style)
    {
        Content.Items.Add(new BreakItem(style));
        HasContent = true;
        _afterCollapsibleSpace = true;
        _column = 0;
    }

    public void AddAtomic(LayoutBox box)
    {
        Content.Items.Add(new AtomicItem(box));
        HasContent = true;
        _afterCollapsibleSpace = false;
    }

    private void AddCollapsed(string text, ComputedStyle style, RgbaColor? background)
    {
        var builder = new StringBuilder(text.Length);
        bool nonSpace = false;
        foreach (char c in text)
        {
            if (c is ' ' or '\t' or '\n' or '\f')
            {
                if (!_afterCollapsibleSpace)
                {
                    builder.Append(' ');
                    _afterCollapsibleSpace = true;
                }
            }
            else
            {
                builder.Append(c);
                _afterCollapsibleSpace = false;
                nonSpace = true;
            }
        }

        if (builder.Length == 0)
        {
            return;
        }

        HasContent |= nonSpace;
        Content.Items.Add(new TextItem(Transform(builder.ToString(), style.TextTransform), style, background, preserved: false));
    }

    private void AddPreserved(string text, ComputedStyle style, RgbaColor? background)
    {
        string[] lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            if (i > 0)
            {
                AddBreak(style);
            }

            string line = ExpandTabs(lines[i]);
            if (line.Length > 0)
            {
                Content.Items.Add(new TextItem(Transform(line, style.TextTransform), style, background, preserved: true));
                HasContent = true;
                _afterCollapsibleSpace = false;
            }
        }
    }

    private string ExpandTabs(string line)
    {
        if (!line.Contains('\t', StringComparison.Ordinal))
        {
            _column += line.Length;
            return line;
        }

        var builder = new StringBuilder(line.Length + 8);
        foreach (char c in line)
        {
            if (c == '\t')
            {
                int spaces = TabSize - (_column % TabSize);
                builder.Append(' ', spaces);
                _column += spaces;
            }
            else
            {
                builder.Append(c);
                _column++;
            }
        }

        return builder.ToString();
    }

    private static string Transform(string text, TextTransformKind transform)
    {
        switch (transform)
        {
            case TextTransformKind.Uppercase:
                return text.ToUpperInvariant();
            case TextTransformKind.Lowercase:
                return text.ToLowerInvariant();
            case TextTransformKind.Capitalize:
                var chars = text.ToCharArray();
                for (int i = 0; i < chars.Length; i++)
                {
                    if ((i == 0 || char.IsWhiteSpace(chars[i - 1])) && char.IsLetter(chars[i]))
                    {
                        chars[i] = char.ToUpperInvariant(chars[i]);
                    }
                }

                return new string(chars);
            default:
                return text;
        }
    }
}
