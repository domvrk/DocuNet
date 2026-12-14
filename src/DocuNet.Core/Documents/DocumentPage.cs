using DocuNet.Core.Imaging;
using DocuNet.Core.Internal;

namespace DocuNet.Core.Documents;

/// <summary>
/// Represents a single page or image frame within a <see cref="Document"/>.
/// Supports both raster-backed pages (PNG, JPEG, TIFF) and lazy/vector-backed pages (PDF)
/// that rasterize on demand at a requested DPI.
/// </summary>
public sealed class DocumentPage
{
    private readonly RasterImage? _rasterImage;
    private readonly Func<double, RasterImage>? _rasterizer;

    /// <summary>The clockwise rotation applied to <see cref="_rasterizer"/>'s output (vector pages only).</summary>
    private readonly RotationAngle _pendingRotation;

    /// <summary>Page width in PDF points (1 point = 1/72 inch).</summary>
    public double WidthPoints { get; }

    /// <summary>Page height in PDF points (1 point = 1/72 inch).</summary>
    public double HeightPoints { get; }

    /// <summary>True when the page already holds an in-memory raster image.</summary>
    public bool IsRaster => _rasterImage is not null;

    private DocumentPage(
        double widthPoints,
        double heightPoints,
        RasterImage? rasterImage,
        Func<double, RasterImage>? rasterizer,
        RotationAngle pendingRotation = RotationAngle.None)
    {
        Guard.ThrowIfNotFinitePositive(widthPoints);
        Guard.ThrowIfNotFinitePositive(heightPoints);

        WidthPoints = widthPoints;
        HeightPoints = heightPoints;
        _rasterImage = rasterImage;
        _rasterizer = rasterizer;
        _pendingRotation = pendingRotation;
    }

    /// <summary>Creates a page backed directly by an existing <see cref="RasterImage"/>.</summary>
    public static DocumentPage FromRaster(RasterImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        return new DocumentPage(image.WidthPoints, image.HeightPoints, image, rasterizer: null);
    }

    /// <summary>Creates a vector/lazy page (such as a PDF page) that renders to a raster at a caller-chosen DPI.</summary>
    public static DocumentPage FromVector(double widthPoints, double heightPoints, Func<double, RasterImage> rasterizer)
    {
        ArgumentNullException.ThrowIfNull(rasterizer);
        return new DocumentPage(widthPoints, heightPoints, rasterImage: null, rasterizer);
    }

    /// <summary>
    /// Returns the page as a <see cref="RasterImage"/>.
    /// For raster-backed pages, returns the underlying image directly;
    /// for vector pages, invokes the page rasterizer at <paramref name="dpi"/>.
    /// </summary>
    /// <param name="dpi">The resolution for vector pages (finite, greater than zero); ignored by raster pages.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="dpi"/> is not a finite number greater than zero.</exception>
    public RasterImage RenderToRaster(double dpi = 150.0)
    {
        Guard.ThrowIfNotFinitePositive(dpi);
        if (_rasterImage is not null)
        {
            return _rasterImage;
        }

        RasterImage rendered = _rasterizer!(dpi);
        return _pendingRotation == RotationAngle.None ? rendered : rendered.Rotate(_pendingRotation);
    }

    /// <summary>Returns a copy of this page rotated clockwise by <paramref name="angle"/>.</summary>
    /// <remarks>
    /// <para>
    /// A raster-backed page returns a new raster-backed page over <see cref="RasterImage.Rotate(RotationAngle)"/>
    /// (a newly allocated image, also for <see cref="RotationAngle.None"/>).
    /// </para>
    /// <para>
    /// A vector page stays lazy: the result renders through the same rasterizer and rotates the rendered image.
    /// Rotations of a vector page compose, so rotating twice by 90° renders with a single 180° rotation, and rotations
    /// that add up to a multiple of 360° add no rotation at all. The rasterizer is shared, so whatever it depends on
    /// (such as the decoded document's backing resource) must stay alive while the rotated page is rendered.
    /// </para>
    /// <para>
    /// For <see cref="RotationAngle.Clockwise90"/> and <see cref="RotationAngle.Clockwise270"/>,
    /// <see cref="WidthPoints"/> and <see cref="HeightPoints"/> swap.
    /// </para>
    /// </remarks>
    /// <param name="angle">The clockwise rotation.</param>
    /// <returns>The rotated page.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="angle"/> is not a defined <see cref="RotationAngle"/>.</exception>
    public DocumentPage Rotate(RotationAngle angle)
    {
        RotationAngleHelpers.ThrowIfUndefined(angle);

        if (_rasterImage is not null)
        {
            return FromRaster(_rasterImage.Rotate(angle));
        }

        bool swap = angle.SwapsAxes();
        return new DocumentPage(
            swap ? HeightPoints : WidthPoints,
            swap ? WidthPoints : HeightPoints,
            rasterImage: null,
            _rasterizer,
            _pendingRotation.Then(angle));
    }
}
