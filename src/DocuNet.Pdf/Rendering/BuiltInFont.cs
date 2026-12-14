using System.Globalization;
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
    public const char FirstChar = ' ';

    public const char LastChar = '~';

    private const double CapHeight = 700;
    private const double MonoAdvance = 600;

    private static readonly Lazy<GlyphOutline[]>[] Faces =
    [
        new(() => BuildFace(BuiltInFace.Sans)),
        new(() => BuildFace(BuiltInFace.SansBold)),
        new(() => BuildFace(BuiltInFace.Mono)),
        new(() => BuildFace(BuiltInFace.MonoBold)),
    ];

    /// <summary>Helvetica advance widths for <c>0x20</c>–<c>0x7E</c> (quote characters as in StandardEncoding).</summary>
    private static readonly short[] HelveticaWidths =
    [
        278, 278, 355, 556, 556, 889, 667, 222, 333, 333, 389, 584, 278, 333, 278, 278, // row 0x20: punctuation
        556, 556, 556, 556, 556, 556, 556, 556, 556, 556, 278, 278, 584, 584, 584, 556, // row 0x30: digits
        1015, 667, 667, 722, 722, 667, 611, 778, 722, 278, 500, 667, 556, 833, 722, 778, // row 0x40: capitals
        667, 778, 722, 667, 611, 722, 667, 944, 667, 667, 611, 278, 278, 278, 469, 556, // row 0x50: capitals
        222, 556, 556, 500, 556, 556, 278, 556, 556, 222, 222, 500, 222, 833, 556, 556, // row 0x60: lowercase
        556, 556, 333, 500, 278, 556, 500, 722, 500, 500, 500, 334, 260, 334, 584,      // row 0x70: lowercase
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

    /// <summary>
    /// Glyph skeletons for <c>0x20</c>–<c>0x7E</c> in a tiny path language (glyph units, y up):
    /// <c>M x y</c> starts a stroke, <c>L x y</c> draws a line, <c>A cx cy rx ry a0 a1</c> continues with an
    /// elliptical arc from angle <c>a0</c> to <c>a1</c> (degrees, counter-clockwise when increasing), <c>E</c> is an
    /// arc that starts a new stroke, and <c>Z</c> closes the stroke. A zero-length stroke is a dot.
    /// </summary>
    private static readonly string[] Skeletons =
    [
        "", // space
        "M139 700 L139 210 M139 0 L139 0", // !
        "M100 700 L100 480 M255 700 L255 480", // "
        "M200 680 L160 20 M396 680 L356 20 M80 470 L500 470 M56 230 L476 230", // #
        "E278 520 200 160 20 270 A278 190 210 170 90 -160 M278 760 L278 -70", // $
        "M680 700 L210 0 E220 550 130 150 0 360 E670 150 130 150 0 360", // %
        "M620 0 L210 470 A305 590 115 110 220 -40 L130 250 A280 190 170 190 150 330 L580 280", // &
        "M120 700 L100 540", // ' (quoteright)
        "E330 310 200 420 125 235", // (
        "E3 310 200 420 55 -55", // )
        "M195 700 L195 470 M90 650 L300 520 M300 650 L90 520", // *
        "M292 80 L292 500 M80 290 L504 290", // +
        "M139 80 L139 0 L95 -130", // ,
        "M50 260 L283 260", // -
        "M139 0 L139 0", // .
        "M260 720 L20 -20", // /
        "E278 350 220 350 0 360", // 0
        "M120 540 L300 700 L300 0", // 1
        "E278 490 215 210 160 -35 L60 0 L500 0", // 2
        "E278 530 200 170 150 -90 A278 190 220 190 90 -150", // 3
        "M420 0 L420 700 L40 220 L530 220", // 4
        "M470 700 L120 700 L90 380 A275 235 225 235 140 -150", // 5
        "E285 225 215 225 0 360 M70 225 L70 420 A295 470 225 230 180 40", // 6
        "M50 700 L510 700 L200 0", // 7
        "E278 535 185 165 0 360 E278 190 225 190 0 360", // 8
        "E271 475 215 225 0 360 M486 475 L486 280 A261 230 225 230 0 -140", // 9
        "M139 500 L139 500 M139 0 L139 0", // :
        "M139 500 L139 500 M139 80 L139 0 L95 -130", // semicolon
        "M500 520 L84 290 L500 60", // <
        "M84 390 L500 390 M84 190 L500 190", // =
        "M84 520 L500 290 L84 60", // >
        "E278 510 200 190 160 -60 L280 250 L280 190 M280 0 L280 0", // ?
        "E508 300 200 200 0 360 M708 480 L708 170 A808 170 100 100 180 345 A508 300 450 420 10 320", // @
        "M20 0 L333 700 L647 0 M130 240 L537 240", // A
        "M80 0 L80 700 L390 700 A390 525 190 175 90 -90 L80 350 M390 350 A390 175 210 175 90 -90 L80 0", // B
        "E400 350 330 350 40 320", // C
        "M80 0 L80 700 L330 700 A330 350 320 350 90 -90 Z", // D
        "M590 700 L80 700 L80 0 L600 0 M80 360 L550 360", // E
        "M560 700 L80 700 L80 0 M80 360 L520 360", // F
        "E410 350 340 350 45 360 L470 350", // G
        "M80 0 L80 700 M642 0 L642 700 M80 360 L642 360", // H
        "M139 0 L139 700", // I
        "M420 700 L420 200 A245 200 175 200 0 -180", // J
        "M80 0 L80 700 M630 700 L80 250 M270 410 L650 0", // K
        "M80 700 L80 0 L520 0", // L
        "M80 0 L80 700 L416 0 L753 700 L753 0", // M
        "M80 0 L80 700 L642 0 L642 700", // N
        "E389 350 330 350 0 360", // O
        "M80 0 L80 700 L390 700 A390 520 200 180 90 -90 L80 340", // P
        "E389 350 330 350 0 360 M470 170 L700 -20", // Q
        "M80 0 L80 700 L400 700 A400 525 200 175 90 -90 L80 350 M400 350 L640 0", // R
        "E333 525 245 175 20 270 A333 175 255 175 90 -160", // S
        "M20 700 L591 700 M305 700 L305 0", // T
        "M80 700 L80 250 A361 250 281 250 180 360 L642 700", // U
        "M20 700 L333 0 L647 700", // V
        "M20 700 L240 0 L472 640 L704 0 L924 700", // W
        "M40 700 L627 0 M627 700 L40 0", // X
        "M20 700 L333 340 L647 700 M333 340 L333 0", // Y
        "M50 700 L560 700 L50 0 L570 0", // Z
        "M230 760 L90 760 L90 -150 L230 -150", // [
        "M20 720 L260 -20", // \
        "M48 760 L188 760 L188 -150 L48 -150", // ]
        "M60 330 L235 700 L410 330", // ^
        "M0 -150 L556 -150", // _
        "M100 540 L120 700", // ` (quoteleft)
        "E270 370 190 150 150 0 L460 40 L505 0 M460 280 L260 280 A260 145 200 140 90 330", // a
        "M70 720 L70 0 E300 260 230 260 0 360", // b
        "E270 260 210 260 50 310", // c
        "M486 720 L486 0 E256 260 230 260 0 360", // d
        "M70 270 L490 270 A280 260 210 260 0 320", // e
        "M100 0 L100 590 A205 590 105 130 180 60 M25 510 L250 510", // f
        "M486 520 L486 -30 A276 -30 210 180 0 -155 E266 285 220 240 0 360", // g
        "M70 720 L70 0 M70 330 A275 330 205 190 180 0 L480 0", // h
        "M111 520 L111 0 M111 700 L111 700", // i
        "M130 520 L130 -110 A40 -110 90 100 0 -90 M130 700 L130 700", // j
        "M70 720 L70 0 M450 520 L70 190 M210 310 L470 0", // k
        "M111 720 L111 0", // l
        "M70 520 L70 0 M70 370 A243 370 173 150 180 0 L416 0 M416 370 A590 370 173 150 180 0 L763 0", // m
        "M70 520 L70 0 M70 330 A275 330 205 190 180 0 L480 0", // n
        "E278 260 210 260 0 360", // o
        "M70 520 L70 -210 E300 260 230 260 0 360", // p
        "M486 520 L486 -210 E256 260 230 260 0 360", // q
        "M70 520 L70 0 M70 300 A250 300 180 210 180 80", // r
        "E250 395 175 125 15 270 A250 135 185 135 90 -165", // s
        "M120 650 L120 90 A200 90 80 90 180 300 M25 520 L250 520", // t
        "M70 520 L70 190 A275 190 205 190 180 360 M480 520 L480 0", // u
        "M20 520 L250 0 L480 520", // v
        "M15 520 L180 0 L361 460 L542 0 L707 520", // w
        "M30 520 L470 0 M470 520 L30 0", // x
        "M20 520 L260 30 M480 520 L190 -200 L100 -205", // y
        "M50 520 L450 520 L50 0 L460 0", // z
        "M280 760 L190 740 L170 400 L70 310 L170 220 L190 -120 L280 -150", // left brace
        "M130 760 L130 -150", // |
        "M54 760 L144 740 L164 400 L264 310 L164 220 L144 -120 L54 -150", // right brace
        "M70 260 L140 330 L240 330 L350 250 L440 250 L510 320", // ~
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

        short[] widths = face == BuiltInFace.SansBold ? HelveticaBoldWidths : HelveticaWidths;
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
        var glyphs = new GlyphOutline[Skeletons.Length + 1];
        for (int i = 0; i < Skeletons.Length; i++)
        {
            char c = (char)(FirstChar + i);
            glyphs[i] = BuildGlyph(face, Skeletons[i], HelveticaWidths[i], Advance(face, c), budget);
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
        double sy = (CapHeight - (2 * radius)) / CapHeight;
        PdfMatrix inset = inkWidth > 4 * radius
            ? new PdfMatrix((inkWidth - (2 * radius)) / inkWidth, 0, 0, sy, 0, radius)
            : new PdfMatrix(1, 0, 0, sy, 0, radius);
        if (inkWidth > 4 * radius)
        {
            // Scale about laidMin, then shift right by the pen radius.
            inset = inset with { E = laidMin + radius - (laidMin * inset.A) };
        }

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

    /// <summary>Parses the skeleton language described at <see cref="Skeletons"/>.</summary>
    private static List<Polyline> ParseSkeleton(string skeleton)
    {
        var strokes = new List<Polyline>();
        Polyline? current = null;
        string[] parts = skeleton.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int i = 0;
        while (i < parts.Length)
        {
            char command = parts[i][0];
            int arity = command switch { 'A' or 'E' => 6, 'Z' => 0, _ => 2 };
            var args = new double[arity];
            for (int k = 0; k < arity; k++)
            {
                string token = k == 0 ? parts[i][1..] : parts[i + k];
                args[k] = double.Parse(token, NumberStyles.Float, CultureInfo.InvariantCulture);
            }

            i += Math.Max(1, arity);
            switch (command)
            {
                case 'M':
                    current = new Polyline();
                    current.Add(args[0], args[1]);
                    strokes.Add(current);
                    break;
                case 'L':
                    current?.Add(args[0], args[1]);
                    break;
                case 'Z':
                    if (current is not null)
                    {
                        current.Closed = true;
                    }

                    break;
                default:
                    if (command == 'E' || current is null)
                    {
                        current = new Polyline();
                        strokes.Add(current);
                    }

                    AddArc(current, args);
                    break;
            }
        }

        return strokes;
    }

    private static void AddArc(Polyline stroke, double[] a)
    {
        (double cx, double cy, double rx, double ry, double start, double end) = (a[0], a[1], a[2], a[3], a[4], a[5]);
        int steps = Math.Max(2, (int)Math.Ceiling(Math.Abs(end - start) / 10));
        for (int s = 0; s <= steps; s++)
        {
            double angle = (start + ((end - start) * s / steps)) * Math.PI / 180;
            stroke.Add(cx + (rx * Math.Cos(angle)), cy + (ry * Math.Sin(angle)));
        }
    }
}
