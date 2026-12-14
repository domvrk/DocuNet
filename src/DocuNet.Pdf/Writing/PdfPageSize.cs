using System.Globalization;

namespace DocuNet.Pdf.Writing;

/// <summary>
/// A page size in PDF points (1/72 inch), used as the page's <c>/MediaBox</c> <c>[0 0 width height]</c>.
/// </summary>
/// <remarks>
/// Use a preset (<see cref="Letter"/>, <see cref="A4"/>, ...) or <see cref="FromInches"/> / <see cref="FromMillimeters"/>,
/// and <see cref="Landscape"/> / <see cref="Portrait"/> to choose the orientation. <c>default(PdfPageSize)</c> has
/// zero dimensions and is rejected wherever a page size is required.
/// </remarks>
public readonly record struct PdfPageSize
{
    /// <summary>
    /// The smallest size, in points, accepted for page dimensions and for drawn sizes, widths and font sizes
    /// (0.001 pt). PDF numbers are written with up to six decimals, so anything smaller could be written as <c>0</c>
    /// (a zero-area page, a singular image matrix or <c>0 Tf</c>).
    /// </summary>
    public const double MinimumDimension = 0.001;

    private const double PointsPerInch = 72.0;
    private const double MillimetersPerInch = 25.4;

    /// <summary>Creates a page size, in points.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A dimension is NaN, infinite, or smaller than <see cref="MinimumDimension"/>.</exception>
    public PdfPageSize(double widthPoints, double heightPoints)
    {
        WidthPoints = Validate(widthPoints, nameof(widthPoints));
        HeightPoints = Validate(heightPoints, nameof(heightPoints));
    }

    /// <summary>US Letter, 8.5 × 11 in (612 × 792 pt): the default page size.</summary>
    public static PdfPageSize Letter { get; } = new(612, 792);

    /// <summary>ISO A4, 210 × 297 mm (595.28 × 841.89 pt).</summary>
    public static PdfPageSize A4 { get; } = new(595.28, 841.89);

    /// <summary>US Legal, 8.5 × 14 in (612 × 1008 pt).</summary>
    public static PdfPageSize Legal { get; } = new(612, 1008);

    /// <summary>ISO A5, 148 × 210 mm (419.53 × 595.28 pt).</summary>
    public static PdfPageSize A5 { get; } = new(419.53, 595.28);

    /// <summary>US Tabloid, 11 × 17 in (792 × 1224 pt).</summary>
    public static PdfPageSize Tabloid { get; } = new(792, 1224);

    /// <summary>The page width in points.</summary>
    public double WidthPoints { get; }

    /// <summary>The page height in points.</summary>
    public double HeightPoints { get; }

    /// <summary>The page width in points (same as <see cref="WidthPoints"/>).</summary>
    public double Width => WidthPoints;

    /// <summary>The page height in points (same as <see cref="HeightPoints"/>).</summary>
    public double Height => HeightPoints;

    /// <summary>True when the page is wider than it is tall.</summary>
    public bool IsLandscape => WidthPoints > HeightPoints;

    /// <summary>A page size given in inches.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A dimension is NaN, infinite, or smaller than <see cref="MinimumDimension"/>.</exception>
    public static PdfPageSize FromInches(double widthInches, double heightInches) =>
        new(Validate(widthInches, nameof(widthInches)) * PointsPerInch, Validate(heightInches, nameof(heightInches)) * PointsPerInch);

    /// <summary>A page size given in millimeters.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A dimension is NaN, infinite, or smaller than <see cref="MinimumDimension"/>.</exception>
    public static PdfPageSize FromMillimeters(double widthMm, double heightMm) =>
        new(
            Validate(widthMm, nameof(widthMm)) * PointsPerInch / MillimetersPerInch,
            Validate(heightMm, nameof(heightMm)) * PointsPerInch / MillimetersPerInch);

    /// <summary>This size in landscape orientation (width and height swapped if the page is portrait).</summary>
    public PdfPageSize Landscape() => WidthPoints < HeightPoints ? new PdfPageSize(HeightPoints, WidthPoints) : this;

    /// <summary>This size in portrait orientation (width and height swapped if the page is landscape).</summary>
    public PdfPageSize Portrait() => WidthPoints > HeightPoints ? new PdfPageSize(HeightPoints, WidthPoints) : this;

    /// <inheritdoc/>
    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{WidthPoints:0.##} x {HeightPoints:0.##} pt");

    /// <summary>Throws unless the size is usable (non-default, i.e. both dimensions positive).</summary>
    internal void EnsureValid(string paramName)
    {
        if (WidthPoints < MinimumDimension || HeightPoints < MinimumDimension)
        {
            throw new ArgumentException("The page size must have positive dimensions (default(PdfPageSize) is not a valid size).", paramName);
        }
    }

    private static double Validate(double value, string paramName)
    {
        if (!double.IsFinite(value) || value < MinimumDimension)
        {
            throw new ArgumentOutOfRangeException(paramName, value, "Page dimensions must be finite numbers of at least 0.001.");
        }

        try
        {
            _ = PdfWriter.FormatReal(value);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            throw new ArgumentOutOfRangeException(paramName, value, ex.Message);
        }

        return value;
    }
}
