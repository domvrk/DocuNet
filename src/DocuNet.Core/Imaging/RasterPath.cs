using System.Numerics;

namespace DocuNet.Core.Imaging;

/// <summary>
/// A set of closed regions in pixel space (y down, pixel (x, y) spans <c>[x, x + 1) × [y, y + 1)</c>) for one
/// <c>width</c> x <c>height</c> target, with builders for the shapes <see cref="RasterCanvas"/> draws and an
/// anti-aliased scanline rasterizer.
/// </summary>
/// <remarks>
/// <para>
/// Polygons and rectangles are stored as straight edges. Ellipses, rounded rectangles and round-pen stroke segments
/// (capsules) are stored analytically: on each sample row their exact horizontal span is solved in closed form, so they
/// are exact to machine precision at any radius and need no flattening (no memory proportional to their size).
/// </para>
/// <para>
/// Coverage is computed with <see cref="SubScanlines"/> sample rows per pixel row; along each sample row the covered
/// spans are accumulated with exact fractional horizontal extents, so vertical edges are exact and every edge is
/// accurate to 1/16 of a pixel. Coverage is clipped to the target, so any finite coordinates work: shapes and edges
/// that cannot touch the target are discarded when they are added, and stroke segments are clipped to the target's
/// neighborhood first (see <see cref="AddCapsule"/>), so drawing far outside a small target allocates nothing.
/// </para>
/// <para>
/// Every analytic shape, like <see cref="AddRectangle"/>, contributes winding −1 inside it, so filling several of them
/// with <see cref="FillRule.NonZero"/> paints their exact union (overlapping parts are never painted twice), and
/// nesting two of them with <see cref="FillRule.EvenOdd"/> cuts a hole.
/// </para>
/// </remarks>
internal sealed class RasterPath
{
    /// <summary>Sample rows per pixel row.</summary>
    public const int SubScanlines = 16;

    private readonly int _width;
    private readonly int _height;
    private Edge[] _edges = [];
    private int _count;
    private Shape[] _shapes = [];
    private int _shapeCount;

    /// <summary>Creates an empty path for a <paramref name="width"/> x <paramref name="height"/> target.</summary>
    public RasterPath(int width, int height)
    {
        _width = width;
        _height = height;
    }

    /// <summary>Adds the closed polygon through <paramref name="points"/> (the last point connects back to the first).</summary>
    public void AddPolygon(ReadOnlySpan<(double X, double Y)> points)
    {
        if (points.Length < 2)
        {
            return;
        }

        double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
        for (int i = 0; i < points.Length; i++)
        {
            (double px, double py) = points[i];
            if (px < minX) minX = px;
            if (px > maxX) maxX = px;
            if (py < minY) minY = py;
            if (py > maxY) maxY = py;
        }

        if (maxX <= 0 || minX >= _width || maxY <= 0 || minY >= _height)
        {
            return;
        }

        for (int i = 0; i < points.Length; i++)
        {
            (double x0, double y0) = points[i];
            (double x1, double y1) = points[(i + 1) % points.Length];
            AddEdge(x0, y0, x1, y1);
        }
    }

    /// <summary>Adds an axis-aligned rectangle (clockwise on screen: winding −1 inside).</summary>
    public void AddRectangle(double x, double y, double width, double height)
    {
        AddEdge(x, y, x + width, y);
        AddEdge(x + width, y, x + width, y + height);
        AddEdge(x + width, y + height, x, y + height);
        AddEdge(x, y + height, x, y);
    }

    /// <summary>Adds the ellipse <c>(x − cx)² / rx² + (y − cy)² / ry² ≤ 1</c> (nothing when a radius is not positive).</summary>
    public void AddEllipse(double centerX, double centerY, double radiusX, double radiusY)
    {
        if (radiusX <= 0 || radiusY <= 0)
        {
            return;
        }

        AddShape(new Shape(
            ShapeKind.Ellipse, centerX, centerY, radiusX, radiusY, 0, 0, 0, 0,
            centerX - radiusX, centerX + radiusX, centerY - radiusY, centerY + radiusY));
    }

    /// <summary>Adds a disc.</summary>
    public void AddCircle(double centerX, double centerY, double radius) => AddEllipse(centerX, centerY, radius, radius);

    /// <summary>Adds a rectangle with quarter-circle corners (the radius is clamped to half the shorter side).</summary>
    public void AddRoundedRectangle(double x, double y, double width, double height, double radius)
    {
        if (width <= 0 || height <= 0)
        {
            return;
        }

        radius = Math.Min(radius, Math.Min(width, height) / 2);
        if (radius <= 0)
        {
            AddRectangle(x, y, width, height);
            return;
        }

        AddShape(new Shape(
            ShapeKind.RoundedRectangle, x, y, width, height, radius, 0, 0, 0,
            x, x + width, y, y + height));
    }

    /// <summary>
    /// Adds the segment from (<paramref name="x0"/>, <paramref name="y0"/>) to (<paramref name="x1"/>, <paramref name="y1"/>)
    /// stroked with a round pen of <paramref name="radius"/> (a stadium; a disc for a zero-length segment).
    /// </summary>
    /// <remarks>
    /// The segment is re-expressed relative to the target's center <c>O</c> as <c>O + c · n + s · u</c> (unit direction
    /// <c>u</c>, normal <c>n</c>, signed distance <c>c</c> of the line from <c>O</c>) and its parameter range is clipped
    /// to <c>|s| ≤ R</c>, with <c>R</c> the pen radius plus the target's half-diagonal plus one: every point of the
    /// target is within the half-diagonal of <c>O</c>, so any segment point within the pen radius of it has
    /// <c>|s| &lt; R</c>, and the clipped capsule covers the target exactly as the original does. A segment that
    /// misses the target by more than the pen radius is dropped. Only the line's distance from the center is subject to
    /// the rounding of the input coordinates; no intermediate overflows for any finite input.
    /// </remarks>
    public void AddCapsule(double x0, double y0, double x1, double y1, double radius)
    {
        if (radius <= 0)
        {
            return;
        }

        // Halved differences never overflow; the unit direction is exact to rounding.
        double hx = (x1 * 0.5) - (x0 * 0.5);
        double hy = (y1 * 0.5) - (y0 * 0.5);
        double halfLength = double.Hypot(hx, hy);
        if (halfLength <= 0)
        {
            AddCircle(x0, y0, radius);
            return;
        }

        double ux = hx / halfLength;
        double uy = hy / halfLength;
        double ox = _width * 0.5;
        double oy = _height * 0.5;
        double reach = radius + double.Hypot(ox, oy) + 1;

        // Compute the signed distance c from whichever endpoint is closer to the canvas center, avoiding catastrophic
        // cancellation when one endpoint is huge (e.g. 1e20) and the other lies near the canvas.
        bool useFirst = Math.Max(Math.Abs(x0 - ox), Math.Abs(y0 - oy)) <= Math.Max(Math.Abs(x1 - ox), Math.Abs(y1 - oy));
        double c = useFirst
            ? (ux * (y0 - oy)) - (uy * (x0 - ox))
            : (ux * (y1 - oy)) - (uy * (x1 - ox));
        if (Math.Abs(c) > reach)
        {
            return; // the whole line is farther than the pen from the target 
        }

        double s0 = Math.Max((ux * (x0 - ox)) + (uy * (y0 - oy)), -reach);
        double s1 = Math.Min((ux * (x1 - ox)) + (uy * (y1 - oy)), reach);
        if (s0 > s1)
        {
            return; // the segment ends before (or starts after) the part of its line near the target
        }

        double baseX = ox - (c * uy);
        double baseY = oy + (c * ux);
        double ax = baseX + (s0 * ux);
        double ay = baseY + (s0 * uy);
        double bx = baseX + (s1 * ux);
        double by = baseY + (s1 * uy);
        if (s1 - s0 <= 0)
        {
            AddCircle(ax, ay, radius);
            return;
        }

        AddShape(new Shape(
            ShapeKind.Capsule, ax, ay, bx, by, radius, ux, uy, s1 - s0,
            Math.Min(ax, bx) - radius, Math.Max(ax, bx) + radius, Math.Min(ay, by) - radius, Math.Max(ay, by) + radius));
    }

    /// <summary>Adds the polyline stroked with a round pen (round caps and joins), closing it when <paramref name="closed"/> is set.</summary>
    public void AddStroke(ReadOnlySpan<(double X, double Y)> points, double radius, bool closed)
    {
        if (points.Length == 0)
        {
            return;
        }

        if (points.Length == 1)
        {
            AddCircle(points[0].X, points[0].Y, radius);
            return;
        }

        int segments = closed && points.Length > 2 ? points.Length : points.Length - 1;
        for (int i = 0; i < segments; i++)
        {
            (double x0, double y0) = points[i];
            (double x1, double y1) = points[(i + 1) % points.Length];
            AddCapsule(x0, y0, x1, y1, radius);
        }
    }

    /// <summary>
    /// Whether the box <c>[minX, maxX] × [minY, maxY]</c> can touch the target. Boxes entirely outside it are skipped
    /// by every builder: an analytic shape adds a balanced pair of crossings on each sample row, so dropping one that
    /// lies wholly beside, above or below the target never changes the winding inside it.
    /// </summary>
    public bool MayTouchTarget(double minX, double maxX, double minY, double maxY) =>
        maxX > 0 && minX < _width && maxY > 0 && minY < _height;

    private void AddShape(in Shape shape)
    {
        if (!MayTouchTarget(shape.MinX, shape.MaxX, shape.MinY, shape.MaxY))
        {
            return;
        }

        if (_shapeCount == _shapes.Length)
        {
            Array.Resize(ref _shapes, Math.Max(8, _shapes.Length * 2));
        }

        _shapes[_shapeCount++] = shape;
    }

    private void AddEdge(double x0, double y0, double x1, double y1)
    {
        if (Math.Abs(y1 - y0) < double.Epsilon)
        {
            return; // horizontal edges never cross a sample row
        }

        if (Math.Max(y0, y1) <= 0 || Math.Min(y0, y1) >= _height)
        {
            return; // never crosses a sample row of the target
        }

        if (_count == _edges.Length)
        {
            Array.Resize(ref _edges, Math.Max(16, _edges.Length * 2));
        }

        _edges[_count++] = y0 < y1
            ? new Edge(x0, y0, x1, y1, 1)
            : new Edge(x1, y1, x0, y0, -1);
    }

    /// <summary>
    /// Rasterizes the path with <paramref name="rule"/> into the target and paints the covered pixels with
    /// <paramref name="painter"/>, each pixel once.
    /// </summary>
    public void Fill(FillRule rule, RasterPainter painter)
    {
        if (_count == 0 && _shapeCount == 0)
        {
            return;
        }

        double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
        for (int i = 0; i < _count; i++)
        {
            ref readonly Edge e = ref _edges[i];
            minX = Math.Min(minX, Math.Min(e.X0, e.X1));
            maxX = Math.Max(maxX, Math.Max(e.X0, e.X1));
            minY = Math.Min(minY, e.Y0);
            maxY = Math.Max(maxY, e.Y1);
        }

        for (int i = 0; i < _shapeCount; i++)
        {
            ref readonly Shape s = ref _shapes[i];
            minX = Math.Min(minX, s.MinX);
            maxX = Math.Max(maxX, s.MaxX);
            minY = Math.Min(minY, s.MinY);
            maxY = Math.Max(maxY, s.MaxY);
        }

        if (double.IsNaN(minX) || double.IsNaN(maxX) || double.IsNaN(minY) || double.IsNaN(maxY))
        {
            return; // only reachable through coordinates so large that their arithmetic overflowed
        }

        int left = (int)Math.Max(0, Math.Floor(Math.Max(minX, -1)));
        int right = (int)Math.Min(_width, Math.Ceiling(Math.Min(maxX, _width + 1.0)));
        int top = (int)Math.Max(0, Math.Floor(Math.Max(minY, -1)));
        int bottom = (int)Math.Min(_height, Math.Ceiling(Math.Min(maxY, _height + 1.0)));
        if (left >= right || top >= bottom)
        {
            return;
        }

        Edge[] edges = _edges;
        Array.Sort(edges, 0, _count, EdgeTopComparer.Instance);
        Shape[] shapes = _shapes;
        Array.Sort(shapes, 0, _shapeCount, ShapeTopComparer.Instance);

        int span = right - left;
        float[] cover = new float[span];
        float[] delta = new float[span + 1]; // the last one only takes the ends of spans that reach the right edge
        ulong[] touched = new ulong[(span >> 6) + 1];
        int[] active = new int[Math.Clamp(_count, 1, 64)];
        int activeCount = 0;
        int[] activeShapes = new int[Math.Clamp(_shapeCount, 1, 64)];
        int activeShapeCount = 0;
        double[] crossX = new double[16];
        int[] crossDir = new int[16];
        const float Weight = 1f / SubScanlines;
        SpanUnion? union = rule == FillRule.NonZero && _count == 0 && _shapeCount > 1 ? new SpanUnion(_shapeCount) : null;

        int next = 0;
        int nextShape = 0;
        for (int y = top; y < bottom; y++)
        {
            bool any = false;
            for (int s = 0; s < SubScanlines; s++)
            {
                double sampleY = y + ((s + 0.5) / SubScanlines);
                while (next < _count && edges[next].Y0 <= sampleY)
                {
                    if (activeCount == active.Length)
                    {
                        Array.Resize(ref active, active.Length * 2);
                    }

                    active[activeCount++] = next++;
                }

                while (nextShape < _shapeCount && shapes[nextShape].MinY <= sampleY)
                {
                    if (activeShapeCount == activeShapes.Length)
                    {
                        Array.Resize(ref activeShapes, activeShapes.Length * 2);
                    }

                    union?.Add(nextShape);
                    activeShapes[activeShapeCount++] = nextShape++;
                }

                int crossings = 0;
                for (int k = activeCount - 1; k >= 0; k--)
                {
                    ref readonly Edge e = ref edges[active[k]];
                    if (e.Y1 <= sampleY)
                    {
                        active[k] = active[--activeCount];
                        continue;
                    }

                    EnsureCrossings(ref crossX, ref crossDir, crossings + 1);
                    double t = ((sampleY * 0.5) - (e.Y0 * 0.5)) / ((e.Y1 * 0.5) - (e.Y0 * 0.5));
                    crossX[crossings] = ((1.0 - t) * e.X0) + (t * e.X1);
                    crossDir[crossings] = e.Direction;
                    crossings++;
                }

                for (int k = activeShapeCount - 1; k >= 0; k--)
                {
                    int index = activeShapes[k];
                    ref readonly Shape shape = ref shapes[index];
                    if (shape.MaxY <= sampleY)
                    {
                        union?.Remove(index);
                        activeShapes[k] = activeShapes[--activeShapeCount];
                        continue;
                    }

                    if (!shape.Span(sampleY, out double xa, out double xb))
                    {
                        union?.Hide(index);
                        continue;
                    }

                    union?.Set(index, xa, xb);
                    EnsureCrossings(ref crossX, ref crossDir, crossings + 2);
                    crossX[crossings] = xa;
                    crossDir[crossings] = -1;
                    crossX[crossings + 1] = xb;
                    crossDir[crossings + 1] = 1;
                    crossings += 2;
                }

                if (crossings < 2)
                {
                    continue;
                }

                if (union is not null && union.TryMerge())
                {
                    foreach ((double xa, double xb) in union.Merged)
                    {
                        any |= AddSpan(cover, delta, touched, left, right, xa, xb, Weight);
                    }

                    continue;
                }

                bool isSorted = crossings == 2 && crossX[0] <= crossX[1];
                if (!isSorted)
                {
                    Array.Sort(crossX, crossDir, 0, crossings);
                }

                int winding = 0;
                double start = 0;
                for (int k = 0; k < crossings; k++)
                {
                    bool wasInside = IsInside(rule, winding);
                    winding += crossDir[k];
                    bool isInside = IsInside(rule, winding);
                    if (!wasInside && isInside)
                    {
                        start = crossX[k];
                    }
                    else if (wasInside && !isInside)
                    {
                        any |= AddSpan(cover, delta, touched, left, right, start, crossX[k], Weight);
                    }
                }
            }

            if (any)
            {
                PaintRow(painter, y, left, cover, delta, touched);
            }
        }

        painter.Complete();
    }

    /// <summary>
    /// Adds up the cells of one row, paints it and clears it again. Between two touched cells the coverage stays the same:
    /// it is a sum of whole sample weights, which are exact.
    /// </summary>
    private static void PaintRow(RasterPainter painter, int y, int left, float[] cover, float[] delta, ulong[] touched)
    {
        float run = 0;
        int end = 0; // of what is painted
        for (int start = NextTouched(touched, 0); start < cover.Length; start = NextTouched(touched, end))
        {
            if (run > 0)
            {
                painter.PaintRun(y, left + end, start - end, run);
            }

            end = start;
            do
            {
                run += delta[end];
                cover[end] += run;
                end++;
            }
            while (end < cover.Length && IsTouched(touched, end));

            painter.PaintCells(y, left + start, cover.AsSpan(start..end));
            Array.Clear(cover, start, end - start);
            Array.Clear(delta, start, end - start);
        }

        if (run > 0 && end < cover.Length)
        {
            painter.PaintRun(y, left + end, cover.Length - end, run);
        }

        Array.Clear(touched);
    }

    private static bool IsTouched(ulong[] touched, int cell) => (touched[cell >> 6] >> (cell & 63) & 1) != 0;

    /// <summary>The first touched cell at or after <paramref name="from"/>, or <see cref="int.MaxValue"/>.</summary>
    private static int NextTouched(ulong[] touched, int from)
    {
        int word = from >> 6;
        ulong bits = word < touched.Length ? touched[word] & (ulong.MaxValue << (from & 63)) : 0;
        while (bits == 0)
        {
            if (++word >= touched.Length)
            {
                return int.MaxValue;
            }

            bits = touched[word];
        }

        return (word << 6) + BitOperations.TrailingZeroCount(bits);
    }

    private static void EnsureCrossings(ref double[] crossX, ref int[] crossDir, int needed)
    {
        if (needed > crossX.Length)
        {
            int size = Math.Max(needed, crossX.Length * 2);
            Array.Resize(ref crossX, size);
            Array.Resize(ref crossDir, size);
        }
    }

    private static bool IsInside(FillRule rule, int winding) =>
        rule == FillRule.NonZero ? winding != 0 : (winding & 1) != 0;

    /// <summary>Adds <paramref name="weight"/> times the exact horizontal coverage of <c>[xa, xb)</c>, clipped to <c>[left, right)</c>, and marks the changed cells as touched.</summary>
    private static bool AddSpan(float[] cover, float[] delta, ulong[] touched, int left, int right, double xa, double xb, float weight)
    {
        xa = Math.Max(xa, left);
        xb = Math.Min(xb, right);
        if (xb <= xa || double.IsNaN(xa) || double.IsNaN(xb))
        {
            return false;
        }

        double a = xa - left;
        double b = xb - left;
        int ia = (int)a;
        int ib = (int)b;
        if (ia == ib)
        {
            touched[ia >> 6] |= 1UL << (ia & 63);
            cover[ia] += (float)(b - a) * weight;
            return true;
        }

        cover[ia] += (float)(ia + 1 - a) * weight;
        delta[ia + 1] += weight;
        delta[ib] -= weight;
        if (ia >> 6 == ib >> 6)
        {
            touched[ia >> 6] |= (3UL << (ia & 63)) | (1UL << (ib & 63));
        }
        else
        {
            touched[ia >> 6] |= 1UL << (ia & 63);
            touched[(ia + 1) >> 6] |= 1UL << ((ia + 1) & 63);
            touched[ib >> 6] |= 1UL << (ib & 63);
        }

        if (ib < cover.Length)
        {
            cover[ib] += (float)(b - ib) * weight;
        }

        return true;
    }

    /// <summary>An edge with <c>Y0 &lt; Y1</c>; <see cref="Direction"/> is +1 when it was drawn downwards.</summary>
    private readonly record struct Edge(double X0, double Y0, double X1, double Y1, int Direction);

    private enum ShapeKind : byte
    {
        Ellipse,
        RoundedRectangle,
        Capsule,
    }

    /// <summary>
    /// A convex analytic shape. Ellipse: <c>(A, B)</c> center, <c>(C, D)</c> radii. Rounded rectangle: <c>(A, B)</c>
    /// top-left, <c>(C, D)</c> size, <c>E</c> corner radius. Capsule: <c>(A, B)</c> → <c>(C, D)</c> segment, <c>E</c>
    /// pen radius, <c>(Ux, Uy)</c> unit direction, <c>Length</c> segment length.
    /// </summary>
    private readonly record struct Shape(
        ShapeKind Kind, double A, double B, double C, double D, double E, double Ux, double Uy, double Length,
        double MinX, double MaxX, double MinY, double MaxY)
    {
        /// <summary>The exact interval <c>[xa, xb]</c> where the shape meets the horizontal line at <paramref name="y"/>.</summary>
        public bool Span(double y, out double xa, out double xb)
        {
            switch (Kind)
            {
                case ShapeKind.Ellipse:
                {
                    double d = Math.Abs(y - B);
                    if (d >= D)
                    {
                        xa = xb = 0;
                        return false;
                    }

                    // |x − cx| ≤ rx · √(1 − (d / ry)²), written as rx − inset to keep precision at huge radii.
                    double v = d / D;
                    double inset = C * (v * v) / (1 + Math.Sqrt((1 - v) * (1 + v)));
                    xa = A - C + inset;
                    xb = A + C - inset;
                    return xa < xb;
                }

                case ShapeKind.RoundedRectangle:
                {
                    double bottom = B + D;
                    if (!(y > B && y < bottom))
                    {
                        xa = xb = 0;
                        return false;
                    }

                    double r = E;
                    double d = 0;
                    if (y < B + r)
                    {
                        d = B + r - y;
                    }
                    else if (y > bottom - r)
                    {
                        d = y - (bottom - r);
                    }

                    double inset = d > 0 ? Inset(r, Math.Min(d, r)) : 0;
                    xa = A + inset;
                    xb = A + C - inset;
                    return xa < xb;
                }

                default:
                    return CapsuleSpan(y, out xa, out xb);
            }
        }

        private bool CapsuleSpan(double y, out double xa, out double xb)
        {
            double r = E;
            double lo = double.PositiveInfinity, hi = double.NegativeInfinity;
            DiscSpan(A, B, r, y, ref lo, ref hi);
            DiscSpan(C, D, r, y, ref lo, ref hi);

            // The band: points whose projection lies on the segment and whose distance to its line is at most r.
            // With X = x − x0 and e = y − y0: distance = ux·e − uy·X, projection = ux·X + uy·e.
            double e = y - B;
            double bandLo = double.NegativeInfinity, bandHi = double.PositiveInfinity;
            bool band = Constrain(-Uy, Ux * e, -r, r, ref bandLo, ref bandHi)
                && Constrain(Ux, Uy * e, 0, Length, ref bandLo, ref bandHi);
            if (band && bandLo < bandHi)
            {
                lo = Math.Min(lo, A + bandLo);
                hi = Math.Max(hi, A + bandHi);
            }

            // The stadium is convex, so its intersection with the line is the single interval spanned by the pieces.
            xa = lo;
            xb = hi;
            return lo < hi;
        }

        /// <summary>
        /// <c>r − √(r² − d²)</c> for <c>0 ≤ d &lt; r</c>, computed as <c>r · v² / (1 + √((1 − v)(1 + v)))</c> with
        /// <c>v = d / r</c>: no overflow at any radius and no cancellation when <c>d</c> is tiny.
        /// </summary>
        private static double Inset(double r, double d)
        {
            double v = d / r;
            return r * (v * v) / (1 + Math.Sqrt((1 - v) * (1 + v)));
        }

        private static void DiscSpan(double cx, double cy, double r, double y, ref double lo, ref double hi)
        {
            double d = Math.Abs(y - cy);
            if (d >= r)
            {
                return;
            }

            double inset = Inset(r, d);
            lo = Math.Min(lo, cx - r + inset);
            hi = Math.Max(hi, cx + r - inset);
        }

        /// <summary>Intersects <c>[lo, hi]</c> with the solutions X of <c>min ≤ slope · X + offset ≤ max</c>; false when empty.</summary>
        private static bool Constrain(double slope, double offset, double min, double max, ref double lo, ref double hi)
        {
            if (Math.Abs(slope) < double.Epsilon)
            {
                return offset >= min && offset <= max;
            }

            double a = (min - offset) / slope;
            double b = (max - offset) / slope;
            if (a > b)
            {
                (a, b) = (b, a);
            }

            lo = Math.Max(lo, a);
            hi = Math.Min(hi, b);
            return !double.IsNaN(lo) && !double.IsNaN(hi) && lo <= hi;
        }
    }

    /// <summary>
    /// The union of the active shapes' spans on one sample row, which is what <see cref="FillRule.NonZero"/> fills when
    /// there are only shapes. The shapes stay ordered by their left ends from one sample row to the next, where that order
    /// hardly changes, so this takes far less time than sorting all crossings again.
    /// </summary>
    private sealed class SpanUnion(int shapeCount)
    {
        private readonly double[] _left = new double[shapeCount];
        private readonly double[] _right = new double[shapeCount];
        private readonly int[] _order = new int[shapeCount];
        private (double Left, double Right)[] _merged = new (double, double)[4];
        private int _count;
        private int _mergedCount;

        /// <summary>The spans found by <see cref="TryMerge"/>, from left to right.</summary>
        public ReadOnlySpan<(double Left, double Right)> Merged => _merged.AsSpan(0, _mergedCount);

        public void Add(int shape) => _order[_count++] = shape;

        public void Remove(int shape) => _left[shape] = double.NaN;

        /// <summary>Records that <paramref name="shape"/> has no span on this sample row.</summary>
        public void Hide(int shape) => _left[shape] = double.PositiveInfinity;

        public void Set(int shape, double left, double right)
        {
            _left[shape] = left;
            _right[shape] = right;
        }

        /// <summary>
        /// Merges the spans. False when one ends exactly where the next one starts: whether those are one span or two
        /// can change the rounding of the coverage, and it depends on the order in which the crossings are sorted.
        /// </summary>
        public bool TryMerge()
        {
            SortByLeft();
            _mergedCount = 0;
            int i = 0;
            while (i < _count && !double.IsPositiveInfinity(_left[_order[i]])) // the hidden shapes come last
            {
                double left = _left[_order[i]];
                double right = _right[_order[i]];
                for (i++; i < _count && _left[_order[i]] <= right; i++)
                {
                    if (_left[_order[i]] >= right)
                    {
                        return false;
                    }

                    right = Math.Max(right, _right[_order[i]]);
                }

                if (_mergedCount == _merged.Length)
                {
                    Array.Resize(ref _merged, _merged.Length * 2);
                }

                _merged[_mergedCount++] = (left, right);
            }

            return true;
        }

        /// <summary>Drops the removed shapes and moves the others into order.</summary>
        private void SortByLeft()
        {
            int count = 0;
            for (int i = 0; i < _count; i++)
            {
                if (!double.IsNaN(_left[_order[i]]))
                {
                    _order[count++] = _order[i];
                }
            }

            _count = count;
            int movesLeft = 64 + (8 * count);
            for (int i = 1; i < count; i++)
            {
                int shape = _order[i];
                double left = _left[shape];
                int to = i;
                for (; to > 0 && _left[_order[to - 1]] > left; to--)
                {
                    _order[to] = _order[to - 1];
                }

                _order[to] = shape;
                movesLeft -= i - to;
                if (movesLeft < 0)
                {
                    // Far from sorted, for example because many shapes start here.
                    double[] keys = new double[count];
                    for (int k = 0; k < count; k++)
                    {
                        keys[k] = _left[_order[k]];
                    }

                    Array.Sort(keys, _order, 0, count);
                    return;
                }
            }
        }
    }

    private sealed class EdgeTopComparer : IComparer<Edge>
    {
        public static readonly EdgeTopComparer Instance = new();

        public int Compare(Edge x, Edge y) => x.Y0.CompareTo(y.Y0);
    }

    private sealed class ShapeTopComparer : IComparer<Shape>
    {
        public static readonly ShapeTopComparer Instance = new();

        public int Compare(Shape x, Shape y) => x.MinY.CompareTo(y.MinY);
    }
}
