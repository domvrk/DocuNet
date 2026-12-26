using DocuNet.Core.Imaging;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary><see cref="PdfDocumentBuilder.AddImagePage"/> accepts every <see cref="PixelFormat"/>.</summary>
public sealed class PdfExtendedPixelFormatTests
{
    public static TheoryData<PixelFormat> Formats => new(Enum.GetValues<PixelFormat>());

    [Theory]
    [MemberData(nameof(Formats))]
    public void Flate_Images_Keep_The_8_Bit_Pixels_Of_Every_Format(PixelFormat format)
    {
        RasterImage source = Pattern(21, 9, format);
        PdfDocument document = PdfDocument.Open(new PdfDocumentBuilder().AddImagePage(source).ToArray());
        PdfImageXObject image = Assert.Single(document.Pages[0].GetImageXObjects(), i => i.Name == "Im0");

        string expectedSpace = format.IsGrayFamily() ? "DeviceGray" : "DeviceRGB";
        Assert.Equal(expectedSpace, Assert.IsType<PdfName>(image.ColorSpace).Value);
        Assert.Equal(format == PixelFormat.Mono1 ? 1 : 8, image.BitsPerComponent);
        Assert.Equal(format.HasAlpha(), image.Stream.Dictionary.ContainsKey("SMask"));

        AssertPixelsEqual(source.ConvertTo(PixelFormat.Rgba32), image.ToRasterImage().ConvertTo(PixelFormat.Rgba32));
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Jpeg_Images_Accept_Every_Format(PixelFormat format)
    {
        RasterImage source = Pattern(16, 16, format);
        var options = new PdfImageEncodingOptions { Compression = PdfImageCompression.Jpeg };
        PdfDocument document = PdfDocument.Open(new PdfDocumentBuilder().AddImagePage(source, options).ToArray());
        RasterImage extracted = Assert.Single(document.Pages[0].GetImageXObjects(), i => i.Name == "Im0").ToRasterImage();
        Assert.Equal((16, 16), (extracted.Width, extracted.Height));
    }
}
