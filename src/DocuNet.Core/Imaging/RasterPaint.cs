namespace DocuNet.Core.Imaging;

/// <summary>The color source of a filled shape, sampled at pixel centers, as straight-alpha channels in <c>[0, 1]</c>.</summary>
internal interface IRasterPaint
{
    /// <summary>The color at (<paramref name="x"/>, <paramref name="y"/>).</summary>
    void Sample(double x, double y, out double r, out double g, out double b, out double a);
}

/// <summary>A single color.</summary>
internal sealed class SolidPaint(RgbaColor color) : IRasterPaint
{
    private readonly double _r = color.R / 255.0;
    private readonly double _g = color.G / 255.0;
    private readonly double _b = color.B / 255.0;
    private readonly double _a = color.A / 255.0;

    public void Sample(double x, double y, out double r, out double g, out double b, out double a)
    {
        r = _r;
        g = _g;
        b = _b;
        a = _a;
    }
}

/// <summary>
/// A gradient over sorted stops, parameterized by <c>t</c> and padded (clamped to the end colors) outside <c>[0, 1]</c>.
/// Colors are interpolated in premultiplied alpha (as CSS and SVG do), so fading to a transparent stop does not darken.
/// </summary>
/// <remarks>
/// At an offset shared by several stops (a hard step), <c>t</c> exactly at that offset takes the last of them, as SVG
/// does; before the first offset the first stop is used. A single stop paints its color everywhere, and a parameter
/// that is not a number (a degenerate geometry) paints the last stop.
/// </remarks>
internal abstract class GradientPaint : IRasterPaint
{
    /// <summary>Above this many stops, the stop pair around <c>t</c> is found by binary search.</summary>
    private const int LinearSearchLimit = 8;

    private readonly double[] _offsets;
    private readonly double[] _pr;
    private readonly double[] _pg;
    private readonly double[] _pb;
    private readonly double[] _a;

    /// <summary>Sorts a copy of <paramref name="stops"/> by offset (stable, so equal offsets keep their order: a hard step).</summary>
    protected GradientPaint(ReadOnlySpan<GradientStop> stops)
    {
        int n = stops.Length;
        var order = new (double Offset, int Index)[n];
        for (int i = 0; i < n; i++)
        {
            order[i] = (stops[i].Offset, i);
        }

        // Ties are broken by the original index, which makes the O(n log n) sort stable.
        Array.Sort(order, static (p, q) =>
        {
            int byOffset = p.Offset.CompareTo(q.Offset);
            return byOffset != 0 ? byOffset : p.Index.CompareTo(q.Index);
        });

        _offsets = new double[n];
        _pr = new double[n];
        _pg = new double[n];
        _pb = new double[n];
        _a = new double[n];
        for (int i = 0; i < n; i++)
        {
            RgbaColor c = stops[order[i].Index].Color;
            double a = c.A / 255.0;
            _offsets[i] = order[i].Offset;
            _a[i] = a;
            _pr[i] = c.R / 255.0 * a;
            _pg[i] = c.G / 255.0 * a;
            _pb[i] = c.B / 255.0 * a;
        }
    }

    /// <summary>
    /// The gradient parameter at (<paramref name="x"/>, <paramref name="y"/>), any value (it is clamped to <c>[0, 1]</c>;
    /// NaN means the last stop).
    /// </summary>
    protected abstract double Parameter(double x, double y);

    public void Sample(double x, double y, out double r, out double g, out double b, out double a)
    {
        int last = _offsets.Length - 1;
        double pr, pg, pb;
        if (last == 0)
        {
            (pr, pg, pb, a) = (_pr[0], _pg[0], _pb[0], _a[0]);
        }
        else
        {
            double t = Parameter(x, y);
            t = double.IsNaN(t) ? 1 : Math.Clamp(t, 0, 1);
            if (t >= _offsets[last])
            {
                (pr, pg, pb, a) = (_pr[last], _pg[last], _pb[last], _a[last]);
            }
            else if (t < _offsets[0])
            {
                (pr, pg, pb, a) = (_pr[0], _pg[0], _pb[0], _a[0]);
            }
            else
            {
                // The last stop at or before t; the next one is after t (so its offset is strictly greater).
                int i = FindStop(t);
                double f = (t - _offsets[i]) / (_offsets[i + 1] - _offsets[i]);
                pr = _pr[i] + ((_pr[i + 1] - _pr[i]) * f);
                pg = _pg[i] + ((_pg[i + 1] - _pg[i]) * f);
                pb = _pb[i] + ((_pb[i + 1] - _pb[i]) * f);
                a = _a[i] + ((_a[i + 1] - _a[i]) * f);
            }
        }

        if (a <= 0)
        {
            r = g = b = a = 0;
            return;
        }

        r = pr / a;
        g = pg / a;
        b = pb / a;
    }

    /// <summary>The largest index <c>i &lt; last</c> with <c>offsets[i] ≤ t</c>, for <c>offsets[0] ≤ t &lt; offsets[last]</c>.</summary>
    private int FindStop(double t)
    {
        double[] offsets = _offsets;
        if (offsets.Length <= LinearSearchLimit)
        {
            int i = 0;
            while (offsets[i + 1] <= t)
            {
                i++;
            }

            return i;
        }

        int lo = 0, hi = offsets.Length - 1; // offsets[lo] <= t < offsets[hi]
        while (hi - lo > 1)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (offsets[mid] <= t)
            {
                lo = mid;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }
}

/// <summary>A linear gradient: <c>t</c> is the projection onto the line from the start point (0) to the end point (1).</summary>
/// <remarks>
/// All arithmetic uses halved coordinates and a unit direction (<c>t = ((p − p0) / 2) · u / (|p1 − p0| / 2)</c>), so no
/// intermediate overflows or underflows for any finite points: gradients from 1e-155 to 1e300 pixels long are exact to
/// rounding.
/// </remarks>
internal sealed class LinearGradientPaint : GradientPaint
{
    private readonly double _x0;
    private readonly double _y0;
    private readonly double _ux;
    private readonly double _uy;
    private readonly double _halfLength;

    public LinearGradientPaint(double x0, double y0, double x1, double y1, ReadOnlySpan<GradientStop> stops)
        : base(stops)
    {
        _x0 = x0;
        _y0 = y0;
        double hx = (x1 * 0.5) - (x0 * 0.5);
        double hy = (y1 * 0.5) - (y0 * 0.5);
        _halfLength = double.Hypot(hx, hy);
        if (_halfLength > 0)
        {
            _ux = hx / _halfLength;
            _uy = hy / _halfLength;
        }
    }

    // A zero-length gradient paints its last stop (as SVG does).
    protected override double Parameter(double x, double y)
    {
        if (_halfLength <= 0)
        {
            return 1;
        }

        double along = ((((x * 0.5) - (_x0 * 0.5)) * _ux) + (((y * 0.5) - (_y0 * 0.5)) * _uy)) / _halfLength;
        return along;
    }
}

/// <summary>A radial gradient: <c>t</c> is the distance from the center divided by the radius.</summary>
/// <remarks>Distances are computed with <see cref="double.Hypot"/> on halved coordinates, so no intermediate overflows.</remarks>
internal sealed class RadialGradientPaint(double centerX, double centerY, double radius, ReadOnlySpan<GradientStop> stops)
    : GradientPaint(stops)
{
    private readonly double _halfRadius = radius * 0.5;

    // A zero radius paints the last stop everywhere.
    protected override double Parameter(double x, double y)
    {
        if (radius <= 0)
        {
            return 1;
        }

        double halfDistance = double.Hypot((x * 0.5) - (centerX * 0.5), (y * 0.5) - (centerY * 0.5));
        return _halfRadius > 0 ? halfDistance / _halfRadius : halfDistance / radius * 2; // a subnormal radius halves to 0
    }
}
