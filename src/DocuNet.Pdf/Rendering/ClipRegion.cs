namespace DocuNet.Pdf.Rendering;

/// <summary>
/// The current clipping region in device pixels: a bounding rectangle, optionally refined by an anti-aliased
/// coverage mask (one byte per pixel of the rectangle). Regions are immutable, so a <c>q</c> / <c>Q</c> pair simply
/// keeps a reference to the outer region.
/// </summary>
/// <remarks>
/// Axis-aligned rectangles (by far the most common clip) are represented by the bounds alone when they lie on whole
/// pixels. Those with fractional edges, and any intersection of them, differ only in the first and the last row: all rows
/// in between are equal and stored once. Any other path is scan-converted into a mask restricted to the intersection of
/// its bounds and the current region.
/// </remarks>
internal sealed class ClipRegion
{
    /// <summary>Rectangles with fewer rows than this get a plain mask, which costs no more than scan-converting three rows separately.</summary>
    private const int MinSharedRowsHeight = 8;

    private readonly byte[]? _mask;
    private readonly byte[][]? _sharedRows; // instead of _mask: the first row, every row in between, and the last row

    private ClipRegion(PixelRect bounds, byte[]? mask)
    {
        Bounds = bounds.IsEmpty ? default : bounds;
        _mask = Bounds.IsEmpty ? null : mask;
    }

    private ClipRegion(PixelRect bounds, byte[][] sharedRows)
    {
        Bounds = bounds;
        _sharedRows = sharedRows;
    }

    /// <summary>Pixels outside these bounds are clipped away.</summary>
    public PixelRect Bounds { get; }

    /// <summary>True when nothing can be painted.</summary>
    public bool IsEmpty => Bounds.IsEmpty;

    /// <summary>True when the region is exactly <see cref="Bounds"/> (no partial pixels).</summary>
    public bool IsRectangular => _mask is null && _sharedRows is null;

    /// <summary>A region that is the whole rectangle <paramref name="bounds"/>.</summary>
    public static ClipRegion FromRectangle(PixelRect bounds) => new(bounds, mask: null);

    /// <summary>The mask row for device row <paramref name="y"/> (inside <see cref="Bounds"/>); empty for rectangular regions.</summary>
    public ReadOnlySpan<byte> MaskRow(int y)
    {
        if (_sharedRows is not null)
        {
            return _sharedRows[SharedRowIndex(y)];
        }

        return _mask is null ? ReadOnlySpan<byte>.Empty : _mask.AsSpan((y - Bounds.Y0) * Bounds.Width, Bounds.Width);
    }

    /// <summary>Intersects with a pixel rectangle.</summary>
    public ClipRegion IntersectRectangle(PixelRect rectangle, RenderBudget budget)
    {
        PixelRect bounds = Bounds.Intersect(rectangle);
        if (bounds.IsEmpty || bounds == Bounds)
        {
            return bounds.IsEmpty ? FromRectangle(default) : this;
        }

        if (IsRectangular)
        {
            return FromRectangle(bounds);
        }

        if (CanShareRows(bounds))
        {
            budget.Allocate(3L * bounds.Width);
            budget.AddWork(3L * bounds.Width);
            return ShareRows(bounds, y => MaskRow(y).Slice(bounds.X0 - Bounds.X0, bounds.Width).ToArray());
        }

        // Crop the mask to the smaller rectangle.
        budget.Allocate(bounds.Area); // every mask counts against the page's total buffer budget
        budget.AddWork(bounds.Area);
        byte[] mask = new byte[bounds.Area];
        for (int y = bounds.Y0; y < bounds.Y1; y++)
        {
            MaskRow(y).Slice(bounds.X0 - Bounds.X0, bounds.Width).CopyTo(mask.AsSpan((y - bounds.Y0) * bounds.Width, bounds.Width));
        }

        return new ClipRegion(bounds, mask);
    }

    /// <summary>Intersects with the inside of device-space <paramref name="polygons"/> under <paramref name="rule"/>.</summary>
    public ClipRegion IntersectPath(List<Polyline> polygons, FillRule rule, ScanlineRasterizer rasterizer, RenderBudget budget)
    {
        PixelRect bounds = Bounds.Intersect(ScanlineRasterizer.Bounds(polygons));
        if (bounds.IsEmpty)
        {
            return FromRectangle(default);
        }

        if (TryGetRectangle(polygons, out double minX, out double minY, out double maxX, out double maxY))
        {
            if (minX <= Bounds.X0 && minY <= Bounds.Y0 && maxX >= Bounds.X1 && maxY >= Bounds.Y1)
            {
                return this; // the rectangle covers the whole region, such as a page-sized clip
            }

            if (CanShareRows(bounds))
            {
                return ShareRows(bounds, y => IntersectMask(polygons, rule, bounds with { Y0 = y, Y1 = y + 1 }, rasterizer, budget)._mask!);
            }
        }

        return IntersectMask(polygons, rule, bounds, rasterizer, budget);
    }

    /// <summary>
    /// True when <paramref name="polygons"/> are one rectangle with exactly horizontal and vertical sides. Even a slight
    /// slant makes the coverage differ from row to row.
    /// </summary>
    private static bool TryGetRectangle(List<Polyline> polygons, out double minX, out double minY, out double maxX, out double maxY)
    {
        minX = minY = maxX = maxY = 0;
        if (polygons is not [{ Count: 4 or 5 } p] || (p.Count == 5 && !(p.X(4).Equals(p.X(0)) && p.Y(4).Equals(p.Y(0)))))
        {
            return false;
        }

        bool startsVertical = p.X(0).Equals(p.X(1)) && p.Y(1).Equals(p.Y(2)) && p.X(2).Equals(p.X(3)) && p.Y(3).Equals(p.Y(0));
        bool startsHorizontal = p.Y(0).Equals(p.Y(1)) && p.X(1).Equals(p.X(2)) && p.Y(2).Equals(p.Y(3)) && p.X(3).Equals(p.X(0));
        (minX, maxX) = (Math.Min(p.X(0), p.X(2)), Math.Max(p.X(0), p.X(2)));
        (minY, maxY) = (Math.Min(p.Y(0), p.Y(2)), Math.Max(p.Y(0), p.Y(2)));
        return startsVertical || startsHorizontal;
    }

    /// <summary>A region whose rows, except for the first and the last, are all equal; <paramref name="createRow"/> makes the row at a given y.</summary>
    private static ClipRegion ShareRows(PixelRect bounds, Func<int, byte[]> createRow) =>
        new(bounds, [createRow(bounds.Y0), createRow(bounds.Y0 + 1), createRow(bounds.Y1 - 1)]);

    /// <summary>True when the intersection of this region with a rectangle, covering <paramref name="bounds"/>, can share its rows.</summary>
    private bool CanShareRows(PixelRect bounds) => _mask is null && bounds.Height >= MinSharedRowsHeight;

    private int SharedRowIndex(int y)
    {
        if (y == Bounds.Y0)
        {
            return 0;
        }

        return y == Bounds.Y1 - 1 ? 2 : 1;
    }

    /// <summary>Scan-converts <paramref name="polygons"/> into a mask of <paramref name="bounds"/>, multiplied by this region's coverage.</summary>
    private ClipRegion IntersectMask(List<Polyline> polygons, FillRule rule, PixelRect bounds, ScanlineRasterizer rasterizer, RenderBudget budget)
    {
        budget.Allocate(bounds.Area); // every mask counts against the page's total buffer budget
        budget.AddWork(bounds.Area);
        byte[] mask = new byte[bounds.Area];
        rasterizer.Fill(polygons, rule, bounds, budget, new MaskSink(this, bounds, mask));
        return new ClipRegion(bounds, mask);
    }

    /// <summary>Writes coverage, multiplied by the outer region's, into the mask of <paramref name="Area"/>.</summary>
    private readonly record struct MaskSink(ClipRegion Outer, PixelRect Area, byte[] Mask) : ICoverageSink
    {
        public void AddRow(int y, int x0, ReadOnlySpan<float> coverage)
        {
            Span<byte> row = Mask.AsSpan(((y - Area.Y0) * Area.Width) + (x0 - Area.X0), coverage.Length);
            ReadOnlySpan<byte> outer = Outer.MaskRow(y);
            int outerOffset = x0 - Outer.Bounds.X0;
            for (int i = 0; i < coverage.Length; i++)
            {
                int value = (int)((coverage[i] * 255) + 0.5f);
                if (!outer.IsEmpty)
                {
                    value = ((value * outer[outerOffset + i]) + 127) / 255;
                }

                row[i] = (byte)value;
            }
        }
    }
}
