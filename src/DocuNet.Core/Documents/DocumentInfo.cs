using DocuNet.Core.Imaging;
using DocuNet.Core.Internal;

namespace DocuNet.Core.Documents;

/// <summary>
/// What the headers of a file say about a document: its format, page count and the size, resolution and pixel format of
/// its first page, as returned by <see cref="Codecs.CodecRegistry.Identify"/> without decoding any pixels.
/// </summary>
public sealed record DocumentInfo
{
    /// <summary>Describes a document whose first page is a raster image.</summary>
    /// <param name="format">The file format.</param>
    /// <param name="width">Width of the first page in pixels.</param>
    /// <param name="height">Height of the first page in pixels.</param>
    /// <param name="dpiX">Horizontal resolution of the first page in dots per inch.</param>
    /// <param name="dpiY">Vertical resolution of the first page in dots per inch.</param>
    /// <param name="pageCount">The number of pages.</param>
    /// <param name="pixelFormat">The pixel format the first page decodes to, or null when unknown.</param>
    /// <exception cref="ArgumentOutOfRangeException">A size, resolution or the page count is not positive (and finite).</exception>
    public DocumentInfo(DocumentFormat format, int width, int height, double dpiX, double dpiY, int pageCount, PixelFormat? pixelFormat)
        : this(format, width, height, dpiX, dpiY, width * 72.0 / dpiX, height * 72.0 / dpiY, pageCount, pixelFormat)
    {
    }

    private DocumentInfo(
        DocumentFormat format,
        int width,
        int height,
        double dpiX,
        double dpiY,
        double widthPoints,
        double heightPoints,
        int pageCount,
        PixelFormat? pixelFormat)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        Guard.ThrowIfNotFinitePositive(dpiX);
        Guard.ThrowIfNotFinitePositive(dpiY);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageCount);

        Format = format;
        Width = width;
        Height = height;
        DpiX = dpiX;
        DpiY = dpiY;
        WidthPoints = widthPoints;
        HeightPoints = heightPoints;
        PageCount = pageCount;
        PixelFormat = pixelFormat;
    }

    /// <summary>The file format.</summary>
    public DocumentFormat Format { get; }

    /// <summary>
    /// Width of the first page in pixels. A vector page (PDF) has no pixels of its own, so this is its size at 72 DPI:
    /// <see cref="WidthPoints"/> rounded to a whole number, at least 1.
    /// </summary>
    public int Width { get; }

    /// <summary>Height of the first page in pixels (for a vector page at 72 DPI, like <see cref="Width"/>).</summary>
    public int Height { get; }

    /// <summary>Horizontal resolution of the first page in dots per inch; 72 when the file states none, and for vector pages.</summary>
    /// <remarks>
    /// Identifying a JPEG stops at its frame header (SOF). A resolution stated only by an EXIF segment after that header is
    /// not seen, so this is 72 although the decoded image has the stated resolution.
    /// </remarks>
    public double DpiX { get; }

    /// <summary>Vertical resolution of the first page in dots per inch; 72 when the file states none, and for vector pages.</summary>
    /// <remarks>
    /// Identifying a JPEG stops at its frame header (SOF). A resolution stated only by an EXIF segment after that header is
    /// not seen, so this is 72 although the decoded image has the stated resolution.
    /// </remarks>
    public double DpiY { get; }

    /// <summary>Width of the first page in PDF points (1 point = 1/72 inch).</summary>
    public double WidthPoints { get; }

    /// <summary>Height of the first page in PDF points (1 point = 1/72 inch).</summary>
    public double HeightPoints { get; }

    /// <summary>The number of pages (1 for single-image formats).</summary>
    public int PageCount { get; }

    /// <summary>
    /// The pixel format the first page decodes to, or null for vector pages (PDF) and when it cannot be told without
    /// decoding the pixels.
    /// </summary>
    /// <remarks>
    /// For a WebP file this follows the alpha flags of its headers, which are only a hint: a lossless still image whose header
    /// claims no alpha is reported as <see cref="Imaging.PixelFormat.Rgb24"/>, but decodes to
    /// <see cref="Imaging.PixelFormat.Rgba32"/> when its pixels do use alpha.
    /// </remarks>
    public PixelFormat? PixelFormat { get; }

    /// <summary>
    /// The EXIF orientation of the first page as stated in the file's headers (a JPEG <c>APP1</c> EXIF segment, a PNG
    /// <c>eXIf</c> chunk before the image data, or a TIFF <c>Orientation</c> tag), or null when the file states none or
    /// it is malformed. <see cref="Width"/> and <see cref="Height"/> are the stored size; for orientations 5 to 8
    /// (<see cref="ExifOrientation.LeftTop"/> to <see cref="ExifOrientation.LeftBottom"/>) the image is displayed, and
    /// <see cref="RasterImage.AutoOrient"/> stores it, with width and height swapped.
    /// </summary>
    /// <remarks>
    /// The PNG specification also allows the <c>eXIf</c> chunk after the image data (<c>IDAT</c>). Finding it there would take
    /// reading the whole file, so such an orientation is null here although the decoded image has it. The same goes for a JPEG
    /// whose EXIF segment comes after the frame header (SOF), where identifying it stops.
    /// </remarks>
    public ExifOrientation? Orientation { get; init; }

    /// <summary>Describes a document whose first page is a vector page of the given size, at a nominal 72 DPI.</summary>
    /// <param name="format">The file format.</param>
    /// <param name="widthPoints">Width of the first page in points.</param>
    /// <param name="heightPoints">Height of the first page in points.</param>
    /// <param name="pageCount">The number of pages.</param>
    /// <returns>The description, with no <see cref="PixelFormat"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A size is not finite and positive, or there are no pages.</exception>
    public static DocumentInfo FromVector(DocumentFormat format, double widthPoints, double heightPoints, int pageCount)
    {
        Guard.ThrowIfNotFinitePositive(widthPoints);
        Guard.ThrowIfNotFinitePositive(heightPoints);
        return new DocumentInfo(
            format, ToPixels(widthPoints), ToPixels(heightPoints), 72.0, 72.0, widthPoints, heightPoints, pageCount, pixelFormat: null);
    }

    /// <summary>Describes an already decoded document (see <see cref="Codecs.IFormatCodec.Identify"/>'s default implementation).</summary>
    /// <exception cref="InvalidOperationException">The document has no pages.</exception>
    internal static DocumentInfo FromDocument(Document document, DocumentFormat format)
    {
        if (document.PageCount == 0)
        {
            throw new InvalidOperationException("The document has no pages to identify.");
        }

        DocumentPage page = document.Pages[0];
        if (!page.IsRaster)
        {
            return FromVector(format, page.WidthPoints, page.HeightPoints, document.PageCount);
        }

        RasterImage image = page.RenderToRaster();
        return new DocumentInfo(format, image.Width, image.Height, image.DpiX, image.DpiY, document.PageCount, image.Format)
        {
            Orientation = image.Orientation,
        };
    }

    private static int ToPixels(double points) => (int)Math.Clamp(Math.Round(points), 1, int.MaxValue);
}
