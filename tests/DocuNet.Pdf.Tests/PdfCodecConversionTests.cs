using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Imaging.Bmp;
using DocuNet.Imaging.Jpeg;
using DocuNet.Imaging.Png;
using DocuNet.Imaging.Tiff;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>End-to-end conversions through <see cref="PdfCodec"/> and <see cref="CodecRegistry"/>.</summary>
public sealed class PdfCodecConversionTests
{
    private readonly PdfCodec _codec = new();

    [Fact]
    public void Codec_Metadata_And_Sniffing()
    {
        Assert.Equal(DocumentFormat.Pdf, _codec.Format);
        Assert.Equal([".pdf"], _codec.FileExtensions);
        Assert.True(_codec.CanEncode);
        Assert.True(_codec.CanDecode("%PDF-1.7\n"u8));
        Assert.True(_codec.CanDecode("\xEF\xBB\xBF%PDF-1.4"u8));
        Assert.False(_codec.CanDecode("%PDF"u8));
        Assert.False(_codec.CanDecode([0x89, 0x50, 0x4E, 0x47]));
        Assert.False(_codec.CanDecode([]));

        CodecRegistry registry = Registry();
        Assert.Equal(DocumentFormat.Pdf, registry.DetectFormat("%PDF-1.4\n%\xE2\xE3"u8));
        Assert.True(registry.TryGetCodecByExtension("scan.PDF", out IFormatCodec byExtension));
        Assert.IsType<PdfCodec>(byExtension);
    }

    [Fact]
    public void Png_With_Alpha_To_Pdf_To_Png_Preserves_Every_Pixel()
    {
        CodecRegistry registry = Registry();
        RasterImage source = Pattern(31, 17, PixelFormat.Rgba32, 96, 96);
        byte[] png = Encode(new PngCodec(), Document.FromRaster(source));

        byte[] pdf = Convert(registry, png, DocumentFormat.Pdf);
        Assert.Equal(DocumentFormat.Pdf, registry.DetectFormat(pdf));
        PdfDocument parsed = PdfDocument.Open(pdf);
        Assert.False(parsed.CrossReferenceTable.WasRebuilt);
        Assert.True(parsed.Pages[0].GetImageXObjects()[0].Stream.Dictionary.ContainsKey("SMask"));

        byte[] roundTripped = Convert(registry, pdf, DocumentFormat.Png);
        RasterImage result = Decode(new PngCodec(), roundTripped).Pages[0].RenderToRaster();
        AssertPixelsEqual(source, result);
        Assert.Equal(96, result.DpiX, 0);
    }

    [Fact]
    public void Jpeg_To_Pdf_To_Jpeg()
    {
        CodecRegistry registry = Registry();
        byte[] jpeg = PdfDocumentBuilderTests.EncodeJpeg(PdfDocumentBuilderTests.Smooth(48, 32), dpi: 0);
        RasterImage original = Decode(new JpegCodec(), jpeg).Pages[0].RenderToRaster();

        byte[] pdf = Convert(registry, jpeg, DocumentFormat.Pdf);
        Document fromPdf = Decode(_codec, pdf);
        AssertPixelsEqual(original, fromPdf.Pages[0].RenderToRaster()); // the PDF step itself is lossless

        byte[] back = Convert(registry, pdf, DocumentFormat.Jpeg, new EncodeOptions { Quality = 95 });
        RasterImage result = Decode(new JpegCodec(), back).Pages[0].RenderToRaster();
        Assert.Equal((48, 32), (result.Width, result.Height));
        for (int y = 0; y < 32; y += 5)
        {
            for (int x = 0; x < 48; x += 5)
            {
                AssertColorNear(original.GetPixel(x, y), result.GetPixel(x, y), 12);
            }
        }
    }

    [Fact]
    public void Three_Page_Tiff_To_Pdf_To_Tiff_Keeps_Pages_Sizes_Dpi_And_Pixels()
    {
        CodecRegistry registry = Registry();
        RasterImage[] pages =
        [
            Pattern(40, 30, PixelFormat.Rgb24, 72, 72),
            Pattern(25, 50, PixelFormat.Gray8, 150, 150),
            Pattern(61, 20, PixelFormat.Mono1, 300, 200),
        ];
        byte[] tiff = Encode(new TiffCodec(), new Document(pages.Select(DocumentPage.FromRaster)));

        byte[] pdf = Convert(registry, tiff, DocumentFormat.Pdf);
        Document pdfDocument = Decode(_codec, pdf);
        Assert.Equal(3, pdfDocument.PageCount);
        Assert.Equal(DocumentFormat.Pdf, pdfDocument.SourceFormat);
        for (int i = 0; i < 3; i++)
        {
            Assert.False(pdfDocument.Pages[i].IsRaster);
            Assert.Equal(pages[i].WidthPoints, pdfDocument.Pages[i].WidthPoints, 6);
            Assert.Equal(pages[i].HeightPoints, pdfDocument.Pages[i].HeightPoints, 6);
        }

        byte[] backToTiff = Convert(registry, pdf, DocumentFormat.Tiff);
        Document result = Decode(new TiffCodec(), backToTiff);
        Assert.Equal(3, result.PageCount);
        for (int i = 0; i < 3; i++)
        {
            RasterImage page = result.Pages[i].RenderToRaster();
            AssertPixelsEqual(pages[i], page);
            Assert.Equal(pages[i].DpiX, page.DpiX, 1);
            Assert.Equal(pages[i].DpiY, page.DpiY, 1);
        }
    }

    [Fact]
    public void Three_Page_Ccitt_Group4_Fax_Tiff_To_Pdf_To_Fax_Tiff()
    {
        // Fax registry: TIFF output uses CCITT Group 4 (registered last, it wins for DocumentFormat.Tiff).
        CodecRegistry registry = Registry().Register(new TiffCodec(compression: TiffCompression.CcittGroup4));
        RasterImage[] pages =
        [
            Pattern(216, 280, PixelFormat.Mono1, 200, 200),
            Pattern(173, 90, PixelFormat.Mono1, 200, 200),
            Pattern(64, 64, PixelFormat.Mono1, 100, 100),
        ];
        var fax = new TiffCodec(compression: TiffCompression.CcittGroup4);
        byte[] tiff = Encode(fax, new Document(pages.Select(DocumentPage.FromRaster)));

        byte[] pdf = Convert(registry, tiff, DocumentFormat.Pdf);
        Assert.Equal(3, Decode(_codec, pdf).PageCount);

        Document result = Decode(fax, Convert(registry, pdf, DocumentFormat.Tiff));
        Assert.Equal(3, result.PageCount);
        for (int i = 0; i < 3; i++)
        {
            RasterImage page = result.Pages[i].RenderToRaster();
            Assert.Equal(PixelFormat.Mono1, page.Format);
            AssertPixelsEqual(pages[i], page);
            Assert.Equal(pages[i].DpiX, page.DpiX, 1);
        }
    }

    [Fact]
    public void Bmp_To_Pdf_To_Bmp_Preserves_Every_Pixel()
    {
        CodecRegistry registry = Registry();
        foreach (PixelFormat format in new[] { PixelFormat.Rgb24, PixelFormat.Gray8, PixelFormat.Mono1 })
        {
            RasterImage source = Pattern(37, 23, format, 150, 150);
            byte[] bmp = Encode(new BmpCodec(), Document.FromRaster(source));
            Assert.Equal(DocumentFormat.Bmp, registry.DetectFormat(bmp));

            byte[] pdf = Convert(registry, bmp, DocumentFormat.Pdf);
            byte[] back = Convert(registry, pdf, DocumentFormat.Bmp);
            RasterImage result = Decode(new BmpCodec(), back).Pages[0].RenderToRaster();

            Assert.Equal((source.Width, source.Height), (result.Width, result.Height));
            Assert.Equal(150.0, result.DpiX, 1);
            AssertPixelsEqual(source.Format == result.Format ? source : source.ConvertTo(result.Format), result);
        }
    }

    [Fact]
    public void Decode_Honors_The_Page_Range()
    {
        var builder = new PdfDocumentBuilder();
        for (int i = 1; i <= 4; i++)
        {
            builder.AddImagePage(new RasterImage(i * 10, 10, PixelFormat.Gray8));
        }

        byte[] pdf = builder.ToArray();
        Document middle = Decode(_codec, pdf, new DecodeOptions { StartPage = 1, PageCount = 2 });
        Assert.Equal(2, middle.PageCount);
        Assert.Equal(20, middle.Pages[0].RenderToRaster().Width);
        Assert.Equal(30, middle.Pages[1].RenderToRaster().Width);

        Assert.Single(Decode(_codec, pdf, new DecodeOptions { StartPage = 3 }).Pages);
        Assert.Throws<ArgumentOutOfRangeException>(() => Decode(_codec, pdf, new DecodeOptions { StartPage = 4 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Decode(_codec, pdf, new DecodeOptions { StartPage = -1 }));
    }

    [Fact]
    public void Decode_Rejects_A_Positive_Start_Page_Of_An_Empty_Document()
    {
        using var output = new MemoryStream();
        var writer = new PdfWriter(output);
        PdfIndirectReference root = writer.WriteObject(D(("Type", N("Pages")), ("Kids", A()), ("Count", I(0))));
        writer.Finish(writer.WriteObject(D(("Type", N("Catalog")), ("Pages", root))));
        byte[] empty = output.ToArray();

        Assert.Empty(Decode(_codec, empty).Pages);
        Assert.Empty(Decode(_codec, empty, new DecodeOptions { StartPage = 0 }).Pages);
        Assert.Throws<ArgumentOutOfRangeException>(() => Decode(_codec, empty, new DecodeOptions { StartPage = 1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Decode(_codec, empty, new DecodeOptions { StartPage = -1 }));
    }

    [Fact]
    public void Decode_Reads_Non_Seekable_Input_Through_The_Registry()
    {
        RasterImage source = Pattern(13, 11, PixelFormat.Rgb24);
        byte[] pdf = new PdfDocumentBuilder().AddImagePage(source).ToArray();

        using var backing = new MemoryStream(pdf);
        Document document = Registry().Decode(new ForwardOnlyStream(backing, readable: true));
        Assert.Equal(DocumentFormat.Pdf, document.SourceFormat);
        AssertPixelsEqual(source, document.Pages[0].RenderToRaster());
    }

    [Fact]
    public void Registry_Detects_A_Pdf_Header_After_Leading_Junk_Within_The_First_Kilobyte()
    {
        RasterImage source = Pattern(9, 7, PixelFormat.Rgb24);
        byte[] pdf = new PdfDocumentBuilder().AddImagePage(source).ToArray();
        byte[] prefixed = [.. System.Text.Encoding.ASCII.GetBytes(new string('j', 900) + "\n"), .. pdf];
        Assert.Equal(DocumentFormat.Pdf, Registry().DetectFormat(prefixed));

        using (Document seekable = Registry().Decode(new MemoryStream(prefixed)))
        {
            AssertPixelsEqual(source, seekable.Pages[0].RenderToRaster());
        }

        using var backing = new MemoryStream(prefixed);
        using Document forwardOnly = Registry().Decode(new ForwardOnlyStream(backing, readable: true));
        Assert.Equal(DocumentFormat.Pdf, forwardOnly.SourceFormat);
        AssertPixelsEqual(source, forwardOnly.Pages[0].RenderToRaster());
    }

    [Fact]
    public void Decode_Enforces_MaxInputBytes_On_Seekable_And_Non_Seekable_Input()
    {
        byte[] pdf = new PdfDocumentBuilder().AddImagePage(Pattern(40, 40, PixelFormat.Rgb24)).ToArray();
        var limits = new ImageDecodeLimits { MaxInputBytes = pdf.Length - 1 };
        var codec = new PdfCodec(limits);

        Assert.Throws<ImageCodecException>(() => Decode(codec, pdf));
        using var backing = new MemoryStream(pdf);
        Assert.Throws<ImageCodecException>(() => codec.Decode(new ForwardOnlyStream(backing, readable: true)));

        CodecRegistry registry = new CodecRegistry().RegisterPdfCodec(limits);
        using var viaRegistry = new MemoryStream(pdf);
        Assert.Throws<ImageCodecException>(() => registry.Decode(new ForwardOnlyStream(viaRegistry, readable: true)));

        Assert.Equal(1, Decode(new PdfCodec(new ImageDecodeLimits { MaxInputBytes = pdf.Length }), pdf).PageCount);
    }

    [Fact]
    public void Encode_Rejects_Empty_Documents_And_Renders_Vector_Pages()
    {
        Assert.Throws<ArgumentException>(() => Encode(_codec, new Document([])));

        // A vector page is rasterized at RenderDpi before being embedded.
        var vector = DocumentPage.FromVector(72, 36, dpi =>
        {
            var image = new RasterImage((int)dpi, (int)(dpi / 2), PixelFormat.Gray8, dpi, dpi);
            image.Data.Fill(42);
            return image;
        });
        byte[] pdf = Encode(_codec, new Document([vector]), new EncodeOptions { RenderDpi = 100 });
        PdfPage page = PdfDocument.Open(pdf).Pages[0];
        Assert.Equal(new PdfRectangle(0, 0, 72, 36), page.MediaBox);
        RasterImage embedded = Assert.Single(page.ExtractImages());
        Assert.Equal((100, 50), (embedded.Width, embedded.Height));
        Assert.Equal(42, embedded.GetReadOnlyRowSpan(0)[0]);
    }

    [Fact]
    public void Jpeg_Image_Options_Use_The_Encode_Quality()
    {
        var codec = new PdfCodec(imageOptions: new PdfImageEncodingOptions { Compression = PdfImageCompression.Jpeg });
        byte[] pdf = Encode(codec, Document.FromRaster(PdfDocumentBuilderTests.Smooth(32, 32)), new EncodeOptions { Quality = 80 });
        Assert.Equal("DCTDecode", PdfDocument.Open(pdf).Pages[0].GetImageXObjects()[0].ImageCodecFilter);
    }

    [Fact]
    public void Vector_Pages_Render_At_The_Requested_Dpi()
    {
        Document document = Decode(_codec, File.ReadAllBytes(TestHelpers.FixturePath("01-minimal-uncompressed.pdf")));
        DocumentPage page = Assert.Single(document.Pages);
        Assert.Equal((612, 792), (page.WidthPoints, page.HeightPoints));

        RasterImage raster = page.RenderToRaster(36);
        Assert.Equal((306, 396, PixelFormat.Rgb24), (raster.Width, raster.Height, raster.Format));
        Assert.Equal(36, raster.DpiX);
        Assert.Equal(RgbaColor.White, raster.GetPixel(10, 10));
        Assert.Equal(new RgbaColor(38, 115, 217), raster.GetPixel(100, 100)); // the filled blue rectangle
    }

    [Fact]
    public void Multi_Image_Pages_Are_Composited_At_Their_Placement()
    {
        // The fixture draws its four images somewhere on a larger page: they must land on a white canvas.
        Document document = Decode(_codec, File.ReadAllBytes(TestHelpers.FixturePath("05-embedded-images.pdf")));
        RasterImage raster = document.Pages[0].RenderToRaster(72);
        Assert.Equal(PixelFormat.Rgb24, raster.Format);
        Assert.Equal((int)Math.Round(document.Pages[0].WidthPoints), raster.Width);

        bool hasColor = false;
        for (int y = 0; y < raster.Height && !hasColor; y++)
        {
            for (int x = 0; x < raster.Width; x++)
            {
                RgbaColor c = raster.GetPixel(x, y);
                if (c.R > 180 && c.G < 90 && c.B < 90)
                {
                    hasColor = true; // a red JPEG quadrant pixel
                    break;
                }
            }
        }

        Assert.True(hasColor);
    }

    [Fact]
    public void Partially_Placed_Image_Is_Composited_Onto_White()
    {
        // A 2x1 gray image drawn into the bottom-left 50x50 pt quarter of a 100x100 pt page.
        byte[] pdf = ImagePdfBytes(
            writer => writer.WriteObject(new PdfStream(D([.. ImageHeader(2, 1, N("DeviceGray"), 8)]), new byte[] { 0, 128 })),
            content: "q 50 0 0 50 0 0 cm /Im0 Do Q");

        RasterImage raster = Decode(_codec, pdf).Pages[0].RenderToRaster(72);
        Assert.Equal((100, 100, PixelFormat.Rgb24), (raster.Width, raster.Height, raster.Format));
        Assert.Equal(RgbaColor.White, raster.GetPixel(10, 10));               // top half: nothing drawn
        Assert.Equal(RgbaColor.Black, raster.GetPixel(10, 90));               // first sample
        Assert.Equal(new RgbaColor(128, 128, 128), raster.GetPixel(40, 90));  // second sample
        Assert.Equal(RgbaColor.White, raster.GetPixel(90, 90));               // right half: nothing drawn

        // Higher DPI scales the canvas, not the placement.
        RasterImage doubled = Decode(_codec, pdf).Pages[0].RenderToRaster(144);
        Assert.Equal((200, 200), (doubled.Width, doubled.Height));
        Assert.Equal(new RgbaColor(128, 128, 128), doubled.GetPixel(80, 180));
    }

    [Fact]
    public void Nested_Graphics_State_And_Flipped_Matrices_Are_Followed()
    {
        // cm inside q/Q is undone; the second draw flips the image vertically.
        byte[] pdf = ImagePdfBytes(
            writer => writer.WriteObject(new PdfStream(D([.. ImageHeader(1, 2, N("DeviceGray"), 8)]), new byte[] { 0, 200 })),
            content: "q 2 0 0 2 0 0 cm q 50 0 0 50 0 0 cm Q Q q 50 0 0 -100 50 100 cm /Im0 Do Q");

        RasterImage raster = Decode(_codec, pdf).Pages[0].RenderToRaster(72);
        Assert.Equal(RgbaColor.White, raster.GetPixel(25, 50));                 // left half untouched
        Assert.Equal(new RgbaColor(200, 200, 200), raster.GetPixel(75, 10));    // flipped: last row on top
        Assert.Equal(RgbaColor.Black, raster.GetPixel(75, 90));
    }

    [Fact]
    public void Rotated_Pages_Swap_Dimensions_And_Rotate_Pixels()
    {
        RasterImage source = Pattern(4, 2, PixelFormat.Rgb24);
        byte[] pdf = ImagePdfBytes(
            writer => writer.WriteObject(new PdfStream(D([.. ImageHeader(4, 2, N("DeviceRGB"), 8)]), source.Data.ToArray())),
            "q 100 0 0 100 0 0 cm /Im0 Do Q",
            ("Rotate", I(90)));

        DocumentPage page = Decode(_codec, pdf).Pages[0];
        Assert.Equal((100, 100), (page.WidthPoints, page.HeightPoints));
        RasterImage raster = page.RenderToRaster();
        Assert.Equal((2, 4), (raster.Width, raster.Height));
        Assert.Equal(4 * 72.0 / 100, raster.DpiY, 6); // the image's horizontal DPI becomes vertical

        // 90° clockwise: the source's bottom-left pixel becomes the top-left.
        Assert.Equal(source.GetPixel(0, 1), raster.GetPixel(0, 0));
        Assert.Equal(source.GetPixel(0, 0), raster.GetPixel(1, 0));
        Assert.Equal(source.GetPixel(3, 1), raster.GetPixel(0, 3));
    }

    [Fact]
    public void Rotate_270_Swaps_The_Page_Size()
    {
        byte[] pdf = ImagePdfBytes(
            writer => writer.WriteObject(new PdfStream(D([.. ImageHeader(1, 1, N("DeviceGray"), 8)]), new byte[] { 9 })),
            "q 100 0 0 100 0 0 cm /Im0 Do Q",
            ("Rotate", I(270)),
            ("CropBox", A(I(0), I(0), I(100), I(40))));

        DocumentPage page = Decode(_codec, pdf).Pages[0];
        Assert.Equal((40, 100), (page.WidthPoints, page.HeightPoints));
        RasterImage raster = page.RenderToRaster(72);
        Assert.Equal((40, 100), (raster.Width, raster.Height));
    }

    [Fact]
    public void Corrupt_Pdf_Input_Throws_PdfParseException()
    {
        Assert.Throws<Parsing.PdfParseException>(() => Decode(_codec, "%PDF-1.4\nnot really a pdf"u8.ToArray()));
    }
}
