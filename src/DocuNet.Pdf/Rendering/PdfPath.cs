using DocuNet.Imaging;

namespace DocuNet.Pdf.Rendering;

/// <summary>The drawing commands of a <see cref="PdfPath"/>.</summary>
internal enum PathVerb : byte
{
    MoveTo,
    LineTo,
    CubicTo,
    Close,
}

/// <summary>
/// A path under construction (§8.5.2), in user space: subpaths of straight lines and cubic Bézier curves. It is turned
/// into device-space polylines by <see cref="Flatten"/> when it is painted.
/// </summary>
internal sealed class PdfPath
{
    /// <summary>Device-space coordinates beyond this magnitude are clamped (they lie far outside any canvas).</summary>
    private const double MaxCoordinate = 1e9;

    /// <summary>Most line segments one curve is split into.</summary>
    private const int MaxCurveSegments = 512;

    private readonly List<PathVerb> _verbs = [];
    private readonly List<double> _coords = [];
    private double _currentX;
    private double _currentY;
    private double _startX;
    private double _startY;
    private bool _hasCurrentPoint;
    private bool _subpathOpen;

    /// <summary>True when no segment has been added.</summary>
    public bool IsEmpty => _verbs.Count == 0;

    /// <summary>The number of commands (the size the interpreter bounds).</summary>
    public int CommandCount => _verbs.Count;

    /// <summary>Removes every subpath.</summary>
    public void Clear()
    {
        _verbs.Clear();
        _coords.Clear();
        _hasCurrentPoint = false;
        _subpathOpen = false;
    }

    /// <summary><c>m</c>: begins a new subpath.</summary>
    public void MoveTo(double x, double y)
    {
        // Consecutive move-tos: only the last one matters.
        if (_verbs.Count > 0 && _verbs[^1] == PathVerb.MoveTo)
        {
            _coords[^2] = x;
            _coords[^1] = y;
        }
        else
        {
            _verbs.Add(PathVerb.MoveTo);
            _coords.Add(x);
            _coords.Add(y);
        }

        _currentX = _startX = x;
        _currentY = _startY = y;
        _hasCurrentPoint = true;
        _subpathOpen = true;
    }

    /// <summary><c>l</c>: a straight line from the current point.</summary>
    public void LineTo(double x, double y)
    {
        if (!EnsureSubpath(x, y))
        {
            return;
        }

        _verbs.Add(PathVerb.LineTo);
        _coords.Add(x);
        _coords.Add(y);
        _currentX = x;
        _currentY = y;
    }

    /// <summary><c>c</c>: a cubic Bézier curve with two control points.</summary>
    public void CurveTo(double x1, double y1, double x2, double y2, double x3, double y3)
    {
        if (!EnsureSubpath(x3, y3))
        {
            return;
        }

        _verbs.Add(PathVerb.CubicTo);
        _coords.Add(x1);
        _coords.Add(y1);
        _coords.Add(x2);
        _coords.Add(y2);
        _coords.Add(x3);
        _coords.Add(y3);
        _currentX = x3;
        _currentY = y3;
    }

    /// <summary><c>v</c>: like <c>c</c>, with the current point as the first control point.</summary>
    public void CurveToV(double x2, double y2, double x3, double y3)
    {
        if (_hasCurrentPoint)
        {
            CurveTo(_currentX, _currentY, x2, y2, x3, y3);
        }
    }

    /// <summary><c>y</c>: like <c>c</c>, with the end point as the second control point.</summary>
    public void CurveToY(double x1, double y1, double x3, double y3) => CurveTo(x1, y1, x3, y3, x3, y3);

    /// <summary><c>h</c>: closes the current subpath with a straight line back to its start.</summary>
    public void Close()
    {
        if (!_subpathOpen)
        {
            return;
        }

        _verbs.Add(PathVerb.Close);
        _currentX = _startX;
        _currentY = _startY;
        _subpathOpen = false;
    }

    /// <summary><c>re</c>: a closed rectangle subpath.</summary>
    public void Rectangle(double x, double y, double width, double height)
    {
        MoveTo(x, y);
        LineTo(x + width, y);
        LineTo(x + width, y + height);
        LineTo(x, y + height);
        Close();
    }

    /// <summary>
    /// True when the path is a single rectangle whose sides stay axis-aligned under <paramref name="transform"/>;
    /// returns its transformed bounds.
    /// </summary>
    public bool TryGetAxisAlignedRectangle(PdfMatrix transform, out double minX, out double minY, out double maxX, out double maxY)
    {
        const double Tolerance = 0.01;
        minX = minY = double.MaxValue;
        maxX = maxY = double.MinValue;
        bool fourPoints = _verbs is [PathVerb.MoveTo, PathVerb.LineTo, PathVerb.LineTo, PathVerb.LineTo, PathVerb.Close];
        bool fivePoints = _verbs is [PathVerb.MoveTo, PathVerb.LineTo, PathVerb.LineTo, PathVerb.LineTo, PathVerb.LineTo, PathVerb.Close];
        if (!fourPoints && !fivePoints)
        {
            return false;
        }

        if (fivePoints)
        {
            // The explicit fifth vertex must return to the first, or the path is a pentagon.
            (double x0, double y0) = transform.Apply(_coords[0], _coords[1]);
            (double x4, double y4) = transform.Apply(_coords[8], _coords[9]);
            if (!(Math.Abs(x4 - x0) < Tolerance && Math.Abs(y4 - y0) < Tolerance))
            {
                return false;
            }
        }

        Span<double> xs = stackalloc double[4];
        Span<double> ys = stackalloc double[4];
        for (int i = 0; i < 4; i++)
        {
            (xs[i], ys[i]) = transform.Apply(_coords[2 * i], _coords[(2 * i) + 1]);
            minX = Math.Min(minX, xs[i]);
            minY = Math.Min(minY, ys[i]);
            maxX = Math.Max(maxX, xs[i]);
            maxY = Math.Max(maxY, ys[i]);
        }

        // The sides must alternate between horizontal and vertical (within a hundredth of a pixel). A side that is
        // both (a repeated vertex) or two parallel sides in a row make a degenerate shape that is not this rectangle.
        bool? firstHorizontal = null;
        for (int i = 0; i < 4; i++)
        {
            int j = (i + 1) % 4;
            bool horizontal = Math.Abs(ys[i] - ys[j]) < Tolerance;
            bool vertical = Math.Abs(xs[i] - xs[j]) < Tolerance;
            if (horizontal == vertical)
            {
                return false;
            }

            firstHorizontal ??= horizontal;
            if (horizontal != (firstHorizontal.Value == (i % 2 == 0)))
            {
                return false;
            }
        }

        return double.IsFinite(minX) && double.IsFinite(minY) && double.IsFinite(maxX) && double.IsFinite(maxY);
    }

    /// <summary>
    /// Transforms the path by <paramref name="transform"/> and flattens its curves into polylines whose deviation from
    /// the true curve is at most <paramref name="tolerance"/> (in transformed units).
    /// </summary>
    /// <exception cref="DocuNet.Imaging.ImageCodecException">The flattened path exceeds the budget.</exception>
    public List<Polyline> Flatten(PdfMatrix transform, double tolerance, RenderBudget budget)
    {
        var result = new List<Polyline>();
        Polyline? current = null;
        double lastX = 0, lastY = 0;
        int c = 0;
        long points = 0;

        foreach (PathVerb verb in _verbs)
        {
            switch (verb)
            {
                case PathVerb.MoveTo:
                    (lastX, lastY) = Transform(transform, _coords[c], _coords[c + 1]);
                    c += 2;
                    current = new Polyline();
                    current.Add(lastX, lastY);
                    result.Add(current);
                    points++;
                    break;
                case PathVerb.LineTo:
                    (lastX, lastY) = Transform(transform, _coords[c], _coords[c + 1]);
                    c += 2;
                    current?.Add(lastX, lastY);
                    points++;
                    break;
                case PathVerb.CubicTo:
                    (double x1, double y1) = Transform(transform, _coords[c], _coords[c + 1]);
                    (double x2, double y2) = Transform(transform, _coords[c + 2], _coords[c + 3]);
                    (double x3, double y3) = Transform(transform, _coords[c + 4], _coords[c + 5]);
                    c += 6;
                    if (current is not null)
                    {
                        points += FlattenCubic(current, lastX, lastY, x1, y1, x2, y2, x3, y3, tolerance);
                    }

                    (lastX, lastY) = (x3, y3);
                    break;
                default:
                    if (current is not null)
                    {
                        current.Closed = true;
                    }

                    break;
            }

            if (points > RenderBudget.MaxPathSegments)
            {
                throw ImageCodecException.LimitExceeded($"PDF: a path flattens to more than {RenderBudget.MaxPathSegments} points");
            }
        }

        budget.AddWork(points);
        return result;
    }

    /// <summary>
    /// Appends a cubic Bézier curve as straight segments. The segment count follows Wang's formula, so the
    /// polyline never deviates from the curve by more than <paramref name="tolerance"/>.
    /// </summary>
    public static int FlattenCubic(
        Polyline output,
        double x0,
        double y0,
        double x1,
        double y1,
        double x2,
        double y2,
        double x3,
        double y3,
        double tolerance)
    {
        double ddx = Math.Max(Math.Abs(x0 - (2 * x1) + x2), Math.Abs(x1 - (2 * x2) + x3));
        double ddy = Math.Max(Math.Abs(y0 - (2 * y1) + y2), Math.Abs(y1 - (2 * y2) + y3));
        double l = Math.Sqrt((ddx * ddx) + (ddy * ddy));
        double estimate = Math.Ceiling(Math.Sqrt(0.75 * l / Math.Max(tolerance, 1e-6)));
        int n = double.IsFinite(estimate) ? (int)Math.Clamp(estimate, 1, MaxCurveSegments) : 1;

        for (int i = 1; i <= n; i++)
        {
            double t = (double)i / n;
            double mt = 1 - t;
            double a = mt * mt * mt;
            double b = 3 * mt * mt * t;
            double cc = 3 * mt * t * t;
            double d = t * t * t;
            output.Add((a * x0) + (b * x1) + (cc * x2) + (d * x3), (a * y0) + (b * y1) + (cc * y2) + (d * y3));
        }

        return n;
    }

    /// <summary>Clamps a transformed coordinate to ±<see cref="MaxCoordinate"/> (NaN becomes 0).</summary>
    public static double ClampCoordinate(double value) => double.IsNaN(value) ? 0 : Math.Clamp(value, -MaxCoordinate, MaxCoordinate);

    /// <summary>Applies <paramref name="m"/> to a point and clamps the result (see <see cref="ClampCoordinate"/>).</summary>
    public static (double X, double Y) Transform(PdfMatrix m, double x, double y)
    {
        (double tx, double ty) = m.Apply(x, y);
        return (ClampCoordinate(tx), ClampCoordinate(ty));
    }

    /// <summary>
    /// Starts an implicit subpath when a segment follows <c>h</c> (it begins at the closed subpath's start).
    /// Returns false when there is no current point at all (the segment is ignored, as most viewers do).
    /// </summary>
    private bool EnsureSubpath(double x, double y)
    {
        if (!_hasCurrentPoint)
        {
            // A segment without a current point is an error; treat its end point as the start of a new subpath.
            MoveTo(x, y);
            return false;
        }

        if (!_subpathOpen)
        {
            MoveTo(_currentX, _currentY);
        }

        return true;
    }
}

/// <summary>A flattened subpath: a list of points, optionally closed.</summary>
internal sealed class Polyline
{
    private readonly List<double> _xy;

    public Polyline()
    {
        _xy = [];
    }

    /// <summary>An empty polyline with room for <paramref name="capacity"/> points.</summary>
    private Polyline(int capacity)
    {
        _xy = new List<double>(2 * capacity);
    }

    /// <summary>The number of points.</summary>
    public int Count => _xy.Count / 2;

    /// <summary>True when the subpath was closed with <c>h</c> (or is a filled area).</summary>
    public bool Closed { get; set; }

    public double X(int index) => _xy[2 * index];

    public double Y(int index) => _xy[(2 * index) + 1];

    public void Add(double x, double y)
    {
        _xy.Add(x);
        _xy.Add(y);
    }

    /// <summary>Returns a copy with every point transformed.</summary>
    public Polyline Transform(PdfMatrix m)
    {
        var result = new Polyline(Count) { Closed = Closed };
        for (int i = 0; i < Count; i++)
        {
            (double x, double y) = PdfPath.Transform(m, X(i), Y(i));
            result.Add(x, y);
        }

        return result;
    }

    /// <summary>
    /// True when the points are a rectangle with exactly horizontal and vertical sides, whose coverage is the same in every
    /// row between the first and the last. Even a slight slant is refused.
    /// </summary>
    public bool TryGetRectangle(out double minX, out double minY, out double maxX, out double maxY)
    {
        minX = minY = maxX = maxY = 0;
        if (Count is not (4 or 5) || (Count == 5 && !(X(4).Equals(X(0)) && Y(4).Equals(Y(0)))))
        {
            return false;
        }

        (minX, maxX) = (Math.Min(X(0), X(2)), Math.Max(X(0), X(2)));
        (minY, maxY) = (Math.Min(Y(0), Y(2)), Math.Max(Y(0), Y(2)));
        bool startsVertical = X(0).Equals(X(1)) && Y(1).Equals(Y(2)) && X(2).Equals(X(3)) && Y(3).Equals(Y(0));
        bool startsHorizontal = Y(0).Equals(Y(1)) && X(1).Equals(X(2)) && Y(2).Equals(Y(3)) && X(3).Equals(X(0));
        return startsVertical || startsHorizontal;
    }

    /// <summary>The signed area (positive when counter-clockwise in a y-up system).</summary>
    public double SignedArea()
    {
        double area = 0;
        int n = Count;
        for (int i = 0; i < n; i++)
        {
            int j = (i + 1) % n;
            area += (X(i) * Y(j)) - (X(j) * Y(i));
        }

        return area / 2;
    }

    /// <summary>Reverses the point order in place.</summary>
    public void Reverse()
    {
        int n = Count;
        for (int i = 0; i < n / 2; i++)
        {
            int j = n - 1 - i;
            (_xy[2 * i], _xy[2 * j]) = (_xy[2 * j], _xy[2 * i]);
            (_xy[(2 * i) + 1], _xy[(2 * j) + 1]) = (_xy[(2 * j) + 1], _xy[(2 * i) + 1]);
        }
    }
}
