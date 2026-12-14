using DocuNet.Pdf.Objects;

namespace DocuNet.Pdf;

/// <summary>
/// A rectangle in PDF user space (§7.9.5), e.g. a page's <c>/MediaBox [0 0 612 792]</c>. Units are points (1/72 inch).
/// </summary>
/// <remarks>
/// PDF writes rectangles as two opposite corners <c>[llx lly urx ury]</c>; any two diagonally opposite corners are
/// allowed, so <see cref="FromCorners"/> normalises them so that <see cref="Left"/> ≤ <see cref="Right"/> and
/// <see cref="Bottom"/> ≤ <see cref="Top"/>.
/// </remarks>
/// <param name="Left">Lower-left x.</param>
/// <param name="Bottom">Lower-left y.</param>
/// <param name="Right">Upper-right x.</param>
/// <param name="Top">Upper-right y.</param>
public readonly record struct PdfRectangle(double Left, double Bottom, double Right, double Top)
{
    /// <summary>US Letter portrait, 612 × 792 points: the fallback when a page has no usable <c>/MediaBox</c>.</summary>
    public static PdfRectangle Letter { get; } = new(0, 0, 612, 792);

    /// <summary>The width (<see cref="Right"/> − <see cref="Left"/>).</summary>
    public double Width => Right - Left;

    /// <summary>The height (<see cref="Top"/> − <see cref="Bottom"/>).</summary>
    public double Height => Top - Bottom;

    /// <summary>Creates a normalised rectangle from any two diagonally opposite corners.</summary>
    public static PdfRectangle FromCorners(double x1, double y1, double x2, double y2) =>
        new(Math.Min(x1, x2), Math.Min(y1, y2), Math.Max(x1, x2), Math.Max(y1, y2));

    /// <summary>Reads a rectangle from a 4-number array such as <c>[0 0 612 792]</c>.</summary>
    public static bool TryFromArray(PdfObject? value, out PdfRectangle rectangle, IPdfObjectResolver? resolver = null)
    {
        if (resolver is not null)
        {
            value = resolver.Resolve(value);
        }

        if (value is PdfArray array && array.Count == 4 && array.TryGetNumbers(out double[] n, resolver))
        {
            rectangle = FromCorners(n[0], n[1], n[2], n[3]);
            return true;
        }

        rectangle = default;
        return false;
    }

    /// <summary>The overlapping area of two rectangles (empty, with zero size, if they do not overlap).</summary>
    public PdfRectangle Intersect(PdfRectangle other)
    {
        double left = Math.Max(Left, other.Left);
        double bottom = Math.Max(Bottom, other.Bottom);
        double right = Math.Max(left, Math.Min(Right, other.Right));
        double top = Math.Max(bottom, Math.Min(Top, other.Top));
        return new PdfRectangle(left, bottom, right, top);
    }

    /// <inheritdoc />
    public override string ToString() => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"[{Left} {Bottom} {Right} {Top}]");
}
