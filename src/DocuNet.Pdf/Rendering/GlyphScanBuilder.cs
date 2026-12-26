namespace DocuNet.Pdf.Rendering;

/// <summary>Makes <see cref="GlyphScan"/>s.</summary>
internal sealed class GlyphScanBuilder
{
    /// <summary>Glyphs with a larger coordinate are refused, so that rounding moves a crossing by less than 1e-9.</summary>
    public const double MaxCoordinate = 1 << 16;

    /// <summary>Taller glyphs are refused.</summary>
    public const int MaxRows = 256;

    /// <summary>Glyphs with more crossings on a sub-scanline are refused.</summary>
    public const int MaxCrossings = 128;

    /// <summary>Crossings that are at least this far apart have the same order wherever the glyph is.</summary>
    public const double MinGap = 1e-8;

    private readonly int[] _firstStart = new int[MaxRows * ScanlineRasterizer.SubSamples];
    private readonly Crossing[] _crossings = new Crossing[MaxCrossings];
    private readonly int[] _spans = new int[2 * MaxCrossings];
    private readonly int[] _unsure = new int[MaxCrossings];
    private Point[] _points = new Point[256];
    private ActiveEdge[] _active = new ActiveEdge[256];

    /// <summary>
    /// Makes <paramref name="scan"/>, which <see cref="TryPlace"/> has just accepted for the same glyph and matrix, that of
    /// <paramref name="glyph"/> under <paramref name="m"/>. False for a glyph beyond the limits of this class.
    /// </summary>
    /// <exception cref="OperationCanceledException">The render is cancelled; the scan is for no glyph.</exception>
    public bool TryBuild(GlyphScan scan, GlyphOutline glyph, PdfMatrix m, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int lines = Math.Max(0, scan.Y1 - scan.Y0) * ScanlineRasterizer.SubSamples;
        if (!TryAddEdges(scan, glyph, lines) || (!scan.Edges.IsEmpty && !TryAddLines(scan, lines, cancellationToken)))
        {
            return false;
        }

        scan.Finish(glyph, m);
        return true;
    }

    /// <summary>
    /// Empties <paramref name="scan"/> and sets its extent, of which only the rows inside <paramref name="clip"/> are scanned.
    /// Transforms the points like <see cref="PdfMatrix.Apply"/>, except for the horizontal offset, which that adds last.
    /// False for a glyph beyond the limits of this class.
    /// </summary>
    public bool TryPlace(GlyphScan scan, GlyphOutline glyph, PdfMatrix m, PixelRect clip)
    {
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        int count = 0;
        foreach (Polyline polygon in glyph.Polygons)
        {
            Reserve(count + polygon.Count);
            for (int i = 0; i < polygon.Count; i++)
            {
                double x = polygon.X(i), y = polygon.Y(i);
                var point = new Point((m.A * x) + (m.C * y), (m.B * x) + (m.D * y) + m.F);
                minX = Math.Min(minX, point.X);
                maxX = Math.Max(maxX, point.X);
                minY = Math.Min(minY, point.Y);
                maxY = Math.Max(maxY, point.Y);
                _points[count++] = point;
            }
        }

        scan.Reset(minX, maxX, minY, maxY, clip, count);
        return minX >= -MaxCoordinate && maxX <= MaxCoordinate && minY >= -MaxCoordinate && maxY <= MaxCoordinate // false for NaN
            && scan.Y0 >= 0 && scan.Y1 - scan.Y0 <= MaxRows;
    }

    private void Reserve(int points)
    {
        if (_points.Length < points)
        {
            int capacity = Math.Max(points, _points.Length * 2);
            Array.Resize(ref _points, capacity);
            _active = new ActiveEdge[capacity];
        }
    }

    /// <summary>
    /// Adds the edges that <see cref="ScanlineRasterizer"/> would use, in its order. False when none is left before the last
    /// row (the clip cuts off the dot of an exclamation mark): it stops there, and stops charging work.
    /// </summary>
    private bool TryAddEdges(GlyphScan scan, GlyphOutline glyph, int lines)
    {
        Array.Fill(_firstStart, -1, 0, lines);
        int first = 0, lastEnd = 0;
        foreach (Polyline polygon in glyph.Polygons)
        {
            ReadOnlySpan<Point> points = _points.AsSpan(first, polygon.Count);
            first += points.Length;
            if (points.IsEmpty)
            {
                continue;
            }

            Point a = points[0];
            int lineA = FirstLineFrom(a.Y - scan.Y0, lines);
            for (int i = 1; i <= points.Length; i++)
            {
                Point b = points[i == points.Length ? 0 : i];
                int lineB = FirstLineFrom(b.Y - scan.Y0, lines);
                bool isAdded = b.Y > a.Y
                    ? TryAddEdge(scan, new GlyphEdge(a.X, a.Y, b.X, b.Y, 1), lineA, lineB)
                    : TryAddEdge(scan, new GlyphEdge(b.X, b.Y, a.X, a.Y, -1), lineB, lineA);
                if (isAdded)
                {
                    lastEnd = Math.Max(lastEnd, Math.Max(lineA, lineB));
                }

                (a, lineA) = (b, lineB);
            }
        }

        return scan.Edges.IsEmpty || lastEnd >= lines - ScanlineRasterizer.SubSamples;
    }

    /// <summary>The first sub-scanline at a height (from the top of the scan, which is not negative, so nothing is rounded) or below it.</summary>
    private static int FirstLineFrom(double height, int lines) =>
        (int)Math.Clamp(Math.Ceiling((height * ScanlineRasterizer.SubSamples) - 0.5), 0, lines);

    /// <summary>False for a horizontal edge, which never crosses a sub-scanline, and one outside the rows.</summary>
    private bool TryAddEdge(GlyphScan scan, in GlyphEdge edge, int startLine, int endLine)
    {
        double height = edge.Y1 - edge.Y0;
        if (height <= 1e-12 || edge.Y1 <= scan.Y0 || edge.Y0 >= scan.Y1)
        {
            return false;
        }

        int index = scan.AddEdge(edge);
        ref ActiveEdge active = ref _active[index];
        active = new ActiveEdge(edge.TopX, edge.Y0, (edge.BottomX - edge.TopX) / height, endLine, edge.Dir) { Next = -1 };
        if (startLine < endLine)
        {
            active.Next = _firstStart[startLine];
            _firstStart[startLine] = index;
        }

        return true;
    }

    private bool TryAddLines(GlyphScan scan, int lines, CancellationToken cancellationToken)
    {
        int count = 0, crossings = 0;
        long work = 0;
        for (int line = 0; line < lines; line++)
        {
            double sampleY = scan.SampleY(line);
            count = MoveCrossings(count, line, sampleY);
            for (int edge = _firstStart[line]; edge >= 0; edge = _active[edge].Next)
            {
                if (count == MaxCrossings)
                {
                    return false;
                }

                InsertCrossing(count++, new Crossing(_active[edge].CrossingAt(sampleY), edge));
            }

            AddSpans(scan, count);
            crossings += count;
            work += ScanlineRasterizer.SortWork(count) + count;
            if (line % ScanlineRasterizer.SubSamples == ScanlineRasterizer.SubSamples - 1)
            {
                cancellationToken.ThrowIfCancellationRequested();
                scan.AddRow(work, crossings);
                (work, crossings) = (0, 0);
            }
        }

        return true;
    }

    /// <summary>Moves the sorted crossings to the next sub-scanline, where most keep their order; drops finished edges.</summary>
    private int MoveCrossings(int count, int line, double sampleY)
    {
        ReadOnlySpan<Crossing> crossings = _crossings.AsSpan(0, count);
        ActiveEdge[] active = _active;
        int kept = 0;
        for (int i = 0; i < crossings.Length; i++)
        {
            int index = crossings[i].Edge;
            ref readonly ActiveEdge edge = ref active[index];
            if (edge.EndLine > line)
            {
                InsertCrossing(kept++, new Crossing(edge.CrossingAt(sampleY), index));
            }
        }

        return kept;
    }

    private void InsertCrossing(int count, Crossing crossing)
    {
        Crossing[] crossings = _crossings;
        int i = count;
        for (; i > 0 && crossings[i - 1].X > crossing.X; i--)
        {
            crossings[i] = crossings[i - 1];
        }

        crossings[i] = crossing;
    }

    /// <summary>
    /// Finds the spans of a sub-scanline under the non-zero rule. Crossings closer than <see cref="MinGap"/> may be in another
    /// order in another glyph, or in <see cref="ScanlineRasterizer"/>: they are taken together, and the place is unsure when the
    /// spans depend on that order. Whatever the order, they differ only in where a span starts or ends inside the group, or
    /// in a gap or a span inside it.
    /// </summary>
    private void AddSpans(GlyphScan scan, int count)
    {
        ReadOnlySpan<Crossing> crossings = _crossings.AsSpan(0, count);
        int spans = 0, unsure = 0;
        int winding = 0, start = 0;
        int i = 0;
        while (i < crossings.Length)
        {
            int group = i;
            int edge = crossings[i].Edge;
            int dir = _active[edge].Dir;
            int next = winding + dir;
            int up = dir < 0 ? 1 : 0;
            for (i++; i < crossings.Length && crossings[i].X - crossings[i - 1].X < MinGap; i++)
            {
                dir = _active[crossings[i].Edge].Dir;
                next += dir;
                up += dir < 0 ? 1 : 0;
            }

            bool isSure;
            if (winding != 0 && next != 0 && winding > 0 == next > 0)
            {
                // Inside before and after: only an order that leaves the shape on the way makes a difference.
                isSure = winding > 0 ? winding > up : -winding > i - group - up;
            }
            else
            {
                isSure = i - group == 1 || Coincide(scan, crossings[group..i]);
                if (winding != 0)
                {
                    _spans[spans++] = Bounding(scan, start);
                    _spans[spans++] = Bounding(scan, edge);
                }

                start = edge;
            }

            if (!isSure)
            {
                _unsure[unsure++] = Bounding(scan, edge);
            }

            winding = next;
        }

        scan.AddLine(_spans.AsSpan(0, spans), _unsure.AsSpan(0, unsure));
    }

    private static bool Coincide(GlyphScan scan, ReadOnlySpan<Crossing> group)
    {
        ReadOnlySpan<GlyphEdge> edges = scan.Edges;
        ref readonly GlyphEdge first = ref edges[group[0].Edge];
        foreach (Crossing crossing in group[1..])
        {
            if (!edges[crossing.Edge].Coincides(first))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Returns <paramref name="edge"/>, having told the scan that a line refers to it.</summary>
    private int Bounding(GlyphScan scan, int edge)
    {
        ref ActiveEdge active = ref _active[edge];
        if (!active.IsBounding)
        {
            active.IsBounding = true;
            scan.AddBoundingEdge(edge);
        }

        return edge;
    }

    private readonly record struct Point(double X, double Y);

    /// <summary>Where an edge crosses a sub-scanline, without the glyph's horizontal offset.</summary>
    private readonly record struct Crossing(double X, int Edge);

    /// <summary>What the walk down the sub-scanlines needs of an edge; <see cref="Next"/> is another one that starts on the same.</summary>
    private struct ActiveEdge(double topX, double y0, double slope, int endLine, int dir)
    {
        public int Next;
        public bool IsBounding;

        public readonly int EndLine => endLine;

        public readonly int Dir => dir;

        public readonly double CrossingAt(double sampleY) => topX + ((sampleY - y0) * slope);
    }
}
