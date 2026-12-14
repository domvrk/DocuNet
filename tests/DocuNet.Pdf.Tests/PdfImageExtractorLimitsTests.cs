using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// Decode budgets, JPEG color interpretation and soft-mask handling of <see cref="PdfImageExtractor"/>.
/// </summary>
public sealed class PdfImageExtractorLimitsTests
{
    [Fact]
    public void A_Small_Declared_Image_Cannot_Inflate_To_The_Pipeline_Budget()
    {
        // 4x4 gray needs 16 bytes; 1 MiB of decompressed data is rejected instead of being inflated and ignored.
        var header = ImageHeader(4, 4, N("DeviceGray"), 8);
        header.Add(("Filter", N("FlateDecode")));
        ImageCodecException ex = Assert.Throws<ImageCodecException>(() => Extract(header, TestHelpers.ZlibCompress(new byte[1 << 20])));
        Assert.True(ex.IsLimitExceeded);
        Assert.Contains("exceeds", ex.Message, StringComparison.Ordinal);

        // The exact data (and a little trailing slack) is fine.
        RasterImage ok = Extract(header, TestHelpers.ZlibCompress(new byte[20]));
        Assert.Equal((4, 4, PixelFormat.Gray8), (ok.Width, ok.Height, ok.Format));
    }

    [Fact]
    public void A_Large_Valid_Image_Within_MaxPixelBufferBytes_Decodes_Beyond_The_Default_Stream_Budget()
    {
        // 5000x5000 RGB = 75 MB: more than the 64 MiB default stream budget, within the 128 MiB pixel buffer limit.
        const int size = 5000;
        var header = ImageHeader(size, size, N("DeviceRGB"), 8);
        header.Add(("Filter", N("FlateDecode")));
        byte[] samples = new byte[size * size * 3];
        samples[^1] = 200;

        RasterImage image = Extract(header, TestHelpers.ZlibCompress(samples));
        Assert.Equal((size, size, PixelFormat.Rgb24), (image.Width, image.Height, image.Format));
        Assert.Equal(new RgbaColor(0, 0, 200), image.GetPixel(size - 1, size - 1));
    }

    [Fact]
    public void ExtractImages_Checks_The_Remaining_Total_Budget_Before_Decoding()
    {
        PdfDocument document = ImagePdf(ImageHeader(20, 10, N("DeviceGray"), 8), new byte[200]);
        var limits = new ImageDecodeLimits { MaxTotalPixelBytes = 100 };

        ImageCodecException ex = Assert.Throws<ImageCodecException>(() => document.Pages[0].ExtractImages(limits));
        Assert.Contains("sample data", ex.Message, StringComparison.Ordinal); // refused before the stream was decoded
        Assert.Single(document.Pages[0].ExtractImages(new ImageDecodeLimits { MaxTotalPixelBytes = 200 }));
    }

    [Fact]
    public void Jpeg_Color_Space_And_Bit_Depth_Must_Match_The_Jpeg()
    {
        byte[] rgb = PdfDocumentBuilderTests.EncodeJpeg(Solid(8, 8, PixelFormat.Rgb24, new RgbaColor(255, 0, 0)), 0);
        byte[] gray = PdfDocumentBuilderTests.EncodeJpeg(Solid(8, 8, PixelFormat.Gray8, new RgbaColor(90, 90, 90)), 0);

        Assert.Equal(PixelFormat.Rgb24, ExtractJpeg(rgb, N("DeviceRGB")).Format);
        Assert.Equal(PixelFormat.Gray8, ExtractJpeg(gray, N("DeviceGray")).Format);

        Assert.Throws<PdfParseException>(() => ExtractJpeg(gray, N("DeviceRGB")));
        Assert.Throws<PdfParseException>(() => ExtractJpeg(rgb, N("DeviceGray")));
        Assert.Throws<PdfParseException>(() => ExtractJpeg(rgb, N("DeviceCMYK")));
        Assert.Throws<PdfParseException>(() => ExtractJpeg(rgb, A(N("Indexed"), N("DeviceRGB"), I(0), new PdfString(new byte[3]))));
        Assert.Throws<PdfParseException>(() => ExtractJpeg(rgb, N("DeviceRGB"), bitsPerComponent: 4));
    }

    [Fact]
    public void Jpeg_ColorTransform_0_Keeps_The_Raw_Components()
    {
        // The encoder stores YCbCr without an Adobe marker; red is Y=76, Cb=85, Cr=255.
        byte[] jpeg = PdfDocumentBuilderTests.EncodeJpeg(Solid(16, 16, PixelFormat.Rgb24, new RgbaColor(255, 0, 0)), 0);

        AssertColorNear(new RgbaColor(255, 0, 0), ExtractJpeg(jpeg, N("DeviceRGB")).GetPixel(8, 8), 6);
        AssertColorNear(
            new RgbaColor(255, 0, 0),
            ExtractJpeg(jpeg, N("DeviceRGB"), parms: D(("ColorTransform", I(1)))).GetPixel(8, 8),
            6);
        AssertColorNear(
            new RgbaColor(76, 85, 255),
            ExtractJpeg(jpeg, N("DeviceRGB"), parms: D(("ColorTransform", I(0)))).GetPixel(8, 8),
            4);
    }

    [Fact]
    public void Soft_Masks_Must_Be_DeviceGray_Images()
    {
        Assert.Throws<PdfParseException>(() => ExtractWithMask(ImageHeader(1, 1, N("DeviceRGB"), 8), [255, 255, 255]));

        var stencil = ImageHeader(1, 1, N("DeviceGray"), 1);
        stencil.Add(("ImageMask", PdfBoolean.True));
        Assert.Throws<PdfParseException>(() => ExtractWithMask(stencil, [0]));

        Assert.Equal(new RgbaColor(255, 255, 255, 7), ExtractWithMask(ImageHeader(1, 1, N("DeviceGray"), 8), [7]).GetPixel(0, 0));
    }

    [Fact]
    public void Matte_Pre_Blending_Is_Undone_Leaving_No_Halo()
    {
        // Pure red at 50% alpha pre-blended with a white matte is stored as (255, 127, 127).
        byte[] color = [255, 127, 127, 255, 0, 0];
        var mask = ImageHeader(2, 1, N("DeviceGray"), 8);
        mask.Add(("Matte", A(I(1), I(1), I(1))));

        RasterImage image = ExtractWithMask(mask, [128, 255], color, width: 2);
        Assert.Equal(PixelFormat.Rgba32, image.Format);
        AssertColorNear(new RgbaColor(255, 0, 0, 128), image.GetPixel(0, 0), 2);
        Assert.Equal(new RgbaColor(255, 0, 0, 255), image.GetPixel(1, 0)); // opaque pixels are unchanged

        // Without /Matte the stored (halo) color is kept as is.
        RasterImage plain = ExtractWithMask(ImageHeader(2, 1, N("DeviceGray"), 8), [128, 255], color, width: 2);
        Assert.Equal(new RgbaColor(255, 127, 127, 128), plain.GetPixel(0, 0));
    }

    [Fact]
    public void Matte_Requires_A_Matching_Mask_Size_And_Component_Count()
    {
        var resized = ImageHeader(1, 1, N("DeviceGray"), 8);
        resized.Add(("Matte", A(I(1), I(1), I(1))));
        Assert.Throws<PdfParseException>(() => ExtractWithMask(resized, [128], [255, 127, 127, 255, 0, 0], width: 2));

        var wrongCount = ImageHeader(2, 1, N("DeviceGray"), 8);
        wrongCount.Add(("Matte", A(I(1))));
        Assert.Throws<PdfParseException>(() => ExtractWithMask(wrongCount, [128, 255], [255, 127, 127, 255, 0, 0], width: 2));
    }

    private static RasterImage Solid(int width, int height, PixelFormat format, RgbaColor color)
    {
        var image = new RasterImage(width, height, format);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                image.SetPixel(x, y, color);
            }
        }

        return image;
    }

    private static RasterImage ExtractJpeg(byte[] jpeg, PdfObject colorSpace, int bitsPerComponent = 8, PdfDictionary? parms = null)
    {
        (int width, int height) = JpegSize(jpeg);
        var header = ImageHeader(width, height, colorSpace, bitsPerComponent);
        header.Add(("Filter", N("DCTDecode")));
        if (parms is not null)
        {
            header.Add(("DecodeParms", parms));
        }

        return Extract(header, jpeg);
    }

    private static (int Width, int Height) JpegSize(byte[] jpeg)
    {
        int sof = jpeg.AsSpan().IndexOf((ReadOnlySpan<byte>)[0xFF, 0xC0]);
        return ((jpeg[sof + 7] << 8) | jpeg[sof + 8], (jpeg[sof + 5] << 8) | jpeg[sof + 6]);
    }

    /// <summary>Extracts an RGB image (1x1 white unless given) with the given soft mask.</summary>
    private static RasterImage ExtractWithMask(
        List<(string Key, PdfObject Value)> maskHeader,
        byte[] maskData,
        byte[]? color = null,
        int width = 1)
    {
        PdfDocument document = ImagePdf(writer =>
        {
            PdfIndirectReference mask = writer.WriteObject(new PdfStream(D([.. maskHeader]), maskData));
            var header = ImageHeader(width, 1, N("DeviceRGB"), 8);
            header.Add(("SMask", mask));
            return writer.WriteObject(new PdfStream(D([.. header]), color ?? [255, 255, 255]));
        });

        return SingleImage(document).ToRasterImage();
    }
}
