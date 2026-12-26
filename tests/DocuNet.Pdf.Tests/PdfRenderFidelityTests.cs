using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Imaging.Jpeg;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;
using DocuNet.Pdf.Rendering;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;
using static DocuNet.Pdf.Tests.RenderTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary><c>/UserUnit</c>, annotation appearances, image masks, warnings for unsupported features, and minified images.</summary>
public class PdfRenderFidelityTests
{
    // ---------------------------------------------------------------- /UserUnit

    [Fact]
    public void UserUnit_Scales_The_Rendered_Page()
    {
        byte[] pdf = PagePdf("1 0 0 rg 0 0 50 50 re f", pageEntries: ("UserUnit", new PdfReal(2.5)));
        PdfPage page = PdfDocument.Open(pdf).Pages[0];
        RasterImage image = page.Render(72);

        Assert.Equal(2.5, page.UserUnit);
        Assert.Equal((250, 250), (image.Width, image.Height));
        Assert.True(IsRed(image.GetPixel(124, 126)));
        AssertWhite(image.GetPixel(126, 126));
        AssertWhite(image.GetPixel(124, 123));
    }

    [Fact]
    public void UserUnit_Applies_To_Decoded_And_Identified_Page_Sizes()
    {
        byte[] pdf = PagePdf(string.Empty, pageEntries: ("UserUnit", I(3)));
        using Document document = Decode(new PdfCodec(), pdf);
        Assert.Equal((300.0, 300.0), (document.Pages[0].WidthPoints, document.Pages[0].HeightPoints));
        Assert.Equal(300, document.Pages[0].RenderToRaster(72).Width);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-2")]
    [InlineData("(two)")]
    public void Invalid_UserUnit_Is_Ignored(string value)
    {
        PdfPage page = PdfDocument.Open(PagePdf(string.Empty, pageEntries: ("UserUnit", TestHelpers.Parse(value)))).Pages[0];
        Assert.Equal(1, page.UserUnit);
        Assert.Equal(100, page.Render(72).Width);
    }

    [Fact]
    public void A_Huge_UserUnit_Hits_The_Size_Limit() =>
        Assert.Throws<ImageCodecException>(() => Render(PagePdf(string.Empty, pageEntries: ("UserUnit", I(1_000_000)))));

    [Theory]
    [InlineData(0.095, false)]
    [InlineData(0.1, true)]
    public void UserUnit_Scales_The_Tolerance_Of_The_Full_Page_Image_Test(double imageWidth, bool isNative)
    {
        // 0.005 units look negligible, but are 5 points here: the strip beside the image must stay green.
        byte[] pdf = PagePdf(
            string.Create(System.Globalization.CultureInfo.InvariantCulture, $"0 1 0 rg 0 0 .1 .1 re f q {imageWidth} 0 0 .1 0 0 cm /Im0 Do Q"),
            writer => [("XObject", D(("Im0", writer.WriteObject(new PdfStream(D([.. ImageHeader(1, 1, N("DeviceGray"), 8)]), new byte[] { 0 })))))],
            width: 0.1,
            height: 0.1,
            ("UserUnit", I(1000)));
        RasterImage image = Render(pdf);
        if (isNative)
        {
            Assert.Equal((1, 1), (image.Width, image.Height));
            return;
        }

        Assert.Equal((100, 100), (image.Width, image.Height));
        for (int x = 0; x < 100; x++)
        {
            AssertNear(x < 95 ? RgbaColor.Black : Rgb(0, 1, 0), image.GetPixel(x, 50));
        }
    }

    // ---------------------------------------------------------------- annotations

    [Theory]
    [InlineData(0, 16, 40, 40)]
    [InlineData(90, 16, 60, 40)]
    [InlineData(180, 16, 60, 60)]
    [InlineData(270, 16, 40, 60)]
    [InlineData(-90, 16, 40, 60)]
    [InlineData(90, 0, 40, 40)]
    public void NoRotate_Annotations_Stay_Upright_At_Their_Upper_Left_Corner(int rotate, int flags, int left, int top)
    {
        // The corner (40, 60) of the 20 × 20 rectangle is where the page rotation takes it; from there the appearance
        // extends right and down. Its left half is red, its right half blue.
        byte[] pdf = AnnotatedPdf(
            w => D(
                ("Type", N("Annot")), ("Subtype", N("Text")), ("Rect", Rect(40, 40, 60, 60)), ("F", I(flags)),
                ("AP", D(("N", w.WriteObject(Form("1 0 0 rg 0 0 5 10 re f 0 0 1 rg 5 0 5 10 re f")))))),
            rotate: rotate);
        RasterImage image = Render(pdf);
        Assert.Equal(400, Count(image, IsInk));

        // Without the flag, the appearance turns with the page: at 90 degrees its left half is on top.
        bool turned = flags == 0;
        AssertNear(Rgb(1, 0, 0), image.GetPixel(left + 2, top + 2));
        AssertNear(turned ? Rgb(0, 0, 1) : Rgb(1, 0, 0), image.GetPixel(left + 2, top + 17));
        AssertNear(turned ? Rgb(1, 0, 0) : Rgb(0, 0, 1), image.GetPixel(left + 17, top + 2));
        AssertNear(Rgb(0, 0, 1), image.GetPixel(left + 17, top + 17));
    }

    [Fact]
    public void Annotation_Appearance_Is_Fitted_Into_Its_Rect_Above_The_Content()
    {
        // A 10 × 10 box, moved and rotated by /Matrix, fills /Rect whatever the matrix; its left half is red.
        RasterImage image = RenderAnnotation(
            "1 0 0 rg 0 0 5 10 re f 0 0 1 rg 5 0 5 10 re f",
            [("Matrix", A(I(0), I(1), I(-1), I(0), I(7), I(9)))],
            content: "0 1 0 rg 0 0 100 100 re f");

        // The quarter turn puts the box's left half at the bottom of the rectangle [20 40 60 80].
        Assert.True(IsRed(At(image, 25, 45)));
        Assert.True(IsRed(At(image, 55, 55)));
        AssertNear(Rgb(0, 0, 1), At(image, 25, 65));
        AssertNear(Rgb(0, 0, 1), At(image, 55, 75));
        AssertNear(Rgb(0, 1, 0), At(image, 15, 50));
        AssertNear(Rgb(0, 1, 0), At(image, 65, 50));
        AssertNear(Rgb(0, 1, 0), At(image, 40, 85));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(4, true)] // Print
    [InlineData(2, false)] // Hidden
    [InlineData(32, false)] // NoView
    public void Hidden_And_NoView_Annotations_Are_Skipped(int flags, bool visible)
    {
        RasterImage image = RenderAnnotation("1 0 0 rg 0 0 10 10 re f", [], ("F", I(flags)));
        Assert.Equal(visible, IsRed(At(image, 40, 60)));
    }

    [Theory]
    [InlineData("Yes", true)]
    [InlineData("Off", false)]
    [InlineData(null, false)]
    public void Form_Field_Draws_The_Appearance_Of_Its_State(string? state, bool visible)
    {
        byte[] pdf = AnnotatedPdf(writer =>
        {
            PdfIndirectReference yes = writer.WriteObject(Form("1 0 0 rg 0 0 10 10 re f"));
            List<(string, PdfObject)> field =
            [
                ("Subtype", N("Widget")), ("FT", N("Btn")), ("Rect", Rect(20, 40, 60, 80)), ("AP", D(("N", D(("Yes", yes))))),
            ];
            if (state is not null)
            {
                field.Add(("AS", N(state)));
            }

            return D([.. field]);
        });

        Assert.Equal(visible, IsRed(At(Render(pdf), 40, 60)));
    }

    [Fact]
    public void Malformed_Annotations_Are_Skipped()
    {
        byte[] pdf = PagePdf("1 0 0 rg 0 0 50 100 re f", pageEntries: ("Annots", A(
            I(5),
            D(("Rect", Rect(0, 0, 10, 10))),
            D(("AP", D(("N", I(1))))),
            D(("Rect", I(1)), ("AP", D(("N", D())))))));
        Assert.True(IsRed(At(Render(pdf), 25, 50)));
    }

    [Fact]
    public void Annotation_Appearances_Share_The_Render_Budget_And_Recursion_Limit()
    {
        // The appearance draws itself twice: without limits that would be exponential.
        byte[] pdf = AnnotatedPdf(writer =>
        {
            PdfIndirectReference self = writer.Allocate();
            writer.WriteObject(self, Form("1 0 0 rg 0 0 10 10 re f /X Do /X Do", ("Resources", D(("XObject", D(("X", self)))))));
            return Annotation(self);
        });
        Assert.True(IsRed(At(Render(pdf), 40, 60)));

        // Room for the canvas and 1,000 bytes more. The slanted /BBox of the appearance needs a clip mask of about 40 × 40
        // pixels; the same file with the annotation hidden renders.
        ImageDecodeLimits limits = ImageDecodeLimits.Default with { MaxTotalPixelBytes = (100 * 100 * 3) + 1_000 };
        byte[] Slanted(int flags) => AnnotatedPdf(writer => Annotation(
            writer.WriteObject(Form("0 0 10 10 re f", ("Matrix", A(I(1), I(1), I(-1), I(1), I(0), I(0))))), ("F", I(flags))));
        AssertWhite(At(Render(Slanted(flags: 2), limits: limits), 40, 60));
        AssertBlack(At(Render(Slanted(flags: 0)), 40, 60));
        var failure = Assert.Throws<ImageCodecException>(() => Render(Slanted(flags: 0), limits: limits));
        Assert.True(failure.IsLimitExceeded);
    }

    // ---------------------------------------------------------------- /Mask

    [Fact]
    public void Color_Key_Mask_Makes_Matching_Pixels_Transparent()
    {
        List<(string Key, PdfObject Value)> entries = ImageHeader(3, 1, N("DeviceRGB"), 8);
        entries.Add(("Mask", A(I(250), I(255), I(0), I(5), I(0), I(5))));
        byte[] data = [255, 0, 0, 255, 6, 0, 0, 0, 255]; // keyed, one component outside its range, not keyed

        RasterImage image = Extract(entries, data);
        Assert.Equal(PixelFormat.Rgba32, image.Format);
        Assert.Equal(0, image.GetPixel(0, 0).A);
        Assert.Equal(new RgbaColor(255, 6, 0, 255), image.GetPixel(1, 0));
        Assert.Equal(new RgbaColor(0, 0, 255, 255), image.GetPixel(2, 0));

        // Drawn, the page shows through.
        RasterImage page = Render(ImagePdfBytes(w => w.WriteObject(new PdfStream(D([.. entries]), data)), "0 1 0 rg 0 0 100 100 re f q 100 0 0 100 0 0 cm /Im0 Do Q"));
        AssertNear(Rgb(0, 1, 0), At(page, 10, 50));
        AssertNear(Rgb(0, 0, 1), At(page, 90, 50));
    }

    [Fact]
    public void Color_Key_Compares_Raw_Samples()
    {
        // Indexed: palette indices, not colors.
        PdfArray palette = A(N("Indexed"), N("DeviceRGB"), I(2), new PdfString([9, 9, 9, 9, 9, 9, 200, 0, 0]));
        RasterImage indexed = Extract([.. ImageHeader(4, 1, palette, 2), ("Mask", A(I(1), I(1)))], [0b00_01_10_01]);
        Assert.Equal([255, 0, 255, 0], Alphas(indexed));

        // An inverting /Decode does not change the samples that are compared.
        RasterImage inverted = Extract([.. ImageHeader(2, 1, N("DeviceGray"), 8), ("Decode", A(I(1), I(0))), ("Mask", A(I(0), I(10)))], [5, 250]);
        Assert.Equal([0, 255], Alphas(inverted));
        Assert.Equal(5, inverted.GetPixel(1, 0).R);

        // 16-bit samples are compared at full precision.
        RasterImage deep = Extract([.. ImageHeader(2, 1, N("DeviceGray"), 16), ("Mask", A(I(0x1200), I(0x1210)))], [0x12, 0x08, 0x12, 0x80]);
        Assert.Equal([0, 255], Alphas(deep));
    }

    [Fact]
    public void Color_Key_Applies_To_Jpeg_Images()
    {
        var source = new RasterImage(16, 16, PixelFormat.Rgb24);
        for (int y = 0; y < 16; y++)
        {
            for (int x = 0; x < 16; x++)
            {
                source.SetPixel(x, y, x < 8 ? RgbaColor.White : RgbaColor.Black);
            }
        }

        byte[] jpeg = Encode(new JpegCodec(), new Document([DocumentPage.FromRaster(source)]));
        RasterImage image = Extract(
            [.. ImageHeader(16, 16, N("DeviceRGB"), 8), ("Filter", N("DCTDecode")), ("Mask", A(I(240), I(255), I(240), I(255), I(240), I(255)))], jpeg);
        Assert.Equal(0, image.GetPixel(2, 8).A);
        Assert.Equal(255, image.GetPixel(13, 8).A);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Explicit_Mask_Hides_The_Masked_Out_Samples(bool invert)
    {
        // A 1 × 1 red image under a 4 × 2 stencil: 1 masks out (0 with /Decode [1 0]).
        PdfDocument document = MaskedImage(1, 1, [255, 0, 0], [0b0101_0000, 0b1111_0000], 4, 2, invert);
        RasterImage image = SingleImage(document).ToRasterImage();

        Assert.Equal((4, 2, PixelFormat.Rgba32), (image.Width, image.Height, image.Format));
        int[] expected = [255, 0, 255, 0, 0, 0, 0, 0];
        Assert.Equal(invert ? expected.Select(a => 255 - a) : expected, Alphas(image));

        RasterImage page = document.Pages[0].Render(72);
        Assert.Equal(!invert, IsRed(At(page, 12, 75)));
        Assert.Equal(invert, IsRed(At(page, 37, 75)));
        Assert.Equal(invert, IsRed(At(page, 50, 25)));
    }

    [Fact]
    public void A_Small_Explicit_Mask_Is_Scaled_To_The_Image()
    {
        byte[] pixels = [.. Enumerable.Repeat((byte)100, 4 * 4 * 3)];
        RasterImage image = SingleImage(MaskedImage(4, 4, pixels, [0b0100_0000], 2, 1)).ToRasterImage();
        Assert.Equal((4, 4), (image.Width, image.Height));
        Assert.Equal([255, 255, 0, 0], Alphas(image).Take(4));
    }

    [Fact]
    public void Explicit_Masks_And_Images_Are_Scaled_By_Pixel_Centres()
    {
        // The centres of 4 pixels lie in samples 0, 1, 1, 2 of 3.
        Assert.Equal([255, 0, 0, 255], Alphas(SingleImage(MaskedImage(4, 1, new byte[12], [0b0100_0000], 3, 1)).ToRasterImage()));
        Assert.Equal([255, 0, 0, 255], Alphas(SingleImage(MaskedImage(1, 4, new byte[12], [0, 0b1000_0000, 0], 1, 3)).ToRasterImage()));

        byte[] rgb = [10, 10, 10, 20, 20, 20, 30, 30, 30];
        RasterImage wide = SingleImage(MaskedImage(3, 1, rgb, [0], 4, 1)).ToRasterImage();
        Assert.Equal([10, 20, 20, 30], Enumerable.Range(0, 4).Select(x => (int)wide.GetPixel(x, 0).R));
        RasterImage tall = SingleImage(MaskedImage(1, 3, rgb, [0, 0, 0, 0], 1, 4)).ToRasterImage();
        Assert.Equal([10, 20, 20, 30], Enumerable.Range(0, 4).Select(y => (int)tall.GetPixel(0, y).R));
    }

    [Theory]
    [InlineData("[-1 256]")]
    [InlineData("[-1 255]")]
    [InlineData("[0 256]")]
    [InlineData("[255 0]")]
    [InlineData("[0.5 200]")]
    [InlineData("/bogus")]
    [InlineData("5")]
    public void Invalid_Masks_Are_Rejected_Or_Ignored_With_A_Warning(string mask)
    {
        byte[] pdf = ImagePdfBytes(w => w.WriteObject(new PdfStream(
            D([.. ImageHeader(1, 1, N("DeviceGray"), 8), ("Mask", TestHelpers.Parse(mask))]), new byte[] { 100 })));
        Assert.Throws<PdfParseException>(() => SingleImage(PdfDocument.Open(pdf)).ToRasterImage());

        PdfDocument lenient = PdfDocument.Open(pdf, new PdfOpenOptions { Lenient = true });
        Assert.Equal([255], Alphas(SingleImage(lenient).ToRasterImage()));
        PdfRenderResult result = lenient.Pages[0].RenderWithDiagnostics(new PdfRenderOptions { Dpi = 72 });
        Assert.Contains("/Mask", Assert.Single(result.Warnings), StringComparison.Ordinal);
        Assert.Equal(100, result.Image.GetPixel(0, 0).R);
    }

    [Theory]
    [InlineData("[0 255]", 8, 0)]
    [InlineData("[0.0 255.0]", 8, 0)]
    [InlineData("[0 3]", 2, 0)]
    [InlineData("[0 65535]", 16, 0)]
    [InlineData("null", 8, 255)]
    public void Color_Key_Bounds_May_Span_The_Whole_Sample_Range(string mask, int bitsPerComponent, int alpha)
    {
        RasterImage image = Extract([.. ImageHeader(1, 1, N("DeviceGray"), bitsPerComponent), ("Mask", TestHelpers.Parse(mask))], [100, 0]);
        Assert.Equal([alpha], Alphas(image));
    }

    [Fact]
    public void SMask_Overrides_Mask()
    {
        PdfDocument document = ImagePdf(writer =>
        {
            PdfIndirectReference soft = writer.WriteObject(new PdfStream(D([.. ImageHeader(1, 1, N("DeviceGray"), 8)]), new byte[] { 128 }));
            return writer.WriteObject(new PdfStream(
                D([.. ImageHeader(1, 1, N("DeviceGray"), 8), ("SMask", soft), ("Mask", A(I(0), I(255)))]), new byte[] { 50 }));
        });
        Assert.Equal([128], Alphas(SingleImage(document).ToRasterImage()));
    }

    [Fact]
    public void A_Malformed_Mask_Is_An_Error_Or_A_Warning()
    {
        foreach (PdfObject mask in new PdfObject[] { A(I(1)), A(I(1), N("x")), A([.. Enumerable.Repeat(I(1), 100_000)]) })
        {
            byte[] pdf = ImagePdfBytes(w => w.WriteObject(new PdfStream(D([.. ImageHeader(1, 1, N("DeviceGray"), 8), ("Mask", mask)]), new byte[] { 0 })));
            Assert.Throws<PdfParseException>(() => SingleImage(PdfDocument.Open(pdf)).ToRasterImage());
            PdfRenderResult result = PdfDocument.Open(pdf, new PdfOpenOptions { Lenient = true }).Pages[0].RenderWithDiagnostics(new PdfRenderOptions { Dpi = 72 });
            Assert.Contains(result.Warnings, w => w.Contains("/Mask", StringComparison.Ordinal));
            AssertBlack(result.Image.GetPixel(0, 0)); // the page is the image
        }
    }

    // ---------------------------------------------------------------- warnings

    [Theory]
    [InlineData("/Sh0 sh /Sh0 sh", "(sh)")]
    [InlineData("/Pattern cs /P0 scn 0 0 50 50 re f /P0 scn 0 0 50 50 re f", "tiling")]
    [InlineData("/Blend gs 0 0 50 50 re f /Blend gs", "/BM")]
    [InlineData("/Soft gs 0 0 50 50 re f", "/SMask")]
    public void Unsupported_Features_Add_One_Warning(string content, string expected)
    {
        byte[] pdf = PagePdf(content, writer =>
        [
            ("Shading", D(("Sh0", D(("ShadingType", I(2)), ("ColorSpace", N("DeviceRGB")))))),
            ("Pattern", D(("P0", writer.WriteObject(Form("0 0 5 5 re f", ("PatternType", I(1)), ("PaintType", I(1)), ("TilingType", I(1)), ("XStep", I(10)), ("YStep", I(10))))))),
            ("ExtGState", D(("Blend", D(("BM", N("Multiply")))), ("Soft", D(("SMask", D(("S", N("Luminosity")))))))),
        ]);

        foreach (bool lenient in new[] { true, false })
        {
            PdfRenderResult result = PdfDocument.Open(pdf, new PdfOpenOptions { Lenient = lenient }).Pages[0].RenderWithDiagnostics();
            Assert.Contains(expected, Assert.Single(result.Warnings), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Supported_Graphics_States_Add_No_Warning()
    {
        byte[] pdf = PagePdf(
            "/A gs /B gs 0 0 50 50 re f",
            _ => [("ExtGState", D(("A", D(("BM", N("Normal")), ("SMask", N("None")))), ("B", D(("BM", A(N("Normal"))), ("ca", new PdfReal(0.5))))))]);
        Assert.Empty(PdfDocument.Open(pdf).Pages[0].RenderWithDiagnostics().Warnings);
    }

    // ---------------------------------------------------------------- minified images

    [Theory]
    [InlineData(PixelFormat.Gray8)]
    [InlineData(PixelFormat.Mono1)]
    public void Thin_Lines_Survive_Downscaling(PixelFormat format)
    {
        // A black line on every tenth row of 500, drawn over 40 × 40 pixels: 10 % black on average.
        RasterImage page = Render(ImagePdfBytes(w => w.WriteObject(Lines(500, 10, format)), "q 40 0 0 40 0 0 cm /Im0 Do Q"));
        var values = new List<int>();
        for (int y = 1; y < 40; y++)
        {
            for (int x = 1; x < 40; x++)
            {
                values.Add(At(page, x + 0.5, y + 0.5).R);
            }
        }

        Assert.InRange(values.Average(), 225, 234);
        Assert.All(values, v => Assert.InRange(v, 200, 245));
        AssertWhite(At(page, 45, 45));
    }

    [Fact]
    public void Thin_Lines_Of_A_Stencil_Mask_Survive_Downscaling()
    {
        PdfStream lines = Lines(500, 10, PixelFormat.Mono1);
        var stencil = new PdfStream(
            D(("Type", N("XObject")), ("Subtype", N("Image")), ("ImageMask", PdfBoolean.True), ("Width", I(500)), ("Height", I(500)), ("BitsPerComponent", I(1))),
            lines.RawData);
        RasterImage page = Render(ImagePdfBytes(w => w.WriteObject(stencil), "1 0 0 rg q 40 0 0 40 0 0 cm /Im0 Do Q"));
        RgbaColor color = At(page, 20, 20);
        Assert.Equal(255, color.R);
        Assert.InRange(color.G, 200, 245);
    }

    [Fact]
    public void Only_The_Minified_Axis_Is_Averaged()
    {
        // 2 columns enlarged to 100 pixels keep a hard edge while 400 rows shrink to 100.
        byte[] pixels = new byte[2 * 400];
        for (int y = 0; y < 400; y++)
        {
            pixels[y * 2] = (byte)(y % 2 == 0 ? 0 : 200);
            pixels[(y * 2) + 1] = 255;
        }

        RasterImage page = Render(ImagePdfBytes(w => w.WriteObject(new PdfStream(D([.. ImageHeader(2, 400, N("DeviceGray"), 8)]), pixels)), Composited));
        AssertNear(new RgbaColor(100, 100, 100), page.GetPixel(49, 50));
        AssertNear(RgbaColor.White, page.GetPixel(50, 50), tolerance: 0);
    }

    [Fact]
    public void Images_At_Or_Above_Their_Own_Size_Keep_Exact_Samples()
    {
        RasterImage pattern = Pattern(50, 50, PixelFormat.Rgb24);
        byte[] pdf = ImagePdfBytes(w => w.WriteObject(new PdfStream(D([.. ImageHeader(50, 50, N("DeviceRGB"), 8)]), Pixels(pattern))), Composited);
        foreach (int scale in new[] { 1, 2, 3 })
        {
            RasterImage page = Render(pdf, dpi: 36 * scale);
            for (int y = 0; y < page.Height; y++)
            {
                for (int x = 0; x < page.Width; x++)
                {
                    Assert.Equal(pattern.GetPixel(x / scale, y / scale), page.GetPixel(x, y));
                }
            }
        }
    }

    [Fact]
    public void Transparent_Samples_Do_Not_Bleed_Their_Color()
    {
        // Alternating opaque red and keyed-out black columns average to half-transparent pure red.
        byte[] pixels = [.. Enumerable.Range(0, 200 * 200).SelectMany(i => i % 2 == 0 ? new byte[] { 255, 0, 0 } : [0, 0, 0])];
        RasterImage page = Render(ImagePdfBytes(w => w.WriteObject(new PdfStream(
            D([.. ImageHeader(200, 200, N("DeviceRGB"), 8), ("Mask", A(I(0), I(0), I(0), I(0), I(0), I(0)))]), pixels)), Composited));
        AssertNear(new RgbaColor(255, 128, 128), page.GetPixel(50, 50), tolerance: 2);
    }

    [Theory]
    [InlineData(1000, 1000, 7.3, 0)]
    [InlineData(1001, 333, 19, 0)]
    [InlineData(640, 480, 11, 0.4)]
    [InlineData(37, 900, 5, 1.1)]
    public void Reduced_Copies_Match_The_Direct_Average(int width, int height, double size, double angle)
    {
        RasterImage image = Pattern(width, height, PixelFormat.Rgba32);
        double c = Math.Cos(angle) * size, s = Math.Sin(angle) * size;
        Assert.True(new PdfMatrix(c, s, -s, c, 0, 0).TryInvert(out PdfMatrix inverse));
        var direct = new ImageSampler(image, 1, 1, inverse);
        (int fx, int fy) = direct.ReductionFactors;
        Assert.True(fx * fy > 1);
        var reduced = new ImageSampler(ImageSampler.Reduce(image, fx, fy, default), fx, fy, inverse, width, height);
        Assert.True(reduced.SamplesPerPixel < 26, $"{reduced.SamplesPerPixel} samples per pixel");

        for (double v = 0.05; v < 1; v += 0.1)
        {
            for (double u = 0.05; u < 1; u += 0.1)
            {
                (RgbColor a, int alphaA) = direct.Sample(u, v);
                (RgbColor b, int alphaB) = reduced.Sample(u, v);
                AssertNear(new RgbaColor(a.R, a.G, a.B, (byte)alphaA), new RgbaColor(b.R, b.G, b.B, (byte)alphaB), tolerance: 20); // cells at the edges of the area count by their average
            }
        }
    }

    [Theory]
    [InlineData(40, 0)] // the 5 × 1 reduced copy (20 bytes) fits, the 160 bytes needed to make it do not
    [InlineData(159, 0)]
    [InlineData(160, 1)]
    public void Reducing_An_Image_Needs_Room_For_Its_Scratch_Memory(int maxBufferBytes, int reducedImages)
    {
        byte[] samples = [0, 0, 0, 0, 0, 200, 200, 200, 200, 200];
        PdfDocument document = ImagePdf(ImageHeader(10, 1, N("DeviceGray"), 8), samples);
        ImageDecodeLimits limits = ImageDecodeLimits.Default with { MaxPixelBufferBytes = maxBufferBytes };
        var canvas = new RasterImage(2, 1, PixelFormat.Rgb24);
        var device = new RasterDevice(
            canvas, PdfMatrix.Identity, new RenderBudget(limits, canvasPixels: 2), PdfWarnings.Strict, new PdfIccProfileCache(document, limits));
        device.DrawImage(
            SingleImage(document), new GraphicsState { Clip = device.FullClip, Ctm = PdfMatrix.Scaling(2, 1) }, isInline: false);

        Assert.Equal(reducedImages, device.ReducedImageCount);
        int tolerance = reducedImages == 0 ? 0 : 25; // the direct average is exact, that of blocks straddling a pixel edge is not
        Assert.InRange((int)canvas.GetPixel(0, 0).R, 0, tolerance);
        Assert.InRange((int)canvas.GetPixel(1, 0).R, 200 - tolerance, 200);
    }

    [Fact]
    [Trait("Category", "Timing")] // GC- or scheduling-sensitive; filter with --filter "Category!=Timing" on noisy machines
    public void Drawing_A_Large_Image_Small_Many_Times_Is_Fast()
    {
        // 2,000 draws of 4 million samples each would read 8 billion samples without a reduced copy.
        byte[] pdf = ImagePdfBytes(
            w => w.WriteObject(Lines(2000, 10, PixelFormat.Mono1)),
            string.Concat(Enumerable.Repeat("q 20 0 0 20 5 5 cm /Im0 Do Q ", 2_000)));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        RasterImage page = Render(pdf);
        clock.Stop();
        Assert.InRange(At(page, 15, 15).R, 200, 245);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.Elapsed}");
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>Draws <c>/Im0</c> over the page, then something off the page, so that the page is not just the image itself (returned as is).</summary>
    private const string Composited = "q 100 0 0 100 0 0 cm /Im0 Do Q 500 500 1 1 re f";

    private static int[] Alphas(RasterImage image) =>
        [.. Enumerable.Range(0, image.Width * image.Height).Select(i => (int)image.GetPixel(i % image.Width, i / image.Width).A)];

    private static PdfArray Rect(int x0, int y0, int x1, int y1) => A(I(x0), I(y0), I(x1), I(y1));

    private static PdfStream Form(string content, params (string Key, PdfObject Value)[] entries) =>
        new(D([("Type", N("XObject")), ("Subtype", N("Form")), ("BBox", Rect(0, 0, 10, 10)), .. entries]), TestHelpers.Latin1(content));

    private static PdfDictionary Annotation(PdfObject appearance, params (string Key, PdfObject Value)[] entries) =>
        D([("Type", N("Annot")), ("Subtype", N("Stamp")), ("Rect", Rect(20, 40, 60, 80)), ("AP", D(("N", appearance))), .. entries]);

    private static RasterImage RenderAnnotation(
        string appearance, (string Key, PdfObject Value)[] formEntries, (string Key, PdfObject Value)? entry = null, string content = "") =>
        Render(AnnotatedPdf(w => Annotation(w.WriteObject(Form(appearance, formEntries)), entry is { } e ? [e] : []), content));

    private static byte[] AnnotatedPdf(Func<PdfWriter, PdfDictionary> annotation, string content = "", int rotate = 0)
    {
        var annotations = new List<PdfObject>();
        using var output = new MemoryStream();
        var writer = new PdfWriter(output);
        PdfIndirectReference catalog = writer.Allocate();
        PdfIndirectReference pages = writer.Allocate();
        annotations.Add(writer.WriteObject(annotation(writer)));
        PdfIndirectReference contents = writer.WriteObject(new PdfStream(PdfDictionary.Empty, TestHelpers.Latin1(content)));
        PdfIndirectReference page = writer.WriteObject(D(
            ("Type", N("Page")), ("Parent", pages), ("MediaBox", Rect(0, 0, 100, 100)), ("Contents", contents), ("Rotate", I(rotate)), ("Annots", A([.. annotations]))));
        writer.WriteObject(pages, D(("Type", N("Pages")), ("Kids", A(page)), ("Count", I(1))));
        writer.WriteObject(catalog, D(("Type", N("Catalog")), ("Pages", pages)));
        writer.Finish(catalog);
        return output.ToArray();
    }

    private static PdfDocument MaskedImage(int width, int height, byte[] rgb, byte[] mask, int maskWidth, int maskHeight, bool invert = false) =>
        ImagePdf(writer =>
        {
            List<(string, PdfObject)> entries =
            [
                ("Type", N("XObject")), ("Subtype", N("Image")), ("ImageMask", PdfBoolean.True),
                ("Width", I(maskWidth)), ("Height", I(maskHeight)), ("BitsPerComponent", I(1)),
            ];
            if (invert)
            {
                entries.Add(("Decode", A(I(1), I(0))));
            }

            PdfIndirectReference stencil = writer.WriteObject(new PdfStream(D([.. entries]), mask));
            return writer.WriteObject(new PdfStream(D([.. ImageHeader(width, height, N("DeviceRGB"), 8), ("Mask", stencil)]), rgb));
        }, Composited);

    /// <summary>A white square image with a black row at every multiple of <paramref name="every"/>.</summary>
    private static PdfStream Lines(int size, int every, PixelFormat format)
    {
        int stride = format == PixelFormat.Mono1 ? (size + 7) / 8 : size;
        byte[] data = new byte[stride * size];
        for (int y = 0; y < size; y++)
        {
            data.AsSpan(y * stride, stride).Fill(y % every == 0 ? (byte)0 : (byte)255);
        }

        return new PdfStream(D([.. ImageHeader(size, size, N("DeviceGray"), format == PixelFormat.Mono1 ? 1 : 8)]), data);
    }

    private static byte[] Pixels(RasterImage image)
    {
        var bytes = new List<byte>();
        for (int y = 0; y < image.Height; y++)
        {
            bytes.AddRange(image.GetReadOnlyRowSpan(y)[..(image.Width * 3)]);
        }

        return [.. bytes];
    }
}
