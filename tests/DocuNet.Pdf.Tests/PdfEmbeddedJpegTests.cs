using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Jpeg;
using Xunit;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// The <c>/DCTDecode</c> image of the PDF fixture is a complete JPEG file that the JPEG codec decodes on its own
/// (moved here from the imaging tests, which do not depend on the PDF library).
/// </summary>
public sealed class PdfEmbeddedJpegTests
{
    [Fact]
    public void Decodes_The_Jpeg_Embedded_In_The_Pdf_Fixture()
    {
        using PdfDocument pdf = PdfDocument.OpenFile(TestHelpers.FixturePath("05-embedded-images.pdf"));
        PdfImageXObject image = pdf.Pages[0].GetImageXObjects().Single(i => i.Name == "ImJpeg");
        Assert.Equal("DCTDecode", image.ImageCodecFilter);

        byte[] jpeg = image.RawData.ToArray();
        var codec = new JpegCodec();
        Assert.True(codec.CanDecode(jpeg));
        using Document document = codec.Decode(new MemoryStream(jpeg));
        RasterImage decoded = document.Pages[0].RenderToRaster();

        Assert.Equal((16, 16), (decoded.Width, decoded.Height));
        Assert.Equal(PixelFormat.Rgb24, decoded.Format);
        AssertColorNear(new RgbaColor(220, 40, 40), decoded.GetPixel(3, 3));    // top-left red
        AssertColorNear(new RgbaColor(40, 180, 70), decoded.GetPixel(12, 3));   // top-right green
        AssertColorNear(new RgbaColor(40, 90, 220), decoded.GetPixel(3, 12));   // bottom-left blue
        AssertColorNear(new RgbaColor(240, 200, 30), decoded.GetPixel(12, 12)); // bottom-right yellow
    }

    private static void AssertColorNear(RgbaColor expected, RgbaColor actual)
    {
        const int Tolerance = 24;
        Assert.InRange(Math.Abs(expected.R - actual.R), 0, Tolerance);
        Assert.InRange(Math.Abs(expected.G - actual.G), 0, Tolerance);
        Assert.InRange(Math.Abs(expected.B - actual.B), 0, Tolerance);
    }
}
