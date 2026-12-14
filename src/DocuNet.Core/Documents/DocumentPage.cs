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

    /// <summary>Page width in PDF points (1 point = 1/72 inch).</summary>
    public double WidthPoints { get; }

    /// <summary>Page height in PDF points (1 point = 1/72 inch).</summary>
    public double HeightPoints { get; }

    /// <summary>True when the page already holds an in-memory raster image.</summary>
    public bool IsRaster => _rasterImage is not null;

    private DocumentPage(double widthPoints, double heightPoints, RasterImage? rasterImage, Func<double, RasterImage>? rasterizer)
    {
        Guard.ThrowIfNotFinitePositive(widthPoints);
        Guard.ThrowIfNotFinitePositive(heightPoints);

        WidthPoints = widthPoints;
        HeightPoints = heightPoints;
        _rasterImage = rasterImage;
        _rasterizer = rasterizer;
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
        return _rasterImage ?? _rasterizer!(dpi);
    }
}
