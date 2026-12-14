using DocuNet.Core.Imaging;
using DocuNet.Pdf.Writing;

namespace DocuNet.Pdf.Html;

/// <summary>
/// A painted item in flow coordinates: <c>x</c> from the left edge of the content area and <c>y</c> growing downwards
/// from the top of the first page's content area, so page <c>n</c> spans <c>[n × H, (n + 1) × H)</c>.
/// </summary>
internal abstract class DisplayItem
{
    public abstract double Top { get; }

    public abstract double Bottom { get; }

    /// <summary>True when the item may be sliced across pages (rectangles); otherwise it is painted on the page of its top.</summary>
    public virtual bool Splittable => false;

    public abstract void Shift(double dx, double dy);
}

internal sealed class TextDisplay(double x, double baseline, double lineTop, string text, PdfStandardFont font, double fontSize, RgbaColor color)
    : DisplayItem
{
    public double X { get; private set; } = x;

    public double Baseline { get; private set; } = baseline;

    public double LineTop { get; private set; } = lineTop;

    public string Text { get; } = text;

    public PdfStandardFont Font { get; } = font;

    public double FontSize { get; } = fontSize;

    public RgbaColor Color { get; } = color;

    public override double Top => LineTop;

    public override double Bottom => Baseline;

    public override void Shift(double dx, double dy)
    {
        X += dx;
        Baseline += dy;
        LineTop += dy;
    }
}

internal sealed class RectDisplay(double x, double y, double width, double height, RgbaColor color) : DisplayItem
{
    public double X { get; private set; } = x;

    public double Y { get; private set; } = y;

    public double Width { get; } = width;

    public double Height { get; } = height;

    public RgbaColor Color { get; } = color;

    public override double Top => Y;

    public override double Bottom => Y + Height;

    public override bool Splittable => true;

    public override void Shift(double dx, double dy)
    {
        X += dx;
        Y += dy;
    }
}

internal sealed class ImageDisplay(double x, double y, double width, double height, RasterImage image) : DisplayItem
{
    public double X { get; private set; } = x;

    public double Y { get; private set; } = y;

    public double Width { get; } = width;

    public double Height { get; } = height;

    public RasterImage Image { get; } = image;

    public override double Top => Y;

    public override double Bottom => Y + Height;

    public override void Shift(double dx, double dy)
    {
        X += dx;
        Y += dy;
    }
}

/// <summary>A filled circle (disc list marker) or ring (circle marker).</summary>
internal sealed class EllipseDisplay(double centerX, double centerY, double radius, RgbaColor color, bool filled, double lineTop) : DisplayItem
{
    public double CenterX { get; private set; } = centerX;

    public double CenterY { get; private set; } = centerY;

    public double Radius { get; } = radius;

    public RgbaColor Color { get; } = color;

    public bool Filled { get; } = filled;

    public double LineTop { get; private set; } = lineTop;

    public override double Top => LineTop;

    public override double Bottom => CenterY + Radius;

    public override void Shift(double dx, double dy)
    {
        CenterX += dx;
        CenterY += dy;
        LineTop += dy;
    }
}

/// <summary>
/// The background and borders of a box. It is added before the box's content (so it paints underneath) and its
/// geometry is filled in once the content height is known. Painting expands it into rectangles, which are sliced at
/// page boundaries.
/// </summary>
internal sealed class BoxDecorationDisplay : DisplayItem
{
    public double X { get; private set; }

    public double Y { get; private set; }

    public double Width { get; private set; }

    public double Height { get; private set; }

    public ComputedStyle? Style { get; private set; }

    /// <summary>Collapsed-border tables: borders are centred on the box edges instead of drawn inside them.</summary>
    public bool Straddle { get; private set; }

    public override double Top => Y - (Straddle ? MaxBorder / 2 : 0);

    public override double Bottom => Y + Height + (Straddle ? MaxBorder / 2 : 0);

    public override bool Splittable => true;

    private double MaxBorder => Style is null ? 0 : Math.Max(Math.Max(Style.BorderWidth(0), Style.BorderWidth(1)), Math.Max(Style.BorderWidth(2), Style.BorderWidth(3)));

    /// <summary>Paints only the background (table rows in the separated-borders model have no borders).</summary>
    public bool BackgroundOnly { get; private set; }

    public void Set(double x, double y, double width, double height, ComputedStyle style, bool straddle = false, bool backgroundOnly = false)
    {
        BackgroundOnly = backgroundOnly;
        X = x;
        Y = y;
        Width = Math.Max(0, width);
        Height = Math.Max(0, height);
        Style = style;
        Straddle = straddle;
    }

    public override void Shift(double dx, double dy)
    {
        X += dx;
        Y += dy;
    }

    /// <summary>Expands the decoration into filled rectangles: background first, then the four borders.</summary>
    public IEnumerable<RectDisplay> ToRectangles()
    {
        if (Style is not { Hidden: false } style)
        {
            yield break;
        }

        if (style.BackgroundColor.A > 0 && Width > 0 && Height > 0)
        {
            yield return new RectDisplay(X, Y, Width, Height, style.BackgroundColor);
        }

        if (BackgroundOnly)
        {
            yield break;
        }

        double top = style.BorderWidth(0);
        double right = style.BorderWidth(1);
        double bottom = style.BorderWidth(2);
        double left = style.BorderWidth(3);
        double inset = Straddle ? 0.5 : 0;
        double x0 = X - (left * inset);
        double y0 = Y - (top * inset);
        double x1 = X + Width + (right * inset);
        double y1 = Y + Height + (bottom * inset);
        if (top > 0)
        {
            yield return new RectDisplay(x0, y0, x1 - x0, top, style.BorderColor(0));
        }

        if (bottom > 0)
        {
            yield return new RectDisplay(x0, y1 - bottom, x1 - x0, bottom, style.BorderColor(2));
        }

        if (left > 0)
        {
            yield return new RectDisplay(x0, y0, left, y1 - y0, style.BorderColor(3));
        }

        if (right > 0)
        {
            yield return new RectDisplay(x1 - right, y0, right, y1 - y0, style.BorderColor(1));
        }
    }
}
