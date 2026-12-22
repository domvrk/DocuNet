using System.Text;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Jpeg;
using DocuNet.Pdf.Html;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>EXIF orientation of images placed in PDFs, reuse of drawn images, soft-mask sampling and object stream checksums.</summary>
public sealed class OrientationAndReuseTests
{
    public static TheoryData<ExifOrientation> Orientations => [.. Enum.GetValues<ExifOrientation>()];

    /// <summary>Four differently colored quadrants, 32 × 16 pixels: every orientation looks different.</summary>
    private static RasterImage Quadrants(double dpiX = 72, double dpiY = 72)
    {
        RgbaColor[] colors = [new(220, 30, 30), new(30, 200, 30), new(30, 30, 220), new(230, 220, 40)];
        var image = new RasterImage(32, 16, PixelFormat.Rgb24, dpiX, dpiY);
        for (int y = 0; y < 16; y++)
        {
            for (int x = 0; x < 32; x++)
            {
                image.SetPixel(x, y, colors[(y < 8 ? 0 : 2) + (x < 16 ? 0 : 1)]);
            }
        }

        return image;
    }

    private static void AssertSameQuadrants(RasterImage expected, RasterImage actual)
    {
        Assert.Equal((expected.Width, expected.Height), (actual.Width, actual.Height));
        foreach ((double x, double y) in new[] { (0.25, 0.25), (0.75, 0.25), (0.25, 0.75), (0.75, 0.75) })
        {
            (int px, int py) = ((int)(expected.Width * x), (int)(expected.Height * y));
            AssertColorNear(expected.GetPixel(px, py), actual.GetPixel(px, py), 12);
        }
    }

    [Theory]
    [MemberData(nameof(Orientations))]
    public void AddJpegPage_Shows_The_Untouched_File_Upright(ExifOrientation orientation)
    {
        RasterImage source = Quadrants().WithOrientation(orientation);
        byte[] jpeg = Encode(new JpegCodec(), Document.FromRaster(source), new EncodeOptions { Quality = 95 });

        PdfDocument document = PdfDocument.Open(new PdfDocumentBuilder().AddJpegPage(jpeg).ToArray());

        PdfPage page = document.Pages[0];
        RasterImage upright = source.AutoOrient();
        Assert.Equal((upright.WidthPoints, upright.HeightPoints), (page.MediaBox.Width, page.MediaBox.Height));
        Assert.Equal(jpeg, SingleImage(document).Stream.RawData.ToArray());
        RasterImage rendered = page.Render(72);
        AssertSameQuadrants(upright, rendered);
        Assert.True(rendered.Orientation is null or ExifOrientation.TopLeft);
    }

    [Fact]
    public void AddJpegPage_Applies_The_Resolution_To_The_Stored_Axes()
    {
        byte[] jpeg = Encode(new JpegCodec(), Document.FromRaster(Quadrants().WithOrientation(ExifOrientation.RightTop)));

        PdfPage page = PdfDocument.Open(new PdfDocumentBuilder().AddJpegPage(jpeg, dpiX: 144, dpiY: 36).ToArray()).Pages[0];

        // Stored: 32 px at 144 DPI = 16 pt by 16 px at 36 DPI = 32 pt; displayed a quarter turn from that.
        Assert.Equal((32.0, 16.0), (page.MediaBox.Width, page.MediaBox.Height));
    }

    [Fact]
    public void AddJpegPage_Uses_The_Exif_Resolution_Without_A_Jfif_Density()
    {
        ExifProfile exif = new ExifProfile()
            .SetRational(ExifTag.XResolution, new ExifRational(144, 1))
            .SetRational(ExifTag.YResolution, new ExifRational(144, 1))
            .SetUInt16(ExifTag.ResolutionUnit, 2);
        byte[] jpeg = Encode(new JpegCodec(), Document.FromRaster(Quadrants().WithExifProfile(exif)));
        byte[] withoutJfif = [.. jpeg[..2], .. jpeg[(4 + ((jpeg[4] << 8) | jpeg[5]))..]];

        PdfPage page = PdfDocument.Open(new PdfDocumentBuilder().AddJpegPage(withoutJfif).ToArray()).Pages[0];

        Assert.Equal((16.0, 8.0), (page.MediaBox.Width, page.MediaBox.Height));
    }

    [Theory]
    [InlineData(uint.MaxValue, 1u)]
    [InlineData(1u, uint.MaxValue)]
    public void AddJpegPage_Falls_Back_To_72_Dpi_For_An_Implausible_Exif_Resolution(uint numerator, uint denominator)
    {
        ExifProfile exif = new ExifProfile()
            .SetRational(ExifTag.XResolution, new ExifRational(numerator, denominator))
            .SetRational(ExifTag.YResolution, new ExifRational(numerator, denominator))
            .SetUInt16(ExifTag.ResolutionUnit, 2);
        byte[] jpeg = Encode(new JpegCodec(), Document.FromRaster(Quadrants().WithExifProfile(exif)));
        byte[] withoutJfif = [.. jpeg[..2], .. jpeg[(4 + ((jpeg[4] << 8) | jpeg[5]))..]];

        PdfPage page = PdfDocument.Open(new PdfDocumentBuilder().AddJpegPage(withoutJfif).ToArray()).Pages[0];

        Assert.Equal((32.0, 16.0), (page.MediaBox.Width, page.MediaBox.Height));
    }

    [Theory]
    [MemberData(nameof(Orientations))]
    public async Task Image_Pages_And_Conversions_Store_Upright_Pixels(ExifOrientation orientation)
    {
        RasterImage source = Quadrants(144, 72).WithOrientation(orientation);
        RasterImage upright = source.AutoOrient();
        using var output = new MemoryStream();
        await new PdfCodec().EncodeAsync(Document.FromRaster(source), output);

        foreach (byte[] pdf in new[]
                 {
                     new PdfDocumentBuilder().AddImagePage(source).ToArray(),
                     Encode(new PdfCodec(), Document.FromRaster(source)),
                     output.ToArray(),
                 })
        {
            PdfDocument document = PdfDocument.Open(pdf);
            PdfPage page = document.Pages[0];
            Assert.Equal((upright.WidthPoints, upright.HeightPoints), (page.MediaBox.Width, page.MediaBox.Height));
            AssertPixelsEqual(upright, SingleImage(document).ToRasterImage());
        }
    }

    [Fact]
    public void Html_Images_Are_Shown_Upright()
    {
        RasterImage source = Quadrants().WithOrientation(ExifOrientation.RightTop);
        RasterImage upright = source.AutoOrient();
        foreach (string src in new[] { HtmlTestHelpers.PngDataUri(source), HtmlTestHelpers.JpegDataUri(source), "resolved" })
        {
            HtmlToPdfOptions options = HtmlTestHelpers.SmallPage(100, 100);
            options.ImageResolver = _ => source;
            using PdfDocument document = HtmlTestHelpers.Open($"<body style=\"margin:0\"><img style=\"display:block\" src=\"{src}\">", options);
            RasterImage page = document.Pages[0].Render(96); // one pixel per CSS pixel

            // 16 x 32 CSS pixels, a quarter turn from the stored 32 x 16.
            foreach ((int x, int y) in new[] { (4, 8), (12, 8), (4, 24), (12, 24) })
            {
                AssertColorNear(upright.GetPixel(x, y), page.GetPixel(x, y), 12);
            }

            Assert.True(RenderTestHelpers.IsWhite(page.GetPixel(24, 8)));
        }
    }

    // ---- Reuse of drawn images -------------------------------------------------------------------------------------

    private static int ImageObjects(byte[] pdf) => Encoding.Latin1.GetString(pdf).Split("/Subtype /Image").Length - 1;

    [Fact]
    public void An_Image_Drawn_On_Many_Pages_Is_Embedded_Once()
    {
        RasterImage logo = Pattern(20, 10, PixelFormat.Rgb24);
        var builder = new PdfDocumentBuilder();
        for (int i = 0; i < 20; i++)
        {
            builder.AddPage(p => p.DrawImage(logo, 10, 10, 40, 20).DrawImage(logo, 100, 10, 80, 40, new PdfImageEncodingOptions()));
        }

        byte[] pdf = builder.ToArray();

        Assert.Equal(1, ImageObjects(pdf));
        PdfDocument document = PdfDocument.Open(pdf);
        Assert.Equal(20, document.Pages.Count);
        Assert.All(document.Pages, p => AssertPixelsEqual(logo, Assert.Single(p.GetImageXObjects()).ToRasterImage()));
    }

    [Fact]
    public void Images_That_Differ_In_Pixels_Or_Encoding_Are_Not_Shared()
    {
        RasterImage image = Pattern(20, 10, PixelFormat.Rgb24);
        RasterImage original = Pattern(20, 10, PixelFormat.Rgb24);
        var jpeg = new PdfImageEncodingOptions { Compression = PdfImageCompression.Jpeg };
        var builder = new PdfDocumentBuilder()
            .AddPage(p => p.DrawImage(image, 0, 0, 40, 20))
            .AddPage(p => p.DrawImage(image, 0, 0, 40, 20, jpeg));

        // Images are encoded when drawn: a later change shows on later pages only.
        image.SetPixel(0, 0, new RgbaColor(1, 2, 3));
        builder.AddPage(p => p.DrawImage(image, 0, 0, 40, 20));

        byte[] pdf = builder.ToArray();
        Assert.Equal(3, ImageObjects(pdf));
        PdfDocument document = PdfDocument.Open(pdf);
        AssertPixelsEqual(original, document.Pages[0].GetImageXObjects()[0].ToRasterImage());
        AssertPixelsEqual(image, document.Pages[2].GetImageXObjects()[0].ToRasterImage());
    }

    [Fact]
    public void Bytes_That_Belong_To_No_Pixel_Do_Not_Prevent_Reuse()
    {
        byte[] buffer = new byte[1024];
        buffer[0] = 0x80;
        var image = new RasterImage(1, 1, PixelFormat.Mono1, buffer);
        var builder = new PdfDocumentBuilder().AddPage(p => p.DrawImage(image, 0, 0, 40, 20));

        buffer.AsSpan(0, 1).Fill(0xFF); // row padding
        builder.AddPage(p => p.DrawImage(image, 0, 0, 40, 20));
        buffer[1] = 1; // past the last row
        buffer[^1] = 1;
        builder.AddPage(p => p.DrawImage(image, 0, 0, 40, 20));
        Assert.Equal(1, ImageObjects(builder.ToArray()));

        image.SetPixel(0, 0, RgbaColor.Black);
        builder.AddPage(p => p.DrawImage(image, 0, 0, 40, 20));
        Assert.Equal(2, ImageObjects(builder.ToArray()));
    }

    // ---- Soft masks ------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(2, 3)]
    [InlineData(3, 5)]
    [InlineData(5, 3)]
    [InlineData(7, 2)]
    public void A_Soft_Mask_Of_Another_Size_Is_Sampled_At_Pixel_Centers(int maskSize, int imageSize)
    {
        byte[] alpha = [.. Enumerable.Range(0, maskSize).Select(i => (byte)(20 + (i * 30)))];
        using PdfDocument document = ImagePdf(writer =>
        {
            PdfIndirectReference mask = writer.WriteObject(new PdfStream(D([.. ImageHeader(maskSize, 1, N("DeviceGray"), 8)]), alpha));
            return writer.WriteObject(new PdfStream(
                D([.. ImageHeader(imageSize, 1, N("DeviceGray"), 8), ("SMask", mask)]), new byte[imageSize]));
        });

        RasterImage image = SingleImage(document).ToRasterImage();

        for (int x = 0; x < imageSize; x++)
        {
            Assert.Equal(alpha[(int)((x + 0.5) * maskSize / imageSize)], image.GetPixel(x, 0).A);
        }
    }

    // ---- Object stream checksums -----------------------------------------------------------------------------------

    /// <summary>A one-page PDF whose catalog, page tree and page live in an object stream, found by an xref stream or only by scanning.</summary>
    private static byte[] ObjectStreamPdf(Func<byte[], byte[]> damage, bool validXref)
    {
        string[] bodies =
        [
            "<< /Type /Catalog /Pages 3 0 R >>",
            "<< /Type /Pages /Kids [4 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 3 0 R /MediaBox [0 0 100 100] >>",
        ];
        var header = new StringBuilder();
        var body = new StringBuilder();
        for (int i = 0; i < bodies.Length; i++)
        {
            header.Append(System.Globalization.CultureInfo.InvariantCulture, $"{i + 2} {body.Length} ");
            body.Append(bodies[i]).Append('\n');
        }

        byte[] data = damage(TestHelpers.ZlibCompress(TestHelpers.Latin1($"{header}{body}")));
        PdfTestBuilder pdf = new PdfTestBuilder("1.5")
            .Stream(1, $"/Type /ObjStm /N 3 /First {header.Length} /Filter /FlateDecode", data);
        long xref = pdf.Position;
        byte[] rows =
        [
            0, 0, 0, 0,
            1, (byte)(pdf.OffsetOf(1) >> 8), (byte)pdf.OffsetOf(1), 0,
            2, 0, 1, 0,
            2, 0, 1, 1,
            2, 0, 1, 2,
            1, (byte)(xref >> 8), (byte)xref, 0,
        ];
        return pdf
            .Stream(5, "/Type /XRef /Size 6 /W [1 2 1] /Root 2 0 R", rows)
            .Write($"startxref\n{(validXref ? xref : 3)}\n%%EOF\n")
            .ToArray();
    }

    private static byte[] CorruptChecksum(byte[] zlib)
    {
        zlib[^1] ^= 0x55;
        return zlib;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Lenient_Mode_Uses_A_Complete_Object_Stream_With_A_Wrong_Checksum_And_Warns(bool validXref)
    {
        foreach (Func<byte[], byte[]> damage in new Func<byte[], byte[]>[] { CorruptChecksum, zlib => zlib[..^2] })
        {
            using PdfDocument document = PdfDocument.Open(ObjectStreamPdf(damage, validXref), PdfOpenOptions.LenientMode);

            PdfPage page = Assert.Single(document.Pages);
            Assert.Equal(100, page.MediaBox.Width);
            Assert.Contains("Adler-32", Assert.Single(page.RenderWithDiagnostics().Warnings), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void An_Intact_Object_Stream_Gives_No_Warning()
    {
        using PdfDocument document = PdfDocument.Open(ObjectStreamPdf(z => z, validXref: true), PdfOpenOptions.LenientMode);
        Assert.Empty(Assert.Single(document.Pages).RenderWithDiagnostics().Warnings);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Strict_Mode_And_Truncated_Data_Still_Reject_The_Object_Stream(bool validXref)
    {
        Assert.ThrowsAny<Exception>(() => PdfDocument.Open(ObjectStreamPdf(CorruptChecksum, validXref), PdfOpenOptions.Strict).Pages.Count);

        // Cut inside the compressed data: part of it inflates, but the end is missing.
        int pages;
        try
        {
            using PdfDocument document = PdfDocument.Open(ObjectStreamPdf(zlib => zlib[..^12], validXref), PdfOpenOptions.LenientMode);
            pages = document.Pages.Count;
        }
        catch (PdfParseException)
        {
            pages = 0;
        }

        Assert.Equal(0, pages);
    }
}
