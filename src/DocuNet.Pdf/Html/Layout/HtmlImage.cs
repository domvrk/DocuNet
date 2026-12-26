using DocuNet.Core.Imaging;
using DocuNet.Pdf.Writing;

namespace DocuNet.Pdf.Html;

/// <summary>A loaded image with its size in pixels: either decoded pixels or a JPEG file to embed without decoding it.</summary>
internal sealed class HtmlImage
{
    public HtmlImage(RasterImage raster)
    {
        Raster = raster;
        Width = raster.Width;
        Height = raster.Height;
    }

    public HtmlImage(int width, int height, PdfDocumentBuilder.ImageEntry jpeg)
    {
        Jpeg = jpeg;
        Width = width;
        Height = height;
    }

    public int Width { get; }

    public int Height { get; }

    /// <summary>The decoded pixels, encoded when the image is painted; null when <see cref="Jpeg"/> is set.</summary>
    public RasterImage? Raster { get; }

    /// <summary>The JPEG file as a PDF image; null when <see cref="Raster"/> is set.</summary>
    public PdfDocumentBuilder.ImageEntry? Jpeg { get; }
}
