using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>Tests for <see cref="PdfImageExtractor"/> against the fixture and synthetic image XObjects.</summary>
public sealed class PdfImageExtractorTests
{
    private static Dictionary<string, RasterImage> FixtureImages()
    {
        PdfPage page = PdfDocument.OpenFile(TestHelpers.FixturePath("05-embedded-images.pdf")).Pages[0];
        IReadOnlyList<PdfImageXObject> xobjects = page.GetImageXObjects();
        IReadOnlyList<RasterImage> images = page.ExtractImages();
        Assert.Equal(xobjects.Count, images.Count);
        return xobjects.Select((x, i) => (x.Name, Image: images[i])).ToDictionary(e => e.Name, e => e.Image);
    }

    [Fact]
    public void Fixture_Rgb_Gradient()
    {
        RasterImage rgb = FixtureImages()["ImRgb"];
        Assert.Equal((16, 16, PixelFormat.Rgb24), (rgb.Width, rgb.Height, rgb.Format));
        for (int y = 0; y < 16; y++)
        {
            for (int x = 0; x < 16; x++)
            {
                Assert.Equal(new RgbaColor((byte)(x * 17), (byte)(y * 17), 160), rgb.GetPixel(x, y));
            }
        }
    }

    [Fact]
    public void Fixture_Gray_Ramp()
    {
        RasterImage gray = FixtureImages()["ImGray"];
        Assert.Equal((16, 16, PixelFormat.Gray8), (gray.Width, gray.Height, gray.Format));
        for (int y = 0; y < 16; y++)
        {
            for (int x = 0; x < 16; x++)
            {
                byte expected = (byte)((x + y) * 255 / 30);
                Assert.Equal(expected, gray.GetReadOnlyRowSpan(y)[x]);
            }
        }
    }

    [Fact]
    public void Fixture_Mono_Checkerboard()
    {
        RasterImage mono = FixtureImages()["ImMono"];
        Assert.Equal((16, 16, PixelFormat.Mono1), (mono.Width, mono.Height, mono.Format));
        for (int y = 0; y < 16; y++)
        {
            for (int x = 0; x < 16; x++)
            {
                Assert.Equal((x + y) % 2 == 0 ? RgbaColor.White : RgbaColor.Black, mono.GetPixel(x, y));
            }
        }
    }

    [Fact]
    public void Fixture_Jpeg_Quadrants()
    {
        RasterImage jpeg = FixtureImages()["ImJpeg"];
        Assert.Equal((16, 16, PixelFormat.Rgb24), (jpeg.Width, jpeg.Height, jpeg.Format));
        const int Tolerance = 24;
        AssertColorNear(new RgbaColor(220, 40, 40), jpeg.GetPixel(3, 3), Tolerance);    // red
        AssertColorNear(new RgbaColor(40, 180, 70), jpeg.GetPixel(12, 3), Tolerance);   // green
        AssertColorNear(new RgbaColor(40, 90, 220), jpeg.GetPixel(3, 12), Tolerance);   // blue
        AssertColorNear(new RgbaColor(240, 200, 30), jpeg.GetPixel(12, 12), Tolerance); // yellow
    }

    [Fact]
    public void Indexed_With_String_Lookup_Over_Rgb()
    {
        byte[] palette = [255, 0, 0, 0, 255, 0, 0, 0, 255, 10, 20, 30];
        PdfArray colorSpace = A(N("Indexed"), N("DeviceRGB"), I(3), new PdfString(palette, isHex: true));
        byte[] samples = [0, 1, 2, 3, 3, 2, 1, 0];

        RasterImage image = Extract(ImageHeader(4, 2, colorSpace, 8), samples);

        Assert.Equal(PixelFormat.Rgb24, image.Format);
        Assert.Equal(new RgbaColor(255, 0, 0), image.GetPixel(0, 0));
        Assert.Equal(new RgbaColor(0, 255, 0), image.GetPixel(1, 0));
        Assert.Equal(new RgbaColor(0, 0, 255), image.GetPixel(2, 0));
        Assert.Equal(new RgbaColor(10, 20, 30), image.GetPixel(3, 0));
        Assert.Equal(new RgbaColor(10, 20, 30), image.GetPixel(0, 1));
        Assert.Equal(new RgbaColor(255, 0, 0), image.GetPixel(3, 1));
    }

    [Fact]
    public void Indexed_With_Flate_Stream_Lookup_Over_Gray_And_Packed_Samples()
    {
        byte[] palette = [0, 85, 170, 255];
        PdfDocument document = ImagePdf(writer =>
        {
            PdfIndirectReference lookup = writer.WriteObject(new PdfStream(D(("Filter", N("FlateDecode"))), TestHelpers.ZlibCompress(palette)));
            PdfArray colorSpace = A(N("Indexed"), N("DeviceGray"), I(3), lookup);
            // 2-bit indices 3,2,1,0 | 0,1,2,3 (one byte per row)
            return writer.WriteObject(new PdfStream(D([.. ImageHeader(4, 2, colorSpace, 2)]), new byte[] { 0b11_10_01_00, 0b00_01_10_11 }));
        });

        RasterImage image = SingleImage(document).ToRasterImage();
        Assert.Equal(PixelFormat.Gray8, image.Format);
        Assert.Equal([255, 170, 85, 0], image.GetReadOnlyRowSpan(0)[..4].ToArray());
        Assert.Equal([0, 85, 170, 255], image.GetReadOnlyRowSpan(1)[..4].ToArray());
    }

    [Fact]
    public void Decode_Array_Inverts_Gray_And_Mono()
    {
        var gray = ImageHeader(3, 1, N("DeviceGray"), 8);
        gray.Add(("Decode", A(I(1), I(0))));
        RasterImage inverted = Extract(gray, [0, 100, 255]);
        Assert.Equal([255, 155, 0], inverted.GetReadOnlyRowSpan(0)[..3].ToArray());

        var mono = ImageHeader(8, 1, N("DeviceGray"), 1);
        mono.Add(("Decode", A(I(1), I(0))));
        RasterImage invertedMono = Extract(mono, [0b1111_0000]);
        Assert.Equal(PixelFormat.Mono1, invertedMono.Format);
        Assert.Equal(RgbaColor.Black, invertedMono.GetPixel(0, 0));
        Assert.Equal(RgbaColor.White, invertedMono.GetPixel(7, 0));

        var rgb = ImageHeader(1, 1, N("DeviceRGB"), 8);
        rgb.Add(("Decode", A(I(1), I(0), I(0), I(1), new PdfReal(0.5), new PdfReal(0.5))));
        Assert.Equal(new RgbaColor(245, 20, 128), Extract(rgb, [10, 20, 30]).GetPixel(0, 0));
    }

    [Fact]
    public void Image_Mask_Becomes_Mono1()
    {
        var entries = new List<(string, PdfObject)>
        {
            ("Type", N("XObject")), ("Subtype", N("Image")), ("Width", I(4)), ("Height", I(1)),
            ("ImageMask", PdfBoolean.True), ("BitsPerComponent", I(1)),
        };
        RasterImage stencil = Extract(entries, [0b1010_0000]);
        Assert.Equal(PixelFormat.Mono1, stencil.Format);
        Assert.Equal(RgbaColor.White, stencil.GetPixel(0, 0));
        Assert.Equal(RgbaColor.Black, stencil.GetPixel(1, 0));

        entries.Add(("Decode", A(I(1), I(0))));
        RasterImage inverted = Extract(entries, [0b1010_0000]);
        Assert.Equal(RgbaColor.Black, inverted.GetPixel(0, 0));
        Assert.Equal(RgbaColor.White, inverted.GetPixel(1, 0));
    }

    [Theory]
    [InlineData(2, new byte[] { 0b00_01_10_11 }, new byte[] { 0, 85, 170, 255 })]
    [InlineData(4, new byte[] { 0x0F, 0x78 }, new byte[] { 0, 255, 119, 136 })]
    [InlineData(16, new byte[] { 0x00, 0xFF, 0xFF, 0x00, 0x80, 0x01, 0x12, 0x34 }, new byte[] { 0, 255, 128, 18 })]
    public void Low_And_High_Bit_Depth_Gray_Becomes_Gray8(int bpc, byte[] samples, byte[] expected)
    {
        RasterImage image = Extract(ImageHeader(4, 1, N("DeviceGray"), bpc), samples);
        Assert.Equal(PixelFormat.Gray8, image.Format);
        Assert.Equal(expected, image.GetReadOnlyRowSpan(0)[..4].ToArray());
    }

    [Fact]
    public void Sixteen_Bit_Rgb_Keeps_The_High_Byte()
    {
        RasterImage image = Extract(ImageHeader(1, 1, N("DeviceRGB"), 16), [0xAB, 0xCD, 0x12, 0x34, 0xFF, 0x00]);
        Assert.Equal(new RgbaColor(0xAB, 0x12, 0xFF), image.GetPixel(0, 0));
    }

    [Fact]
    public void Cmyk_And_IccBased_Are_Converted_To_Rgb()
    {
        RasterImage cmyk = Extract(ImageHeader(2, 1, N("DeviceCMYK"), 8), [0, 0, 0, 0, 255, 0, 0, 0]);
        Assert.Equal(new RgbaColor(255, 255, 255), cmyk.GetPixel(0, 0));
        Assert.Equal(new RgbaColor(0, 255, 255), cmyk.GetPixel(1, 0));

        PdfDocument document = ImagePdf(writer =>
        {
            PdfIndirectReference profile = writer.WriteObject(new PdfStream(D(("N", I(1))), new byte[16]));
            return writer.WriteObject(new PdfStream(D([.. ImageHeader(2, 1, A(N("ICCBased"), profile), 8)]), new byte[] { 7, 9 }));
        });
        RasterImage icc = SingleImage(document).ToRasterImage();
        Assert.Equal(PixelFormat.Gray8, icc.Format);
        Assert.Equal([7, 9], icc.GetReadOnlyRowSpan(0)[..2].ToArray());
    }

    [Fact]
    public void SMask_Is_Combined_Into_Rgba32()
    {
        PdfDocument document = ImagePdf(writer =>
        {
            PdfIndirectReference mask = writer.WriteObject(new PdfStream(D([.. ImageHeader(2, 1, N("DeviceGray"), 8)]), new byte[] { 0, 200 }));
            var entries = ImageHeader(2, 1, N("DeviceRGB"), 8);
            entries.Add(("SMask", mask));
            return writer.WriteObject(new PdfStream(D([.. entries]), new byte[] { 1, 2, 3, 4, 5, 6 }));
        });

        RasterImage image = SingleImage(document).ToRasterImage();
        Assert.Equal(PixelFormat.Rgba32, image.Format);
        Assert.Equal(new RgbaColor(1, 2, 3, 0), image.GetPixel(0, 0));
        Assert.Equal(new RgbaColor(4, 5, 6, 200), image.GetPixel(1, 0));
    }

    [Fact]
    public void SMask_With_A_Different_Resolution_Is_Resampled()
    {
        PdfDocument document = ImagePdf(writer =>
        {
            PdfIndirectReference mask = writer.WriteObject(new PdfStream(D([.. ImageHeader(1, 1, N("DeviceGray"), 8)]), new byte[] { 77 }));
            var entries = ImageHeader(2, 2, N("DeviceGray"), 8);
            entries.Add(("SMask", mask));
            return writer.WriteObject(new PdfStream(D([.. entries]), new byte[] { 1, 2, 3, 4 }));
        });

        RasterImage image = SingleImage(document).ToRasterImage();
        Assert.All(new[] { (0, 0), (1, 0), (0, 1), (1, 1) }, p => Assert.Equal(77, image.GetPixel(p.Item1, p.Item2).A));
        Assert.Equal(new RgbaColor(4, 4, 4, 77), image.GetPixel(1, 1));
    }

    [Fact]
    public void Limits_Are_Enforced_Before_Decoding()
    {
        var header = ImageHeader(64, 64, N("DeviceRGB"), 8);
        byte[] data = new byte[64 * 64 * 3];
        Assert.Throws<ImageCodecException>(() => Extract(header, data, new ImageDecodeLimits { MaxWidth = 32 }));
        Assert.Throws<ImageCodecException>(() => Extract(header, data, new ImageDecodeLimits { MaxPixelBufferBytes = 1000 }));
        Assert.Equal(64, Extract(header, data).Width);

        // The huge claimed size is refused without allocating or reading the (tiny) data.
        Assert.Throws<ImageCodecException>(() => Extract(ImageHeader(65_535, 65_535, N("DeviceRGB"), 16), [1, 2, 3]));
    }

    [Fact]
    public void Unsupported_Or_Malformed_Images_Throw_PdfParseException()
    {
        Assert.Throws<PdfParseException>(() => Extract(ImageHeader(2, 2, N("DeviceRGB"), 8), [1, 2, 3])); // truncated
        Assert.Throws<PdfParseException>(() => Extract(ImageHeader(2, 2, N("Lab"), 8), new byte[12]));
        Assert.Throws<PdfParseException>(() => Extract(ImageHeader(2, 2, N("DeviceGray"), 3), new byte[4]));
        Assert.Throws<PdfParseException>(() => Extract(ImageHeader(0, 2, N("DeviceGray"), 8), new byte[4]));

        var jbig = ImageHeader(2, 2, N("DeviceGray"), 1);
        jbig.Add(("Filter", N("JBIG2Decode")));
        Assert.Throws<PdfParseException>(() => Extract(jbig, new byte[4]));
    }

    [Fact]
    public void Builder_Output_Extracts_Through_The_Page_Api()
    {
        RasterImage source = Pattern(12, 7, PixelFormat.Rgb24);
        PdfDocument document = PdfDocument.Open(new PdfDocumentBuilder().AddImagePage(source).ToArray());
        AssertPixelsEqual(source, Assert.Single(document.Pages[0].ExtractImages()));
        AssertPixelsEqual(source, PdfImageExtractor.ToRasterImage(document.Pages[0].GetImageXObjects()[0]));
    }
}
