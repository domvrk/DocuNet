namespace DocuNet.Pdf.Rendering;

/// <summary>
/// The current clipping region in device pixels: a bounding rectangle, optionally refined by an anti-aliased
/// coverage mask (one byte per pixel of the rectangle). Regions are immutable, so a <c>q</c> / <c>Q</c> pair simply
/// keeps a reference to the outer region.
/// </summary>
/// <remarks>
/// Axis-aligned rectangles (by far the most common clip) are represented by the bounds alone; any other path is
/// scan-converted into a mask restricted to the intersection of its bounds and the current region.
/// </remarks>
internal sealed class ClipRegion
{
    private readonly byte[]? _mask;

    private ClipRegion(PixelRect bounds, byte[]? mask)
    {
        Bounds = bounds.IsEmpty ? default : bounds;
        _mask = Bounds.IsEmpty ? null : mask;
    }

    /// <summary>Pixels outside these bounds are clipped away.</summary>
    public PixelRect Bounds { get; }

    /// <summary>True when nothing can be painted.</summary>
    public bool IsEmpty => Bounds.IsEmpty;

    /// <summary>True when the region is exactly <see cref="Bounds"/> (no partial pixels).</summary>
    public bool IsRectangular => _mask is null;

    /// <summary>A region that is the whole rectangle <paramref name="bounds"/>.</summary>
    public static ClipRegion FromRectangle(PixelRect bounds) => new(bounds, null);

    /// <summary>The mask row for device row <paramref name="y"/> (inside <see cref="Bounds"/>); empty for rectangular regions.</summary>
    public ReadOnlySpan<byte> MaskRow(int y) =>
        _mask is null ? ReadOnlySpan<byte>.Empty : _mask.AsSpan((y - Bounds.Y0) * Bounds.Width, Bounds.Width);

    /// <summary>The coverage (0–255) of pixel <c>(x, y)</c>.</summary>
    public byte Coverage(int x, int y)
    {
        if (x < Bounds.X0 || x >= Bounds.X1 || y < Bounds.Y0 || y >= Bounds.Y1)
        {
            return 0;
        }

        return _mask is null ? (byte)255 : _mask[((y - Bounds.Y0) * Bounds.Width) + (x - Bounds.X0)];
    }

    /// <summary>Intersects with a pixel rectangle.</summary>
    public ClipRegion IntersectRectangle(PixelRect rectangle, RenderBudget budget)
    {
        PixelRect bounds = Bounds.Intersect(rectangle);
        if (bounds.IsEmpty || bounds == Bounds)
        {
            return bounds.IsEmpty ? new ClipRegion(default, null) : this;
        }

        if (_mask is null)
        {
            return new ClipRegion(bounds, null);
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
            return new ClipRegion(default, null);
        }

        budget.Allocate(bounds.Area); // every mask counts against the page's total buffer budget
        budget.AddWork(bounds.Area);
        byte[] mask = new byte[bounds.Area];
        int width = bounds.Width;
        rasterizer.Fill(polygons, rule, bounds, budget, (y, x0, coverage) =>
        {
            Span<byte> row = mask.AsSpan(((y - bounds.Y0) * width) + (x0 - bounds.X0), coverage.Length);
            ReadOnlySpan<byte> outer = MaskRow(y);
            int outerOffset = x0 - Bounds.X0;
            for (int i = 0; i < coverage.Length; i++)
            {
                int value = (int)((coverage[i] * 255) + 0.5f);
                if (!outer.IsEmpty)
                {
                    value = ((value * outer[outerOffset + i]) + 127) / 255;
                }

                row[i] = (byte)value;
            }
        });

        return new ClipRegion(bounds, mask);
    }
}
