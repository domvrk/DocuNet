using System.Runtime.InteropServices;

namespace DocuNet.Pdf.Rendering;

/// <summary>
/// An edge of a glyph from its top <c>(TopX, Y0)</c> down to <c>(BottomX, Y1)</c>, in device pixels but without the glyph's
/// horizontal offset; <see cref="Dir"/> is +1 if the outline goes down along it.
/// </summary>
internal readonly record struct GlyphEdge(double TopX, double Y0, double BottomX, double Y1, int Dir)
{
    /// <summary>True for edges with the same ends, which cross every sub-scanline at the very same place.</summary>
    public bool Coincides(in GlyphEdge other) =>
        TopX.Equals(other.TopX) && Y0.Equals(other.Y0) && BottomX.Equals(other.BottomX) && Y1.Equals(other.Y1);
}

/// <summary>
/// What <see cref="GlyphRasterizer"/> keeps of a glyph for others that differ only in their horizontal offset: its edges and,
/// for every sub-scanline, those at the ends of its spans. The buffers are reused when a slot is given to another glyph.
/// </summary>
internal sealed class GlyphScan
{
    private readonly List<GlyphEdge> _edges = [];
    private readonly List<int> _bounding = [];
    private readonly List<int> _lineEdges = [];
    private readonly List<(int SpanEnd, int End)> _lines = [];
    private readonly List<(long Work, int Crossings)> _rows = [];
    private readonly List<(double Y0, int Edge)> _order = [];
    private GlyphOutline? _glyph;
    private PdfMatrix _matrix;
    private int _top;
    private int _bottom;

    /// <summary>The leftmost point, without the offset.</summary>
    public double MinX { get; private set; }

    /// <summary>The rightmost point, without the offset.</summary>
    public double MaxX { get; private set; }

    /// <summary>The first row inside the clip.</summary>
    public int Y0 { get; private set; }

    /// <summary>The row after the last one inside the clip.</summary>
    public int Y1 { get; private set; }

    /// <summary>The edges that reach into the rows, in the order of the outline.</summary>
    public ReadOnlySpan<GlyphEdge> Edges => CollectionsMarshal.AsSpan(_edges);

    /// <summary>The number of sub-scanlines stored in this scan (for tests).</summary>
    internal int LineCount => _lines.Count;

    /// <summary>The edges that the lines refer to.</summary>
    public ReadOnlySpan<int> BoundingEdges => CollectionsMarshal.AsSpan(_bounding);

    /// <summary>
    /// The edges by their tops. Edges that start at the same height are in the order that <see cref="ScanlineRasterizer"/>
    /// gives them, because this is the same sort of the same keys.
    /// </summary>
    public ReadOnlySpan<(double Y0, int Edge)> EdgesByTop
    {
        get
        {
            if (_order.Count == 0)
            {
                _order.EnsureCapacity(_edges.Count);
                for (int i = 0; i < _edges.Count; i++)
                {
                    _order.Add((_edges[i].Y0, i));
                }

                _order.Sort(static (a, b) => a.Y0.CompareTo(b.Y0));
            }

            return CollectionsMarshal.AsSpan(_order);
        }
    }

    /// <summary>The height at which sub-scanline <paramref name="line"/> (from the top of row <see cref="Y0"/>) samples the outline.</summary>
    public double SampleY(int line) => Y0 + ((line + 0.5) / ScanlineRasterizer.SubSamples);

    /// <summary>True when this is the scan of <paramref name="glyph"/> under <paramref name="m"/>, whatever its horizontal offset.</summary>
    public bool IsFor(GlyphOutline glyph, PdfMatrix m, PixelRect clip) =>
        ReferenceEquals(_glyph, glyph) && _matrix == m with { E = 0 } && Math.Max(_top, clip.Y0) == Y0 && Math.Min(_bottom, clip.Y1) == Y1;

    /// <summary>The work of a row, without that for its width, and the crossings on its sub-scanlines.</summary>
    public (long Work, int Crossings) Row(int row) => _rows[row];

    /// <summary>
    /// The edges at the start and the end of each span of a sub-scanline in turn, and in <paramref name="unsure"/> one edge
    /// from each place where the spans depend on which of several edges comes first.
    /// </summary>
    public ReadOnlySpan<int> Line(int line, out ReadOnlySpan<int> unsure)
    {
        int start = line == 0 ? 0 : _lines[line - 1].End;
        (int spanEnd, int end) = _lines[line];
        ReadOnlySpan<int> edges = CollectionsMarshal.AsSpan(_lineEdges);
        unsure = edges[spanEnd..end];
        return edges[start..spanEnd];
    }

    /// <summary>
    /// Empties the scan, which is for no glyph until <see cref="Finish"/>, and sets its extent: the horizontal one without the
    /// offset, and the vertical one, of which only the rows inside <paramref name="clip"/> are scanned.
    /// </summary>
    public void Reset(double minX, double maxX, double minY, double maxY, PixelRect clip, int maxEdges)
    {
        _glyph = null;
        _edges.Clear();
        _bounding.Clear();
        _lineEdges.Clear();
        _lines.Clear();
        _rows.Clear();
        _order.Clear();
        (MinX, MaxX) = (minX, maxX);
        PixelRect rows = PixelRect.Enclosing(0, minY, 0, maxY);
        (_top, _bottom) = (rows.Y0, rows.Y1);
        (Y0, Y1) = (Math.Max(_top, clip.Y0), Math.Min(_bottom, clip.Y1));
        _edges.EnsureCapacity(maxEdges);
    }

    public int AddEdge(in GlyphEdge edge)
    {
        _edges.Add(edge);
        return _edges.Count - 1;
    }

    public void AddBoundingEdge(int edge) => _bounding.Add(edge);

    public void AddLine(ReadOnlySpan<int> spans, ReadOnlySpan<int> unsure)
    {
        _lineEdges.AddRange(spans);
        int spanEnd = _lineEdges.Count;
        _lineEdges.AddRange(unsure);
        _lines.Add((spanEnd, _lineEdges.Count));
    }

    public void AddRow(long work, int crossings) => _rows.Add((work, crossings));

    public void Finish(GlyphOutline glyph, PdfMatrix m)
    {
        _matrix = m with { E = 0 };
        _glyph = glyph;
    }
}
