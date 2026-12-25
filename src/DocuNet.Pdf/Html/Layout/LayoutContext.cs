using System.Globalization;

namespace DocuNet.Pdf.Html;

/// <summary>A list marker waiting for the first line box of its list item.</summary>
internal sealed record PendingMarker(BlockBox Box, double ContentX);

/// <summary>
/// The output and pagination state of a layout: the display list, the page height of the content area and the
/// list markers waiting for a line. Unbreakable things (line boxes, images, table rows) are moved to the next page
/// with <see cref="Fit"/> when they would cross a page boundary.
/// </summary>
internal sealed class LayoutContext(double pageHeight, int maxPages, CancellationToken cancellationToken = default)
{
    public const double Epsilon = 0.01;

    /// <summary>
    /// The line boxes allowed per permitted page (<see cref="HtmlToPdfOptions.MaxPages"/>). Lines that do not advance
    /// the flow (<c>line-height: 0</c>) never reach the page limit, so the total is bounded separately.
    /// </summary>
    public const int MaxLinesPerPage = 5_000;

    private long _lines;

    public List<IDisplayItem> Items { get; private set; } = [];

    /// <summary>The height of a page's content area, in points.</summary>
    public double PageHeight { get; } = pageHeight;

    /// <summary>False while laying out content that is positioned later as a whole (inline-blocks, table rows).</summary>
    public bool Paginate { get; set; } = true;

    public List<PendingMarker> PendingMarkers { get; private set; } = [];

    public int PageIndex(double y) => (int)Math.Clamp(Math.Floor((y + Epsilon) / PageHeight), 0, int.MaxValue - 1);

    /// <summary>
    /// The index of the last page that content ending at <paramref name="bottom"/> occupies. The bottom edge is
    /// exclusive, so content ending exactly at a page boundary does not reach into the next page.
    /// </summary>
    public int LastPageIndex(double bottom)
    {
        double pages = Math.Ceiling((bottom - Epsilon) / PageHeight);
        return double.IsNaN(pages) ? 0 : (int)Math.Clamp(pages - 1, 0, int.MaxValue - 1);
    }

    public double PageTop(double y) => PageIndex(y) * PageHeight;

    /// <summary>Throws <see cref="OperationCanceledException"/> if the conversion was cancelled.</summary>
    public void ThrowIfCancellationRequested() => cancellationToken.ThrowIfCancellationRequested();

    /// <summary>
    /// Throws when something painted with its top at flow position <paramref name="y"/> would land on a page beyond
    /// <see cref="HtmlToPdfOptions.MaxPages"/>, so runaway content is rejected while it is laid out rather than after.
    /// </summary>
    /// <exception cref="HtmlToPdfException">The position is beyond the page limit.</exception>
    public void EnsurePositionAllowed(double y) => EnsurePageAllowed(PageIndex(Math.Max(0, y)));

    public bool AtPageTop(double y) => y - PageTop(y) < Epsilon;

    /// <summary>The top of the page after the one containing <paramref name="y"/>.</summary>
    /// <exception cref="HtmlToPdfException">That page would exceed <see cref="HtmlToPdfOptions.MaxPages"/>.</exception>
    public double NextPageTop(double y)
    {
        int next = PageIndex(y) + 1;
        EnsurePageAllowed(next);
        return next * PageHeight;
    }

    /// <summary>True when something of <paramref name="height"/> placed at <paramref name="y"/> would cross a page boundary.</summary>
    public bool Crosses(double y, double height) => Paginate && y + height > PageTop(y) + PageHeight + Epsilon;

    /// <summary>
    /// Where to place an unbreakable item of <paramref name="height"/> that would start at <paramref name="y"/>: the
    /// same position if it fits on the page (or is already at a page top), otherwise the top of the next page.
    /// </summary>
    public double Fit(double y, double height)
    {
        if (!Crosses(y, height) || AtPageTop(y))
        {
            return y;
        }

        return NextPageTop(y);
    }

    /// <summary>
    /// A forced page break: the top of the next page, unless <paramref name="y"/> is already at a page top or nothing
    /// has been painted on its page yet (only collapsed margins precede it), so a break never produces a blank page.
    /// </summary>
    public double ForceBreak(double y) => !Paginate || AtPageTop(y) || !PageHasContent(y) ? y : NextPageTop(y);

    /// <summary>Whether any painted item reaches into the page containing <paramref name="y"/>.</summary>
    private bool PageHasContent(double y)
    {
        double pageTop = PageTop(y);
        for (int i = Items.Count - 1; i >= 0; i--)
        {
            IDisplayItem item = Items[i];
            if (item is BoxDecorationDisplay { Style: null })
            {
                continue; // an ancestor's decoration, sized once its content is done
            }

            if (item.Bottom > pageTop + Epsilon)
            {
                return true;
            }

            if (item is TextDisplay)
            {
                return false; // text is laid out in flow order: everything before it is higher up
            }
        }

        return false;
    }

    /// <summary>Counts one laid-out line box against the conversion-wide line limit (<see cref="MaxLinesPerPage"/> per page).</summary>
    /// <exception cref="HtmlToPdfException">The conversion lays out more line boxes than its page limit allows.</exception>
    public void ChargeLine()
    {
        long limit = (long)maxPages * MaxLinesPerPage;
        if (++_lines > limit)
        {
            throw new HtmlToPdfException(string.Create(
                CultureInfo.InvariantCulture,
                $"The HTML produces more line boxes than the limit of {limit} ({MaxLinesPerPage} per page of HtmlToPdfOptions.MaxPages)."));
        }
    }

    public void EnsurePageAllowed(int pageIndex)
    {
        if (pageIndex >= maxPages)
        {
            throw new HtmlToPdfException(string.Create(
                CultureInfo.InvariantCulture, $"The HTML produces more pages than the limit of {maxPages} (HtmlToPdfOptions.MaxPages)."));
        }
    }

    /// <summary>Removes the items added after <paramref name="count"/> items.</summary>
    public void Truncate(int count) => Items.RemoveRange(count, Items.Count - count);

    /// <summary>Moves the items from index <paramref name="start"/> on.</summary>
    public void Shift(int start, double dx, double dy)
    {
        if (Math.Abs(dx) < 1e-9 && Math.Abs(dy) < 1e-9)
        {
            return;
        }

        for (int i = start; i < Items.Count; i++)
        {
            Items[i].Shift(dx, dy);
        }
    }

    /// <summary>Starts laying out a self-contained fragment into a fresh, unpaginated display list.</summary>
    public IsolationScope Isolate()
    {
        var scope = new IsolationScope(Items, Paginate, PendingMarkers);
        Items = [];
        Paginate = false;
        PendingMarkers = [];
        return scope;
    }

    /// <summary>Ends <paramref name="scope"/> and returns the fragment's items.</summary>
    public List<IDisplayItem> Restore(IsolationScope scope)
    {
        List<IDisplayItem> fragment = Items;
        Items = scope.Items;
        Paginate = scope.Paginate;
        PendingMarkers = scope.Markers;
        return fragment;
    }

    public List<PendingMarker> SnapshotMarkers() => [.. PendingMarkers];

    public void RestoreMarkers(List<PendingMarker> snapshot)
    {
        PendingMarkers.Clear();
        PendingMarkers.AddRange(snapshot);
    }

    internal sealed record IsolationScope(List<IDisplayItem> Items, bool Paginate, List<PendingMarker> Markers);
}

/// <summary>Adjoining vertical margins being collapsed: the largest positive and the most negative margin.</summary>
internal readonly record struct MarginStrut(double Positive, double Negative)
{
    public double Value => Positive + Negative;

    public static MarginStrut Of(double margin) => margin >= 0 ? new(margin, 0) : new(0, margin);

    public MarginStrut Add(MarginStrut other) => new(Math.Max(Positive, other.Positive), Math.Min(Negative, other.Negative));
}
