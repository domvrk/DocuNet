using System.Globalization;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;

namespace DocuNet.Pdf.Rendering;

/// <summary>The faces of the built-in font.</summary>
internal enum BuiltInFace
{
    /// <summary>Proportional sans-serif with Helvetica metrics.</summary>
    Sans,

    /// <summary>Bold proportional sans-serif with Helvetica-Bold metrics.</summary>
    SansBold,

    /// <summary>Monospace with Courier metrics (every glyph 600 units wide).</summary>
    Mono,

    /// <summary>Bold monospace with Courier-Bold metrics.</summary>
    MonoBold,
}

/// <summary>A ready-to-fill glyph: closed counter-clockwise polygons in glyph space (1000 units per em, y up).</summary>
internal sealed class GlyphOutline(List<Polyline> polygons, double advance)
{
    /// <summary>The polygons (fill them together with the non-zero rule).</summary>
    public List<Polyline> Polygons { get; } = polygons;

    /// <summary>The advance width the outline was laid out for, in glyph units.</summary>
    public double Advance { get; } = advance;

    /// <summary>True for glyphs without ink (space).</summary>
    public bool IsEmpty => Polygons.Count == 0;
}

/// <summary>
/// A zero-dependency scalable vector font for the printable ASCII range (<c>0x20</c>–<c>0x7E</c>), used for every PDF
/// font (no font program is parsed). Each glyph is a monoline skeleton of lines and elliptical arcs, stroked with a
/// round pen into polygons once per face; text therefore renders crisply at any resolution without OS fonts.
/// </summary>
/// <remarks>
/// Skeletons are designed on Helvetica's metrics (cap height 700, x-height 520, descender −210). The bold face uses
/// a heavier pen and Helvetica-Bold widths; the monospace faces center every glyph in a 600-unit cell. Characters
/// without a design render as a hollow box.
/// </remarks>
internal static class BuiltInFont
{
    /// <summary>The first and last character with a design.</summary>
    public const char FirstChar = RasterVectorFont.FirstChar;

    public const char LastChar = RasterVectorFont.LastChar;

    private const double MonoAdvance = 600;

    private static readonly Lazy<GlyphOutline[]>[] Faces =
    [
        new(() => BuildFace(BuiltInFace.Sans)),
        new(() => BuildFace(BuiltInFace.SansBold)),
        new(() => BuildFace(BuiltInFace.Mono)),
        new(() => BuildFace(BuiltInFace.MonoBold)),
    ];

    /// <summary>Helvetica-Bold advance widths for <c>0x20</c>–<c>0x7E</c>.</summary>
    private static readonly short[] HelveticaBoldWidths =
    [
        278, 333, 474, 556, 556, 889, 722, 278, 333, 333, 389, 584, 278, 333, 278, 278,
        556, 556, 556, 556, 556, 556, 556, 556, 556, 556, 333, 333, 584, 584, 584, 611,
        975, 722, 722, 722, 722, 667, 611, 778, 722, 278, 556, 722, 611, 833, 722, 778,
        667, 778, 722, 667, 611, 722, 667, 944, 667, 667, 611, 333, 278, 333, 584, 556,
        278, 556, 611, 556, 611, 556, 333, 611, 611, 278, 278, 556, 278, 889, 611, 611,
        611, 611, 389, 556, 333, 611, 556, 778, 556, 556, 500, 389, 280, 389, 584,
    ];

    /// <summary>The glyph for <paramref name="c"/> in <paramref name="face"/> (a box when there is no design).</summary>
    public static GlyphOutline GetGlyph(BuiltInFace face, char c)
    {
        GlyphOutline[] glyphs = Faces[(int)face].Value;
        return c is >= FirstChar and <= LastChar ? glyphs[c - FirstChar] : glyphs[^1];
    }

    /// <summary>The face's own advance width of <paramref name="c"/> (glyph units), used when a font has no <c>/Widths</c>.</summary>
    public static double Advance(BuiltInFace face, char c)
    {
        if (face is BuiltInFace.Mono or BuiltInFace.MonoBold)
        {
            return MonoAdvance;
        }

        ReadOnlySpan<short> widths = face == BuiltInFace.SansBold ? HelveticaBoldWidths : RasterVectorFont.HelveticaWidths;
        return c is >= FirstChar and <= LastChar ? widths[c - FirstChar] : 556;
    }

    /// <summary>True for the monospace faces.</summary>
    public static bool IsMonospace(BuiltInFace face) => face is BuiltInFace.Mono or BuiltInFace.MonoBold;

    private static double PenRadius(BuiltInFace face) => face switch
    {
        BuiltInFace.SansBold => 70,
        BuiltInFace.Mono => 34,
        BuiltInFace.MonoBold => 60,
        _ => 42,
    };

    private static GlyphOutline[] BuildFace(BuiltInFace face)
    {
        var budget = new RenderBudget(ImageDecodeLimits.Default, 0);
        ReadOnlySpan<string> skeletons = RasterVectorFont.GlyphSkeletons;
        ReadOnlySpan<short> helveticaWidths = RasterVectorFont.HelveticaWidths;
        var glyphs = new GlyphOutline[skeletons.Length + 1];
        for (int i = 0; i < skeletons.Length; i++)
        {
            char c = (char)(FirstChar + i);
            glyphs[i] = BuildGlyph(face, skeletons[i], helveticaWidths[i], Advance(face, c), budget);
        }

        double boxAdvance = Advance(face, '\0');
        string box = string.Create(CultureInfo.InvariantCulture, $"M60 0 L60 700 L{boxAdvance - 60} 700 L{boxAdvance - 60} 0 Z");
        glyphs[^1] = BuildGlyph(face, box, boxAdvance, boxAdvance, budget);
        return glyphs;
    }

    /// <summary>Lays a skeleton out for the face (width, pen compensation) and strokes it into polygons.</summary>
    private static GlyphOutline BuildGlyph(BuiltInFace face, string skeleton, double designAdvance, double advance, RenderBudget budget)
    {
        List<Polyline> strokes = ParseSkeleton(skeleton);
        if (strokes.Count == 0)
        {
            return new GlyphOutline([], advance);
        }

        double radius = PenRadius(face);
        (double inkMin, double inkMax) = HorizontalExtent(strokes);
        PdfMatrix layout = IsMonospace(face)
            ? CenterInCell(inkMin, inkMax)
            : PdfMatrix.Scaling(advance / designAdvance, 1);

        // Pull the skeleton inwards by the pen radius so the stroked outline keeps the designed extents.
        double laidMin = layout.Apply(inkMin, 0).X, laidMax = layout.Apply(inkMax, 0).X;
        double inkWidth = laidMax - laidMin;
        double sy = (RasterVectorFont.CapHeight - (2 * radius)) / RasterVectorFont.CapHeight;
        double sx = inkWidth > 4 * radius ? (inkWidth - (2 * radius)) / inkWidth : 1;
        double e = inkWidth > 4 * radius ? laidMin + radius - (laidMin * sx) : 0;
        var inset = new PdfMatrix(sx, 0, 0, sy, e, radius);

        PdfMatrix transform = layout.Multiply(inset);
        var placed = strokes.ConvertAll(s => s.Transform(transform));
        var style = new StrokeStyle(2 * radius, LineCap.Round, LineJoin.Round, 10, [], 0);
        return new GlyphOutline(Stroker.Stroke(placed, style, tolerance: 2, budget), advance);
    }

    private static PdfMatrix CenterInCell(double inkMin, double inkMax)
    {
        double width = inkMax - inkMin;
        double scale = width > 480 ? 480 / width : 1;
        double center = (inkMin + inkMax) / 2;
        return new PdfMatrix(scale, 0, 0, 1, (MonoAdvance / 2) - (center * scale), 0);
    }

    private static (double Min, double Max) HorizontalExtent(List<Polyline> strokes)
    {
        double min = double.MaxValue, max = double.MinValue;
        foreach (Polyline stroke in strokes)
        {
            for (int i = 0; i < stroke.Count; i++)
            {
                min = Math.Min(min, stroke.X(i));
                max = Math.Max(max, stroke.X(i));
            }
        }

        return (min, max);
    }

    /// <summary>Parses a glyph skeleton via <see cref="RasterVectorFont.ParseSkeleton"/> into polylines.</summary>
    private static List<Polyline> ParseSkeleton(string skeleton)
    {
        List<(List<(double X, double Y)> Points, bool Closed)> parsed = RasterVectorFont.ParseSkeleton(skeleton, arcStepDegrees: 10);
        var strokes = new List<Polyline>(parsed.Count);
        foreach ((List<(double X, double Y)> points, bool closed) in parsed)
        {
            var polyline = new Polyline { Closed = closed };
            foreach ((double x, double y) in points)
            {
                polyline.Add(x, y);
            }

            strokes.Add(polyline);
        }

        return strokes;
    }
}
