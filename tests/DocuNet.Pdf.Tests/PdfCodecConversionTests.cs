using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Jpeg;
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

    public static TheoryData<DocumentFormat, PixelFormat> LosslessConversions()
    {
        var data = new TheoryData<DocumentFormat, PixelFormat>();
        foreach (DocumentFormat format in new[] { DocumentFormat.Png, DocumentFormat.Bmp, DocumentFormat.Tiff })
        {
            foreach (PixelFormat pixels in new[] { PixelFormat.Rgba32, PixelFormat.Rgb24, PixelFormat.Gray8, PixelFormat.Mono1 })
            {
                data.Add(format, pixels);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(LosslessConversions))]
    public void Lossless_Image_To_Pdf_And_Back_Preserves_Every_Pixel(DocumentFormat format, PixelFormat pixels)
    {
        CodecRegistry registry = Registry();
        Assert.True(registry.TryGetCodec(format, out IFormatCodec codec));
        RasterImage source = Pattern(37, 23, pixels, 150, 96);
        byte[] image = Encode(codec, Document.FromRaster(source));
        Assert.Equal(format, registry.DetectFormat(image));

        byte[] pdf = Convert(registry, image, DocumentFormat.Pdf);
        Assert.Equal(DocumentFormat.Pdf, registry.DetectFormat(pdf));
        PdfDocument parsed = PdfDocument.Open(pdf);
        Assert.False(parsed.CrossReferenceTable.WasRebuilt);
        Assert.Equal(pixels == PixelFormat.Rgba32, parsed.Pages[0].GetImageXObjects()[0].Stream.Dictionary.ContainsKey("SMask"));

        byte[] back = Convert(registry, pdf, format);
        Assert.Equal(format, registry.DetectFormat(back));
        RasterImage result = Decode(codec, back).Pages[0].RenderToRaster();
        Assert.Equal((source.Width, source.Height, source.Format), (result.Width, result.Height, result.Format));
        AssertPixelsEqual(source, result);
        Assert.Equal(150.0, result.DpiX, 1);
        Assert.Equal(96.0, result.DpiY, 1);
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

    [Theory]
    [InlineData(TiffCompression.Deflate)]
    [InlineData(TiffCompression.CcittGroup4)] // fax pages: the PDF and the TIFF stay bilevel
    public void Three_Page_Tiff_To_Pdf_To_Tiff_Keeps_Pages_Sizes_Dpi_And_Pixels(TiffCompression compression)
    {
        // The registry's TIFF output uses the same compression (registered last, the codec wins for DocumentFormat.Tiff).
        var codec = new TiffCodec(compression: compression);
        CodecRegistry registry = Registry().Register(codec);
        RasterImage[] pages = compression == TiffCompression.CcittGroup4
            ?
            [
                Pattern(216, 280, PixelFormat.Mono1, 200, 200),
                Pattern(173, 90, PixelFormat.Mono1, 200, 200),
                Pattern(64, 64, PixelFormat.Mono1, 100, 100),
            ]
            :
            [
                Pattern(40, 30, PixelFormat.Rgb24, 72, 72),
                Pattern(25, 50, PixelFormat.Gray8, 150, 150),
                Pattern(61, 20, PixelFormat.Mono1, 300, 200),
            ];
        byte[] tiff = Encode(codec, new Document(pages.Select(DocumentPage.FromRaster)));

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
        Document result = Decode(codec, backToTiff);
        Assert.Equal(3, result.PageCount);
        for (int i = 0; i < 3; i++)
        {
            RasterImage page = result.Pages[i].RenderToRaster();
            Assert.Equal(pages[i].Format, page.Format);
            AssertPixelsEqual(pages[i], page);
            Assert.Equal(pages[i].DpiX, page.DpiX, 1);
            Assert.Equal(pages[i].DpiY, page.DpiY, 1);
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

    [Theory]
    [InlineData(90)]
    [InlineData(270)]
    public void Rotated_Pages_Swap_Dimensions_And_Rotate_Pixels(int rotation)
    {
        RasterImage source = Pattern(4, 2, PixelFormat.Rgb24);
        byte[] Rotated(params (string Key, PdfObject Value)[] pageEntries) => ImagePdfBytes(
            writer => writer.WriteObject(new PdfStream(D([.. ImageHeader(4, 2, N("DeviceRGB"), 8)]), source.Data.ToArray())),
            "q 100 0 0 100 0 0 cm /Im0 Do Q",
            [("Rotate", I(rotation)), .. pageEntries]);

        DocumentPage page = Decode(_codec, Rotated()).Pages[0];
        Assert.Equal((100, 100), (page.WidthPoints, page.HeightPoints));
        RasterImage raster = page.RenderToRaster();
        Assert.Equal((2, 4), (raster.Width, raster.Height));
        Assert.Equal(4 * 72.0 / 100, raster.DpiY, 6); // the image's horizontal DPI becomes vertical

        // Clockwise by 90° the source's bottom-left pixel becomes the top-left; by 270° its top-right pixel does.
        bool quarter = rotation == 90;
        Assert.Equal(quarter ? source.GetPixel(0, 1) : source.GetPixel(3, 0), raster.GetPixel(0, 0));
        Assert.Equal(quarter ? source.GetPixel(0, 0) : source.GetPixel(3, 1), raster.GetPixel(1, 0));
        Assert.Equal(quarter ? source.GetPixel(3, 1) : source.GetPixel(0, 0), raster.GetPixel(0, 3));

        // A page that is not square swaps its width and height.
        DocumentPage cropped = Decode(_codec, Rotated(("CropBox", A(I(0), I(0), I(100), I(40))))).Pages[0];
        Assert.Equal((40, 100), (cropped.WidthPoints, cropped.HeightPoints));
        RasterImage croppedRaster = cropped.RenderToRaster(72);
        Assert.Equal((40, 100), (croppedRaster.Width, croppedRaster.Height));
    }
}
