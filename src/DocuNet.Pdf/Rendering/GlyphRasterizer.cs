using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace DocuNet.Pdf.Rendering;

/// <summary>Receives the coverage that <see cref="GlyphRasterizer"/> finds.</summary>
internal interface IGlyphCoverageSink : ICoverageSink
{
    /// <summary>The opacity (0–255) that <paramref name="coverage"/> gives pixel <c>(x, y)</c>. It never falls when the coverage rises.</summary>
    int AlphaAt(int y, int x, float coverage);
}

/// <summary>
/// Scan-converts glyphs to exactly the pixels, and for exactly the work, of <see cref="ScanlineRasterizer"/> under the
/// non-zero rule. It finds the edges that bound the inside only once for all glyphs of a page that differ in nothing but
/// their horizontal position: the same character at the same size on the same line.
/// </summary>
/// <remarks>
/// <para>
/// Moving a glyph sideways changes neither which edges cross a sub-scanline nor, unless they (nearly) meet there, their
/// order. A <see cref="GlyphScan"/> therefore keeps the two edges at the ends of every span, and each glyph computes its
/// own crossings with them by the operations of <see cref="ScanlineRasterizer"/>, in its order, so that even the rounding
/// is the same.
/// </para>
/// <para>
/// Outlines are full of edges that meet: the pieces of a stroke share their sides. There, the order in which rounding and
/// sorting put the crossings decides whether a span is cut in two, which can move the coverage of that pixel by a rounding
/// error. When that could change the opacity of the pixel, the row is computed again from all edges in that very order.
/// </para>
/// </remarks>
internal sealed class GlyphRasterizer
{
    /// <summary>
    /// Times the crossings of a row, more than the coverage of its pixels can differ between two orders of crossings that
    /// nearly meet: each of the two sums has at most one addition per crossing, which rounds by at most 2^-25 (and its operand
    /// by 2^-27), and the crossings that change places are less than <see cref="GlyphScanBuilder.MinGap"/> apart.
    /// </summary>
    private const float TolerancePerCrossing = 1f / (1 << 22);

    /// <summary>More than the distance between crossings that are taken together.</summary>
    private const double GroupWidth = 1e-5;

    private const float SampleWeight = 1f / ScanlineRasterizer.SubSamples;

    /// <summary>The number of scans kept (a power of two); a line of text needs about 30.</summary>
    private const int Slots = 128;

    private readonly GlyphScan?[] _scans = new GlyphScan?[Slots];
    private readonly GlyphScanBuilder _builder = new();
    private readonly List<int> _unsurePixels = [];
    private float[] _cover = new float[64];
    private float[] _delta = new float[64];
    private float[] _row = new float[64];
    private double[] _top = new double[256];
    private double[] _slope = new double[256];
    private readonly double[] _crossX = new double[GlyphScanBuilder.MaxCrossings];
    private readonly int[] _crossDir = new int[GlyphScanBuilder.MaxCrossings];

    /// <summary>The number of scans made (for tests).</summary>
    internal int ScanCount { get; private set; }

    /// <summary>The number of rows computed again (for tests).</summary>
    internal int ExactRowCount { get; private set; }

    /// <summary>
    /// Paints <paramref name="glyph"/>, transformed by <paramref name="m"/>, inside <paramref name="clip"/>. False, having
    /// painted and charged nothing, for a glyph beyond the limits of <see cref="GlyphScanBuilder"/>.
    /// </summary>
    /// <exception cref="DocuNet.Imaging.ImageCodecException">The work exceeds <paramref name="budget"/>.</exception>
    public bool TryFill<TSink>(GlyphOutline glyph, PdfMatrix m, PixelRect clip, RenderBudget budget, TSink sink)
        where TSink : struct, IGlyphCoverageSink
    {
        if (Math.Abs(m.E) > GlyphScanBuilder.MaxCoordinate)
        {
            return false;
        }

        GlyphScan scan = _scans[Slot(glyph, m)] ??= new GlyphScan();
        bool isMade = scan.IsFor(glyph, m, clip);
        if (!isMade && !_builder.TryPlace(scan, glyph, m, clip))
        {
            return false;
        }

        // A glyph outside the clip is charged for no rows, so it must not cost a scan either.
        PixelRect columns = PixelRect.Enclosing(scan.MinX + m.E, 0, scan.MaxX + m.E, 0);
        PixelRect area = new PixelRect(columns.X0, scan.Y0, columns.X1, scan.Y1).Intersect(clip);
        if (!isMade && !area.IsEmpty)
        {
            ScanCount++;
            if (!_builder.TryBuild(scan, glyph, m, budget.CancellationToken))
            {
                return false;
            }
        }

        budget.AddWork(glyph.Polygons.Count);
        if (area.IsEmpty || scan.Edges.IsEmpty)
        {
            return true;
        }

        budget.AddWork(ScanlineRasterizer.SortWork(scan.Edges.Length));
        EnsureCapacity(area.Width + 2, scan.Edges.Length);
        PlaceBoundingEdges(scan, m.E);
        for (int y = area.Y0; y < area.Y1; y++)
        {
            FillRow(scan, m.E, area, y, budget, sink);
        }

        return true;
    }

    private static int Slot(GlyphOutline glyph, PdfMatrix m)
    {
        ulong bits = BitConverter.DoubleToUInt64Bits(m.F) ^ BitOperations.RotateLeft(BitConverter.DoubleToUInt64Bits(m.A), 21);
        bits = (bits ^ (uint)RuntimeHelpers.GetHashCode(glyph)) * 0x9E3779B97F4A7C15;
        return (int)(bits >> 32) & (Slots - 1);
    }

    private void EnsureCapacity(int cells, int edges)
    {
        if (_cover.Length < cells)
        {
            int capacity = Math.Max(cells, _cover.Length * 2);
            _cover = new float[capacity];
            _delta = new float[capacity];
            _row = new float[capacity];
        }

        if (_top.Length < edges)
        {
            int capacity = Math.Max(edges, _top.Length * 2);
            _top = new double[capacity];
            _slope = new double[capacity];
        }
    }

    private void PlaceBoundingEdges(GlyphScan scan, double offset)
    {
        ReadOnlySpan<GlyphEdge> edges = scan.Edges;
        foreach (int index in scan.BoundingEdges)
        {
            ref readonly GlyphEdge edge = ref edges[index];
            _top[index] = edge.TopX + offset;
            _slope[index] = Slope(edge, offset);
        }
    }

    /// <summary>The slope of an edge at <paramref name="offset"/>, rounded as if the edge had been transformed there.</summary>
    private static double Slope(in GlyphEdge edge, double offset) => (edge.BottomX + offset - (edge.TopX + offset)) / (edge.Y1 - edge.Y0);

    private void FillRow<TSink>(GlyphScan scan, double offset, PixelRect area, int y, RenderBudget budget, TSink sink)
        where TSink : struct, IGlyphCoverageSink
    {
        int row = y - area.Y0;
        ClearRow(area.Width);
        TouchedRange touched = AddRow(scan, row, area);
        (long work, int crossings) = scan.Row(row);
        budget.AddWork(area.Width + work);
        if (touched.IsEmpty)
        {
            return;
        }

        ReadOnlySpan<float> coverage = IntegrateRow(touched);
        if (IsUnsure(coverage, area.X0, touched.Min, y, crossings * TolerancePerCrossing, sink))
        {
            ExactRowCount++;
            ClearRow(area.Width);
            touched = AddExactRow(scan, offset, row, area);
            if (touched.IsEmpty)
            {
                return;
            }

            coverage = IntegrateRow(touched);
        }

        sink.AddRow(y, area.X0 + touched.Min, coverage);
    }

    private void ClearRow(int width)
    {
        Array.Clear(_cover, 0, width + 2);
        Array.Clear(_delta, 0, width + 2);
    }

    /// <summary>Adds the spans of a row, and lists the pixels whose coverage may be off by a rounding error.</summary>
    private TouchedRange AddRow(GlyphScan scan, int row, PixelRect area)
    {
        _unsurePixels.Clear();
        ReadOnlySpan<GlyphEdge> edges = scan.Edges;
        TouchedRange touched = TouchedRange.Empty;
        for (int s = 0; s < ScanlineRasterizer.SubSamples; s++)
        {
            int line = (row * ScanlineRasterizer.SubSamples) + s;
            double sampleY = scan.SampleY(line);
            ReadOnlySpan<int> spans = scan.Line(line, out ReadOnlySpan<int> unsure);
            for (int i = 0; i + 1 < spans.Length; i += 2)
            {
                double a = Cross(edges, spans[i], sampleY), b = Cross(edges, spans[i + 1], sampleY);
                AddSpan(a - area.X0, b - area.X0, area.Width, ref touched);
            }

            foreach (int edge in unsure)
            {
                AddUnsurePixels(Cross(edges, edge, sampleY) - area.X0, area.Width);
            }
        }

        return touched;
    }

    private double Cross(ReadOnlySpan<GlyphEdge> edges, int index, double sampleY) =>
        _top[index] + ((sampleY - edges[index].Y0) * _slope[index]);

    private void AddUnsurePixels(double x, int width)
    {
        int first = (int)Math.Clamp(Math.Floor(x - GroupWidth), 0, width);
        int last = (int)Math.Clamp(Math.Floor(x + GroupWidth), -1, width - 1);
        for (int i = first; i <= last; i++)
        {
            if (_unsurePixels.Count == 0 || _unsurePixels[^1] != i)
            {
                _unsurePixels.Add(i);
            }
        }
    }

    /// <summary>True when the exact coverage of a pixel could give it another opacity than the coverage found.</summary>
    private bool IsUnsure<TSink>(ReadOnlySpan<float> coverage, int x0, int first, int y, float tolerance, TSink sink)
        where TSink : struct, IGlyphCoverageSink
    {
        foreach (int pixel in CollectionsMarshal.AsSpan(_unsurePixels))
        {
            int i = pixel - first;
            float found = (uint)i < (uint)coverage.Length ? coverage[i] : 0;
            int low = sink.AlphaAt(y, x0 + pixel, Math.Max(found - tolerance, 0));
            int high = sink.AlphaAt(y, x0 + pixel, Math.Min(found + tolerance, 1));
            if (low != high)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Adds the spans of a row by the steps of <see cref="ScanlineRasterizer"/>, with all edges in its order.</summary>
    private TouchedRange AddExactRow(GlyphScan scan, double offset, int row, PixelRect area)
    {
        ReadOnlySpan<GlyphEdge> edges = scan.Edges;
        ReadOnlySpan<(double Y0, int Edge)> order = scan.EdgesByTop;
        TouchedRange touched = TouchedRange.Empty;
        for (int s = 0; s < ScanlineRasterizer.SubSamples; s++)
        {
            double sampleY = scan.SampleY((row * ScanlineRasterizer.SubSamples) + s);
            int count = 0;
            for (int i = 0; i < order.Length && order[i].Y0 <= sampleY; i++)
            {
                ref readonly GlyphEdge edge = ref edges[order[i].Edge];
                if (edge.Y1 > sampleY)
                {
                    _crossX[count] = edge.TopX + offset + ((sampleY - edge.Y0) * Slope(edge, offset));
                    _crossDir[count++] = edge.Dir;
                }
            }

            Array.Sort(_crossX, _crossDir, 0, count);
            AddSortedCrossings(count, area, ref touched);
        }

        return touched;
    }

    private void AddSortedCrossings(int count, PixelRect area, ref TouchedRange touched)
    {
        int winding = 0;
        double start = 0;
        for (int i = 0; i < count; i++)
        {
            int next = winding + _crossDir[i];
            if (winding == 0)
            {
                start = _crossX[i];
            }
            else if (next == 0)
            {
                AddSpan(start - area.X0, _crossX[i] - area.X0, area.Width, ref touched);
            }

            winding = next;
        }
    }

    /// <summary>Adds a span <c>[a, b)</c> with the arithmetic of <see cref="ScanlineRasterizer"/>.</summary>
    private void AddSpan(double a, double b, int width, ref TouchedRange touched)
    {
        a = Math.Clamp(a, 0, width);
        b = Math.Clamp(b, 0, width);
        if (b <= a)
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

        touched = new TouchedRange(Math.Min(touched.Min, ia), Math.Max(touched.Max, Math.Min(ib, width - 1)));
    }

    private ReadOnlySpan<float> IntegrateRow(TouchedRange touched)
    {
        int count = touched.Max - touched.Min + 1;
        Span<float> row = _row.AsSpan(0, count);
        ReadOnlySpan<float> cover = _cover.AsSpan(touched.Min, count);
        ReadOnlySpan<float> delta = _delta.AsSpan(touched.Min, count);
        float running = 0;
        for (int i = 0; i < row.Length; i++)
        {
            running += delta[i];
            row[i] = Math.Clamp(cover[i] + running, 0f, 1f);
        }

        return row;
    }

    /// <summary>The first and the last pixel of a row that a span reaches.</summary>
    private readonly record struct TouchedRange(int Min, int Max)
    {
        public static TouchedRange Empty => new(int.MaxValue, -1);

        public bool IsEmpty => Max < Min;
    }
}
