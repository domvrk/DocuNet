using System.Runtime.CompilerServices;
using DocuNet.Pdf.Writing;

namespace DocuNet.Pdf.Html;

/// <summary>The resolved horizontal and vertical box metrics of a block-level box, in points.</summary>
internal readonly record struct BoxMetrics(
    double MarginLeft,
    double MarginRight,
    double BorderLeft,
    double BorderRight,
    double BorderTop,
    double BorderBottom,
    double PaddingLeft,
    double PaddingRight,
    double PaddingTop,
    double PaddingBottom,
    double ContentWidth)
{
    public double BorderBoxWidth => BorderLeft + PaddingLeft + ContentWidth + PaddingRight + BorderRight;

    public double MarginBoxWidth => MarginLeft + BorderBoxWidth + MarginRight;

    public double Top => BorderTop + PaddingTop;

    public double Bottom => PaddingBottom + BorderBottom;
}

/// <summary>
/// Block formatting: lays out block boxes top to bottom with margin collapsing, explicit and automatic page breaks
/// and <c>break-inside: avoid</c>, delegating inline content to <see cref="InlineLayout"/> and tables to
/// <see cref="TableLayout"/>. Also computes intrinsic (min/max-content) widths.
/// </summary>
internal sealed class LayoutEngine
{
    private readonly LayoutContext _context;
    private readonly InlineLayout _inline;
    private readonly TableLayout _tables;

    /// <summary>
    /// A <c>break-after: page</c> of the last box laid out that still has to take effect: it propagates out of the
    /// blocks that end with it and breaks the page before the next in-flow box (and is dropped at the end of the
    /// document, so it never adds a trailing blank page).
    /// </summary>
    private bool _pendingBreakAfter;

    public LayoutEngine(LayoutContext context)
    {
        _context = context;
        _inline = new InlineLayout(context, this);
        _tables = new TableLayout(context, this);
    }

    public LayoutContext Context => _context;

    /// <summary>Drops a pending <c>break-after: page</c>, so it cannot take effect outside the content that set it (a table cell).</summary>
    public void ClearPendingBreakAfter() => _pendingBreakAfter = false;

    /// <summary>Lays out the root box in a content area <paramref name="width"/> wide; returns the bottom of the content.</summary>
    public double LayoutRoot(BlockBox root, double width)
    {
        double y = Math.Max(0, TopMarginChain(root, width).Value);
        double height = LayoutBlockBox(root, 0, y, width);
        return y + height + Math.Max(0, BottomMarginChain(root, width).Value);
    }

    // ---- Block-level boxes ----------------------------------------------------------------------------------------

    /// <summary>
    /// Lays out a block-level box whose border box starts at <paramref name="y"/> inside a containing block at
    /// <paramref name="x"/> that is <paramref name="width"/> wide; returns the vertical space it used from
    /// <paramref name="y"/> (its border-box height, plus any gap left by moving it to the next page).
    /// </summary>
    public double LayoutBlockLevel(LayoutBox box, double x, double y, double width)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        _context.ThrowIfCancellationRequested();
        if (box.Style.BreakInside != BreakKind.Avoid || !_context.Paginate || box is ImageBox)
        {
            return LayoutBlockLevelCore(box, x, y, width);
        }

        int mark = _context.Items.Count;
        List<PendingMarker> markers = _context.SnapshotMarkers();
        bool pendingBreak = _pendingBreakAfter;
        double height = LayoutBlockLevelCore(box, x, y, width);
        if (height <= _context.PageHeight && _context.Crosses(y, height) && !_context.AtPageTop(y))
        {
            _context.Truncate(mark);
            _context.RestoreMarkers(markers);
            _pendingBreakAfter = pendingBreak;
            double next = _context.NextPageTop(y);
            return next - y + LayoutBlockLevelCore(box, x, next, width);
        }

        return height;
    }

    private double LayoutBlockLevelCore(LayoutBox box, double x, double y, double width)
    {
        switch (box)
        {
            case TableBox table:
                double height = _tables.Layout(table, x, y, width);
                _pendingBreakAfter = false; // breaks inside cells stay inside the table
                return height;
            case ImageBox image:
                return LayoutBlockImage(image, x, y, width);
            default:
                return LayoutBlockBox((BlockBox)box, x, y, width);
        }
    }

    /// <summary>Lays out a block container; returns its border-box height (see <see cref="LayoutBlockLevel"/>).</summary>
    /// <remarks>
    /// Every recursive layout cycle passes through here (block children, table cells, and inline-blocks, which recurse
    /// through <see cref="InlineLayout"/> without <see cref="LayoutBlockLevel"/>), so the stack is checked here.
    /// </remarks>
    public double LayoutBlockBox(BlockBox box, double x, double y, double width, double? fixedWidth = null)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        ComputedStyle style = box.Style;
        BoxMetrics m = ResolveHorizontal(style, width, fixedWidth);
        double boxX = x + m.MarginLeft;
        double contentX = boxX + m.BorderLeft + m.PaddingLeft;
        double contentTop = y + m.Top;
        BoxDecorationDisplay? decoration = AddDecoration(style);
        if (box.HasMarker)
        {
            _context.PendingMarkers.Add(new PendingMarker(box, contentX));
        }

        double contentHeight = box.Inline is { } inline
            ? _inline.Layout(inline, style, contentX, contentTop, m.ContentWidth)
            : LayoutChildren(box, contentX, contentTop, m.ContentWidth);

        if (box.HasMarker && _context.PendingMarkers.Exists(p => p.Box == box))
        {
            // No line box was laid out (e.g. the item holds only a table or an image): put the marker at the top.
            double ascent = InlineLayout.Ascent(style);
            _inline.EmitMarkers(contentTop + ascent, contentTop);
        }

        contentHeight = ApplyHeight(style, contentHeight, m);
        double borderHeight = m.Top + contentHeight + m.Bottom;
        decoration?.Set(boxX, y, m.BorderBoxWidth, borderHeight, style);
        return borderHeight;
    }

    /// <summary>Lays out the block-level children of <paramref name="box"/>; returns the content height.</summary>
    private double LayoutChildren(BlockBox box, double x, double y, double width)
    {
        double cursor = y;
        MarginStrut strut = default;
        bool collapseTop = CollapsesTop(box);
        for (int i = 0; i < box.Children.Count; i++)
        {
            LayoutBox child = box.Children[i];
            if (i > 0 || !collapseTop)
            {
                strut = strut.Add(TopMarginChain(child, width));
            }

            if (child.Style.BreakBefore == BreakKind.Page || _pendingBreakAfter)
            {
                _pendingBreakAfter = false;
                double broken = _context.ForceBreak(cursor);
                if (broken > cursor)
                {
                    cursor = broken;
                    strut = default;
                }
            }

            double childY = cursor + strut.Value;
            cursor = childY + LayoutBlockLevel(child, x, childY, width);
            strut = BottomMarginChain(child, width);
            if (child.Style.BreakAfter == BreakKind.Page && _context.Paginate)
            {
                // Taken before the next sibling, or before the next box after the enclosing blocks if this is the last.
                _pendingBreakAfter = true;
            }
        }

        if (!CollapsesBottom(box))
        {
            cursor += strut.Value;
        }

        return Math.Max(0, cursor - y);
    }

    /// <summary>The block's own top margin collapsed with the top margins of its first descendants that adjoin it.</summary>
    private static MarginStrut TopMarginChain(LayoutBox box, double width)
    {
        MarginStrut strut = MarginStrut.Of(box.Style.Margin.Top.Resolve(width));
        LayoutBox current = box;
        int guard = 0;
        while (current is BlockBox block && CollapsesTop(block) && guard++ < HtmlToPdfOptions.MaxSupportedDomDepth)
        {
            current = block.Children[0];
            strut = strut.Add(MarginStrut.Of(current.Style.Margin.Top.Resolve(width)));
        }

        return strut;
    }

    private static MarginStrut BottomMarginChain(LayoutBox box, double width)
    {
        MarginStrut strut = MarginStrut.Of(box.Style.Margin.Bottom.Resolve(width));
        LayoutBox current = box;
        int guard = 0;
        while (current is BlockBox block && CollapsesBottom(block) && guard++ < HtmlToPdfOptions.MaxSupportedDomDepth)
        {
            current = block.Children[^1];
            strut = strut.Add(MarginStrut.Of(current.Style.Margin.Bottom.Resolve(width)));
        }

        return strut;
    }

    /// <summary>Whether a block's top margin adjoins its first child's (no border, padding or new formatting context in between).</summary>
    private static bool CollapsesTop(BlockBox box)
    {
        ComputedStyle style = box.Style;
        return box.Children.Count > 0
            && style.Display is DisplayKind.Block or DisplayKind.ListItem
            && style.BorderWidth(0) <= 0
            && style.Padding.Top.Resolve(0) <= 0 && style.Padding.Top.Kind != CssLengthKind.Percent
            && style.BreakInside != BreakKind.Avoid;
    }

    private static bool CollapsesBottom(BlockBox box)
    {
        ComputedStyle style = box.Style;
        return box.Children.Count > 0
            && style.Display is DisplayKind.Block or DisplayKind.ListItem
            && style.BorderWidth(2) <= 0
            && style.Padding.Bottom.Resolve(0) <= 0 && style.Padding.Bottom.Kind != CssLengthKind.Percent
            && style.Height.IsAuto && style.MinHeight.Resolve(0) <= 0
            && style.BreakInside != BreakKind.Avoid;
    }

    /// <summary>Applies <c>height</c>, <c>min-height</c> and <c>max-height</c> (absolute values only) to a content height.</summary>
    private static double ApplyHeight(ComputedStyle style, double contentHeight, BoxMetrics m)
    {
        double extras = style.BorderBox ? m.Top + m.Bottom : 0;
        double height = contentHeight;
        if (style.Height.Kind == CssLengthKind.Points)
        {
            height = Math.Max(0, style.Height.Value - extras);
        }

        if (style.MaxHeight.Kind == CssLengthKind.Points)
        {
            height = Math.Min(height, Math.Max(0, style.MaxHeight.Value - extras));
        }

        if (style.MinHeight.Kind == CssLengthKind.Points)
        {
            height = Math.Max(height, style.MinHeight.Value - extras);
        }

        return height;
    }

    /// <summary>
    /// Resolves widths, horizontal margins (including <c>auto</c> centring), borders and paddings in a containing
    /// block <paramref name="width"/> wide. <paramref name="fixedWidth"/> overrides an auto border-box width
    /// (shrink-to-fit inline-blocks, table cells).
    /// </summary>
    public static BoxMetrics ResolveHorizontal(ComputedStyle style, double width, double? fixedWidth = null)
    {
        double bl = style.BorderWidth(3);
        double br = style.BorderWidth(1);
        double pl = Math.Max(0, style.Padding.Left.Resolve(width));
        double pr = Math.Max(0, style.Padding.Right.Resolve(width));
        double extras = bl + br + pl + pr;
        CssLength marginLeft = style.Margin.Left;
        CssLength marginRight = style.Margin.Right;
        double ml = marginLeft.Resolve(width);
        double mr = marginRight.Resolve(width);

        double content;
        bool definite;
        if (fixedWidth is { } fixedBorderBox)
        {
            content = fixedBorderBox - extras;
            definite = true;
        }
        else if (style.Width.IsDefinite)
        {
            content = style.Width.Resolve(width) - (style.BorderBox ? extras : 0);
            definite = true;
        }
        else
        {
            content = width - extras - ml - mr;
            definite = false;
        }

        content = ClampWidth(style, content, width, extras);
        if (definite || style.MaxWidth.IsDefinite)
        {
            double remaining = width - content - extras - (marginLeft.IsAuto ? 0 : ml) - (marginRight.IsAuto ? 0 : mr);
            if (marginLeft.IsAuto && marginRight.IsAuto)
            {
                ml = mr = Math.Max(0, remaining / 2);
            }
            else if (marginLeft.IsAuto)
            {
                ml = Math.Max(0, remaining);
            }
            else if (marginRight.IsAuto)
            {
                mr = Math.Max(0, remaining);
            }
        }

        // Clamped so that deeply nested percentages cannot grow geometry without bound (or to infinity).
        return new BoxMetrics(
            Bound(ml), Bound(mr), bl, br, style.BorderWidth(0), style.BorderWidth(2), Bound(pl), Bound(pr),
            Bound(Math.Max(0, style.Padding.Top.Resolve(width))), Bound(Math.Max(0, style.Padding.Bottom.Resolve(width))), Bound(Math.Max(0, content)));
    }

    /// <summary>Clamps a resolved length to ±<see cref="CssValues.MaxLength"/> (NaN becomes 0).</summary>
    private static double Bound(double value) => double.IsNaN(value) ? 0 : Math.Clamp(value, -CssValues.MaxLength, CssValues.MaxLength);

    private static double ClampWidth(ComputedStyle style, double content, double width, double extras)
    {
        double adjust = style.BorderBox ? extras : 0;
        if (style.MaxWidth.IsDefinite)
        {
            content = Math.Min(content, style.MaxWidth.Resolve(width) - adjust);
        }

        if (style.MinWidth.IsDefinite)
        {
            content = Math.Max(content, style.MinWidth.Resolve(width) - adjust);
        }

        return content;
    }

    /// <summary>Whether <see cref="AddDecoration"/> adds a placeholder for <paramref name="style"/>.</summary>
    public static bool HasDecoration(ComputedStyle style) => style.BackgroundColor.A > 0 || style.HasBorder;

    /// <summary>Adds a placeholder for a box's background and borders when it has any.</summary>
    public BoxDecorationDisplay? AddDecoration(ComputedStyle style)
    {
        if (!HasDecoration(style))
        {
            return null;
        }

        var decoration = new BoxDecorationDisplay();
        _context.Items.Add(decoration);
        return decoration;
    }

    // ---- Images -------------------------------------------------------------------------------------------------

    /// <summary>The used content size of an image: CSS/attribute dimensions, aspect ratio, and clamping to the available width and page height.</summary>
    public (double Width, double Height) ImageSize(ImageBox box, double availableWidth)
    {
        ComputedStyle style = box.Style;
        BoxMetrics m = ResolveHorizontal(style, availableWidth, 0);
        double extras = HorizontalExtras(m);
        double margins = (style.Margin.Left.IsAuto ? 0 : m.MarginLeft) + (style.Margin.Right.IsAuto ? 0 : m.MarginRight);
        double ratio = box.IntrinsicHeight / box.IntrinsicWidth;
        double horizontalAdjust = style.BorderBox ? extras : 0;
        double verticalAdjust = style.BorderBox ? m.Top + m.Bottom : 0;
        double? width = style.Width.IsDefinite ? style.Width.Resolve(availableWidth) - horizontalAdjust : null;
        double? height = style.Height.Kind == CssLengthKind.Points ? style.Height.Value - verticalAdjust : null;
        double w;
        double h;
        if (width is { } ww && height is { } hh)
        {
            (w, h) = (ww, hh);
        }
        else if (width is { } onlyWidth)
        {
            (w, h) = (onlyWidth, onlyWidth * ratio);
        }
        else if (height is { } onlyHeight)
        {
            (w, h) = (onlyHeight / ratio, onlyHeight);
        }
        else
        {
            (w, h) = (box.IntrinsicWidth, box.IntrinsicHeight);
        }

        if (style.MaxWidth.IsDefinite)
        {
            double max = Math.Max(0, style.MaxWidth.Resolve(availableWidth) - horizontalAdjust);
            if (w > max)
            {
                h = height is null ? max * ratio : h;
                w = max;
            }
        }

        double maxWidth = Math.Max(1, availableWidth - extras - margins);
        if (w > maxWidth)
        {
            h *= maxWidth / w;
            w = maxWidth;
        }

        double maxHeight = Math.Max(1, _context.PageHeight - m.Top - m.Bottom);
        if (h > maxHeight)
        {
            w *= maxHeight / h;
            h = maxHeight;
        }

        return (Math.Max(w, PdfPageSize.MinimumDimension), Math.Max(h, PdfPageSize.MinimumDimension));
    }

    private double LayoutBlockImage(ImageBox box, double x, double y, double width)
    {
        (double w, double h) = ImageSize(box, width);
        BoxMetrics m = ResolveHorizontal(box.Style, width, w + HorizontalExtras(ResolveHorizontal(box.Style, width, 0)));
        double borderHeight = m.Top + h + m.Bottom;
        double top = _context.Fit(y, borderHeight);
        double boxX = x + m.MarginLeft;
        PaintImage(box, boxX, top, w, h, m);
        return top - y + borderHeight;
    }

    /// <summary>Adds an image's decoration and picture with its border box at (<paramref name="x"/>, <paramref name="y"/>).</summary>
    public void PaintImage(ImageBox box, double x, double y, double width, double height, BoxMetrics m)
    {
        BoxDecorationDisplay? decoration = AddDecoration(box.Style);
        decoration?.Set(x, y, m.BorderLeft + m.PaddingLeft + width + m.PaddingRight + m.BorderRight, m.Top + height + m.Bottom, box.Style);
        if (!box.Style.Hidden)
        {
            _context.Items.Add(new ImageDisplay(x + m.BorderLeft + m.PaddingLeft, y + m.Top, width, height, box.Image));
        }
    }

    // ---- Atomic inline-level blocks -----------------------------------------------------------------------------

    /// <summary>
    /// Lays out an inline-block (shrink-to-fit width) into a separate fragment positioned with its margin box at the
    /// origin; returns the margin-box size and the fragment's items.
    /// </summary>
    public (double Width, double Height, List<DisplayItem> Items) LayoutInlineBlock(BlockBox box, double availableWidth)
    {
        ComputedStyle style = box.Style;
        double? fixedWidth = null;
        if (!style.Width.IsDefinite)
        {
            BoxMetrics margins = ResolveHorizontal(style, availableWidth);
            (double min, double max) = Intrinsic(box);
            double available = Math.Max(0, availableWidth - margins.MarginLeft - margins.MarginRight);
            fixedWidth = Math.Min(Math.Max(min, available), max);
        }

        BoxMetrics m = ResolveHorizontal(style, availableWidth, fixedWidth);
        LayoutContext.IsolationScope scope = _context.Isolate();
        double height;
        List<DisplayItem> items;
        try
        {
            double top = Math.Max(0, style.Margin.Top.Resolve(availableWidth));
            height = top + LayoutBlockBox(box, 0, top, availableWidth, m.BorderBoxWidth) + Math.Max(0, style.Margin.Bottom.Resolve(availableWidth));
        }
        finally
        {
            items = _context.Restore(scope);
        }

        return (m.MarginLeft + m.BorderBoxWidth + m.MarginRight, height, items);
    }

    // ---- Intrinsic widths -----------------------------------------------------------------------------------------

    /// <summary>The min-content and max-content widths of <paramref name="box"/>'s border box.</summary>
    public (double Min, double Max) Intrinsic(LayoutBox box)
    {
        if (box.IntrinsicWidths is { } cached)
        {
            return cached;
        }

        RuntimeHelpers.EnsureSufficientExecutionStack();
        ComputedStyle style = box.Style;
        double extras = style.BorderWidth(1) + style.BorderWidth(3) + AbsoluteOrZero(style.Padding.Left) + AbsoluteOrZero(style.Padding.Right);
        (double min, double max) = box switch
        {
            ImageBox image => ImageIntrinsic(image),
            TableBox table => _tables.Intrinsic(table),
            BlockBox { Inline: { } inline } => _inline.Intrinsic(inline),
            BlockBox block => ChildrenIntrinsic(block),
            _ => (0, 0),
        };

        if (box is not TableBox)
        {
            min += extras;
            max += extras;
        }

        if (style.Width.Kind == CssLengthKind.Points && box is not TableBox)
        {
            double fixedWidth = style.Width.Value + (style.BorderBox ? 0 : extras);
            min = box is ImageBox ? fixedWidth : Math.Max(fixedWidth, Math.Min(min, fixedWidth));
            max = fixedWidth;
            min = Math.Min(min, max);
        }

        if (style.MaxWidth.Kind == CssLengthKind.Points)
        {
            max = Math.Min(max, style.MaxWidth.Value + (style.BorderBox ? 0 : extras));
            min = Math.Min(min, max);
        }

        if (style.MinWidth.Kind == CssLengthKind.Points)
        {
            double floor = style.MinWidth.Value + (style.BorderBox ? 0 : extras);
            min = Math.Max(min, floor);
            max = Math.Max(max, floor);
        }

        max = Math.Max(min, max);
        box.IntrinsicWidths = (min, max);
        return (min, max);
    }

    /// <summary>The intrinsic widths of a box's margin box (adds absolute horizontal margins).</summary>
    public (double Min, double Max) IntrinsicMarginBox(LayoutBox box)
    {
        (double min, double max) = Intrinsic(box);
        double margins = Math.Max(0, AbsoluteOrZero(box.Style.Margin.Left)) + Math.Max(0, AbsoluteOrZero(box.Style.Margin.Right));
        return (min + margins, max + margins);
    }

    private (double Min, double Max) ChildrenIntrinsic(BlockBox block)
    {
        double min = 0;
        double max = 0;
        foreach (LayoutBox child in block.Children)
        {
            (double childMin, double childMax) = IntrinsicMarginBox(child);
            min = Math.Max(min, childMin);
            max = Math.Max(max, childMax);
        }

        return (min, max);
    }

    private static (double Min, double Max) ImageIntrinsic(ImageBox image)
    {
        ComputedStyle style = image.Style;
        double ratio = image.IntrinsicWidth / image.IntrinsicHeight;
        double width = image.IntrinsicWidth;
        if (style.Width.Kind == CssLengthKind.Points)
        {
            width = style.Width.Value;
        }
        else if (style.Height.Kind == CssLengthKind.Points)
        {
            width = style.Height.Value * ratio;
        }

        // A percentage width shrinks with its container, so it contributes nothing to the min-content width.
        return style.Width.Kind == CssLengthKind.Percent ? (0, width) : (width, width);
    }

    /// <summary>The horizontal borders and paddings of resolved metrics.</summary>
    public static double HorizontalExtras(BoxMetrics m) => m.BorderLeft + m.BorderRight + m.PaddingLeft + m.PaddingRight;

    private static double AbsoluteOrZero(CssLength length) => length.Kind == CssLengthKind.Points ? length.Value : 0;
}
