using System.Runtime.InteropServices;

namespace DocuNet.Pdf.Rendering;

/// <summary>How the inside of a self-intersecting or nested path is decided (§8.5.3.3).</summary>
internal enum FillRule
{
    /// <summary>Inside when the winding number is non-zero (<c>f</c>, <c>B</c>, <c>W</c>).</summary>
    NonZero,

    /// <summary>Inside when the number of crossings is odd (<c>f*</c>, <c>B*</c>, <c>W*</c>).</summary>
    EvenOdd,
}

/// <summary>An integer pixel rectangle <c>[X0, X1) × [Y0, Y1)</c>.</summary>
internal readonly record struct PixelRect(int X0, int Y0, int X1, int Y1)
{
    public int Width => Math.Max(0, X1 - X0);

    public int Height => Math.Max(0, Y1 - Y0);

    public bool IsEmpty => X1 <= X0 || Y1 <= Y0;

    public long Area => (long)Width * Height;

    public PixelRect Intersect(PixelRect other) =>
        new(Math.Max(X0, other.X0), Math.Max(Y0, other.Y0), Math.Min(X1, other.X1), Math.Min(Y1, other.Y1));

    /// <summary>The pixel rectangle covering the real rectangle (rounded outwards, clamped to <c>int</c>).</summary>
    public static PixelRect Enclosing(double minX, double minY, double maxX, double maxY) =>
        new(FloorClamp(minX), FloorClamp(minY), CeilingClamp(maxX), CeilingClamp(maxY));

    private static int FloorClamp(double value) => double.IsNaN(value) ? 0 : (int)Math.Clamp(Math.Floor(value), -1e9, 1e9);

    private static int CeilingClamp(double value) => double.IsNaN(value) ? 0 : (int)Math.Clamp(Math.Ceiling(value), -1e9, 1e9);
}

/// <summary>
/// Receives the coverage of a <see cref="ScanlineRasterizer"/> fill. Implemented by structs, so painting a shape (a page
/// of text fills thousands) allocates neither a closure nor a delegate.
/// </summary>
internal interface ICoverageSink
{
    /// <summary>Receives one row of anti-aliased coverage: <c>coverage[i]</c> (0..1) belongs to pixel <c>(x0 + i, y)</c>.</summary>
    void AddRow(int y, int x0, ReadOnlySpan<float> coverage);
}

/// <summary>
/// An anti-aliasing polygon scan converter. Each pixel row is sampled on <see cref="SubSamples"/> horizontal
/// sub-scanlines; on every sub-scanline the spans inside the polygon (by the non-zero or even-odd rule) are added
/// with exact fractional coverage at their ends. The result is accurate area coverage horizontally and
/// <see cref="SubSamples"/>-level coverage vertically, and edges on pixel boundaries are reproduced exactly.
/// </summary>
internal sealed class ScanlineRasterizer
{
    /// <summary>Sub-scanlines per pixel row.</summary>
    public const int SubSamples = 4;

    private const float SampleWeight = 1f / SubSamples;

    private readonly List<Edge> _edges = [];
    private readonly List<int> _active = [];
    private float[] _cover = new float[64];
    private float[] _delta = new float[64];
    private float[] _row = new float[64];
    private double[] _crossX = new double[16];
    private int[] _crossDir = new int[16];

    // The transformed points (x, y pairs) of the polygons being filled, and the end of each polygon in them.
    private readonly List<double> _points = [];
    private readonly List<int> _polygonEnds = [];

    /// <summary>The bounds of <paramref name="polygons"/>, rounded outwards to whole pixels.</summary>
    public static PixelRect Bounds(List<Polyline> polygons)
    {
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (Polyline polygon in polygons)
        {
            for (int i = 0; i < polygon.Count; i++)
            {
                minX = Math.Min(minX, polygon.X(i));
                maxX = Math.Max(maxX, polygon.X(i));
                minY = Math.Min(minY, polygon.Y(i));
                maxY = Math.Max(maxY, polygon.Y(i));
            }
        }

        return minX > maxX ? default : PixelRect.Enclosing(minX, minY, maxX, maxY);
    }

    /// <summary>
    /// Scan-converts <paramref name="polygons"/> (each implicitly closed) inside <paramref name="clip"/> and calls
    /// <paramref name="sink"/> for every row that has coverage.
    /// </summary>
    /// <exception cref="DocuNet.Imaging.ImageCodecException">The work exceeds <paramref name="budget"/>.</exception>
    public void Fill<TSink>(List<Polyline> polygons, FillRule rule, PixelRect clip, RenderBudget budget, TSink sink)
        where TSink : struct, ICoverageSink
    {
        PixelRect area = Bounds(polygons).Intersect(clip);
        if (area.IsEmpty)
        {
            return;
        }

        BuildEdges(polygons, area);
        Scan(rule, area, budget, sink);
    }

    /// <summary>
    /// Like <see cref="Fill{TSink}(List{Polyline}, FillRule, PixelRect, RenderBudget, TSink)"/> for polygons that are first
    /// mapped to device space by <paramref name="transform"/>: the same coverage and the same work as filling
    /// <see cref="Polyline.Transform"/> copies, without allocating them.
    /// </summary>
    /// <exception cref="DocuNet.Imaging.ImageCodecException">The work exceeds <paramref name="budget"/>.</exception>
    public void Fill<TSink>(List<Polyline> polygons, PdfMatrix transform, FillRule rule, PixelRect clip, RenderBudget budget, TSink sink)
        where TSink : struct, ICoverageSink
    {
        PixelRect area = TransformPoints(polygons, transform).Intersect(clip);
        if (area.IsEmpty)
        {
            return;
        }

        BuildEdgesFromPoints(area);
        Scan(rule, area, budget, sink);
    }

    /// <summary>Scan-converts <see cref="_edges"/> inside <paramref name="area"/>.</summary>
    private void Scan<TSink>(FillRule rule, PixelRect area, RenderBudget budget, TSink sink)
        where TSink : struct, ICoverageSink
    {
        if (_edges.Count == 0)
        {
            return;
        }

        budget.AddWork(SortWork(_edges.Count)); // BuildEdges sorted them: O(n log n)
        int width = area.Width;
        EnsureCapacity(width + 2);
        _active.Clear();
        int nextEdge = 0;

        for (int y = area.Y0; y < area.Y1; y++)
        {
            Array.Clear(_cover, 0, width + 2);
            Array.Clear(_delta, 0, width + 2);
            int touchedMin = int.MaxValue, touchedMax = -1;
            long work = width;

            for (int s = 0; s < SubSamples; s++)
            {
                double sampleY = y + ((s + 0.5) / SubSamples);
                while (nextEdge < _edges.Count && _edges[nextEdge].Y0 <= sampleY)
                {
                    _active.Add(nextEdge++);
                }

                int crossings = CollectCrossings(sampleY);
                work += SortWork(crossings) + _active.Count; // CollectCrossings sorts them: O(n log n)
                AccumulateSpans(crossings, rule, area.X0, width, ref touchedMin, ref touchedMax);
            }

            budget.AddWork(work);
            if (touchedMax < touchedMin)
            {
                if (_active.Count == 0 && nextEdge >= _edges.Count)
                {
                    break; // nothing left below
                }

                continue;
            }

            EmitRow(y, area.X0, width, touchedMin, touchedMax, sink);
        }
    }

    /// <summary>The work of sorting <paramref name="count"/> items: n log2 n comparisons.</summary>
    internal static long SortWork(int count) => (long)count * (1 + System.Numerics.BitOperations.Log2((uint)count + 1));

    private void BuildEdges(List<Polyline> polygons, PixelRect area)
    {
        _edges.Clear();
        foreach (Polyline polygon in polygons)
        {
            int n = polygon.Count;
            if (n < 2)
            {
                continue;
            }

            for (int i = 0; i < n; i++)
            {
                int j = i + 1 == n ? 0 : i + 1;
                AddEdge(polygon.X(i), polygon.Y(i), polygon.X(j), polygon.Y(j), area);
            }
        }

        SortEdges();
    }

    /// <summary>Fills <see cref="_points"/> with the transformed polygons and returns their <see cref="Bounds"/>.</summary>
    private PixelRect TransformPoints(List<Polyline> polygons, PdfMatrix transform)
    {
        _points.Clear();
        _polygonEnds.Clear();
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (Polyline polygon in polygons)
        {
            for (int i = 0; i < polygon.Count; i++)
            {
                (double x, double y) = PdfPath.Transform(transform, polygon.X(i), polygon.Y(i));
                _points.Add(x);
                _points.Add(y);
                minX = Math.Min(minX, x);
                maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y);
                maxY = Math.Max(maxY, y);
            }

            _polygonEnds.Add(_points.Count);
        }

        return minX > maxX ? default : PixelRect.Enclosing(minX, minY, maxX, maxY);
    }

    /// <summary><see cref="BuildEdges"/> for the polygons in <see cref="_points"/>: the same edges in the same order.</summary>
    private void BuildEdgesFromPoints(PixelRect area)
    {
        _edges.Clear();
        ReadOnlySpan<double> points = CollectionsMarshal.AsSpan(_points);
        int start = 0;
        foreach (int end in _polygonEnds)
        {
            ReadOnlySpan<double> polygon = points[start..end];
            start = end;
            if (polygon.Length < 4)
            {
                continue; // fewer than two points
            }

            for (int i = 0; i < polygon.Length; i += 2)
            {
                int j = i + 2 == polygon.Length ? 0 : i + 2;
                AddEdge(polygon[i], polygon[i + 1], polygon[j], polygon[j + 1], area);
            }
        }

        SortEdges();
    }

    private void SortEdges() => _edges.Sort(static (a, b) => a.Y0.CompareTo(b.Y0));

    private void AddEdge(double xa, double ya, double xb, double yb, PixelRect area)
    {
        if (!double.IsFinite(xa) || !double.IsFinite(ya) || !double.IsFinite(xb) || !double.IsFinite(yb))
        {
            return; // non-finite coordinates have no position to scan-convert
        }

        if (Math.Abs(yb - ya) <= 1e-12)
        {
            return; // horizontal edges never cross a sub-scanline
        }

        int dir = yb > ya ? 1 : -1;
        if (dir < 0)
        {
            (xa, xb) = (xb, xa);
            (ya, yb) = (yb, ya);
        }

        if (yb <= area.Y0 || ya >= area.Y1)
        {
            return; // entirely above or below the area
        }

        double slope = (xb - xa) / (yb - ya);
        if (!double.IsFinite(slope))
        {
            return;
        }

        _edges.Add(new Edge(xa, ya, yb, slope, dir));
    }

    /// <summary>Finds where the active edges cross <paramref name="sampleY"/>, sorted by x; drops finished edges.</summary>
    private int CollectCrossings(double sampleY)
    {
        int count = 0;
        int write = 0;
        for (int i = 0; i < _active.Count; i++)
        {
            int index = _active[i];
            Edge edge = _edges[index];
            if (edge.Y1 <= sampleY)
            {
                continue; // finished: not copied back
            }

            _active[write++] = index;
            if (edge.Y0 > sampleY)
            {
                continue;
            }

            if (count == _crossX.Length)
            {
                Array.Resize(ref _crossX, count * 2);
                Array.Resize(ref _crossDir, count * 2);
            }

            _crossX[count] = edge.X0 + ((sampleY - edge.Y0) * edge.Slope);
            _crossDir[count] = edge.Dir;
            count++;
        }

        _active.RemoveRange(write, _active.Count - write);
        Array.Sort(_crossX, _crossDir, 0, count);
        return count;
    }

    /// <summary>Walks the sorted crossings and adds every inside span to the row accumulators.</summary>
    private void AccumulateSpans(int crossings, FillRule rule, int x0, int width, ref int touchedMin, ref int touchedMax)
    {
        int winding = 0;
        double spanStart = 0;
        for (int k = 0; k < crossings; k++)
        {
            bool wasInside = IsInside(winding, rule);
            winding += _crossDir[k];
            bool isInside = IsInside(winding, rule);
            if (!wasInside && isInside)
            {
                spanStart = _crossX[k];
            }
            else if (wasInside && !isInside)
            {
                AddSpan(spanStart - x0, _crossX[k] - x0, width, ref touchedMin, ref touchedMax);
            }
        }
    }

    private static bool IsInside(int winding, FillRule rule) => rule == FillRule.NonZero ? winding != 0 : (winding & 1) != 0;

    /// <summary>
    /// Adds a span <c>[a, b)</c> (local pixel coordinates) of one sub-scanline: partial cells get their exact
    /// fraction, whole cells go into a difference array that <see cref="EmitRow{TSink}"/> integrates.
    /// </summary>
    private void AddSpan(double a, double b, int width, ref int touchedMin, ref int touchedMax)
    {
        a = Math.Clamp(a, 0, width);
        b = Math.Clamp(b, 0, width);
        if (double.IsNaN(a) || double.IsNaN(b) || b <= a)
        {
            return;
        }

        int ia = (int)a;
        int ib = (int)b;
        if (ia == ib)
        {
            _cover[ia] += (float)((b - a) * SampleWeight);
        }
        else
        {
            _cover[ia] += (float)((ia + 1 - a) * SampleWeight);
            _delta[ia + 1] += SampleWeight;
            _delta[ib] -= SampleWeight;
            _cover[ib] += (float)((b - ib) * SampleWeight);
        }

        touchedMin = Math.Min(touchedMin, ia);
        touchedMax = Math.Max(touchedMax, Math.Min(ib, width - 1));
    }

    private void EmitRow<TSink>(int y, int x0, int width, int touchedMin, int touchedMax, TSink sink)
        where TSink : struct, ICoverageSink
    {
        float running = 0;
        for (int i = 0; i < touchedMin; i++)
        {
            running += _delta[i];
        }

        int count = Math.Min(touchedMax, width - 1) - touchedMin + 1;
        for (int i = 0; i < count; i++)
        {
            int cell = touchedMin + i;
            running += _delta[cell];
            _row[i] = Math.Clamp(_cover[cell] + running, 0f, 1f);
        }

        sink.AddRow(y, x0 + touchedMin, _row.AsSpan(0, count));
    }

    private void EnsureCapacity(int size)
    {
        if (_cover.Length < size)
        {
            int capacity = Math.Max(size, _cover.Length * 2);
            _cover = new float[capacity];
            _delta = new float[capacity];
            _row = new float[capacity];
        }
    }

    /// <summary>An edge from <c>(X0, Y0)</c> downwards to <c>Y1</c>; <see cref="Dir"/> is +1 if the original went down.</summary>
    private readonly record struct Edge(double X0, double Y0, double Y1, double Slope, int Dir);
}
