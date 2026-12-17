using System.IO.Compression;
using System.Text;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Imaging.Color;
using DocuNet.Imaging.Jpeg;
using DocuNet.Imaging.Png;
using DocuNet.Imaging.Tests;
using DocuNet.Imaging.Tiff;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// <c>/ICCBased</c> support: embedding profiles with <see cref="PdfDocumentBuilder"/> (deduplicated), extracting them
/// with <see cref="PdfImageExtractor"/>, color-managed rendering, and ICC preservation across every codec.
/// </summary>
public sealed class PdfIccTests
{
    private static readonly byte[] GrayLevels = [0, 32, 64, 96, 128, 160, 192, 255];

    // ---- PdfDocumentBuilder -----------------------------------------------------------------------------------------

    public static TheoryData<PixelFormat> BuilderFormats() => [PixelFormat.Rgb24, PixelFormat.Rgba32, PixelFormat.Gray8, PixelFormat.Mono1];

    [Theory]
    [MemberData(nameof(BuilderFormats))]
    public void Builder_Writes_IccBased_Color_Space_And_Extractor_Reads_It_Back(PixelFormat format)
    {
        bool gray = format is PixelFormat.Gray8 or PixelFormat.Mono1;
        byte[] profile = gray ? IccTestProfiles.GrayGamma(2.8) : IccTestProfiles.DisplayP3();
        RasterImage source = Pattern(13, 9, format).WithIccProfile(profile);

        PdfDocument document = PdfDocument.Open(new PdfDocumentBuilder().AddImagePage(source).ToArray());
        PdfImageXObject image = SingleImage(document);

        PdfArray colorSpace = Assert.IsType<PdfArray>(image.ColorSpace);
        Assert.True(colorSpace.TryGetName(0, out PdfName family, document));
        Assert.Equal("ICCBased", family.Value);
        Assert.True(colorSpace.TryGetStream(1, out PdfStream stream, document));
        Assert.True(stream.Dictionary.TryGetInt("N", out int n, document));
        Assert.Equal(gray ? 1 : 3, n);
        Assert.Equal(gray ? "DeviceGray" : "DeviceRGB", Assert.IsType<PdfName>(stream.Dictionary.Get("Alternate", document)).Value);
        Assert.Equal(profile, document.DecodeStream(stream));

        RasterImage extracted = image.ToRasterImage();
        AssertPixelsEqual(source, extracted);
        Assert.Equal(profile, extracted.IccProfile.ToArray());
    }

    [Fact]
    public void Builder_Embeds_Each_Distinct_Profile_Once()
    {
        byte[] p3 = IccTestProfiles.DisplayP3();
        var builder = new PdfDocumentBuilder();
        for (int i = 0; i < 4; i++)
        {
            builder.AddImagePage(Pattern(8 + i, 8, PixelFormat.Rgb24).WithIccProfile(p3));
        }

        builder.AddImagePage(Pattern(8, 8, PixelFormat.Gray8).WithIccProfile(IccTestProfiles.GrayGamma(2.2)));
        builder.AddImagePage(Pattern(8, 8, PixelFormat.Rgb24)); // no profile: DeviceRGB
        byte[] pdf = builder.ToArray();

        Assert.Equal(5, CountOccurrences(pdf, "/ICCBased"u8.ToArray())); // five images reference...
        Assert.Equal(2, DistinctIccReferences(pdf)); // ...two profile streams
        Assert.Equal(2, CountOccurrences(pdf, "/Alternate"u8.ToArray()));

        PdfDocument document = PdfDocument.Open(pdf);
        for (int page = 0; page < 4; page++)
        {
            Assert.Equal(p3, Assert.Single(PdfImageExtractor.ExtractImages(document.Pages[page])).IccProfile.ToArray());
        }

        Assert.False(Assert.Single(PdfImageExtractor.ExtractImages(document.Pages[5])).HasIccProfile);
    }

    [Fact]
    public void Builder_Writes_Device_Space_For_A_Mismatched_Profile()
    {
        RasterImage gray = Pattern(6, 6, PixelFormat.Gray8).WithIccProfile(IccTestProfiles.Srgb());
        PdfDocument document = PdfDocument.Open(new PdfDocumentBuilder().AddImagePage(gray).ToArray());
        Assert.Equal("DeviceGray", Assert.IsType<PdfName>(SingleImage(document).ColorSpace).Value);
        Assert.False(SingleImage(document).ToRasterImage().HasIccProfile);
    }

    [Fact]
    public void Builder_Jpeg_Pages_Use_IccBased_Without_Duplicating_The_Profile_In_App2()
    {
        byte[] profile = IccTestProfiles.DisplayP3();
        RasterImage source = Smooth(32, 24).WithIccProfile(profile);
        byte[] pdf = new PdfDocumentBuilder()
            .AddImagePage(source, new PdfImageEncodingOptions { Compression = PdfImageCompression.Jpeg })
            .ToArray();

        Assert.Equal(0, CountOccurrences(pdf, "ICC_PROFILE"u8.ToArray()));
        RasterImage extracted = SingleImage(PdfDocument.Open(pdf)).ToRasterImage();
        Assert.Equal(profile, extracted.IccProfile.ToArray());
    }

    // ---- PdfImageExtractor ------------------------------------------------------------------------------------------

    [Fact]
    public void Extractor_Attaches_The_Profile_Of_An_Indexed_IccBased_Image()
    {
        byte[] profile = IccTestProfiles.DisplayP3();
        byte[] palette = [255, 0, 0, 0, 0, 255];
        PdfDocument document = ImagePdf(writer =>
        {
            PdfIndirectReference icc = writer.WriteObject(new PdfStream(D(("N", I(3))), profile));
            PdfArray colorSpace = A(N("Indexed"), A(N("ICCBased"), icc), I(1), new PdfString(palette));
            return writer.WriteObject(new PdfStream(D([.. ImageHeader(2, 1, colorSpace, 8)]), new byte[] { 0, 1 }));
        });

        RasterImage image = SingleImage(document).ToRasterImage();
        Assert.Equal(PixelFormat.Rgb24, image.Format);
        Assert.Equal(profile, image.IccProfile.ToArray());
    }

    [Fact]
    public void Extractor_Ignores_Oversized_Corrupt_And_Mismatched_Profiles()
    {
        byte[] profile = IccTestProfiles.Srgb();
        byte[] pixels = [10, 20, 30, 40, 50, 60];

        // Over MaxIccProfileBytes.
        RasterImage oversized = SingleImage(IccImagePdf(profile, n: 3, pixels)).ToRasterImage(new ImageDecodeLimits { MaxIccProfileBytes = 100 });
        Assert.False(oversized.HasIccProfile);
        Assert.Equal(pixels, oversized.ReadOnlyData.ToArray());

        // Corrupt Flate data in the profile stream.
        PdfDocument corrupt = ImagePdf(writer =>
        {
            PdfIndirectReference icc = writer.WriteObject(new PdfStream(D(("N", I(3)), ("Filter", N("FlateDecode"))), new byte[] { 1, 2, 3, 4, 5, 6, 7 }));
            return writer.WriteObject(new PdfStream(D([.. ImageHeader(2, 1, A(N("ICCBased"), icc), 8)]), pixels));
        });
        Assert.False(SingleImage(corrupt).ToRasterImage().HasIccProfile);

        // A gray profile declared for an RGB image.
        Assert.False(SingleImage(IccImagePdf(IccTestProfiles.GrayGamma(2.2), n: 3, pixels)).ToRasterImage().HasIccProfile);

        // A CMYK profile: the image converts to RGB and the profile does not apply.
        RasterImage cmyk = SingleImage(IccImagePdf(IccTestProfiles.Cmyk(), n: 4, [0, 0, 0, 0, 255, 255, 255, 255])).ToRasterImage();
        Assert.False(cmyk.HasIccProfile);
    }

    // ---- Rendering --------------------------------------------------------------------------------------------------

    [Fact]
    public void Renderer_Converts_A_Composited_IccBased_Image_To_Srgb()
    {
        var color = new RgbaColor(200, 60, 60);
        byte[] pixels = [.. Enumerable.Repeat<byte[]>([color.R, color.G, color.B], 16).SelectMany(p => p)];
        const string HalfPage = "q 50 0 0 50 25 25 cm /Im0 Do Q";

        RasterImage managed = RenderTestHelpers.Render(IccImagePdfBytes(IccTestProfiles.DisplayP3(), 3, pixels, 4, 4, HalfPage));
        RasterImage device = RenderTestHelpers.Render(ImagePdfBytes(
            writer => writer.WriteObject(new PdfStream(D([.. ImageHeader(4, 4, N("DeviceRGB"), 8)]), pixels)), HalfPage));

        RgbaColor expected = ConvertPixel(IccTestProfiles.DisplayP3(), color);
        AssertColorNear(expected, RenderTestHelpers.At(managed, 50, 50), 1);
        AssertColorNear(color, RenderTestHelpers.At(device, 50, 50), 1);
        Assert.True(Math.Abs(expected.R - color.R) + Math.Abs(expected.G - color.G) >= 15, $"{expected} vs {color}");
        Assert.False(managed.HasIccProfile);
        RenderTestHelpers.AssertWhite(RenderTestHelpers.At(managed, 5, 5));
    }

    [Fact]
    public void Renderer_Keeps_Native_Full_Page_Pixels_And_Attaches_The_Profile()
    {
        byte[] profile = IccTestProfiles.DisplayP3();
        RasterImage source = Pattern(20, 10, PixelFormat.Rgb24).WithIccProfile(profile);
        RasterImage rendered = PdfDocument.Open(new PdfDocumentBuilder().AddImagePage(source).ToArray()).Pages[0].Render();

        AssertPixelsEqual(source, rendered);
        Assert.Equal(profile, rendered.IccProfile.ToArray());
        Assert.True(IccColorConverter.TryConvertToSrgb(rendered, out _));

        // /Rotate keeps the profile too.
        byte[] rotated = RenderTestHelpers.PagePdf(
            "q 100 0 0 100 0 0 cm /Im0 Do Q",
            writer =>
            {
                PdfIndirectReference icc = writer.WriteObject(new PdfStream(D(("N", I(3))), profile));
                PdfIndirectReference image = writer.WriteObject(
                    new PdfStream(D([.. ImageHeader(2, 1, A(N("ICCBased"), icc), 8)]), new byte[] { 1, 2, 3, 4, 5, 6 }));
                return [("XObject", D(("Im0", image)))];
            },
            pageEntries: ("Rotate", I(90)));
        RasterImage rotatedPage = PdfDocument.Open(rotated).Pages[0].Render();
        Assert.Equal((1, 2), (rotatedPage.Width, rotatedPage.Height));
        Assert.Equal(profile, rotatedPage.IccProfile.ToArray());
    }

    [Fact]
    public void Renderer_Color_Manages_IccBased_Fill_Colors()
    {
        RgbaColor expected = ConvertPixel(IccTestProfiles.DisplayP3(), new RgbaColor(200, 60, 60));
        RasterImage page = RenderFill(IccTestProfiles.DisplayP3(), n: 3, "0.78431373 0.23529412 0.23529412");
        AssertColorNear(expected, RenderTestHelpers.At(page, 50, 50), 1);

        // Gray TRC: gamma 2.8 at 50% gray.
        byte gray = IccTestProfiles.ReferenceGray(x => Math.Pow(x, 2.8), 128);
        RasterImage grayPage = RenderFill(IccTestProfiles.GrayGamma(2.8), n: 1, "0.50196078");
        AssertColorNear(new RgbaColor(gray, gray, gray), RenderTestHelpers.At(grayPage, 50, 50), 1);
    }

    [Theory]
    [InlineData("clut")]
    [InlineData("garbage")]
    [InlineData("mismatched")]
    public void Renderer_Falls_Back_To_The_Device_Space_For_Unsupported_Profiles(string kind)
    {
        byte[] profile = kind switch
        {
            "clut" => IccTestProfiles.ClutOnlyRgb(),
            "garbage" => Encoding.ASCII.GetBytes("this is not an ICC profile at all, just some text bytes"),
            _ => IccTestProfiles.GrayGamma(2.2), // a gray profile on a 3-component space
        };

        RasterImage page = RenderFill(profile, n: 3, "0.78431373 0.23529412 0.23529412");
        AssertColorNear(new RgbaColor(200, 60, 60), RenderTestHelpers.At(page, 50, 50), 1);

        byte[] pixels = [200, 60, 60, 200, 60, 60, 200, 60, 60, 200, 60, 60];
        RasterImage image = RenderTestHelpers.Render(IccImagePdfBytes(profile, 3, pixels, 2, 2, "q 50 0 0 50 25 25 cm /Im0 Do Q"));
        AssertColorNear(new RgbaColor(200, 60, 60), RenderTestHelpers.At(image, 50, 50), 1);
    }

    // ---- Cross-format round trip ------------------------------------------------------------------------------------

    [Theory]
    [InlineData(PixelFormat.Rgb24)]
    [InlineData(PixelFormat.Gray8)]
    public void Profile_Survives_Png_Jpeg_Tiff_Pdf_Png(PixelFormat format)
    {
        byte[] profile = format == PixelFormat.Gray8
            ? IccTestProfiles.GrayGamma(2.8)
            : IccTestProfiles.RgbMatrixTrc(IccTestProfiles.P3ToXyzD65, IccTestProfiles.Para(3, IccTestProfiles.SrgbParameters), paddingBytes: 100_000);
        RasterImage source = (format == PixelFormat.Gray8 ? Smooth(24, 16).ConvertTo(PixelFormat.Gray8) : Smooth(24, 16)).WithIccProfile(profile);

        IFormatCodec[] chain = [new PngCodec(), new JpegCodec(), new TiffCodec(), new PdfCodec(), new PngCodec()];
        Document document = Document.FromRaster(source);
        foreach (IFormatCodec codec in chain)
        {
            using var buffer = new MemoryStream();
            codec.Encode(document, buffer);
            document.Dispose();

            // Lazily decoded formats (TIFF) read a seekable input in place, so the decoded document gets its own copy.
            document = codec.Decode(new MemoryStream(buffer.ToArray(), writable: false));
            RasterImage page = document.Pages[0].RenderToRaster(72);
            Assert.True(page.HasIccProfile, $"{codec.Format} lost the profile");
            Assert.Equal(profile, page.IccProfile.ToArray());
        }

        document.Dispose();
    }

    // ---- Cumulative budget and sharing ------------------------------------------------------------------------------

    [Fact]
    public void Extraction_Shares_A_Profile_Stream_And_Charges_It_Once()
    {
        byte[] profile = IccTestProfiles.DisplayP3();
        byte[] pdf = TwoImagePdf(writer =>
        {
            PdfIndirectReference icc = IccStream(writer, profile, 3);
            return (icc, icc);
        });

        var limits = new ImageDecodeLimits { MaxTotalIccProfileBytes = profile.Length };
        IReadOnlyList<RasterImage> images = PdfDocument.Open(pdf).Pages[0].ExtractImages(limits);
        Assert.Equal(2, images.Count);
        Assert.All(images, image => Assert.Equal(profile, image.IccProfile.ToArray()));
    }

    [Fact]
    public void Extraction_Bounds_The_Total_Of_Distinct_Profiles()
    {
        byte[] first = IccTestProfiles.DisplayP3();
        byte[] second = IccTestProfiles.Srgb();
        byte[] pdf = TwoImagePdf(writer => (IccStream(writer, first, 3), IccStream(writer, second, 3)));

        var limits = new ImageDecodeLimits { MaxTotalIccProfileBytes = Math.Max(first.Length, second.Length) };
        IReadOnlyList<RasterImage> images = PdfDocument.Open(pdf).Pages[0].ExtractImages(limits);
        Assert.Equal(1, images.Count(image => image.HasIccProfile));

        Assert.All(PdfDocument.Open(pdf).Pages[0].ExtractImages(), image => Assert.True(image.HasIccProfile));
    }

    [Fact]
    public void Rendering_Falls_Back_To_The_Device_Space_When_The_Icc_Budget_Is_Spent()
    {
        byte[] pdf = RenderTestHelpers.PagePdf(
            "/CS0 cs 0.50196078 sc 0 0 100 100 re f",
            writer => [("ColorSpace", D(("CS0", A(N("ICCBased"), IccStream(writer, IccTestProfiles.GrayGamma(2.8), 1)))))]);

        byte managed = IccTestProfiles.ReferenceGray(x => Math.Pow(x, 2.8), 128);
        AssertColorNear(new RgbaColor(managed, managed, managed), RenderTestHelpers.At(RenderTestHelpers.Render(pdf), 50, 50), 1);

        RasterImage limited = RenderTestHelpers.Render(pdf, limits: new ImageDecodeLimits { MaxTotalIccProfileBytes = 64 });
        AssertColorNear(new RgbaColor(128, 128, 128), RenderTestHelpers.At(limited, 50, 50), 1);
    }

    // ---- Gray + /SMask and CMYK sources -----------------------------------------------------------------------------

    [Fact]
    public void Gray_Image_With_Soft_Mask_Applies_A_Gray_Profile_And_Attaches_None()
    {
        RasterImage image = SingleImage(GraySoftMaskPdf(IccTestProfiles.GrayGamma(2.8), GrayLevels, alpha: 200, matte: false)).ToRasterImage();

        Assert.Equal(PixelFormat.Rgba32, image.Format);
        Assert.False(image.HasIccProfile);
        for (int x = 0; x < GrayLevels.Length; x++)
        {
            byte expected = IccTestProfiles.ReferenceGray(v => Math.Pow(v, 2.8), GrayLevels[x]);
            AssertColorNear(new RgbaColor(expected, expected, expected, 200), image.GetPixel(x, 0), 1);
        }
    }

    [Fact]
    public void Gray_Image_With_Matte_Is_Unmatted_In_Source_Space_Before_The_Gray_Profile()
    {
        const int Alpha = 128;
        byte[] stored = [.. GrayLevels.Select(g => (byte)Math.Round(g * Alpha / 255.0))]; // pre-blended with matte 0
        RasterImage image = SingleImage(GraySoftMaskPdf(IccTestProfiles.GrayGamma(2.8), stored, Alpha, matte: true)).ToRasterImage();

        Assert.False(image.HasIccProfile);
        for (int x = 0; x < stored.Length; x++)
        {
            int straight = Math.Clamp(((stored[x] * 255) + ((Alpha / 2) * Math.Sign(stored[x]))) / Alpha, 0, 255);
            byte expected = IccTestProfiles.ReferenceGray(v => Math.Pow(v, 2.8), (byte)straight);
            AssertColorNear(new RgbaColor(expected, expected, expected, Alpha), image.GetPixel(x, 0), 1);
        }
    }

    [Fact]
    public void Gray_Image_With_Soft_Mask_Rejects_An_Rgb_Profile()
    {
        RasterImage image = SingleImage(GraySoftMaskPdf(IccTestProfiles.Srgb(), GrayLevels, alpha: 200, matte: false)).ToRasterImage();
        Assert.False(image.HasIccProfile);
        for (int x = 0; x < GrayLevels.Length; x++)
        {
            Assert.Equal(new RgbaColor(GrayLevels[x], GrayLevels[x], GrayLevels[x], 200), image.GetPixel(x, 0));
        }
    }

    [Fact]
    public void Cmyk_Image_Never_Carries_An_Rgb_Profile()
    {
        PdfDocument document = ImagePdf(writer =>
        {
            PdfIndirectReference icc = IccStream(writer, IccTestProfiles.Srgb(), 4);
            return writer.WriteObject(new PdfStream(D([.. ImageHeader(2, 1, A(N("ICCBased"), icc), 8)]), new byte[] { 0, 0, 0, 0, 0, 255, 255, 0 }));
        });

        RasterImage image = SingleImage(document).ToRasterImage();
        Assert.Equal(PixelFormat.Rgb24, image.Format);
        Assert.False(image.HasIccProfile);
        Assert.Equal(new RgbaColor(255, 255, 255), image.GetPixel(0, 0));
    }

    // ---- /Alternate fallback ----------------------------------------------------------------------------------------

    [Theory]
    [InlineData("corrupt")]
    [InlineData("truncated")]
    [InlineData("mismatched")]
    [InlineData("oversized")]
    public void Extraction_Uses_The_Alternate_When_The_Profile_Is_Unusable(string kind)
    {
        byte[] alternateProfile = IccTestProfiles.DisplayP3();
        byte[] pixels = [10, 20, 30, 40, 50, 60];
        PdfDocument document = ImagePdf(writer =>
        {
            PdfIndirectReference alternate = IccStream(writer, alternateProfile, 3);
            PdfStream broken = kind switch
            {
                "corrupt" => new PdfStream(D(("N", I(3)), ("Filter", N("FlateDecode")), ("Alternate", A(N("ICCBased"), alternate))), new byte[] { 1, 2, 3, 4, 5, 6, 7 }),
                "truncated" => new PdfStream(D(("N", I(3)), ("Filter", N("FlateDecode")), ("Alternate", A(N("ICCBased"), alternate))), Zlib(IccTestProfiles.Srgb())[..^4]),
                "mismatched" => new PdfStream(D(("N", I(3)), ("Alternate", A(N("ICCBased"), alternate))), IccTestProfiles.GrayGamma(2.2)),
                _ => new PdfStream(D(("N", I(3)), ("Alternate", A(N("ICCBased"), alternate))), IccTestProfiles.RgbMatrixTrc(IccTestProfiles.SrgbToXyzD65, IccTestProfiles.CurvGamma(2.2), paddingBytes: 4096)),
            };

            PdfIndirectReference icc = writer.WriteObject(broken);
            return writer.WriteObject(new PdfStream(D([.. ImageHeader(2, 1, A(N("ICCBased"), icc), 8)]), pixels));
        });

        var limits = new ImageDecodeLimits { MaxIccProfileBytes = alternateProfile.Length };
        RasterImage image = SingleImage(document).ToRasterImage(limits);
        Assert.Equal(pixels, image.ReadOnlyData.ToArray());
        Assert.Equal(alternateProfile, image.IccProfile.ToArray());
    }

    [Fact]
    public void Extraction_Ignores_An_Alternate_With_The_Wrong_Component_Count()
    {
        byte[] pixels = [10, 20, 30, 40, 50, 60];
        PdfDocument document = ImagePdf(writer =>
        {
            PdfIndirectReference icc = writer.WriteObject(new PdfStream(D(("N", I(3)), ("Alternate", N("DeviceGray"))), new byte[] { 1, 2, 3 }));
            return writer.WriteObject(new PdfStream(D([.. ImageHeader(2, 1, A(N("ICCBased"), icc), 8)]), pixels));
        });

        RasterImage image = SingleImage(document).ToRasterImage();
        Assert.Equal(PixelFormat.Rgb24, image.Format);
        Assert.Equal(pixels, image.ReadOnlyData.ToArray());
        Assert.False(image.HasIccProfile);
    }

    [Fact]
    public void Rendering_Uses_The_Alternate_For_An_Unsupported_Profile()
    {
        // A lookup-table-only profile cannot be converted: the /Lab alternate (3 components, like /N) is used, so
        // L* 50 paints a mid gray instead of the device RGB (50, 0, 0) clamped to red.
        RgbaColor color = RenderTestHelpers.At(
            RenderTestHelpers.RenderContent(
                "/CS0 cs 50 0 0 sc 0 0 100 100 re f",
                writer =>
                {
                    PdfDictionary lab = D(("WhitePoint", A(new PdfReal(0.9505), I(1), new PdfReal(1.089))));
                    PdfIndirectReference icc = writer.WriteObject(new PdfStream(
                        D(("N", I(3)), ("Alternate", A(N("Lab"), lab))), IccTestProfiles.ClutOnlyRgb()));
                    return [("ColorSpace", D(("CS0", A(N("ICCBased"), icc))))];
                }),
            50,
            50);

        Assert.InRange(color.R, 100, 140);
        Assert.InRange(Math.Abs(color.R - color.G), 0, 6);
        Assert.InRange(Math.Abs(color.R - color.B), 0, 6);
    }

    [Fact]
    public void Rendering_Rejects_A_Truncated_Profile_Stream()
    {
        // Strict decoding: the Flate stream without its Adler-32 trailer is not accepted as a profile.
        byte[] pdf = RenderTestHelpers.PagePdf(
            "/CS0 cs 0.50196078 sc 0 0 100 100 re f",
            writer =>
            {
                PdfIndirectReference icc = writer.WriteObject(new PdfStream(
                    D(("N", I(1)), ("Filter", N("FlateDecode"))), Zlib(IccTestProfiles.GrayGamma(2.8))[..^4]));
                return [("ColorSpace", D(("CS0", A(N("ICCBased"), icc))))];
            });

        AssertColorNear(new RgbaColor(128, 128, 128), RenderTestHelpers.At(RenderTestHelpers.Render(pdf), 50, 50), 1);
    }

    // ---- JPEG profiles ----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(PixelFormat.Rgb24)]
    [InlineData(PixelFormat.Gray8)]
    public void AddJpegPage_Declares_The_Embedded_Profile_As_IccBased(PixelFormat format)
    {
        byte[] profile = format == PixelFormat.Gray8 ? IccTestProfiles.GrayGamma(2.2) : IccTestProfiles.DisplayP3();
        byte[] jpeg = JpegWithProfile(format, profile);
        Assert.True(jpeg.AsSpan().IndexOf("ICC_PROFILE\0"u8) > 0, "the JPEG carries APP2 ICC chunks");

        byte[] pdf = new PdfDocumentBuilder().AddJpegPage(jpeg).AddJpegPage(jpeg).ToArray();
        Assert.True(pdf.AsSpan().IndexOf(jpeg) >= 0, "the JPEG must be embedded byte for byte");

        PdfDocument document = PdfDocument.Open(pdf);
        var profileStreams = new HashSet<string>(StringComparer.Ordinal);
        foreach (PdfPage page in document.Pages)
        {
            PdfImageXObject image = Assert.Single(page.GetImageXObjects());
            PdfArray colorSpace = Assert.IsType<PdfArray>(image.ColorSpace);
            Assert.Equal("ICCBased", Assert.IsType<PdfName>(colorSpace[0]).Value);
            PdfStream stream = Assert.IsType<PdfStream>(document.Resolve(colorSpace[1]));
            Assert.True(stream.Dictionary.TryGetInt("N", out int n));
            Assert.Equal(format == PixelFormat.Gray8 ? 1 : 3, n);
            profileStreams.Add(colorSpace[1].ToString()!);

            RasterImage extracted = image.ToRasterImage();
            Assert.Equal(profile, extracted.IccProfile.ToArray());
        }

        Assert.Single(profileStreams); // deduplicated
    }

    [Fact]
    public void AddJpegPage_Without_A_Profile_Keeps_The_Device_Space()
    {
        byte[] jpeg = TestEncode(new JpegCodec(), Pattern(16, 8, PixelFormat.Rgb24));
        PdfImageXObject image = SingleImage(PdfDocument.Open(new PdfDocumentBuilder().AddJpegPage(jpeg).ToArray()));
        Assert.Equal("DeviceRGB", Assert.IsType<PdfName>(image.ColorSpace).Value);
        Assert.False(image.ToRasterImage().HasIccProfile);
    }

    [Fact]
    public void DctDecode_Device_Image_Keeps_The_Jpeg_Profile_But_IccBased_Wins()
    {
        byte[] jpegProfile = IccTestProfiles.DisplayP3();
        byte[] jpeg = JpegWithProfile(PixelFormat.Rgb24, jpegProfile);

        RasterImage device = Extract([.. ImageHeader(16, 8, N("DeviceRGB"), 8), ("Filter", N("DCTDecode"))], jpeg);
        Assert.Equal(jpegProfile, device.IccProfile.ToArray());

        byte[] pdfProfile = IccTestProfiles.Srgb();
        PdfDocument document = ImagePdf(writer =>
        {
            PdfIndirectReference icc = IccStream(writer, pdfProfile, 3);
            return writer.WriteObject(new PdfStream(D([.. ImageHeader(16, 8, A(N("ICCBased"), icc), 8), ("Filter", N("DCTDecode"))]), jpeg));
        });
        Assert.Equal(pdfProfile, SingleImage(document).ToRasterImage().IccProfile.ToArray());
    }

    // ---- Helpers ----------------------------------------------------------------------------------------------------

    private static RasterImage Smooth(int width, int height)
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

    private static RgbaColor ConvertPixel(byte[] profile, RgbaColor color)
    {
        var image = new RasterImage(1, 1, PixelFormat.Rgb24);
        image.SetPixel(0, 0, color);
        return IccColorConverter.ConvertToSrgb(image.WithIccProfile(profile)).GetPixel(0, 0);
    }

    private static PdfDocument IccImagePdf(byte[] profile, int n, byte[] pixels) =>
        PdfDocument.Open(IccImagePdfBytes(profile, n, pixels, pixels.Length / n, 1, "q 100 0 0 100 0 0 cm /Im0 Do Q"));

    private static byte[] IccImagePdfBytes(byte[] profile, int n, byte[] pixels, int width, int height, string content) =>
        ImagePdfBytes(
            writer =>
            {
                PdfIndirectReference icc = writer.WriteObject(new PdfStream(D(("N", I(n))), profile));
                return writer.WriteObject(new PdfStream(D([.. ImageHeader(width, height, A(N("ICCBased"), icc), 8)]), pixels));
            },
            content);

    /// <summary>Renders a page filled with <paramref name="components"/> in an <c>/ICCBased</c> space.</summary>
    private static RasterImage RenderFill(byte[] profile, int n, string components) =>
        RenderTestHelpers.RenderContent(
            $"/CS0 cs {components} sc 0 0 100 100 re f",
            writer =>
            {
                PdfIndirectReference icc = writer.WriteObject(new PdfStream(D(("N", I(n))), profile));
                return [("ColorSpace", D(("CS0", A(N("ICCBased"), icc))))];
            });

    private static int DistinctIccReferences(byte[] pdf)
    {
        PdfDocument document = PdfDocument.Open(pdf);
        var references = new HashSet<string>(StringComparer.Ordinal);
        foreach (PdfPage page in document.Pages)
        {
            foreach (PdfImageXObject image in page.GetImageXObjects())
            {
                if (image.Stream.Dictionary.Get("ColorSpace") is PdfArray { Count: 2 } array && array[1] is PdfIndirectReference reference)
                {
                    references.Add(reference.ToString());
                }
            }
        }

        return references.Count;
    }

    private static int CountOccurrences(byte[] haystack, byte[] needle)
    {
        int count = 0;
        ReadOnlySpan<byte> rest = haystack;
        int index;
        while ((index = rest.IndexOf(needle)) >= 0)
        {
            count++;
            rest = rest[(index + needle.Length)..];
        }

        return count;
    }

    private static byte[] JpegWithProfile(PixelFormat format, byte[] profile)
    {
        RasterImage source = Pattern(16, 8, PixelFormat.Rgb24);
        if (format == PixelFormat.Gray8)
        {
            source = source.ConvertTo(PixelFormat.Gray8);
        }

        return TestEncode(new JpegCodec(), source.WithIccProfile(profile));
    }

    private static byte[] TestEncode(JpegCodec codec, RasterImage image) => Encode(codec, Document.FromRaster(image));

    private static PdfIndirectReference IccStream(PdfWriter writer, byte[] profile, int n) =>
        writer.WriteObject(new PdfStream(D(("N", I(n))), profile));

    /// <summary>A 8×1 gray <c>/ICCBased</c> image (profile declared /N 1) with a constant soft mask, optionally with <c>/Matte [0]</c>.</summary>
    private static PdfDocument GraySoftMaskPdf(byte[] profile, byte[] samples, int alpha, bool matte) =>
        ImagePdf(writer =>
        {
            List<(string, PdfObject)> maskEntries = ImageHeader(samples.Length, 1, N("DeviceGray"), 8);
            if (matte)
            {
                maskEntries.Add(("Matte", A(I(0))));
            }

            PdfIndirectReference mask = writer.WriteObject(new PdfStream(D([.. maskEntries]), Enumerable.Repeat((byte)alpha, samples.Length).ToArray()));
            PdfIndirectReference icc = IccStream(writer, profile, 1);
            return writer.WriteObject(new PdfStream(D([.. ImageHeader(samples.Length, 1, A(N("ICCBased"), icc), 8), ("SMask", mask)]), samples));
        });

    /// <summary>A page drawing two 2×1 RGB images, each in an <c>/ICCBased</c> space with the given profile stream.</summary>
    private static byte[] TwoImagePdf(Func<PdfWriter, (PdfIndirectReference First, PdfIndirectReference Second)> profiles)
    {
        using var output = new MemoryStream();
        var writer = new PdfWriter(output);
        PdfIndirectReference catalog = writer.Allocate();
        PdfIndirectReference pages = writer.Allocate();
        (PdfIndirectReference first, PdfIndirectReference second) = profiles(writer);
        byte[] pixels = [10, 20, 30, 40, 50, 60];
        PdfIndirectReference im0 = writer.WriteObject(new PdfStream(D([.. ImageHeader(2, 1, A(N("ICCBased"), first), 8)]), pixels));
        PdfIndirectReference im1 = writer.WriteObject(new PdfStream(D([.. ImageHeader(2, 1, A(N("ICCBased"), second), 8)]), pixels));
        PdfIndirectReference contents = writer.WriteObject(new PdfStream(
            PdfDictionary.Empty, TestHelpers.Latin1("q 50 0 0 50 0 0 cm /Im0 Do Q q 50 0 0 50 50 50 cm /Im1 Do Q")));
        PdfIndirectReference page = writer.WriteObject(D(
            ("Type", N("Page")),
            ("Parent", pages),
            ("MediaBox", A(I(0), I(0), I(100), I(100))),
            ("Resources", D(("XObject", D(("Im0", im0), ("Im1", im1))))),
            ("Contents", contents)));
        writer.WriteObject(pages, D(("Type", N("Pages")), ("Kids", A(page)), ("Count", I(1))));
        writer.WriteObject(catalog, D(("Type", N("Catalog")), ("Pages", pages)));
        writer.Finish(catalog);
        return output.ToArray();
    }

    private static byte[] Zlib(byte[] data)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(data);
        }

        return output.ToArray();
    }
}
