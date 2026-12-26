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

    /// <summary>The work of <c>Fill</c> for the two edges of a rectangle, before its rows.</summary>
    public static readonly long RectangleWork = SortWork(2);

    /// <summary>The work of <c>Fill</c> for each sub-scanline that crosses a rectangle.</summary>
    public static readonly long RectangleSampleWork = SortWork(2) + 2;

    private const float SampleWeight = 1f / SubSamples;

    /// <summary>Fewer pixels without coverage than this are emitted like any others.</summary>
    private const int MinGap = 16;

    /// <summary>The number of pixels without edges that are given their coverage together.</summary>
    private const int RunLength = 64;

    /// <summary>Rows with fewer pixels per crossing than this are not searched for gaps.</summary>
    private const int MinPixelsPerCrossing = 16;

    /// <summary>More crossings than this are left to the general sort.</summary>
    private const int MaxInsertionSort = 16;

    /// <summary>More active edges than this are followed one sub-scanline at a time, which needs a quarter of the memory.</summary>
    private const int MaxRowCrossings = 4096;

    private readonly List<Edge> _edges = [];
    private readonly List<int> _active = [];
    private float[] _cover = new float[64];
    private float[] _delta = new float[64];
    private float[] _row = new float[64];
    private bool _abandoned;
    private double[] _crossX = new double[16];
    private int[] _crossDir = new int[16];
    private double[] _rowX = new double[16 * SubSamples];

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
        StartRows();
        _active.Clear();
        int nextEdge = 0;
        int y = area.Y0 - 1;
        CoveredRow row = CoveredRow.Empty;
        int touchedMin, touchedMax = -1; // the pixels of row y emitted last

        while (true)
        {
            if (touchedMax < row.Max)
            {
                touchedMin = NextCovered(touchedMax + 1, row.Max); // the rest of the row, after a gap
            }
            else
            {
                do
                {
                    ClearCells(row.Min, row.Max);
                    if (++y == area.Y1)
                    {
                        _abandoned = false;
                        return;
                    }

                    row = AccumulateRow(y, rule, area, budget, ref nextEdge);
                    if (row.IsEmpty && _active.Count == 0 && nextEdge >= _edges.Count)
                    {
                        _abandoned = false;
                        return; // nothing left below
                    }
                }
                while (row.IsEmpty);

                touchedMin = row.Min;
            }

            touchedMax = FindGap(touchedMin, row);

            EmitRow(y, area.X0, width, touchedMin, touchedMax, sink);
        }
    }

    /// <summary>
    /// The coverage that <c>Fill</c> gives one row of a rectangle whose sides are at <paramref name="left"/> and
    /// <paramref name="right"/> (pixels from the first of <paramref name="width"/> columns) when
    /// <paramref name="samples"/> of the row's sub-scanlines cross it. Every pixel but the first and the last has the same
    /// coverage. The span is valid until the next call.
    /// </summary>
    /// <param name="left">The left side.</param>
    /// <param name="right">The right side.</param>
    /// <param name="width">The number of columns.</param>
    /// <param name="samples">The number of sub-scanlines inside the rectangle (see <see cref="CountSamples"/>).</param>
    /// <param name="start">The column of the first value.</param>
    public ReadOnlySpan<float> RectangleRow(double left, double right, int width, int samples, out int start)
    {
        EnsureCapacity(width + 2);
        StartRows();
        int touchedMin = int.MaxValue, touchedMax = -1;
        for (int s = 0; s < samples; s++)
        {
            AddSpan(left, right, width, ref touchedMin, ref touchedMax);
        }

        if (touchedMax < touchedMin)
        {
            _abandoned = false;
            start = 0;
            return default; // no width, or no sub-scanline inside
        }

        start = touchedMin;
        int count = touchedMax - touchedMin + 1;
        IntegrateRow(touchedMin, count);
        ClearCells(touchedMin, touchedMax);
        _abandoned = false;
        return _row.AsSpan(0, count);
    }

    /// <summary>False for a side between <paramref name="ya"/> and <paramref name="yb"/> that is horizontal: it never crosses a sub-scanline.</summary>
    public static bool IsEdge(double ya, double yb) => Math.Abs(yb - ya) > 1e-12;

    /// <summary>The number of sub-scanlines of row <paramref name="y"/> in <c>[minY, maxY)</c>.</summary>
    public static int CountSamples(int y, double minY, double maxY)
    {
        int count = 0;
        for (int s = 0; s < SubSamples; s++)
        {
            double sampleY = SampleY(y, s);
            count += minY <= sampleY && sampleY < maxY ? 1 : 0;
        }

        return count;
    }

    /// <summary>Adds the coverage of row <paramref name="y"/> to the accumulators.</summary>
    private CoveredRow AccumulateRow(int y, FillRule rule, PixelRect area, RenderBudget budget, ref int nextEdge)
    {
        int width = area.Width;
        int touchedMin = int.MaxValue, touchedMax = -1;
        int rowCrossings = 0;
        long work = width;

        if (CollectRowCrossings(y, nextEdge))
        {
            int crossings = _active.Count;
            for (int s = 0; s < SubSamples; s++)
            {
                TakeSample(s);
                AccumulateSpans(crossings, rule, area.X0, width, ref touchedMin, ref touchedMax);
            }

            budget.AddWork(work + (SubSamples * (SortWork(crossings) + crossings)));
            return touchedMax < touchedMin ? CoveredRow.Empty : new CoveredRow(touchedMin, touchedMax, crossings * SubSamples);
        }

        for (int s = 0; s < SubSamples; s++)
        {
            double sampleY = SampleY(y, s);
            while (nextEdge < _edges.Count && _edges[nextEdge].Y0 <= sampleY)
            {
                _active.Add(nextEdge++);
            }

            int crossings = CollectCrossings(sampleY);
            rowCrossings += crossings;
            work += SortWork(crossings) + _active.Count; // CollectCrossings sorts them: O(n log n)
            AccumulateSpans(crossings, rule, area.X0, width, ref touchedMin, ref touchedMax);
        }

        budget.AddWork(work);
        return touchedMax < touchedMin ? CoveredRow.Empty : new CoveredRow(touchedMin, touchedMax, rowCrossings);
    }

    /// <summary>
    /// The last pixel to emit before the next gap (<see cref="MinGap"/> or more pixels without coverage) after
    /// <paramref name="first"/>: the inside of an outline is mostly gap. Rows of one span (lines, convex shapes) and rows with
    /// many crossings are not worth searching.
    /// </summary>
    private int FindGap(int first, CoveredRow row)
    {
        if (row.Crossings <= 2 * SubSamples || (long)row.Crossings * MinPixelsPerCrossing > row.Max - first)
        {
            return row.Max;
        }

        float running = _delta[first];
        int i = first + 1;
        while (i + MinGap < row.Max)
        {
            if (running > 0)
            {
                int change = Bits(_delta.AsSpan(i, row.Max - i)).IndexOfAnyExcept(0); // covered at least until there
                if (change < 0)
                {
                    break;
                }

                i += change;
            }
            else if (!Bits(_cover.AsSpan(i, MinGap)).ContainsAnyExcept(0) && !Bits(_delta.AsSpan(i, MinGap)).ContainsAnyExcept(0))
            {
                return i - 1;
            }

            running += _delta[i++];
        }

        return row.Max;
    }

    /// <summary>The first covered pixel after a gap; a span always covers a part of its first one.</summary>
    private int NextCovered(int first, int last)
    {
        int skipped = Bits(_cover.AsSpan(first, last - first)).IndexOfAnyExcept(0);
        return skipped < 0 ? last : first + skipped;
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

        if (!IsEdge(ya, yb))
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
        SortCrossings(_crossX.AsSpan(0, count), _crossDir.AsSpan(0, count));
        return count;
    }

    /// <summary>
    /// Finds where the active edges cross all sub-scanlines of row <paramref name="y"/>, in one pass. False, with nothing
    /// changed, when an edge starts or ends in the row, or when there are too many to keep them for the whole row.
    /// </summary>
    private bool CollectRowCrossings(int y, int nextEdge)
    {
        ReadOnlySpan<Edge> edges = CollectionsMarshal.AsSpan(_edges);
        ReadOnlySpan<int> active = CollectionsMarshal.AsSpan(_active);
        double first = SampleY(y, 0), last = SampleY(y, SubSamples - 1);
        if (active.IsEmpty || active.Length > MaxRowCrossings || (nextEdge < edges.Length && edges[nextEdge].Y0 <= last))
        {
            return false;
        }

        foreach (int index in active)
        {
            if (edges[index].Y1 <= last || edges[index].Y0 > first)
            {
                return false;
            }
        }

        if (_crossX.Length < active.Length)
        {
            Array.Resize(ref _crossX, active.Length * 2);
            Array.Resize(ref _crossDir, active.Length * 2);
        }

        if (_rowX.Length < active.Length * SubSamples)
        {
            _rowX = new double[Math.Min(active.Length * 2, MaxRowCrossings) * SubSamples];
        }

        Span<double> rowX = _rowX.AsSpan(0, active.Length * SubSamples);
        for (int i = 0; i < active.Length; i++)
        {
            ref readonly Edge edge = ref edges[active[i]];
            Span<double> x = rowX.Slice(i * SubSamples, SubSamples);
            for (int s = 0; s < x.Length; s++)
            {
                x[s] = edge.X0 + ((SampleY(y, s) - edge.Y0) * edge.Slope);
            }
        }

        return true;
    }

    /// <summary>Takes the crossings of one sub-scanline from <see cref="CollectRowCrossings"/>, sorted by x.</summary>
    private void TakeSample(int sample)
    {
        ReadOnlySpan<Edge> edges = CollectionsMarshal.AsSpan(_edges);
        ReadOnlySpan<int> active = CollectionsMarshal.AsSpan(_active);
        Span<double> crossX = _crossX.AsSpan(0, active.Length);
        Span<int> crossDir = _crossDir.AsSpan(0, active.Length);
        for (int i = 0; i < active.Length; i++)
        {
            crossX[i] = _rowX[(i * SubSamples) + sample];
            crossDir[i] = edges[active[i]].Dir;
        }

        SortCrossings(crossX, crossDir);
    }

    /// <summary>
    /// Sorts the crossings by x. Most sub-scanlines have a few, for which a general sort is mostly overhead. Crossings at the
    /// same x end in the order <see cref="Array.Sort{TKey, TValue}(TKey[], TValue[])"/> gives them: another order splits the spans
    /// differently, and their coverage is rounded differently.
    /// </summary>
    private static void SortCrossings(Span<double> x, Span<int> dir)
    {
        if (x.Length > MaxInsertionSort)
        {
            x.Sort(dir);
        }
        else if (x.Length == 3)
        {
            SwapIfGreater(x, dir, 0, 1);
            SwapIfGreater(x, dir, 0, 2);
            SwapIfGreater(x, dir, 1, 2);
        }
        else
        {
            for (int i = 1; i < x.Length; i++)
            {
                double key = x[i];
                int value = dir[i];
                int j = i;
                for (; j > 0 && key < x[j - 1]; j--)
                {
                    x[j] = x[j - 1];
                    dir[j] = dir[j - 1];
                }

                x[j] = key;
                dir[j] = value;
            }
        }
    }

    private static void SwapIfGreater(Span<double> x, Span<int> dir, int i, int j)
    {
        if (x[i] > x[j])
        {
            (x[i], x[j]) = (x[j], x[i]);
            (dir[i], dir[j]) = (dir[j], dir[i]);
        }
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
        int count = Math.Min(touchedMax, width - 1) - touchedMin + 1;
        IntegrateRow(touchedMin, count);

        sink.AddRow(y, x0 + touchedMin, _row.AsSpan(0, count));
    }

    /// <summary>
    /// Turns the accumulators into the coverage of <paramref name="count"/> cells, in <see cref="_row"/>. No span reaches
    /// left of <paramref name="first"/>, so there is nothing to carry over from there.
    /// </summary>
    private void IntegrateRow(int first, int count)
    {
        Span<float> row = _row.AsSpan(0, count);
        ReadOnlySpan<float> cover = _cover.AsSpan(first, row.Length);
        ReadOnlySpan<float> delta = _delta.AsSpan(first, row.Length);
        float running = 0;
        int i = 0;
        while (i < row.Length)
        {
            int end = Math.Min(i + RunLength, row.Length);
            if (end - i == RunLength && !Bits(cover[i..end]).ContainsAnyExcept(0) && !Bits(delta[i..end]).ContainsAnyExcept(0))
            {
                row[i..end].Fill(Math.Min(running, 1f)); // inside or outside of the shape
                i = end;
                continue;
            }

            for (; i < end; i++)
            {
                running += delta[i];
                row[i] = Math.Clamp(cover[i] + running, 0f, 1f);
            }
        }
    }

    /// <summary>
    /// The accumulators as integers, to search them for anything but zero: a search for a float is not vectorized. A negative
    /// zero counts as something, which only makes its pixels take the path of any other.
    /// </summary>
    private static ReadOnlySpan<int> Bits(ReadOnlySpan<float> values) => MemoryMarshal.Cast<float, int>(values);

    private static double SampleY(int y, int sample) => y + ((sample + 0.5) / SubSamples);

    /// <summary>
    /// Every row leaves the accumulators empty for the next, unless an exception (a limit, a cancellation) ended the last
    /// shape halfway: then they are emptied here.
    /// </summary>
    private void StartRows()
    {
        if (_abandoned)
        {
            Array.Clear(_cover);
            Array.Clear(_delta);
        }

        _abandoned = true; // until the shape is finished
    }

    /// <summary>Empties the accumulators from <paramref name="first"/> up to the cell after <paramref name="last"/>, where a span may end.</summary>
    private void ClearCells(int first, int last)
    {
        Array.Clear(_cover, first, last - first + 2);
        Array.Clear(_delta, first, last - first + 2);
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

    /// <summary>The first and the last pixel of a row that a span reaches, and how many crossings the row has.</summary>
    private readonly record struct CoveredRow(int Min, int Max, int Crossings)
    {
        public static CoveredRow Empty => new(0, -1, 0);

        public bool IsEmpty => Max < Min;
    }

    /// <summary>An edge from <c>(X0, Y0)</c> downwards to <c>Y1</c>; <see cref="Dir"/> is +1 if the original went down.</summary>
    private readonly record struct Edge(double X0, double Y0, double Y1, double Slope, int Dir);
}
