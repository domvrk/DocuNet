using System.IO.Compression;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Imaging.Jpeg;
using DocuNet.Imaging.Tests;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// Regressions for <c>/ICCBased</c> handling: cumulative ICC budgets and sharing during extraction and rendering,
/// gray + <c>/SMask</c> (and <c>/Matte</c>) images, CMYK sources, the <c>/Alternate</c> fallback, strict profile stream
/// decoding, and <see cref="PdfDocumentBuilder.AddJpegPage"/> / <c>/DCTDecode</c> JPEG profiles.
/// </summary>
public sealed class PdfIccRegressionTests
{
    private static readonly byte[] GrayLevels = [0, 32, 64, 96, 128, 160, 192, 255];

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
