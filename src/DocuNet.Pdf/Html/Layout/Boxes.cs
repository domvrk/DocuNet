using DocuNet.Core.Imaging;

namespace DocuNet.Pdf.Html;

/// <summary>A box of the layout tree, generated from a styled element (or anonymous).</summary>
internal abstract class LayoutBox(ComputedStyle style, HtmlElement? element)
{
    public ComputedStyle Style { get; } = style;

    public HtmlElement? Element { get; } = element;

    /// <summary>The cached min-content and max-content widths of the border box (see <see cref="LayoutEngine.Intrinsic"/>).</summary>
    public (double Min, double Max)? IntrinsicWidths { get; set; }
}

/// <summary>A block container: either block-level children or inline content, never both.</summary>
internal sealed class BlockBox(ComputedStyle style, HtmlElement? element) : LayoutBox(style, element)
{
    public List<LayoutBox> Children { get; } = [];

    public InlineContent? Inline { get; set; }

    /// <summary>The list marker of a list item: its text (ordered lists), or null for bullets.</summary>
    public string? MarkerText { get; set; }

    public bool HasMarker { get; set; }
}

/// <summary>A replaced element: an image with its intrinsic size in points (CSS pixels × 0.75).</summary>
internal sealed class ImageBox(ComputedStyle style, HtmlElement? element, RasterImage image) : LayoutBox(style, element)
{
    public RasterImage Image { get; } = image;

    public double IntrinsicWidth => Image.Width * CssValues.PointsPerPixel;

    public double IntrinsicHeight => Image.Height * CssValues.PointsPerPixel;
}

/// <summary>A table: captions, rows (header rows first, footer rows last) and stray content shown before it.</summary>
internal sealed class TableBox(ComputedStyle style, HtmlElement? element) : LayoutBox(style, element)
{
    public List<BlockBox> Captions { get; } = [];

    public List<LayoutBox> Fostered { get; } = [];

    public List<TableRowBox> Rows { get; } = [];

    public int HeaderRowCount { get; set; }

    /// <summary>The column count, computed when cells are placed in the grid.</summary>
    public int ColumnCount { get; set; }
}

internal sealed class TableRowBox(ComputedStyle style, HtmlElement? element) : LayoutBox(style, element)
{
    public List<TableCell> Cells { get; } = [];
}

/// <summary>A cell: its content box, spans and (once placed) the first grid column it occupies.</summary>
internal sealed class TableCell(BlockBox box, int columnSpan, int rowSpan)
{
    public BlockBox Box { get; } = box;

    public int ColumnSpan { get; } = columnSpan;

    public int RowSpan { get; } = rowSpan;

    public int Column { get; set; }
}

/// <summary>The inline-level content of a block container, after white-space processing.</summary>
internal sealed class InlineContent
{
    public List<IInlineItem> Items { get; } = [];
}

/// <summary>An item of inline content: text, a forced break or an atomic inline.</summary>
internal interface IInlineItem;

/// <summary>Text in one style; collapsible white space is already collapsed to single spaces.</summary>
/// <param name="text">The text.</param>
/// <param name="style">The style of the element the text belongs to.</param>
/// <param name="background">The background of the innermost inline ancestor that has one, if any.</param>
/// <param name="preserved">True for <c>pre</c>/<c>pre-wrap</c> text, whose spaces are not collapsed or trimmed.</param>
internal sealed class TextItem(string text, ComputedStyle style, RgbaColor? background, bool preserved) : IInlineItem
{
    public string Text { get; } = text;

    public ComputedStyle Style { get; } = style;

    public RgbaColor? Background { get; } = background;

    public bool Preserved { get; } = preserved;
}

/// <summary>A forced line break (<c>&lt;br&gt;</c> or a preserved newline).</summary>
internal sealed class BreakItem(ComputedStyle style) : IInlineItem
{
    public ComputedStyle Style { get; } = style;
}

/// <summary>An atomic inline: an image or an inline-block.</summary>
internal sealed class AtomicItem(LayoutBox box) : IInlineItem
{
    public LayoutBox Box { get; } = box;
}
