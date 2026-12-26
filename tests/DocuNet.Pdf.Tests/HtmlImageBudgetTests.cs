using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Imaging.Gif;
using DocuNet.Imaging.Png;
using DocuNet.Imaging.Tiff;
using DocuNet.Pdf.Html;
using Xunit;
using static DocuNet.Pdf.Tests.HtmlTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// Image limits in HTML-to-PDF conversion (<see cref="HtmlToPdfOptions.ImageDecodeLimits"/>): an exhausted conversion-wide
/// pixel budget (<see cref="ImageDecodeLimits.MaxTotalPixelBytes"/>) aborts the conversion, while an image rejected for any
/// other reason falls back to its alternative text, whatever the image format.
/// </summary>
public sealed class HtmlImageBudgetTests
{
    private static readonly RgbaColor Red = new(255, 0, 0);
    private static readonly RgbaColor Green = new(0, 128, 0);

    // ---- The conversion-wide budget: throws ----

    /// <summary>
    /// An optional first image of 10 x 10 pixels, then one of <paramref name="size"/> x <paramref name="size"/> pixels that no
    /// longer fits. PNG and TIFF decode these images to 3 bytes per pixel, GIF to 4.
    /// </summary>
    [Theory]
    [InlineData("png", null, 100, 20_000, null)] // more than the whole budget
    [InlineData("tiff", null, 100, 20_000, null)]
    [InlineData("gif", null, 100, 20_000, null)]
    [InlineData("png", "png", 100, 30_100, null)] // more than what the first image left
    [InlineData("tiff", "tiff", 100, 30_100, null)]
    [InlineData("gif", "gif", 100, 40_100, null)]
    [InlineData("png", "png", 24, 2_000, 2_000)] // what is left is also less than the limit of a single image
    [InlineData("tiff", "png", 24, 2_000, 2_000)]
    [InlineData("gif", "png", 21, 2_000, 2_000)]
    public void An_Image_Over_The_Pixel_Budget_Throws(string format, string? firstFormat, int size, int budget, int? perImage)
    {
        var limits = new ImageDecodeLimits { MaxTotalPixelBytes = budget };
        if (perImage is { } bytes)
        {
            limits = limits with { MaxPixelBufferBytes = bytes, MaxPages = 1, MaxWidth = 50, MaxHeight = 50 };
        }

        var options = new HtmlToPdfOptions { ImageDecodeLimits = limits };
        string html = $"<img src='{DataUri(format, Gradient(size, size))}' alt=fallback>";
        if (firstFormat is not null)
        {
            using (PdfDocument document = Open(html, options))
            {
                Assert.Single(document.Pages[0].GetImageXObjects()); // alone it fits
            }

            html = $"<img src='{DataUri(firstFormat, SolidImage(10, 10, Red))}'>" + html;
        }

        HtmlToPdfException ex = Assert.Throws<HtmlToPdfException>(() => HtmlToPdfConverter.Convert(html, options));
        Assert.Contains("MaxTotalPixelBytes", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Decoded_Images_Share_A_Conversion_Wide_Pixel_Budget()
    {
        // 10 x 10 RGB(A) images decode to 300 or 400 pixel bytes each: two fit in 850 bytes, three do not.
        string[] uris =
        [
            PngDataUri(SolidImage(10, 10, new RgbaColor(255, 0, 0))),
            PngDataUri(SolidImage(10, 10, new RgbaColor(0, 255, 0))),
            PngDataUri(SolidImage(10, 10, new RgbaColor(0, 0, 255))),
        ];
        var options = new HtmlToPdfOptions { ImageDecodeLimits = new ImageDecodeLimits { MaxTotalPixelBytes = 850 } };

        // The same source many times is decoded (and charged) once.
        string repeated = string.Concat(Enumerable.Repeat($"<img src='{uris[0]}'>", 20)) + $"<img src='{uris[1]}'>";
        using (PdfDocument document = PdfDocument.Open(HtmlToPdfConverter.Convert(repeated, options), PdfOpenOptions.Strict))
        {
            Assert.Single(document.Pages);
        }

        string three = string.Concat(uris.Select(u => $"<img src='{u}' alt=fallback>"));
        HtmlToPdfException ex = Assert.Throws<HtmlToPdfException>(() => HtmlToPdfConverter.Convert(three, options));
        Assert.Contains("MaxTotalPixelBytes", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Gif_Data_Uris_Show_Their_First_Frame_Within_The_Pixel_Budget()
    {
        string uri = DataUri("gif", SolidImage(10, 10, Green), SolidImage(10, 10, RgbaColor.Black));
        string html = $"<img src='{uri}' width=100 height=100 alt=x>";

        var options = SmallPage(300, 300);
        options.ImageDecodeLimits = new ImageDecodeLimits { MaxTotalPixelBytes = 10 * 10 * 4 }; // one Rgba32 frame
        using PdfDocument document = Open(html, options);
        Assert.Single(document.Pages[0].GetImageXObjects());
        Assert.True(Near(PixelFromTop(Render(document.Pages[0]), 50, 50), Green));

        options.ImageDecodeLimits = new ImageDecodeLimits { MaxTotalPixelBytes = (10 * 10 * 4) - 1 };
        Assert.Throws<HtmlToPdfException>(() => HtmlToPdfConverter.Convert(html, options));
    }

    // ---- Images turned upright: limited and charged at their turned size ----

    /// <summary>64 x 1 <c>Mono1</c> pixels take 8 bytes, but 64 once turned to 1 x 64 (every row is padded to a byte).</summary>
    private static string MonoStrip(ExifOrientation orientation, bool white = false)
    {
        byte[] pixels = new byte[8];
        Array.Fill(pixels, white ? (byte)0xFF : (byte)0x0F);
        return DataUri("tiff", new RasterImage(64, 1, PixelFormat.Mono1, pixels).WithOrientation(orientation));
    }

    [Theory]
    [InlineData(ExifOrientation.BottomRight, 8, 8, true)]
    [InlineData(ExifOrientation.RightTop, 8, 8, false)]
    [InlineData(ExifOrientation.RightTop, 63, 1_000, false)]
    [InlineData(ExifOrientation.RightTop, 64, 64, true)]
    [InlineData(ExifOrientation.LeftTop, 64, 64, true)]
    public void A_Turned_Image_Is_Held_To_The_Pixel_Limits_At_Its_Turned_Size(ExifOrientation orientation, int perImage, int total, bool shown)
    {
        var options = new HtmlToPdfOptions
        {
            ImageDecodeLimits = new ImageDecodeLimits { MaxPixelBufferBytes = perImage, MaxTotalPixelBytes = total },
        };
        using PdfDocument document = Open($"<img src='{MonoStrip(orientation)}' alt=fallback>", options);

        Assert.Equal(shown ? 1 : 0, document.Pages[0].GetImageXObjects().Count);
        Assert.Equal(shown ? string.Empty : "fallback", AllText(document.Pages[0]).Trim());
    }

    [Fact]
    public void A_Turned_Image_Is_Charged_At_Its_Turned_Size()
    {
        string first = $"<img src='{MonoStrip(ExifOrientation.RightTop)}'>";
        string second = $"<img src='{MonoStrip(ExifOrientation.RightTop, white: true)}'>";
        HtmlToPdfOptions Budget(int total) => new() { ImageDecodeLimits = new ImageDecodeLimits { MaxTotalPixelBytes = total } };

        Assert.Throws<HtmlToPdfException>(() => HtmlToPdfConverter.Convert(first, Budget(63)));
        Assert.Throws<HtmlToPdfException>(() => HtmlToPdfConverter.Convert(first + second, Budget(127)));
        using PdfDocument document = Open(first + second, Budget(128));
        Assert.Equal(2, document.Pages[0].GetImageXObjects().Count);
    }

    // ---- Every other limit or error: alternative text ----

    [Theory]
    [InlineData("png")]
    [InlineData("tiff")]
    [InlineData("gif")]
    public void An_Image_Over_The_Per_Image_Pixel_Limit_Falls_Back_To_Alt_Text(string format)
    {
        var options = new HtmlToPdfOptions { ImageDecodeLimits = new ImageDecodeLimits { MaxPixelBufferBytes = 1_000 } };
        using PdfDocument document = Open($"<img src='{DataUri(format, Gradient(100, 100))}' alt=fallback>", options);
        Assert.Empty(document.Pages[0].GetImageXObjects());
        Assert.Equal("fallback", AllText(document.Pages[0]));
    }

    [Fact]
    public void An_Image_Over_Per_Image_Limit_Still_Falls_Back_To_Alt_Text_After_A_Prior_Image()
    {
        // Remaining budget after the first 10x10 PNG (300 bytes) is 49,700 bytes, still well above MaxPixelBufferBytes (1,000).
        // The second 100x100 PNG (30,000 bytes) exceeds only the per-image limit and must fall back to alt text instead of throwing.
        var options = new HtmlToPdfOptions
        {
            ImageDecodeLimits = new ImageDecodeLimits { MaxPixelBufferBytes = 1_000, MaxTotalPixelBytes = 50_000 },
        };
        string html = $"<img src='{PngDataUri(SolidImage(10, 10, Red))}'><img src='{DataUri("png", Gradient(100, 100))}' alt=fallback>";

        using PdfDocument document = Open(html, options);
        Assert.Single(document.Pages[0].GetImageXObjects());
        Assert.Equal("fallback", AllText(document.Pages[0]).Trim());
    }

    /// <summary>The same limits as the last rows above: 1700 of 2000 bytes are left, so a rejected image must not be mistaken for an exhausted budget.</summary>
    [Theory]
    [InlineData("png", nameof(ImageDecodeLimits.MaxWidth))]
    [InlineData("png", nameof(ImageDecodeLimits.MaxHeight))]
    [InlineData("tiff", nameof(ImageDecodeLimits.MaxWidth))]
    [InlineData("tiff", nameof(ImageDecodeLimits.MaxHeight))]
    [InlineData("gif", nameof(ImageDecodeLimits.MaxWidth))]
    [InlineData("gif", nameof(ImageDecodeLimits.MaxHeight))]
    [InlineData("gif", nameof(ImageDecodeLimits.MaxPages))]
    public void An_Image_Over_Another_Limit_Falls_Back_To_Alt_Text_While_Budget_Is_Left(string format, string limit)
    {
        RasterImage[] frames = limit switch
        {
            nameof(ImageDecodeLimits.MaxWidth) => [SolidImage(51, 1, Green)],
            nameof(ImageDecodeLimits.MaxHeight) => [SolidImage(1, 51, Green)],
            _ => [SolidImage(2, 2, Green), SolidImage(2, 2, Red)],
        };
        HtmlToPdfOptions options = SmallPage(300, 300);
        options.ImageDecodeLimits = new ImageDecodeLimits { MaxPixelBufferBytes = 2_000, MaxTotalPixelBytes = 2_000, MaxPages = 1, MaxWidth = 50, MaxHeight = 50 };

        string html = $"<img src='{PngDataUri(SolidImage(10, 10, Red))}'><img src='{DataUri(format, frames)}' alt='fallback'>";
        using PdfDocument document = Open(html, options);
        Assert.Single(document.Pages[0].GetImageXObjects());
        Assert.Equal("fallback", AllText(document.Pages[0]).Trim());
    }

    [Fact]
    public void Malformed_Or_Unresolved_Images_Still_Fall_Back_To_Alt_Text()
    {
        var options = new HtmlToPdfOptions { ImageDecodeLimits = new ImageDecodeLimits { MaxTotalPixelBytes = 1 } };
        using PdfDocument document = Open("<img src='data:image/png;base64,AAAA' alt=one> <img src='missing.png' alt=two>", options);
        Assert.Equal("one two", AllText(document.Pages[0]));
    }

    // ---- Helpers ----

    private static RasterImage Gradient(int width, int height)
    {
        var image = new RasterImage(width, height, PixelFormat.Rgb24);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                image.SetPixel(x, y, new RgbaColor((byte)(x * 2), (byte)(y * 2), (byte)(x + y)));
            }
        }

        return image;
    }

    private static string DataUri(string format, params RasterImage[] pages)
    {
        IFormatCodec codec = format switch
        {
            "gif" => new GifCodec(),
            "tiff" => new TiffCodec(),
            _ => new PngCodec(),
        };
        using var stream = new MemoryStream();
        codec.Encode(new Document(pages.Select(DocumentPage.FromRaster)), stream);
        return $"data:image/{format};base64," + Convert.ToBase64String(stream.ToArray());
    }
}
