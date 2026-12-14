using System.Text;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Imaging.Jpeg;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>Round-trip tests for <see cref="PdfDocumentBuilder"/>: write → <see cref="PdfDocument.Open(ReadOnlyMemory{byte}, Filters.PdfFilterPipeline?)"/> → extract.</summary>
public sealed class PdfDocumentBuilderTests
{
    private static PdfDocument Open(PdfDocumentBuilder builder)
    {
        PdfDocument document = PdfDocument.Open(builder.ToArray());
        Assert.False(document.CrossReferenceTable.WasRebuilt);
        Assert.Equal("1.4", document.Version);
        return document;
    }

    private static PdfImageXObject Im0(PdfPage page) => Assert.Single(page.GetImageXObjects(), i => i.Name == "Im0");

    [Theory]
    [InlineData(PixelFormat.Rgb24, "DeviceRGB", 8)]
    [InlineData(PixelFormat.Gray8, "DeviceGray", 8)]
    [InlineData(PixelFormat.Mono1, "DeviceGray", 1)]
    public void Lossless_Formats_Round_Trip_Exactly(PixelFormat format, string colorSpace, int bpc)
    {
        RasterImage source = Pattern(37, 19, format); // odd width exercises row padding
        foreach (bool predictor in new[] { true, false })
        {
            var builder = new PdfDocumentBuilder().AddImagePage(source, new PdfImageEncodingOptions { UsePngPredictor = predictor });
            PdfPage page = Assert.Single(Open(builder).Pages);
            PdfImageXObject image = Im0(page);

            Assert.Equal(colorSpace, Assert.IsType<PdfName>(image.ColorSpace).Value);
            Assert.Equal(bpc, image.BitsPerComponent);
            Assert.Equal("FlateDecode", Assert.Single(image.Filters).Name);
            Assert.False(image.Stream.Dictionary.ContainsKey("SMask"));
            AssertPixelsEqual(source, image.ToRasterImage());
        }
    }

    [Fact]
    public void Rgba_Is_Written_As_Rgb_Plus_SMask_And_Alpha_Survives()
    {
        RasterImage source = Pattern(23, 17, PixelFormat.Rgba32);
        PdfDocument document = Open(new PdfDocumentBuilder().AddImagePage(source));
        PdfImageXObject image = Im0(document.Pages[0]);

        Assert.Equal("DeviceRGB", Assert.IsType<PdfName>(image.ColorSpace).Value);
        PdfStream mask = Assert.IsType<PdfStream>(image.Stream.Dictionary.Get("SMask", document));
        Assert.True(mask.Dictionary.IsName("ColorSpace", "DeviceGray"));
        Assert.True(mask.Dictionary.TryGetInt("BitsPerComponent", out int maskBpc));
        Assert.Equal(8, maskBpc);
        Assert.True(mask.Dictionary.IsName("Filter", "FlateDecode"));

        RasterImage extracted = image.ToRasterImage();
        Assert.Equal(PixelFormat.Rgba32, extracted.Format);
        AssertPixelsEqual(source, extracted);

        // The soft mask is not listed as a separate page image.
        Assert.Single(document.Pages[0].ExtractImages());
    }

    [Fact]
    public void MediaBox_Follows_Image_Size_And_Dpi_And_Content_Paints_The_Image()
    {
        var image = new RasterImage(300, 150, PixelFormat.Gray8, dpiX: 300, dpiY: 100);
        PdfPage page = Assert.Single(Open(new PdfDocumentBuilder().AddImagePage(image)).Pages);

        Assert.Equal(new PdfRectangle(0, 0, 72, 108), page.MediaBox); // 300px @300dpi = 1in, 150px @100dpi = 1.5in
        Assert.Equal("q 72 0 0 108 0 0 cm /Im0 Do Q\n", Encoding.ASCII.GetString(page.GetDecodedContentBytes()));

        var fractional = new RasterImage(100, 100, PixelFormat.Gray8, dpiX: 96, dpiY: 96);
        PdfPage fractionalPage = Assert.Single(Open(new PdfDocumentBuilder().AddImagePage(fractional)).Pages);
        Assert.Equal(75, fractionalPage.MediaBox.Width, 6);
        Assert.Contains("q 75 0 0 75 0 0 cm", Encoding.ASCII.GetString(fractionalPage.GetDecodedContentBytes()));

        var tiny = new RasterImage(1, 1, PixelFormat.Gray8, dpiX: 7, dpiY: 7);
        PdfPage tinyPage = Assert.Single(Open(new PdfDocumentBuilder().AddImagePage(tiny)).Pages);
        Assert.Equal(72.0 / 7, tinyPage.MediaBox.Width, 5);
    }

    [Fact]
    public void Multi_Page_Documents_Keep_Page_Order_And_Formats()
    {
        RasterImage[] sources =
        [
            Pattern(10, 12, PixelFormat.Rgb24, 72, 72),
            Pattern(20, 8, PixelFormat.Gray8, 144, 144),
            Pattern(33, 9, PixelFormat.Mono1, 200, 100),
            Pattern(5, 5, PixelFormat.Rgba32, 72, 36),
        ];
        var builder = new PdfDocumentBuilder();
        foreach (RasterImage source in sources)
        {
            builder.AddImagePage(source);
        }

        Assert.Equal(4, builder.PageCount);
        PdfDocument document = Open(builder);
        Assert.Equal(4, document.PageCount);
        for (int i = 0; i < sources.Length; i++)
        {
            PdfPage page = document.Pages[i];
            Assert.Equal(sources[i].WidthPoints, page.MediaBox.Width, 6);
            Assert.Equal(sources[i].HeightPoints, page.MediaBox.Height, 6);
            AssertPixelsEqual(sources[i], Im0(page).ToRasterImage());
        }
    }

    [Fact]
    public void Info_Dictionary_Holds_Metadata_Including_Unicode()
    {
        var builder = new PdfDocumentBuilder
        {
            Title = "Quarterly (Q3) Report \\ draft",
            Author = "Zoë Ångström",
            Subject = "Tests",
            Creator = "DocuNet tests",
            Producer = "DocuNet 4",
            CreationDate = new DateTimeOffset(2026, 1, 31, 23, 59, 58, TimeSpan.FromHours(-5.5)),
        };
        builder.AddImagePage(new RasterImage(2, 2, PixelFormat.Gray8));

        PdfDocument document = Open(builder);
        PdfDictionary info = Assert.IsType<PdfDictionary>(document.Trailer.Get("Info", document));
        string Text(string key) => Assert.IsType<PdfString>(info.Get(key, document)).GetText();

        Assert.Equal("Quarterly (Q3) Report \\ draft", Text("Title"));
        Assert.Equal("Zoë Ångström", Text("Author"));
        Assert.Equal("Tests", Text("Subject"));
        Assert.Equal("DocuNet tests", Text("Creator"));
        Assert.Equal("DocuNet 4", Text("Producer"));
        Assert.Equal("D:20260131235958-05'30'", Text("CreationDate"));
    }

    [Fact]
    public void Info_Is_Omitted_When_There_Is_No_Metadata()
    {
        var builder = new PdfDocumentBuilder { Producer = null }.AddImagePage(new RasterImage(1, 1, PixelFormat.Gray8));
        Assert.False(Open(builder).Trailer.ContainsKey("Info"));
    }

    [Fact]
    public void Output_Is_Deterministic_And_Works_On_Non_Seekable_Streams()
    {
        var builder = new PdfDocumentBuilder { Title = "x" }.AddImagePage(Pattern(9, 9, PixelFormat.Rgb24));
        byte[] first = builder.ToArray();
        Assert.Equal(first, builder.ToArray());

        using var backing = new MemoryStream();
        builder.Save(new ForwardOnlyStream(backing, readable: false));
        Assert.Equal(first, backing.ToArray());
    }

    [Fact]
    public void Empty_Builder_And_Bad_Options_Are_Rejected()
    {
        Assert.Throws<InvalidOperationException>(() => new PdfDocumentBuilder().ToArray());
        Assert.Throws<ArgumentOutOfRangeException>(() => new PdfDocumentBuilder().AddImagePage(
            new RasterImage(1, 1, PixelFormat.Rgb24),
            new PdfImageEncodingOptions { Compression = PdfImageCompression.Jpeg, JpegQuality = 0 }));
        Assert.Throws<ArgumentNullException>(() => new PdfDocumentBuilder().AddImagePage(null!));
    }

    [Fact]
    public void Jpeg_Compression_Option_Embeds_DctDecode()
    {
        var options = new PdfImageEncodingOptions { Compression = PdfImageCompression.Jpeg, JpegQuality = 95 };
        PdfImageXObject image = Im0(Open(new PdfDocumentBuilder().AddImagePage(Smooth(32, 24), options)).Pages[0]);
        Assert.Equal("DCTDecode", image.ImageCodecFilter);
        Assert.Equal([0xFF, 0xD8], image.RawData.Span[..2].ToArray());
        RasterImage decoded = image.ToRasterImage();
        Assert.Equal((32, 24, PixelFormat.Rgb24), (decoded.Width, decoded.Height, decoded.Format));

        // RGBA + JPEG: color is lossy, but the alpha /SMask stays lossless.
        RasterImage rgba = Pattern(16, 16, PixelFormat.Rgba32);
        RasterImage extracted = Im0(Open(new PdfDocumentBuilder().AddImagePage(rgba, options)).Pages[0]).ToRasterImage();
        Assert.Equal(PixelFormat.Rgba32, extracted.Format);
        for (int y = 0; y < 16; y++)
        {
            for (int x = 0; x < 16; x++)
            {
                Assert.Equal(rgba.GetPixel(x, y).A, extracted.GetPixel(x, y).A);
            }
        }
    }

    [Fact]
    public void AddJpegPage_Embeds_The_File_Verbatim()
    {
        RasterImage source = Smooth(40, 30);
        byte[] jpeg = EncodeJpeg(source, dpi: 0);

        PdfDocument document = Open(new PdfDocumentBuilder().AddJpegPage(jpeg, dpiX: 144, dpiY: 72));
        PdfPage page = Assert.Single(document.Pages);
        PdfImageXObject image = Im0(page);

        Assert.Equal(jpeg, image.RawData.ToArray());
        Assert.Equal("DCTDecode", image.ImageCodecFilter);
        Assert.Equal("DeviceRGB", Assert.IsType<PdfName>(image.ColorSpace).Value);
        Assert.Equal((40, 30), (image.Width, image.Height));
        Assert.Equal(new PdfRectangle(0, 0, 20, 30), page.MediaBox);

        RasterImage expected = new JpegCodec().Decode(new MemoryStream(jpeg)).Pages[0].RenderToRaster();
        AssertPixelsEqual(expected, image.ToRasterImage());
    }

    [Fact]
    public void AddJpegPage_Detects_Grayscale_And_Uses_The_Jfif_Density()
    {
        byte[] jpeg = EncodeJpeg(Pattern(16, 8, PixelFormat.Gray8, 144, 144), dpi: 144);
        PdfPage page = Assert.Single(Open(new PdfDocumentBuilder().AddJpegPage(jpeg)).Pages);
        PdfImageXObject image = Im0(page);

        Assert.Equal("DeviceGray", Assert.IsType<PdfName>(image.ColorSpace).Value);
        Assert.Equal(PixelFormat.Gray8, image.ToRasterImage().Format);
        Assert.Equal(8, page.MediaBox.Width, 6); // 16px @ 144dpi
        Assert.Equal(4, page.MediaBox.Height, 6);
    }

    [Fact]
    public void AddJpegPage_Rejects_Non_Jpeg_Data()
    {
        var builder = new PdfDocumentBuilder();
        Assert.Throws<ImageCodecException>(() => builder.AddJpegPage(new byte[] { 0x89, 0x50, 0x4E, 0x47 }));
        Assert.Throws<ImageCodecException>(() => builder.AddJpegPage(new byte[] { 0xFF, 0xD8, 0xFF }));
        Assert.Throws<ImageCodecException>(() => builder.AddJpegPage(new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddJpegPage(EncodeJpeg(Smooth(8, 8), 0), dpiX: -1));
        Assert.Equal(0, builder.PageCount);
    }

    [Fact]
    public void AddJpegPage_Rejects_Jpegs_The_Extractor_Cannot_Decode()
    {
        byte[] valid = EncodeJpeg(Smooth(8, 8), 0);
        int sof = valid.AsSpan().IndexOf((ReadOnlySpan<byte>)[0xFF, 0xC0]);
        Assert.True(sof > 0);
        var builder = new PdfDocumentBuilder();

        // Four components (CMYK/YCCK): the frame's component count byte is at SOF + 9.
        byte[] cmyk = (byte[])valid.Clone();
        cmyk[sof + 9] = 4;
        Assert.Throws<ImageCodecException>(() => builder.AddJpegPage(cmyk));

        // Progressive (SOF2), lossless (SOF3) and arithmetic (SOF9) frames.
        foreach (byte marker in new byte[] { 0xC2, 0xC3, 0xC9 })
        {
            byte[] other = (byte[])valid.Clone();
            other[sof + 1] = marker;
            Assert.Throws<ImageCodecException>(() => builder.AddJpegPage(other));
        }

        // 12-bit samples.
        byte[] twelveBit = (byte[])valid.Clone();
        twelveBit[sof + 4] = 12;
        Assert.Throws<ImageCodecException>(() => builder.AddJpegPage(twelveBit));

        // Truncated before EOI, and a scan header without a frame.
        Assert.Throws<ImageCodecException>(() => builder.AddJpegPage(valid[..^2]));
        int sos = valid.AsSpan().IndexOf((ReadOnlySpan<byte>)[0xFF, 0xDA]);
        Assert.Throws<ImageCodecException>(() => builder.AddJpegPage((byte[])[0xFF, 0xD8, .. valid[sos..]]));

        // An Adobe APP14 segment shorter than its 12-byte payload.
        Assert.Throws<ImageCodecException>(() => builder.AddJpegPage(InsertAfterSoi(valid, [0xFF, 0xEE, 0x00, 0x07, .. "Adobe"u8])));
        Assert.Equal(0, builder.PageCount);
    }

    [Fact]
    public void AddJpegPage_Accepts_A_Complete_Adobe_Segment_And_Extracts_Like_The_Jpeg_Codec()
    {
        // Adobe APP14 with transform 1 (YCbCr), which is what the encoder produced anyway.
        byte[] app14 = [0xFF, 0xEE, 0x00, 0x0E, .. "Adobe"u8, 0x00, 0x64, 0x00, 0x00, 0x00, 0x00, 0x01];
        byte[] jpeg = InsertAfterSoi(EncodeJpeg(Smooth(16, 8), 0), app14);

        PdfPage page = Assert.Single(Open(new PdfDocumentBuilder().AddJpegPage(jpeg)).Pages);
        RasterImage expected = new JpegCodec().Decode(new MemoryStream(jpeg)).Pages[0].RenderToRaster();
        AssertPixelsEqual(expected, Assert.Single(page.ExtractImages()));
    }

    [Fact]
    public void Extreme_Dpi_That_Would_Write_A_Zero_Area_MediaBox_Is_Rejected()
    {
        var builder = new PdfDocumentBuilder();
        Assert.Throws<ArgumentException>(() => builder.AddImagePage(new RasterImage(1, 1, PixelFormat.Gray8, 1e9, 1e9)));
        Assert.Throws<ArgumentException>(() => builder.AddJpegPage(EncodeJpeg(Smooth(8, 8), 0), dpiX: 1e10)); // 8 px -> 5.76e-8 pt, written as "0"
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddJpegPage(EncodeJpeg(Smooth(8, 8), 0), dpiX: double.PositiveInfinity));
        Assert.Equal(0, builder.PageCount);

        // A small but representable size still works.
        PdfPage page = Assert.Single(Open(builder.AddImagePage(new RasterImage(1, 1, PixelFormat.Gray8, 72_000, 72_000))).Pages);
        Assert.Equal(0.001, page.MediaBox.Width, 9);
    }

    private static byte[] InsertAfterSoi(byte[] jpeg, byte[] segment) => [.. jpeg[..2], .. segment, .. jpeg[2..]];

    internal static RasterImage Smooth(int width, int height)
    {
        var image = new RasterImage(width, height, PixelFormat.Rgb24);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                image.SetPixel(x, y, new RgbaColor((byte)(x * 255 / (width - 1)), (byte)(y * 255 / (height - 1)), 128));
            }
        }

        return image;
    }

    internal static byte[] EncodeJpeg(RasterImage image, double dpi)
    {
        RasterImage tagged = dpi > 0
            ? new RasterImage(image.Width, image.Height, image.Format, image.Data.ToArray(), dpi, dpi)
            : image;
        return Encode(new JpegCodec(), Document.FromRaster(tagged), new EncodeOptions { Quality = 92 });
    }
}
