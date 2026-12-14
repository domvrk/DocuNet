using DocuNet.Imaging;

namespace DocuNet.Pdf.Rendering;

/// <summary>Line cap styles (<c>J</c>, §8.4.3.3).</summary>
internal enum LineCap
{
    Butt = 0,
    Round = 1,
    Square = 2,
}

/// <summary>Line join styles (<c>j</c>, §8.4.3.4).</summary>
internal enum LineJoin
{
    Miter = 0,
    Round = 1,
    Bevel = 2,
}

/// <summary>The stroke parameters of the graphics state, in the coordinate space the path is stroked in.</summary>
internal sealed record StrokeStyle(double Width, LineCap Cap, LineJoin Join, double MiterLimit, double[] Dash, double DashPhase);

/// <summary>
/// Expands polylines into the polygons covered by a stroke: one quadrilateral per segment plus join, cap and dash
/// geometry. All polygons are emitted counter-clockwise, so filling them together with the non-zero winding rule
/// paints their union exactly once (overlaps do not darken semi-transparent strokes).
/// </summary>
internal static class Stroker
{
    /// <summary>Turns sharper than this (radians) get real join geometry; gentler ones (flattened curves) a bevel.</summary>
    private const double SmoothTurn = 0.2;

    /// <summary>Most dashes produced for one path; denser patterns are stroked solid.</summary>
    private const int MaxDashes = 200_000;

    private const double Epsilon = 1e-9;

    /// <summary>
    /// Work charged per outline point: producing one (dash splitting, joins, caps, list copies and the caller's
    /// transform to device space, allocations included) costs about as much as this many units of rasterizer work.
    /// </summary>
    private const long StrokePointWork = 48;

    /// <summary>Work charged per input point copied and deduplicated before stroking.</summary>
    private const long InputPointWork = 2;

    /// <summary>Work charged per point produced while splitting a path into dashes.</summary>
    private const long DashPointWork = 4;

    /// <summary>Strokes <paramref name="paths"/> (already flattened, in the space of <paramref name="style"/>).</summary>
    /// <param name="paths">The subpaths.</param>
    /// <param name="style">Width, caps, joins and dash pattern.</param>
    /// <param name="tolerance">Maximum deviation of round joins and caps from true circles.</param>
    /// <param name="budget">
    /// Charged as the outline is built (input copies, dash points and every polygon point produced, including
    /// degenerate polygons that are then discarded), so a crafted stroke fails before its full outline is allocated.
    /// </param>
    /// <exception cref="ImageCodecException">The stroke outline exceeds the path budget.</exception>
    public static List<Polyline> Stroke(List<Polyline> paths, StrokeStyle style, double tolerance, RenderBudget budget)
    {
        double halfWidth = style.Width / 2;
        var output = new List<Polyline>();
        if (!double.IsFinite(halfWidth) || halfWidth <= 0)
        {
            return output;
        }

        var context = new StrokeContext(style, halfWidth, CircleSegments(halfWidth, tolerance), output, budget);
        bool dashed = IsDashed(style.Dash) && DashCountWithinLimit(paths, style.Dash);
        foreach (Polyline path in paths)
        {
            budget.AddWork(path.Count * InputPointWork);
            var raw = new List<(double X, double Y)>(path.Count);
            for (int i = 0; i < path.Count; i++)
            {
                raw.Add((path.X(i), path.Y(i)));
            }

            List<(double X, double Y)> points = Deduplicate(raw, path.Closed);
            if (dashed)
            {
                foreach (List<(double X, double Y)> dash in ApplyDash(points, path.Closed, style.Dash, style.DashPhase, budget))
                {
                    StrokePolyline(context, Deduplicate(dash, closed: false), closed: false);
                }
            }
            else
            {
                StrokePolyline(context, points, path.Closed);
            }
        }

        return output;
    }

    /// <summary>The number of segments a circle of <paramref name="radius"/> needs to stay within <paramref name="tolerance"/>.</summary>
    public static int CircleSegments(double radius, double tolerance)
    {
        if (double.IsNaN(radius) || double.IsNaN(tolerance) || radius <= tolerance || tolerance <= 0)
        {
            return 8;
        }

        double step = 2 * Math.Acos(1 - (tolerance / radius));
        double count = Math.Ceiling(2 * Math.PI / step);
        return double.IsFinite(count) ? (int)Math.Clamp(count, 8, 256) : 8;
    }

    private static bool IsDashed(double[] dash)
    {
        if (dash.Length == 0)
        {
            return false;
        }

        double sum = 0;
        foreach (double d in dash)
        {
            if (!double.IsFinite(d) || d < 0)
            {
                return false; // an invalid pattern is ignored (solid line)
            }

            sum += d;
        }

        // An odd array repeats with on/off swapped, so its period is twice the sum (and may overflow).
        double period = dash.Length % 2 == 1 ? 2.0 * sum : sum;
        return double.IsFinite(period) && period > Epsilon;
    }

    private static bool DashCountWithinLimit(List<Polyline> paths, double[] dash)
    {
        double patternLength = 0;
        foreach (double d in dash)
        {
            patternLength += d;
        }

        if (dash.Length % 2 == 1)
        {
            patternLength *= 2; // an odd array repeats with on/off swapped
        }

        double length = 0;
        foreach (Polyline path in paths)
        {
            for (int i = 1; i < path.Count; i++)
            {
                length += Distance(path.X(i - 1), path.Y(i - 1), path.X(i), path.Y(i));
            }

            if (path.Closed && path.Count > 1)
            {
                length += Distance(path.X(path.Count - 1), path.Y(path.Count - 1), path.X(0), path.Y(0)); // the closing edge
            }
        }

        return length / patternLength * dash.Length < MaxDashes;
    }

    /// <summary>Copies the points, dropping consecutive duplicates (and a closing point equal to the first).</summary>
    private static List<(double X, double Y)> Deduplicate(List<(double X, double Y)> input, bool closed)
    {
        var points = new List<(double X, double Y)>(input.Count);
        foreach ((double x, double y) in input)
        {
            if (points.Count == 0 || Distance(points[^1].X, points[^1].Y, x, y) > Epsilon)
            {
                points.Add((x, y));
            }
        }

        if (closed && points.Count > 1 && Distance(points[0].X, points[0].Y, points[^1].X, points[^1].Y) <= Epsilon)
        {
            points.RemoveAt(points.Count - 1);
        }

        return points;
    }

    /// <summary>Splits a polyline into its dashes (§8.4.3.6).</summary>
    private static List<List<(double X, double Y)>> ApplyDash(
        List<(double X, double Y)> points, bool closed, double[] dash, double phase, RenderBudget budget)
    {
        var result = new List<List<(double X, double Y)>>();
        if (points.Count < 2)
        {
            return result;
        }

        var route = new List<(double X, double Y)>(points);
        if (closed)
        {
            route.Add(points[0]);
        }

        // Find the dash element and the distance into it where the phase starts.
        int index = 0;
        bool on = true;
        double total = 0;
        foreach (double d in dash)
        {
            total += d;
        }

        double period = dash.Length % 2 == 1 ? 2 * total : total;
        double remainingPhase = double.IsFinite(phase) ? phase % period : 0;
        if (remainingPhase < 0)
        {
            remainingPhase += period;
        }

        if (!double.IsFinite(remainingPhase))
        {
            remainingPhase = 0;
        }

        // The phase lies within one period, so at most two passes over the array reach it (the bound also guards
        // against rounding that keeps the remainder above an element forever).
        for (int step = 0; step < dash.Length * 2 && remainingPhase > dash[index]; step++)
        {
            remainingPhase -= dash[index];
            index = (index + 1) % dash.Length;
            on = !on;
        }

        remainingPhase = Math.Min(remainingPhase, dash[index]);

        double left = dash[index] - remainingPhase;
        List<(double X, double Y)>? current = on ? [route[0]] : null;

        for (int i = 1; i < route.Count; i++)
        {
            (double x0, double y0) = route[i - 1];
            (double x1, double y1) = route[i];
            double length = Distance(x0, y0, x1, y1);
            double position = 0;
            while (length - position > left)
            {
                budget.AddWork(DashPointWork); // one cut point (ending one dash or starting the next)
                position += left;
                double t = position / length;
                (double X, double Y) cut = (x0 + ((x1 - x0) * t), y0 + ((y1 - y0) * t));
                if (on && current is not null)
                {
                    current.Add(cut);
                    result.Add(current);
                    current = null;
                }
                else
                {
                    current = [cut];
                }

                on = !on;
                index = (index + 1) % dash.Length;
                left = dash[index];
                if (result.Count > MaxDashes)
                {
                    return result;
                }
            }

            left -= length - position;
            if (current is not null)
            {
                budget.AddWork(DashPointWork);
                current.Add((x1, y1));
            }
        }

        if (on && current is { Count: > 1 })
        {
            result.Add(current);
        }

        return result;
    }

    private static void StrokePolyline(StrokeContext context, List<(double X, double Y)> points, bool closed)
    {
        int n = points.Count;
        if (n == 0)
        {
            return;
        }

        if (n == 1)
        {
            // A degenerate subpath paints a dot only with round caps; other caps have no orientation (§8.5.3.2).
            if (context.Style.Cap == LineCap.Round)
            {
                context.AddCircle(points[0].X, points[0].Y);
            }

            return;
        }

        if (closed && n == 2)
        {
            // A closed two-point path goes there and back: one segment with a 180° join at each end and no caps.
            AddSegment(context, points[0], points[1], extendStart: false, extendEnd: false);
            AddJoin(context, points[1], points[0], points[1]);
            AddJoin(context, points[0], points[1], points[0]);
            return;
        }

        int segments = closed ? n : n - 1;
        for (int i = 0; i < segments; i++)
        {
            (double X, double Y) a = points[i];
            (double X, double Y) b = points[(i + 1) % n];
            bool extendStart = !closed && i == 0 && context.Style.Cap == LineCap.Square;
            bool extendEnd = !closed && i == segments - 1 && context.Style.Cap == LineCap.Square;
            AddSegment(context, a, b, extendStart, extendEnd);
        }

        int firstJoin = closed ? 0 : 1;
        int lastJoin = closed ? n - 1 : n - 2;
        for (int i = firstJoin; i <= lastJoin; i++)
        {
            AddJoin(context, points[(i - 1 + n) % n], points[i], points[(i + 1) % n]);
        }

        if (!closed && context.Style.Cap == LineCap.Round)
        {
            context.AddCircle(points[0].X, points[0].Y);
            context.AddCircle(points[^1].X, points[^1].Y);
        }
    }

    private static void AddSegment(StrokeContext context, (double X, double Y) a, (double X, double Y) b, bool extendStart, bool extendEnd)
    {
        double length = Distance(a.X, a.Y, b.X, b.Y);
        double h = context.HalfWidth;
        double dx = (b.X - a.X) / length;
        double dy = (b.Y - a.Y) / length;
        double nx = -dy * h;
        double ny = dx * h;
        (double sx, double sy) = extendStart ? (a.X - (dx * h), a.Y - (dy * h)) : a;
        (double ex, double ey) = extendEnd ? (b.X + (dx * h), b.Y + (dy * h)) : b;
        context.AddPolygon([(sx + nx, sy + ny), (ex + nx, ey + ny), (ex - nx, ey - ny), (sx - nx, sy - ny)]);
    }

    private static void AddJoin(StrokeContext context, (double X, double Y) previous, (double X, double Y) vertex, (double X, double Y) next)
    {
        double l0 = Distance(previous.X, previous.Y, vertex.X, vertex.Y);
        double l1 = Distance(vertex.X, vertex.Y, next.X, next.Y);
        double d0x = (vertex.X - previous.X) / l0, d0y = (vertex.Y - previous.Y) / l0;
        double d1x = (next.X - vertex.X) / l1, d1y = (next.Y - vertex.Y) / l1;
        double cross = (d0x * d1y) - (d0y * d1x);
        double dot = (d0x * d1x) + (d0y * d1y);
        double turn = Math.Atan2(Math.Abs(cross), dot);
        if (turn < 1e-6)
        {
            return; // straight continuation
        }

        // The join fills the wedge on the outer side of the turn.
        double h = context.HalfWidth;
        double side = cross > 0 ? -1 : 1;
        (double X, double Y) outer0 = (vertex.X + (-d0y * h * side), vertex.Y + (d0x * h * side));
        (double X, double Y) outer1 = (vertex.X + (-d1y * h * side), vertex.Y + (d1x * h * side));

        LineJoin join = turn < SmoothTurn ? LineJoin.Bevel : context.Style.Join;
        switch (join)
        {
            case LineJoin.Round:
                context.AddCircle(vertex.X, vertex.Y);
                break;
            case LineJoin.Miter when 1 / Math.Cos(turn / 2) <= context.Style.MiterLimit:
                // The miter tip lies on the bisector of the two outer normals, at h / cos(turn / 2) from the vertex.
                double mx = outer0.X + outer1.X - (2 * vertex.X);
                double my = outer0.Y + outer1.Y - (2 * vertex.Y);
                double ml = Math.Sqrt((mx * mx) + (my * my));
                double reach = h / Math.Cos(turn / 2);
                (double X, double Y) tip = (vertex.X + (mx / ml * reach), vertex.Y + (my / ml * reach));
                context.AddPolygon([vertex, outer0, tip, outer1]);
                break;
            default:
                context.AddPolygon([vertex, outer0, outer1]);
                break;
        }
    }

    private static double Distance(double x0, double y0, double x1, double y1)
    {
        double dx = x1 - x0;
        double dy = y1 - y0;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    /// <summary>Collects the stroke polygons, counts their points and charges every polygon produced to the budget.</summary>
    private sealed class StrokeContext(StrokeStyle style, double halfWidth, int circleSegments, List<Polyline> output, RenderBudget budget)
    {
        public StrokeStyle Style { get; } = style;

        public double HalfWidth { get; } = halfWidth;

        public long Points { get; private set; }

        public void AddCircle(double cx, double cy)
        {
            var circle = new Polyline { Closed = true };
            for (int i = 0; i < circleSegments; i++)
            {
                double angle = 2 * Math.PI * i / circleSegments;
                circle.Add(cx + (HalfWidth * Math.Cos(angle)), cy + (HalfWidth * Math.Sin(angle)));
            }

            Add(circle);
        }

        public void AddPolygon(ReadOnlySpan<(double X, double Y)> points)
        {
            var polygon = new Polyline { Closed = true };
            foreach ((double x, double y) in points)
            {
                polygon.Add(x, y);
            }

            Add(polygon);
        }

        private void Add(Polyline polygon)
        {
            // Charged before the area check: discarded (degenerate) polygons cost as much to build as kept ones.
            budget.AddWork(polygon.Count * StrokePointWork);
            double area = polygon.SignedArea();
            if (!double.IsFinite(area) || Math.Abs(area) < 1e-12)
            {
                return;
            }

            if (area < 0)
            {
                polygon.Reverse();
            }

            output.Add(polygon);
            Points += polygon.Count;
            if (Points > RenderBudget.MaxPathSegments)
            {
                throw ImageCodecException.LimitExceeded($"PDF: a stroke outline has more than {RenderBudget.MaxPathSegments} points");
            }
        }
    }
}
