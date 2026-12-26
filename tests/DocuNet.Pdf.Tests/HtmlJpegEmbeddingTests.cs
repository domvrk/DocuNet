using System.Text;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Imaging.Jpeg;
using DocuNet.Imaging.Tests;
using DocuNet.Pdf.Html;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.HtmlTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// JPEG <c>data:</c> URIs that are embedded in the PDF without decoding them. Explicit
/// <see cref="HtmlToPdfOptions.ImageEncodingOptions"/> turn that off without changing anything else, which gives the
/// reference that every result is compared with.
/// </summary>
public sealed class HtmlJpegEmbeddingTests
{
    [Theory]
    [InlineData(PixelFormat.Rgb24, false, JpegChromaSubsampling.Yuv420, 0)]
    [InlineData(PixelFormat.Rgb24, false, JpegChromaSubsampling.Yuv422, 5)]
    [InlineData(PixelFormat.Rgb24, true, JpegChromaSubsampling.Yuv444, 0)]
    [InlineData(PixelFormat.Rgb24, true, JpegChromaSubsampling.Yuv420, 5)]
    [InlineData(PixelFormat.Gray8, false, JpegChromaSubsampling.Yuv420, 5)]
    [InlineData(PixelFormat.Gray8, true, JpegChromaSubsampling.Yuv420, 0)]
    public void An_Intact_Jpeg_Is_Embedded_And_Shows_The_Decoded_Pixels(
        PixelFormat format, bool progressive, JpegChromaSubsampling subsampling, int restartInterval)
    {
        byte[] jpeg = Jpeg(Photo(120, 90, format), progressive, subsampling, restartInterval);
        string html = $"<p>before</p><img src='{Uri(jpeg)}' width=100 alt=fallback>";

        byte[] pdf = HtmlToPdfConverter.Convert(html, SmallPage());
        PdfImageXObject image = Assert.Single(OpenStrict(pdf).Pages[0].GetImageXObjects());

        Assert.Equal("DCTDecode", image.ImageCodecFilter);
        Assert.True(image.Stream.RawData.Length <= jpeg.Length);
        Assert.Equal(Pixels(ConvertDecoded(html)), Pixels(pdf));
    }

    [Fact]
    public void Metadata_Does_Not_Reach_The_Pdf()
    {
        ExifProfile exif = new ExifProfile().SetString(ExifTag.Make, "SecretCamera").SetGpsCoordinates(48.2, 16.4);
        RasterImage photo = Photo(120, 90, PixelFormat.Rgb24).WithExifProfile(exif).WithXmpProfile("<x:xmpmeta>SecretXmp</x:xmpmeta>"u8.ToArray());
        byte[] jpeg = Jpeg(photo);
        Assert.True(jpeg.AsSpan().IndexOf("SecretCamera"u8) > 0 && jpeg.AsSpan().IndexOf("SecretXmp"u8) > 0);
        byte[] first =
        [
            .. Segment(0xE0, [.. "JFIF\0"u8, 1, 2, 0, 0, 1, 0, 1, 2, 2, .. "SecretThumbs"u8]), // a 2 x 2 RGB thumbnail
            .. Segment(0xE0, [.. "JFXX\0"u8, 0x10, .. "SecretThumb"u8]),
            .. Segment(0xE2, "MPF\0SecretMpf"u8),
            .. Segment(0xED, "Photoshop 3.0\0SecretIptc"u8),
            .. Segment(0xFE, "SecretComment"u8),
        ];
        jpeg = [.. jpeg[..2], .. first, .. jpeg[2..^2], .. Segment(0xFE, "SecretLate"u8), 0xFF, 0xD9, .. "SecretTrailer"u8];

        byte[] pdf = HtmlToPdfConverter.Convert($"<img src='{Uri(jpeg)}'>");

        PdfImageXObject image = Assert.Single(OpenStrict(pdf).Pages[0].GetImageXObjects());
        Assert.Equal("DCTDecode", image.ImageCodecFilter);
        Assert.Equal(-1, pdf.AsSpan().IndexOf("Secret"u8));
        Assert.Equal(-1, pdf.AsSpan().IndexOf("Exif"u8));
        Assert.All(
            JpegTestWriter.Segments(image.Stream.RawData.ToArray()),
            s => Assert.True(s.Marker is not (>= 0xE0 and <= 0xEF) and not 0xFE, $"The marker FF{s.Marker:X2} was embedded."));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_Photoshop_Jpeg_Is_Embedded_Without_The_Rest_Of_Its_Adobe_Segment(bool progressive)
    {
        // Component ids from 0, no JFIF segment, and an Adobe marker that carries more than its standard fields.
        byte[] jpeg = Jpeg(Photo(120, 90, PixelFormat.Rgb24), progressive);
        foreach ((byte marker, int start, _) in JpegTestWriter.Segments(jpeg).Where(s => s.Marker is 0xC0 or 0xC2 or 0xDA))
        {
            int count = marker == 0xDA ? start + 4 : start + 9;
            for (int i = jpeg[count]; i > 0; i--)
            {
                jpeg[count + 1 + ((i - 1) * (marker == 0xDA ? 2 : 3))]--;
            }
        }

        int jfifEnd = JpegTestWriter.Segments(jpeg).Single(s => s.Marker == 0xE0).End;
        jpeg = [.. jpeg[..2], .. Segment(0xEE, [.. "Adobe"u8, 0, 100, 0x53, 0x65, 0x63, 0x72, 1, .. "SecretPayload"u8]), .. jpeg[jfifEnd..]];
        string html = $"<img src='{Uri(jpeg)}' alt=fallback>";

        byte[] pdf = HtmlToPdfConverter.Convert(html, SmallPage());

        PdfImageXObject image = Assert.Single(OpenStrict(pdf).Pages[0].GetImageXObjects());
        Assert.Equal("DCTDecode", image.ImageCodecFilter);
        Assert.Equal(JpegTestWriter.Adobe(1), image.Stream.RawData.Slice(2, 16).ToArray());
        Assert.Equal(-1, pdf.AsSpan().IndexOf("Secr"u8));
        Assert.Equal(Pixels(ConvertDecoded(html)), Pixels(pdf));
    }

    [Theory]
    [InlineData(PixelFormat.Rgb24, "rgb", true)]
    [InlineData(PixelFormat.Gray8, "gray", true)]
    [InlineData(PixelFormat.Rgb24, "gray", false)]
    [InlineData(PixelFormat.Rgb24, "invalid", false)]
    public void A_Fitting_Icc_Profile_Becomes_The_Color_Space(PixelFormat format, string kind, bool used)
    {
        byte[] profile = kind switch
        {
            "rgb" => IccTestProfiles.DisplayP3(),
            "gray" => IccTestProfiles.GrayGamma(2.2),
            _ => new byte[200],
        };
        byte[] jpeg = Jpeg(Photo(120, 90, format));
        jpeg = [.. jpeg[..2], .. Segment(0xE2, [.. "ICC_PROFILE\0"u8, 1, 1, .. profile]), .. jpeg[2..]];
        string html = $"<img src='{Uri(jpeg)}'>";

        PdfDocument document = Open(html);
        PdfDocument decoded = OpenStrict(ConvertDecoded(html, page: null));
        PdfImageXObject image = Assert.Single(document.Pages[0].GetImageXObjects());
        PdfImageXObject expected = Assert.Single(decoded.Pages[0].GetImageXObjects());

        Assert.Equal("DCTDecode", image.ImageCodecFilter);
        Assert.Equal(-1, image.Stream.RawData.Span.IndexOf("ICC_PROFILE"u8));
        Assert.Equal(used, image.ColorSpace is PdfArray);
        Assert.Equal(used, expected.ColorSpace is PdfArray);
        RasterImage actualPixels = document.Pages[0].ExtractImages()[0];
        RasterImage expectedPixels = decoded.Pages[0].ExtractImages()[0];
        Assert.Equal(expectedPixels.ReadOnlyData.ToArray(), actualPixels.ReadOnlyData.ToArray());
        Assert.Equal(used, actualPixels.HasIccProfile);
        Assert.Equal(expectedPixels.IccProfile.ToArray(), actualPixels.IccProfile.ToArray());
    }

    [Theory]
    [InlineData("turned")]
    [InlineData("cmyk")]
    [InlineData("adobe rgb")]
    [InlineData("tiny")]
    [InlineData("truncated")]
    [InlineData("no end marker")]
    public void Every_Other_Jpeg_Is_Decoded_As_Before(string kind)
    {
        byte[] photo = Jpeg(Photo(120, 90, PixelFormat.Rgb24));
        byte[] jpeg = kind switch
        {
            "turned" => Jpeg(Photo(120, 90, PixelFormat.Rgb24).WithOrientation(ExifOrientation.RightTop)),
            "cmyk" => JpegTestWriter.Merge(JpegTestWriter.SmoothPlanes(80, 60), progressive: false, extraSegments: JpegTestWriter.Adobe(0)),
            "adobe rgb" => JpegTestWriter.Merge(JpegTestWriter.SmoothPlanes(80, 60)[..3], progressive: false, extraSegments: JpegTestWriter.Adobe(0)),
            "tiny" => Jpeg(Photo(8, 8, PixelFormat.Rgb24)),
            "truncated" => photo[..(photo.Length / 2)],
            _ => photo[..^2],
        };
        string html = $"<img src='{Uri(jpeg)}' alt=fallback>";

        byte[] pdf = HtmlToPdfConverter.Convert(html, SmallPage());

        Assert.Equal(ConvertDecoded(html), pdf);
        bool broken = kind is "truncated" or "no end marker";
        Assert.Equal(broken ? "fallback" : string.Empty, AllText(OpenStrict(pdf).Pages[0]).Trim());
    }

    /// <summary>Viewers built on libjpeg (Poppler) show a blank image for a JPEG beyond 65500 pixels.</summary>
    [Theory]
    [InlineData(65_500, 16, true)]
    [InlineData(65_501, 16, false)]
    [InlineData(16, 65_500, true)]
    [InlineData(16, 65_501, false)]
    public void A_Jpeg_Too_Large_For_Libjpeg_Is_Embedded_As_Pixels(int width, int height, bool embedded)
    {
        string html = $"<img src='{Uri(Jpeg(Photo(width, height, PixelFormat.Gray8)))}' width=100 height=100 alt=fallback>";

        byte[] pdf = HtmlToPdfConverter.Convert(html, SmallPage());

        PdfImageXObject image = Assert.Single(OpenStrict(pdf).Pages[0].GetImageXObjects());
        Assert.Equal((width, height), (image.Width, image.Height));
        Assert.Equal(embedded ? "DCTDecode" : null, image.ImageCodecFilter);
        if (!embedded)
        {
            Assert.Equal(ConvertDecoded(html), pdf);
        }
    }

    [Fact]
    public void Encoding_Options_Still_Apply()
    {
        string html = $"<img src='{Uri(Jpeg(Photo(120, 90, PixelFormat.Rgb24)))}'>";
        Assert.Null(SingleImage(PdfImageEncodingOptions.Default).ImageCodecFilter);

        PdfImageXObject low = SingleImage(new PdfImageEncodingOptions { Compression = PdfImageCompression.Jpeg, JpegQuality = 5 });
        Assert.Equal("DCTDecode", low.ImageCodecFilter);
        Assert.True(low.Stream.RawData.Length < SingleImage(null).Stream.RawData.Length);

        PdfImageXObject SingleImage(PdfImageEncodingOptions? encoding) =>
            Assert.Single(Open(html, new HtmlToPdfOptions { ImageEncodingOptions = encoding }).Pages[0].GetImageXObjects());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Damaged_Jpegs_Look_As_When_They_Are_Decoded(bool progressive)
    {
        byte[] jpeg = Jpeg(Photo(64, 48, PixelFormat.Rgb24), progressive, restartInterval: progressive ? 0 : 4);
        var random = new Random(5);
        for (int i = 0; i < 120; i++)
        {
            byte[] damaged = i % 4 == 0 ? jpeg[..random.Next(4, jpeg.Length)] : (byte[])jpeg.Clone();
            for (int flips = i % 4; flips > 0; flips--)
            {
                damaged[random.Next(2, damaged.Length)] ^= (byte)(1 << random.Next(8));
            }

            string html = $"<img src='{Uri(damaged)}' alt=fallback>";
            Assert.Equal(Pixels(ConvertDecoded(html)), Pixels(HtmlToPdfConverter.Convert(html, SmallPage())));
        }
    }

    [Fact]
    public void A_Repeated_Jpeg_Is_Embedded_Once()
    {
        string uri = Uri(Jpeg(Photo(120, 90, PixelFormat.Rgb24)));
        string html = string.Concat(Enumerable.Repeat($"<p><img src='{uri}'></p>", 12));

        byte[] pdf = HtmlToPdfConverter.Convert(html, SmallPage());

        Assert.True(OpenStrict(pdf).Pages.Count > 1);
        Assert.Equal(1, Count(pdf, "/DCTDecode"));
    }

    [Fact]
    public void One_Image_Resolved_For_Several_Sources_Is_Embedded_Once()
    {
        RasterImage image = Photo(40, 30, PixelFormat.Rgb24);
        byte[] pdf = HtmlToPdfConverter.Convert("<img src=a><img src=b>", new HtmlToPdfOptions { ImageResolver = _ => image });
        Assert.Equal(1, Count(pdf, "/Subtype /Image"));
    }

    [Fact]
    public void An_Embedded_Jpeg_Is_Charged_Like_Its_Pixels()
    {
        const int PixelBytes = 128 * 96 * 3;
        string first = $"<img src='{Uri(Jpeg(Photo(128, 96, PixelFormat.Rgb24)))}' alt=fallback>";
        string second = $"<img src='{Uri(Jpeg(Photo(128, 96, PixelFormat.Rgb24), progressive: false, JpegChromaSubsampling.Yuv422))}' alt=fallback>";

        Assert.Equal(1, Images(first, new ImageDecodeLimits { MaxTotalPixelBytes = PixelBytes }));
        Assert.Equal(2, Images(first + second, new ImageDecodeLimits { MaxTotalPixelBytes = 2 * PixelBytes }));
        Assert.Throws<HtmlToPdfException>(() => Images(first, new ImageDecodeLimits { MaxTotalPixelBytes = PixelBytes - 1 }));
        Assert.Throws<HtmlToPdfException>(() => Images(first + second, new ImageDecodeLimits { MaxTotalPixelBytes = (2 * PixelBytes) - 1 }));

        // The limits of a single image: its alternative text.
        Assert.Equal(0, Images(first, new ImageDecodeLimits { MaxPixelBufferBytes = PixelBytes - 1 }));
        Assert.Equal(0, Images(first, new ImageDecodeLimits { MaxWidth = 127 }));
        Assert.Equal(0, Images(first, new ImageDecodeLimits { MaxInputBytes = 100 }));

        static int Images(string html, ImageDecodeLimits limits) =>
            Open(html, new HtmlToPdfOptions { ImageDecodeLimits = limits }).Pages[0].GetImageXObjects().Count;
    }

    [Fact]
    public void Checking_A_Jpeg_Observes_Cancellation()
    {
        using var source = new CancellationTokenSource();
        string uri = Uri(Jpeg(Photo(120, 90, PixelFormat.Rgb24)));
        var options = new HtmlToPdfOptions
        {
            ImageResolver = _ =>
            {
                source.Cancel(); // while the boxes are built, just before the JPEG is loaded
                return null;
            },
        };
        var loader = new HtmlImageLoader(options, new HtmlConversionBudget(options, source.Token));
        Assert.Null(loader.Load("cancel"));
        Assert.Throws<OperationCanceledException>(() => loader.Load(uri));
    }

    // ---- Helpers ----

    /// <summary>The conversion that decodes every image and compresses its pixels with the default settings.</summary>
    private static byte[] ConvertDecoded(string html) => ConvertDecoded(html, SmallPage());

    private static byte[] ConvertDecoded(string html, HtmlToPdfOptions? page)
    {
        HtmlToPdfOptions options = page ?? new HtmlToPdfOptions();
        options.ImageEncodingOptions = PdfImageEncodingOptions.Default;
        return HtmlToPdfConverter.Convert(html, options);
    }

    private static PdfDocument OpenStrict(byte[] pdf) => PdfDocument.Open(pdf, PdfOpenOptions.Strict);

    private static byte[] Pixels(byte[] pdf) => Render(OpenStrict(pdf).Pages[0]).ReadOnlyData.ToArray();

    private static string Uri(byte[] jpeg) => "data:image/jpeg;base64," + Convert.ToBase64String(jpeg);

    private static int Count(byte[] pdf, string text) => Encoding.Latin1.GetString(pdf).Split(text).Length - 1;

    private static byte[] Segment(byte marker, ReadOnlySpan<byte> payload) =>
        [0xFF, marker, (byte)((payload.Length + 2) >> 8), (byte)(payload.Length + 2), .. payload];

    private static byte[] Jpeg(
        RasterImage image, bool progressive = false, JpegChromaSubsampling subsampling = JpegChromaSubsampling.Yuv420, int restartInterval = 0)
    {
        using var stream = new MemoryStream();
        new JpegCodec(encoderOptions: new JpegEncoderOptions { Progressive = progressive, ChromaSubsampling = subsampling, RestartInterval = restartInterval })
            .Encode(Document.FromRaster(image), stream, new EncodeOptions { Quality = 85 });
        return stream.ToArray();
    }

    private static RasterImage Photo(int width, int height, PixelFormat format)
    {
        var image = new RasterImage(width, height, format);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                double wave = 60 * Math.Sin(x / 9.0) * Math.Cos(y / 7.0);
                image.SetPixel(x, y, new RgbaColor((byte)(128 + wave), (byte)(110 - wave), (byte)(x * 255 / width)));
            }
        }

        return image;
    }
}
