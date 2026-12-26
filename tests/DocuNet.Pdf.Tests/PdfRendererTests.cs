using System.Text;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Imaging.Png;
using DocuNet.Imaging.Tiff;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;
using static DocuNet.Pdf.Tests.RenderTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// Pixel-level tests of the content stream interpreter and rasterizer: the seven fixture PDFs, then each feature
/// (fill rules, curves, transforms, clipping, strokes, forms, transparency, text, inline images, limits).
/// </summary>
public sealed class PdfRendererTests
{
    private static RasterImage RenderFixture(string name, int page = 0, double dpi = 72) =>
        PdfDocument.OpenFile(TestHelpers.FixturePath(name)).Pages[page].Render(dpi);

    // ---- Fixtures --------------------------------------------------------------------------------------------

    [Fact]
    public void Fixture01_Blue_Rect_Red_Triangle_Green_Line_On_White()
    {
        RasterImage raster = RenderFixture("01-minimal-uncompressed.pdf");
        Assert.Equal((612, 792, PixelFormat.Rgb24), (raster.Width, raster.Height, raster.Format));

        AssertNear(Rgb(0.15, 0.45, 0.85), At(raster, 172, 640));          // filled rectangle 72..272 x 580..700
        AssertNear(Rgb(0.15, 0.45, 0.85), At(raster, 73, 581));
        AssertNear(Rgb(0.85, 0.20, 0.20), At(raster, 370, 640), 20);      // left edge of the triangle (4 pt stroke)
        AssertNear(Rgb(0.85, 0.20, 0.20), At(raster, 420, 580), 20);      // closing edge (s closes the path)
        AssertNear(Rgb(0.85, 0.20, 0.20), At(raster, 470, 640), 20);      // right edge
        AssertWhite(At(raster, 420, 620));                                 // the triangle is stroked, not filled
        AssertNear(Rgb(0.15, 0.65, 0.30), At(raster, 300, 520));          // 6 pt green line
        AssertWhite(At(raster, 300, 527));
        AssertWhite(At(raster, 300, 300));
        AssertWhite(At(raster, 10, 10));
    }

    [Fact]
    public void Fixture02_Panel_Swatches_And_Bezier_Wave()
    {
        RasterImage raster = RenderFixture("02-flate-compressed-stream.pdf");
        AssertNear(Rgb(0.95, 0.96, 0.98), At(raster, 50, 100));
        AssertWhite(At(raster, 20, 20)); // outside the 36..576 x 36..756 panel

        AssertNear(Rgb(0.90, 0.25, 0.25), At(raster, 122, 670));
        AssertNear(Rgb(0.25, 0.75, 0.35), At(raster, 242, 670));
        AssertNear(Rgb(0.20, 0.45, 0.90), At(raster, 362, 670));
        AssertNear(Rgb(0.95, 0.75, 0.15), At(raster, 482, 670));

        // B(0.5) of 72 480 m 180 600 300 360 520 480 c is (254, 480); the 3 pt dark stroke passes through it.
        Assert.True(Count(raster, IsDark, region: (252, 478, 257, 483)) > 0, "the wave passes through its midpoint");
        Assert.True(Count(raster, IsDark, region: (60, 330, 560, 620)) > 1000, "the whole wave is drawn");
        Assert.Equal(0, Count(raster, IsDark, region: (60, 100, 560, 300)));
    }

    [Fact]
    public void Fixture03_Three_Rects_From_Three_Chained_Filter_Streams()
    {
        RasterImage raster = RenderFixture("03-chained-stream-filters.pdf");
        AssertNear(Rgb(0.85, 0.25, 0.25), At(raster, 142, 650)); // /Contents 3: ASCII85 + Flate
        AssertNear(Rgb(0.20, 0.70, 0.35), At(raster, 306, 650)); // /Contents 1: ASCIIHex
        AssertNear(Rgb(0.20, 0.45, 0.85), At(raster, 470, 650)); // /Contents 2: ASCII85
        AssertWhite(At(raster, 224, 650));                         // the gaps between them
        AssertWhite(At(raster, 388, 650));
    }

    [Fact]
    public void Fixture04_Three_Pages_With_Sizes_Shapes_And_Text()
    {
        RasterImage page1 = RenderFixture("04-multipage-text-and-state.pdf", 0);
        Assert.Equal((612, 792), (page1.Width, page1.Height));
        AssertNear(Rgb(0.10, 0.50, 0.80), At(page1, 162, 590));    // 1 0 0 1 72 560 cm 0 0 180 60 re f
        AssertWhite(At(page1, 300, 590));
        Assert.True(Count(page1, IsDark, region: (70, 712, 450, 745)) > 400, "24 pt bold title");
        Assert.True(Count(page1, IsDark, region: (70, 684, 450, 700)) > 150, "12 pt Helvetica line");
        Assert.True(Count(page1, IsDark, region: (70, 660, 450, 676)) > 100, "11 pt Courier TJ line");
        Assert.Equal(0, Count(page1, IsDark, region: (0, 0, 612, 500)));

        RasterImage page2 = RenderFixture("04-multipage-text-and-state.pdf", 1);
        Assert.Equal((792, 612), (page2.Width, page2.Height));
        RgbaColor orange = Rgb(0.85, 0.35, 0.15);
        AssertNear(orange, At(page2, 269, 335));                    // centre of the 30° rotated 160x80 rect at (220, 260)
        AssertWhite(At(page2, 370, 270));                            // inside the unrotated rect, outside the rotated one
        AssertNear(orange, At(page2, 220 + (0.866 * 150) - (0.5 * 70), 260 + (0.5 * 150) + (0.866 * 70)), 6);
        Assert.True(Count(page2, IsDark, region: (70, 530, 760, 560)) > 400, "landscape title");

        RasterImage page3 = RenderFixture("04-multipage-text-and-state.pdf", 2);
        Assert.Equal((595, 842), (page3.Width, page3.Height));
        Assert.True(Count(page3, IsDark, region: (70, 762, 560, 795)) > 400, "A4 title");
        Assert.True(Count(page3, IsDark, region: (70, 735, 560, 752)) > 100, "escaped parentheses and backslash");
    }

    [Fact]
    public void Fixture05_Four_Image_Quadrants_And_Heading_Text()
    {
        RasterImage raster = RenderFixture("05-embedded-images.pdf");

        // /ImJpeg at 320..480 x 290..450: red, green (top), blue, yellow (bottom).
        AssertColorNear(new RgbaColor(220, 40, 40), At(raster, 360, 410), 30);
        AssertColorNear(new RgbaColor(40, 180, 70), At(raster, 440, 410), 30);
        AssertColorNear(new RgbaColor(40, 90, 220), At(raster, 360, 330), 30);
        AssertColorNear(new RgbaColor(240, 200, 30), At(raster, 440, 330), 30);

        // /ImRgb, /ImGray and /ImMono are drawn in their own boxes.
        Assert.False(IsWhite(At(raster, 152, 600)));
        RgbaColor gray = At(raster, 330, 670);
        Assert.True(gray.R == gray.G && gray.G == gray.B && gray.R < 60, $"top-left of the gray ramp is dark gray, got {gray}");
        int black = Count(raster, IsDark, region: (72, 290, 232, 450));
        int white = Count(raster, IsWhite, region: (72, 290, 232, 450));
        Assert.True(black > 8000 && white > 8000, $"checkerboard has both colors ({black} black, {white} white)");

        // Headings above every image.
        Assert.True(Count(raster, IsDark, region: (70, 736, 400, 756)) > 300, "main heading");
        foreach ((double x, double y) in new[] { (72.0, 700.0), (320.0, 700.0), (72.0, 470.0), (320.0, 470.0) })
        {
            Assert.True(Count(raster, IsDark, region: (x - 2, y - 3, x + 150, y + 10)) > 100, $"heading at ({x}, {y})");
        }

        AssertWhite(At(raster, 290, 600)); // between the images
    }

    [Fact]
    public void Fixture06_Incremental_Update_Shows_Only_The_Green_Box()
    {
        RasterImage raster = RenderFixture("06-incremental-update.pdf");
        AssertNear(Rgb(0.15, 0.70, 0.30), At(raster, 200, 575));
        AssertBlack(At(raster, 100, 575)); // 3 pt black border around 100 500 200 150 re
        AssertBlack(At(raster, 300, 600));
        AssertBlack(At(raster, 200, 650));
        AssertBlack(At(raster, 200, 500));
        Assert.Equal(0, Count(raster, IsRed));
    }

    [Fact]
    public void Fixture07_Xref_Stream_Blue_Banner()
    {
        RasterImage raster = RenderFixture("07-xref-stream-pdf15.pdf");
        AssertNear(Rgb(0.25, 0.35, 0.75), At(raster, 306, 650));
        AssertNear(Rgb(0.25, 0.35, 0.75), At(raster, 73, 601));
        AssertWhite(At(raster, 306, 590));
        Assert.Equal(468 * 100, Count(raster, c => !IsWhite(c)));
    }

    [Fact]
    public void Fixtures_Scale_With_Dpi()
    {
        RasterImage raster = RenderFixture("07-xref-stream-pdf15.pdf", dpi: 144);
        Assert.Equal((1224, 1584), (raster.Width, raster.Height));
        Assert.Equal(144, raster.DpiX);
        Assert.Equal(936 * 200, Count(raster, c => !IsWhite(c), dpi: 144));
    }

    [Fact]
    public void Page_Render_Defaults_To_150_Dpi()
    {
        RasterImage raster = PdfDocument.OpenFile(TestHelpers.FixturePath("01-minimal-uncompressed.pdf")).Pages[0].Render();
        Assert.Equal((1275, 1650), (raster.Width, raster.Height));
        Assert.Throws<ArgumentOutOfRangeException>(() => PdfDocument.OpenFile(TestHelpers.FixturePath("01-minimal-uncompressed.pdf")).Pages[0].Render(0));
    }

    [Fact]
    public void Pdf_To_Png_Round_Trip_Through_The_Codec_Registry()
    {
        CodecRegistry registry = Registry();
        byte[] png = Convert(registry, File.ReadAllBytes(TestHelpers.FixturePath("01-minimal-uncompressed.pdf")), DocumentFormat.Png, new EncodeOptions { RenderDpi = 72 });
        RasterImage decoded = Decode(new PngCodec(), png).Pages[0].RenderToRaster();
        Assert.Equal((612, 792), (decoded.Width, decoded.Height));
        AssertNear(Rgb(0.15, 0.45, 0.85), At(decoded, 172, 640));
        AssertNear(Rgb(0.15, 0.65, 0.30), At(decoded, 300, 520));

        byte[] multi = File.ReadAllBytes(TestHelpers.FixturePath("04-multipage-text-and-state.pdf"));
        RasterImage first = Decode(new PngCodec(), Convert(registry, multi, DocumentFormat.Png, new EncodeOptions { RenderDpi = 72 })).Pages[0].RenderToRaster();
        AssertNear(Rgb(0.10, 0.50, 0.80), At(first, 162, 590));
        Assert.True(Count(first, IsDark, region: (70, 712, 450, 745)) > 400);

        // Every page survives a PDF → TIFF conversion with its own size.
        Document tiff = Decode(new TiffCodec(), Convert(registry, multi, DocumentFormat.Tiff, new EncodeOptions { RenderDpi = 72 }));
        Assert.Equal(3, tiff.PageCount);
        Assert.Equal((792, 612), (tiff.Pages[1].RenderToRaster().Width, tiff.Pages[1].RenderToRaster().Height));
        AssertNear(Rgb(0.85, 0.35, 0.15), At(tiff.Pages[1].RenderToRaster(), 269, 335));
    }

    // ---- Fill rules and geometry -----------------------------------------------------------------------------

    [Fact]
    public void Nonzero_And_Even_Odd_Fill_Concentric_Squares()
    {
        const string Squares = "10 10 80 80 re 30 30 40 40 re ";
        RasterImage nonzero = RenderContent(Squares + "f");
        AssertBlack(At(nonzero, 50, 50));
        AssertBlack(At(nonzero, 20, 50));

        RasterImage evenOdd = RenderContent(Squares + "f*");
        AssertWhite(At(evenOdd, 50, 50));
        AssertBlack(At(evenOdd, 20, 50));
        AssertWhite(At(evenOdd, 5, 50));

        // A reversed inner square is a hole for both rules.
        RasterImage reversed = RenderContent("10 10 80 80 re 30 30 m 30 70 l 70 70 l 70 30 l h f");
        AssertWhite(At(reversed, 50, 50));
        AssertBlack(At(reversed, 20, 50));
    }

    [Fact]
    public void Nonzero_And_Even_Odd_Fill_A_Self_Intersecting_Star()
    {
        // A pentagram: its centre has winding number 2.
        string star = string.Join(' ', Enumerable.Range(0, 5).Select(i =>
        {
            double angle = (90 + (i * 144)) * Math.PI / 180;
            return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{50 + (40 * Math.Cos(angle)):0.###} {50 + (40 * Math.Sin(angle)):0.###} {(i == 0 ? "m" : "l")}");
        })) + " h ";

        AssertBlack(At(RenderContent(star + "f"), 50, 50));
        AssertWhite(At(RenderContent(star + "f*"), 50, 50));
        AssertBlack(At(RenderContent(star + "f*"), 50, 85)); // a point of the star is inside for both
    }

    [Theory]
    [InlineData("10 10 m 10 90 90 90 90 10 c f", 50, 60, 50, 78)] // apex at (50, 70)
    [InlineData("10 10 m 90 90 90 10 v f", 50, 30, 50, 50)]       // first control point = current point: (50, 40)
    [InlineData("10 10 m 10 90 90 10 y f", 50, 30, 50, 50)]       // second control point = end point: (50, 40)
    public void Bezier_Curves_C_V_Y(string content, double insideX, double insideY, double outsideX, double outsideY)
    {
        RasterImage raster = RenderContent(content);
        AssertBlack(At(raster, insideX, insideY));
        AssertWhite(At(raster, outsideX, outsideY));
    }

    [Fact]
    public void Transforms_Translate_Scale_Rotate()
    {
        RasterImage translated = RenderContent("q 1 0 0 1 50 50 cm 0 0 20 20 re f Q");
        AssertBlack(At(translated, 60, 60));
        AssertWhite(At(translated, 40, 40));

        RasterImage scaled = RenderContent("q 2 0 0 2 0 0 cm 0 0 10 10 re f Q");
        AssertBlack(At(scaled, 15, 15));
        AssertWhite(At(scaled, 25, 25));

        // Rotated 90° counter-clockwise about (50, 10): a 30x10 rect becomes x 40..50, y 10..40.
        RasterImage rotated = RenderContent("q 0 1 -1 0 50 10 cm 0 0 30 10 re f Q");
        AssertBlack(At(rotated, 45, 25));
        AssertWhite(At(rotated, 60, 15));
        Assert.Equal(300, Count(rotated, IsDark));
    }

    [Fact]
    public void Q_Restores_Color_Line_Width_And_Ctm()
    {
        RasterImage raster = RenderContent("q 1 0 0 rg 0 0 1 RG 9 w 1 0 0 1 50 0 cm Q 0 0 20 20 re f 30 50.5 m 90 50.5 l S");
        AssertBlack(At(raster, 10, 10));      // black, at the untranslated position
        AssertWhite(At(raster, 60, 10));
        AssertBlack(At(raster, 60, 50.5));     // stroked black at the default 1 pt width
        AssertWhite(At(raster, 60, 53));
    }

    [Fact]
    public void Cmyk_Gray_And_Color_Space_Operators()
    {
        RasterImage raster = RenderContent(
            "0 1 1 0 k 0 0 25 100 re f 0.5 g 25 0 25 100 re f /DeviceRGB cs 0 0 1 sc 50 0 25 100 re f /DeviceGray cs 0.25 scn 75 0 25 100 re f");
        AssertNear(new RgbaColor(255, 0, 0), At(raster, 12, 50));
        AssertNear(new RgbaColor(128, 128, 128), At(raster, 37, 50));
        AssertNear(new RgbaColor(0, 0, 255), At(raster, 62, 50));
        AssertNear(new RgbaColor(64, 64, 64), At(raster, 87, 50));
    }

    // ---- Clipping --------------------------------------------------------------------------------------------

    [Fact]
    public void Triangle_Clip_Restricts_Painting()
    {
        RasterImage raster = RenderContent("10 10 m 90 10 l 50 90 l h W n 1 0 0 rg 0 0 100 100 re f");
        AssertNear(new RgbaColor(255, 0, 0), At(raster, 50, 30));
        AssertWhite(At(raster, 15, 80));
        AssertWhite(At(raster, 85, 80));
        AssertWhite(At(raster, 50, 5));

        // The anti-aliased edge has intermediate values.
        Assert.True(Count(raster, c => c.R == 255 && c.G is > 20 and < 235) > 20);
    }

    [Fact]
    public void Even_Odd_Clip_And_Clip_Restored_By_Q()
    {
        RasterImage evenOdd = RenderContent("10 10 80 80 re 30 30 40 40 re W* n 0 0 100 100 re f");
        AssertBlack(At(evenOdd, 20, 50));
        AssertWhite(At(evenOdd, 50, 50));
        AssertWhite(At(evenOdd, 5, 5));

        RasterImage restored = RenderContent("q 10 10 m 90 10 l 50 90 l h W n Q 0 0 100 100 re f");
        AssertBlack(At(restored, 15, 80));

        RasterImage nested = RenderContent("0 0 60 100 re W n 40 0 60 100 re W n 0 0 100 100 re f");
        Assert.Equal(20 * 100, Count(nested, IsDark));
    }

    [Fact]
    public void Clip_Applies_After_The_Painting_Operator_That_Ends_The_Path()
    {
        // "re W f" fills the rectangle and then clips to it.
        RasterImage raster = RenderContent("20 20 20 20 re W f 1 0 0 rg 0 0 100 100 re f");
        AssertNear(new RgbaColor(255, 0, 0), At(raster, 30, 30));
        AssertWhite(At(raster, 60, 60));
    }

    // ---- Strokes ---------------------------------------------------------------------------------------------

    [Fact]
    public void Stroke_Width_Is_Scaled_By_The_Ctm()
    {
        RasterImage raster = RenderContent("10 w 10 50 m 90 50 l S");
        AssertBlack(At(raster, 50, 54));
        AssertWhite(At(raster, 50, 57));

        RasterImage scaled = RenderContent("q 2 0 0 2 0 0 cm 5 w 5 25 m 45 25 l S Q");
        AssertBlack(At(scaled, 50, 54));
        AssertWhite(At(scaled, 50, 57));
    }

    [Theory]
    [InlineData(0, false, false)]
    [InlineData(1, true, false)]
    [InlineData(2, true, true)]
    public void Line_Caps(int cap, bool beyondEnd, bool corner)
    {
        RasterImage raster = RenderContent($"10 w {cap} J 20 50 m 80 50 l S");
        Assert.Equal(beyondEnd, IsDark(At(raster, 17, 50)));
        Assert.Equal(corner, IsDark(At(raster, 15, 55)));
        AssertBlack(At(raster, 50, 50));
    }

    [Theory]
    [InlineData(0, true, true)]   // miter: tip ~11 pt above the vertex
    [InlineData(1, true, false)]  // round: radius 5
    [InlineData(2, false, false)] // bevel: flat at ~2.2 pt above the vertex
    public void Line_Joins(int join, bool at84, bool at88)
    {
        RasterImage raster = RenderContent($"10 w {join} j 20 20 m 50 80 l 80 20 l S");
        Assert.Equal(at84, IsDark(At(raster, 50, 84)));
        Assert.Equal(at88, IsDark(At(raster, 50, 88)));
    }

    [Fact]
    public void Miter_Limit_Turns_Sharp_Miters_Into_Bevels()
    {
        // Miter ratio is ~2.24 here: a limit of 2 bevels it.
        RasterImage raster = RenderContent("10 w 0 j 2 M 20 20 m 50 80 l 80 20 l S");
        AssertWhite(At(raster, 50, 86));
    }

    [Fact]
    public void Dash_Patterns_And_Phase()
    {
        RasterImage dashed = RenderContent("[10 10] 0 d 6 w 0 50 m 100 50 l S");
        AssertBlack(At(dashed, 5, 50));
        AssertWhite(At(dashed, 15, 50));
        AssertBlack(At(dashed, 25, 50));
        Assert.InRange(Count(dashed, IsDark), 280, 320); // half of a 100 x 6 line

        RasterImage phased = RenderContent("[10 10] 5 d 6 w 0 50 m 100 50 l S");
        AssertBlack(At(phased, 2, 50));
        AssertWhite(At(phased, 10, 50));
        AssertBlack(At(phased, 20, 50));

        // Round caps on zero-length dashes draw dots.
        RasterImage dots = RenderContent("[0 20] 0 d 1 J 8 w 10 50 m 90 50 l S");
        AssertBlack(At(dots, 30, 50));
        AssertWhite(At(dots, 40, 50));
    }

    [Fact]
    public async Task Huge_Dash_Entry_With_Negative_Phase_Does_Not_Hang()
    {
        // [1e308] repeats with a period of 2e308, which overflows: the pattern used to spin forever on the phase.
        string huge = "1" + new string('0', 308);
        string[] contents =
        [
            $"[{huge}] -1 d 10 w 0 50 m 100 50 l S",
            $"[{huge}] -1 d 0.1 w 0 50 m 100 50 l S",                         // hairline: the dash is scaled to device space
            $"[{huge} 1] -1 d 10 w 0 50 m 100 50 l S",
            $"1000000 0 0 1000000 0 0 cm [{huge[..^10]}] -1 d 0 w 0 0 m 0.0001 0 l S",
        ];

        RasterImage[] rasters = await Task.Run(() => contents.Select(c => RenderContent(c)).ToArray()).WaitAsync(TimeSpan.FromSeconds(60));
        AssertBlack(At(rasters[0], 50, 50)); // an unusable pattern strokes solid
    }

    [Fact]
    public void Hairlines_Are_One_Pixel_Wide()
    {
        RasterImage raster = RenderContent("0 w 10 50.5 m 90 50.5 l S");
        Assert.InRange(Count(raster, c => c.R < 128), 79, 82);
    }

    // ---- Forms and transparency ------------------------------------------------------------------------------

    [Fact]
    public void Form_XObject_Uses_Its_Matrix_BBox_And_Resources()
    {
        RasterImage raster = RenderContent("/Fm1 Do", writer =>
        {
            PdfIndirectReference form = writer.WriteObject(new PdfStream(
                D(("Type", N("XObject")), ("Subtype", N("Form")), ("BBox", A(I(0), I(0), I(50), I(50))),
                    ("Matrix", A(I(1), I(0), I(0), I(1), I(25), I(25))),
                    ("Resources", D(("ExtGState", D(("Half", D(("ca", new PdfReal(0.5))))))))),
                "0 0 1 rg 0 0 100 100 re f /Half gs 1 0 0 rg 10 10 10 10 re f"u8.ToArray()));
            return [("XObject", D(("Fm1", form)))];
        });

        AssertNear(new RgbaColor(0, 0, 255), At(raster, 50, 50));
        AssertWhite(At(raster, 80, 80)); // outside the /BBox (25..75)
        AssertWhite(At(raster, 10, 10));
        AssertNear(new RgbaColor(128, 0, 128), At(raster, 40, 40), 2); // half-transparent red over blue
    }

    [Fact]
    public void Self_Referencing_Form_Terminates()
    {
        RasterImage raster = RenderContent("/Fm1 Do", writer =>
        {
            PdfIndirectReference self = writer.Allocate();
            PdfIndirectReference resources = writer.WriteObject(D(("XObject", D(("Fm1", self)))));
            writer.WriteObject(self, new PdfStream(
                D(("Type", N("XObject")), ("Subtype", N("Form")), ("BBox", A(I(0), I(0), I(100), I(100))), ("Resources", resources)),
                "0 0 10 10 re f 1 0 0 1 10 10 cm /Fm1 Do"u8.ToArray()));
            return [("XObject", D(("Fm1", self)))];
        });

        AssertBlack(At(raster, 5, 5));
    }

    [Fact]
    public void ExtGState_Alpha_Line_Width_And_Caps()
    {
        RasterImage raster = RenderContent(
            "/A gs 1 0 0 rg 0 0 50 100 re f 0 0 1 RG 0 50 m 90 50 l S",
            _ => [("ExtGState", D(("A", D(("ca", new PdfReal(0.5)), ("CA", new PdfReal(0.25)), ("LW", I(8)), ("LC", I(2))))))]);

        AssertNear(new RgbaColor(255, 128, 128), At(raster, 25, 20));
        AssertNear(new RgbaColor(191, 191, 255), At(raster, 75, 50));        // 25% blue over white
        AssertNear(new RgbaColor(191, 96, 159), At(raster, 25, 50), 3);      // 25% blue over 50% red
        Assert.False(IsWhite(At(raster, 75, 53)));                           // /LW 8
        Assert.False(IsWhite(At(raster, 93, 50)));                           // /LC 2 projects past the end at x = 90
    }

    [Fact]
    public void Overlapping_Stroke_Segments_Are_Painted_Once()
    {
        // With 50% stroke alpha, a self-overlapping polyline must not darken where it overlaps itself.
        RasterImage raster = RenderContent("/A gs 10 w 1 J 1 j 10 50 m 90 50 l 50 50 l 50 90 l S",
            _ => [("ExtGState", D(("A", D(("CA", new PdfReal(0.5))))))]);
        AssertNear(new RgbaColor(128, 128, 128), At(raster, 70, 50));
        AssertNear(new RgbaColor(128, 128, 128), At(raster, 50, 50));
    }

    // ---- Text ------------------------------------------------------------------------------------------------

    [Fact]
    public void Tj_Draws_Text_Where_It_Is_Placed()
    {
        RasterImage raster = RenderContent("BT /F1 20 Tf 10 40 Td (HELLO) Tj ET", StandardFonts);
        Assert.True(Count(raster, IsInk, region: (10, 38, 80, 56)) > 150);
        Assert.Equal(0, Count(raster, IsInk, region: (0, 60, 100, 100)));
        Assert.Equal(0, Count(raster, IsInk, region: (0, 0, 100, 35)));
    }

    [Fact]
    public void TJ_Kerning_Moves_The_Following_Glyphs()
    {
        int plain = RightmostInk(RenderContent("BT /F1 20 Tf 5 40 Td (AB) Tj ET", StandardFonts), 0, 100);
        int kerned = RightmostInk(RenderContent("BT /F1 20 Tf 5 40 Td [(A) -1000 (B)] TJ ET", StandardFonts), 0, 100);
        int tightened = RightmostInk(RenderContent("BT /F1 20 Tf 5 40 Td [(A) 500 (B)] TJ ET", StandardFonts), 0, 100);
        Assert.InRange(kerned - plain, 19, 21);  // -1000 thousandths of 20 pt = 20 pt to the right
        Assert.InRange(plain - tightened, 9, 11);
    }

    [Fact]
    public void Courier_Is_Monospaced_And_Helvetica_Proportional()
    {
        static int RowEnd(string font, string text) =>
            RightmostInk(Render(PagePdf($"BT /{font} 20 Tf 5 40 Td ({text}) Tj ET", StandardFonts, width: 300)), 0, 100);

        Assert.InRange(Math.Abs(RowEnd("F3", "iiiiiiiiii|") - RowEnd("F3", "MMMMMMMMMM|")), 0, 1);
        Assert.True(RowEnd("F1", "MMMMMMMMMM|") - RowEnd("F1", "iiiiiiiiii|") > 100);

        // Courier advances 600/1000 em per glyph: ten glyphs at 20 pt are 120 pt.
        int one = RowEnd("F3", "|");
        int eleven = RowEnd("F3", "iiiiiiiiii|");
        Assert.InRange(eleven - one, 119, 121);
    }

    [Fact]
    public void Bold_Font_Paints_Heavier_Strokes()
    {
        // Total ink (255 - red summed over the page) grows with the stem width: 140 vs 84 glyph units.
        static long Ink(string font)
        {
            RasterImage raster = RenderContent($"BT /{font} 16 Tf 5 40 Td (HHHHH) Tj ET", StandardFonts);
            long ink = 0;
            for (int y = 0; y < raster.Height; y++)
            {
                for (int x = 0; x < raster.Width; x++)
                {
                    ink += 255 - raster.GetPixel(x, y).R;
                }
            }

            return ink;
        }

        long regular = Ink("F1");
        long bold = Ink("F2");
        Assert.True(bold > regular * 1.4, $"bold {bold} vs regular {regular}");
    }

    [Fact]
    public void Text_Render_Modes()
    {
        Assert.Equal(0, Count(RenderContent("BT 3 Tr /F1 20 Tf 10 40 Td (Invisible) Tj ET", StandardFonts), c => !IsWhite(c)));

        RasterImage stroked = RenderContent("BT 1 Tr 1 0 0 RG 0 0 1 rg /F1 20 Tf 10 40 Td (Stroke) Tj ET", StandardFonts);
        Assert.True(Count(stroked, IsRed) > 50);
        Assert.Equal(0, Count(stroked, c => c.B > 180 && c.R < 100));

        RasterImage filled = RenderContent("BT 0 Tr 1 0 0 RG 0 0 1 rg /F1 20 Tf 10 40 Td (Fill) Tj ET", StandardFonts);
        Assert.Equal(0, Count(filled, IsRed));
        Assert.True(Count(filled, c => c.B > 180 && c.R < 100) > 50);
    }

    [Fact]
    public void Text_State_Spacing_Scaling_Rise_And_Leading()
    {
        int baseline = RightmostInk(RenderContent("BT /F3 10 Tf 5 40 Td (ab) Tj ET", StandardFonts), 0, 100);
        int charSpaced = RightmostInk(RenderContent("BT /F3 10 Tf 5 Tc 5 40 Td (ab) Tj ET", StandardFonts), 0, 100);
        int wordSpaced = RightmostInk(RenderContent("BT /F3 10 Tf 7 Tw 5 40 Td (a b) Tj ET", StandardFonts), 0, 100);
        int unspaced = RightmostInk(RenderContent("BT /F3 10 Tf 5 40 Td (a b) Tj ET", StandardFonts), 0, 100);
        int scaled = RightmostInk(RenderContent("BT /F3 10 Tf 200 Tz 5 40 Td (ab) Tj ET", StandardFonts), 0, 100);
        Assert.InRange(charSpaced - baseline, 4, 6);
        Assert.InRange(wordSpaced - unspaced, 6, 8);
        Assert.True(scaled - baseline > 8);

        RasterImage risen = RenderContent("BT /F1 10 Tf 20 Ts 5 40 Td (X) Tj ET", StandardFonts);
        Assert.Equal(0, Count(risen, IsInk, region: (0, 35, 100, 55)));
        Assert.True(Count(risen, IsInk, region: (0, 58, 100, 72)) > 10);

        RasterImage lines = RenderContent("BT /F1 10 Tf 20 TL 5 80 Td (A) Tj T* (B) Tj (C) ' ET", StandardFonts);
        Assert.True(Count(lines, IsInk, region: (0, 58, 100, 70)) > 10);
        Assert.True(Count(lines, IsInk, region: (0, 38, 100, 50)) > 10);
    }

    [Fact]
    public void Text_Uses_The_Font_Widths_And_Text_Matrix()
    {
        // /Widths makes every glyph 1000 units wide; Tm scales the text 2x.
        PdfDictionary font = D(
            ("Type", N("Font")),
            ("Subtype", N("Type1")),
            ("BaseFont", N("Helvetica")),
            ("FirstChar", I(124)),
            ("LastChar", I(124)),
            ("Widths", A(I(1000))));
        RasterImage raster = RenderContent("BT /W1 10 Tf 2 0 0 2 5 40 Tm (||) Tj ET", _ => [("Font", D(("W1", font)))]);

        int columns = 0;
        for (int x = 0; x < raster.Width; x++)
        {
            bool dark = IsInk(raster.GetPixel(x, 50));
            bool previous = x > 0 && IsInk(raster.GetPixel(x - 1, 50));
            columns += dark && !previous ? 1 : 0;
        }

        Assert.Equal(2, columns);
        Assert.True(Count(raster, IsInk, region: (33, 40, 37, 50)) > 0, "second bar one 20 pt em to the right of the first");
        Assert.True(Count(raster, IsInk, region: (13, 40, 17, 50)) > 0, "first bar centred in its em");
    }

    [Fact]
    public void Unknown_Characters_Draw_A_Box_And_Missing_Fonts_Fall_Back()
    {
        RasterImage box = RenderContent("BT /F1 30 Tf 10 30 Td (\u0001) Tj ET", StandardFonts);
        Assert.True(Count(box, IsInk) > 50);
        AssertWhite(At(box, 18, 40)); // hollow

        RasterImage fallback = RenderContent("BT /NoSuchFont 20 Tf 10 40 Td (OK) Tj ET");
        Assert.True(Count(fallback, IsInk) > 50);
    }

    [Fact]
    public void Repeated_Overlapping_CMap_Ranges_Are_Bounded()
    {
        // ~45,000 ranges of 32,768 codes each: over a billion writes unless the parser counts writes, not entries.
        var cmap = new StringBuilder("1 begincodespacerange <0000> <FFFF> endcodespacerange 45000 beginbfrange\n");
        for (int i = 0; i < 45_000; i++)
        {
            cmap.Append("<0000><7FFF><0041>\n");
        }

        cmap.Append("endbfrange");
        byte[] pdf = PagePdf("BT /F9 12 Tf 10 40 Td (AB) Tj /F8 12 Tf <00010002> Tj ET", writer =>
        {
            PdfIndirectReference toUnicode = writer.WriteObject(new PdfStream(PdfDictionary.Empty, Encoding.ASCII.GetBytes(cmap.ToString())));

            // The same for /W: 20,000 ranges of 30,001 CIDs each.
            PdfArray wArray = A([.. Enumerable.Range(0, 20_000).SelectMany(_ => new PdfObject[] { I(0), I(30_000), I(500) })]);
            PdfDictionary type0 = D(
                ("Type", N("Font")), ("Subtype", N("Type0")), ("BaseFont", N("Wide")),
                ("DescendantFonts", A(D(("Type", N("Font")), ("Subtype", N("CIDFontType2")), ("W", wArray)))));
            PdfDictionary simple = D(("Type", N("Font")), ("Subtype", N("Type1")), ("BaseFont", N("Helvetica")), ("ToUnicode", toUnicode));
            return [("Font", D(("F9", simple), ("F8", type0)))];
        });

        // Termination is what is tested: the parsers charge every write against the work budget, so this renders in
        // well under a second, whereas an unbounded parser would perform over a billion writes. No wall-clock
        // threshold is asserted, so slow or heavily loaded CI machines cannot make the test flaky.
        RasterImage raster = Render(pdf);
        Assert.True(Count(raster, IsInk) > 0);
    }

    // ---- Images ----------------------------------------------------------------------------------------------

    [Fact]
    public void Inline_Images_Are_Painted()
    {
        RasterImage raster = RenderContent("q 50 0 0 50 25 25 cm BI /W 2 /H 1 /CS /RGB /BPC 8 ID ÿ\0\0\0\0ÿ EI Q 0 1 0 rg 0 0 10 10 re f");
        AssertNear(new RgbaColor(255, 0, 0), At(raster, 35, 50));
        AssertNear(new RgbaColor(0, 0, 255), At(raster, 65, 50));
        AssertWhite(At(raster, 50, 80));
        AssertNear(new RgbaColor(0, 255, 0), At(raster, 5, 5)); // the content after EI still runs
    }

    [Fact]
    public void Stencil_Inline_Image_Uses_The_Fill_Color()
    {
        RasterImage raster = RenderContent("1 0 0 rg q 100 0 0 100 0 0 cm BI /W 2 /H 1 /IM true ID @ EI Q");
        AssertNear(new RgbaColor(255, 0, 0), At(raster, 25, 50)); // sample 0 painted
        AssertWhite(At(raster, 75, 50));
    }

    [Fact]
    public void Image_Alpha_From_ExtGState()
    {
        RasterImage raster = RenderContent("/A gs q 100 0 0 100 0 0 cm BI /W 1 /H 1 /CS /G /BPC 8 ID \0 EI Q",
            _ => [("ExtGState", D(("A", D(("ca", new PdfReal(0.5))))))]);
        AssertNear(new RgbaColor(128, 128, 128), At(raster, 50, 50));
    }

    [Fact]
    public void Image_Under_An_Overflowing_Matrix_Is_Skipped_Not_Thrown()
    {
        // The inverse matrix maps pixel centres to NaN, which used to index the image with a negative sample.
        string big = "1" + new string('0', 306);
        string tiny = "0." + new string('0', 305) + "1";
        string content = $"q {big} {big} 0 {tiny} 0 0 cm /Im0 Do Q q {big} 0 {big} {tiny} 0 0 cm /Im0 Do Q 1 0 0 rg 0 0 10 10 re f";
        PdfRendererFuzzTests.AssertRendersSafely(PagePdf(content, PdfRendererFuzzTests.FuzzResources, 100, 100), "NaN image mapping");
        AssertNear(new RgbaColor(255, 0, 0), At(Render(PagePdf(content, PdfRendererFuzzTests.FuzzResources, 100, 100)), 5, 5));
    }

    [Fact]
    public void Indexed_Over_Lab_Scales_Lookup_Bytes_To_The_Lab_Ranges()
    {
        // Entry 0 is (255, 128, 128): L* 100 and a*, b* ~0 (default /Range [-100 100 -100 100]), i.e. white.
        // Entry 1 is (0, 128, 128): L* 0, black. The second space has /Range [0 0 0 0]: a* = b* = 0 whatever the bytes.
        PdfDictionary lab = D(("WhitePoint", A(new PdfReal(0.9505), I(1), new PdfReal(1.089))));
        PdfDictionary flatLab = D(("WhitePoint", A(new PdfReal(0.9505), I(1), new PdfReal(1.089))), ("Range", A(I(0), I(0), I(0), I(0))));
        RasterImage raster = RenderContent(
            "/L1 cs 0 sc 0 0 25 100 re f 1 sc 25 0 25 100 re f /L2 cs 0 sc 50 0 50 100 re f",
            _ =>
            [
                ("ColorSpace", D(
                    ("L1", A(N("Indexed"), A(N("Lab"), lab), I(1), new PdfString(new byte[] { 255, 128, 128, 0, 128, 128 }))),
                    ("L2", A(N("Indexed"), A(N("Lab"), flatLab), I(0), new PdfString(new byte[] { 255, 0, 255 }))))),
            ]);

        RgbaColor light = At(raster, 12, 50);
        Assert.True(light.R > 240 && light.G > 240 && light.B > 240, $"L* 100 is white, got {light}");
        AssertBlack(At(raster, 37, 50));
        AssertNear(new RgbaColor(255, 255, 255), At(raster, 75, 50), 2);
    }

    // ---- Text clipping and the lossless full-page image path -------------------------------------------------

    [Fact]
    public void Clip_Only_Text_Mode_7_Clips_A_Following_Fill()
    {
        RasterImage raster = RenderContent("BT 7 Tr /F2 60 Tf 10 30 Td (H) Tj ET 1 0 0 rg 0 0 100 100 re f", StandardFonts);

        int red = Count(raster, IsRed);
        Assert.True(red is > 100 and < 2500, $"the fill shows only through the glyph ({red} red pixels)");
        Assert.Equal(0, Count(raster, IsDark));                                          // mode 7 paints no glyph itself
        Assert.Equal(0, Count(raster, c => !IsWhite(c), region: (65, 0, 100, 100)));      // nothing right of the H
        Assert.Equal(0, Count(raster, c => !IsWhite(c), region: (0, 80, 100, 100)));      // nor above it
    }

    [Fact]
    public void Text_Clip_Modes_Fill_And_Clip_And_Are_Restored_By_Q()
    {
        // Mode 4 fills (blue) and clips; the green fill inside q ... Q shows through the glyph only.
        RasterImage raster = RenderContent(
            "q BT 4 Tr 0 0 1 rg /F2 60 Tf 10 30 Td (H) Tj ET 0 1 0 rg 0 0 100 100 re f Q 1 0 0 rg 80 80 20 20 re f",
            StandardFonts);
        Assert.True(Count(raster, c => c.G > 180 && c.R < 100 && c.B < 100) > 100, "green through the glyph");
        Assert.Equal(0, Count(raster, c => !IsWhite(c), region: (65, 0, 80, 100)));
        AssertNear(new RgbaColor(255, 0, 0), At(raster, 90, 90)); // after Q the clip is gone

        // A clipping text object with no text-showing operators leaves the clip unchanged.
        // Showing spaces, an empty string, or zero-size text clips everything away (§9.3.6).
        RasterImage unshown = RenderContent("BT 7 Tr ET 1 0 0 rg 0 0 100 100 re f", StandardFonts);
        Assert.Equal(100 * 100, Count(unshown, IsRed));
        RasterImage spacesOnly = RenderContent("BT 7 Tr /F1 12 Tf ( ) Tj ET 1 0 0 rg 0 0 100 100 re f", StandardFonts);
        Assert.Equal(0, Count(spacesOnly, IsRed));
    }

    [Theory]
    [InlineData("BT 7 Tr /F1 12 Tf ( ) Tj ET")]
    [InlineData("BT 7 Tr /F1 12 Tf () Tj ET")]
    [InlineData("BT 7 Tr /F1 0 Tf (H) Tj ET")]
    [InlineData("BT 4 Tr /F1 12 Tf [] TJ ET")]
    [InlineData("BT 7 Tr /F1 12 Tf ( ) ' ET")]
    [InlineData("BT 7 Tr /F1 12 Tf 0 0 () \" ET")]
    public void Clipping_Text_Showing_No_Visible_Glyphs_Clips_Subsequent_Drawing(string textObject)
    {
        RasterImage raster = RenderContent($"{textObject} 1 0 0 rg 0 0 100 100 re f", StandardFonts);
        Assert.Equal(0, Count(raster, IsRed));
    }

    [Theory]
    [InlineData("", "Im0", true)]
    [InlineData("/Norm gs", "Im0", true)]                                        // /BM [/Normal] and /SMask /None are defaults
    [InlineData("/Half gs", "Im0", false)]                                       // /ca < 1
    [InlineData("/Multiply gs", "Im0", false)]                                   // /BM /Multiply
    [InlineData("/MultiplyArray gs", "Im0", false)]                              // /BM [/Multiply /Normal]
    [InlineData("/Soft gs", "Im0", false)]                                       // an ExtGState /SMask
    [InlineData("0 0 50 50 re W n", "Im0", false)]                               // a path clip
    [InlineData("BT 7 Tr /F1 60 Tf 10 30 Td (H) Tj ET", "Im0", false)]          // a text clip
    [InlineData("", "Stencil", false)]                                           // an /ImageMask stencil
    public void Full_Page_Image_Fast_Path_Requires_A_Plain_Graphics_State(string prefix, string image, bool native)
    {
        RasterImage raster = Render(PagePdf($"{prefix} q 100 0 0 100 0 0 cm /{image} Do Q", FastPathResources));
        var expected = native ? (2, 2, PixelFormat.Gray8) : (100, 100, PixelFormat.Rgb24);
        Assert.Equal(expected, (raster.Width, raster.Height, raster.Format));
    }

    // ---- Geometry regressions --------------------------------------------------------------------------------

    [Fact]
    public void Five_Point_Rectangle_Detection_Checks_The_Last_Vertex_And_Alternating_Sides()
    {
        static bool IsRectangle(params (double X, double Y)[] points)
        {
            var path = new Rendering.PdfPath();
            path.MoveTo(points[0].X, points[0].Y);
            foreach ((double x, double y) in points[1..])
            {
                path.LineTo(x, y);
            }

            path.Close();
            return path.TryGetAxisAlignedRectangle(Rendering.PdfMatrix.Identity, out _, out _, out _, out _);
        }

        Assert.True(IsRectangle((0, 0), (10, 0), (10, 10), (0, 10)));
        Assert.True(IsRectangle((0, 0), (10, 0), (10, 10), (0, 10), (0, 0)));
        Assert.False(IsRectangle((0, 0), (10, 0), (10, 10), (0, 10), (5, 5)));   // a notched pentagon
        Assert.False(IsRectangle((0, 0), (10, 0), (10, 10), (10, 0)));           // a zero-area L
        Assert.False(IsRectangle((0, 0), (10, 0), (10, 0), (0, 0)));             // repeated vertices

        // As clips: the notch is excluded, and the zero-area L hides everything.
        RasterImage notched = RenderContent("10 10 m 90 10 l 90 90 l 10 90 l 50 50 l h W n 0 0 100 100 re f");
        AssertWhite(At(notched, 15, 50));
        AssertBlack(At(notched, 70, 50));
        Assert.Equal(0, Count(RenderContent("10 10 m 90 10 l 90 90 l 90 10 l h W n 0 0 100 100 re f"), c => !IsWhite(c)));
    }

    [Fact]
    public void Fractional_Rectangle_Clips_Keep_Partial_Coverage()
    {
        // A clip from x 10.5 to 11.5 covers half of two pixels rather than rounding to one (or zero) whole pixels.
        RasterImage raster = RenderContent("10.5 0 1 100 re W n 0 0 100 100 re f");
        RgbaColor left = At(raster, 10, 50);
        RgbaColor right = At(raster, 11, 50);
        Assert.InRange(left.R, 100, 155);
        Assert.InRange(right.R, 100, 155);
        AssertWhite(At(raster, 12, 50));
    }

    [Fact]
    public void Degenerate_And_Closed_Two_Point_Strokes()
    {
        // A zero-length subpath paints a dot only with round caps.
        Assert.Equal(0, Count(RenderContent("10 w 2 J 50 50 m 50 50 l S"), c => !IsWhite(c)));
        Assert.Equal(0, Count(RenderContent("10 w 0 J 50 50 m 50 50 l S"), c => !IsWhite(c)));
        AssertBlack(At(RenderContent("10 w 1 J 50 50 m 50 50 l S"), 50, 50));

        // A closed two-point path has joins, not caps: projecting caps do not extend it.
        RasterImage closed = RenderContent("10 w 2 J 20 50 m 80 50 l h S");
        AssertBlack(At(closed, 50, 50));
        AssertWhite(At(closed, 16, 50));
        AssertWhite(At(closed, 84, 50));
    }

    // ---- Page geometry and limits ----------------------------------------------------------------------------

    [Fact]
    public void Rotate_Is_Applied_To_Vector_Pages()
    {
        byte[] pdf = PagePdf("0 0 20 20 re f", width: 100, height: 50, pageEntries: ("Rotate", I(90)));
        RasterImage raster = Render(pdf);
        Assert.Equal((50, 100), (raster.Width, raster.Height));
        AssertBlack(raster.GetPixel(5, 5));   // the bottom-left corner is now top-left
        AssertWhite(raster.GetPixel(45, 95));
    }

    [Fact]
    public void Crop_Box_Offsets_The_Drawing()
    {
        byte[] pdf = PagePdf("50 50 10 10 re f", pageEntries: ("CropBox", A(I(40), I(40), I(100), I(100))));
        RasterImage raster = Render(pdf);
        Assert.Equal((60, 60), (raster.Width, raster.Height));
        AssertBlack(raster.GetPixel(15, 45));
        Assert.Equal(100, Count(raster, IsDark));
    }

    [Fact]
    public void Cumulative_Paint_Work_Is_Bounded()
    {
        string content = string.Concat(Enumerable.Repeat("0 0 1000 1000 re f ", 400));
        ImageCodecException ex = Assert.Throws<ImageCodecException>(() => Render(PagePdf(content, width: 1000, height: 1000)));
        Assert.True(ex.IsLimitExceeded, ex.ToString());
        Assert.Contains("cumulative page render work", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Canvas_Size_Is_Bounded_By_The_Limits()
    {
        byte[] pdf = PagePdf("0 0 10 10 re f");
        Assert.Throws<ImageCodecException>(() => Render(pdf, 72, new ImageDecodeLimits { MaxWidth = 50 }));
        Assert.Throws<ImageCodecException>(() => Render(pdf, 72, new ImageDecodeLimits { MaxPixelBufferBytes = 1000 }));
    }

    [Fact]
    public void Nested_Clip_Masks_Count_Against_The_Total_Buffer_Budget()
    {
        // Every nested non-rectangular clip allocates a mask of up to 100 x 100 bytes.
        var limits = new ImageDecodeLimits { MaxTotalPixelBytes = 500_000 };
        const string Triangle = "q 0 0 m 100 0 l 0 100 l h W n ";
        byte[] deep = PagePdf(string.Concat(Enumerable.Repeat(Triangle, 200)) + "0 0 100 100 re f");
        Assert.Throws<ImageCodecException>(() => Render(deep, 72, limits));

        byte[] shallow = PagePdf(string.Concat(Enumerable.Repeat(Triangle, 5)) + "0 0 100 100 re f");
        AssertBlack(At(Render(shallow, 72, limits), 10, 10));
    }

    [Fact]
    public void Huge_Coordinates_And_Degenerate_Matrices_Are_Harmless()
    {
        RasterImage raster = RenderContent(
            "q 0 0 0 0 0 0 cm 0 0 100 100 re f 10 w 0 0 m 100 100 l S Q " +
            "-99999999999999999999 -99999999999999999999 m 99999999999999999999 -99999999999999999999 l 99999999999999999999 99999999999999999999 l h f " +
            "q 1000000000000 0 0 1000000000000 0 0 cm 0 0 1 1 re f 5 w 0 0 m 1 1 l S Q 1 0 0 rg 0 0 10 10 re f");
        AssertNear(new RgbaColor(255, 0, 0), At(raster, 5, 5));
    }

    [Fact]
    public void Deep_Form_Nesting_Is_A_Limit_Violation()
    {
        // Twenty forms, each drawing the next: nesting past the limit is a budget violation, not silently skipped.
        ImageCodecException ex = Assert.Throws<ImageCodecException>(() => RenderContent("/F0 Do", writer =>
        {
            const int Depth = 20;
            var refs = Enumerable.Range(0, Depth).Select(_ => writer.Allocate()).ToArray();
            for (int i = 0; i < Depth; i++)
            {
                string body = i + 1 < Depth ? $"0 0 1 1 re f /F{i + 1} Do" : "0 0 100 100 re f";
                PdfObject resources = i + 1 < Depth ? D(("XObject", D(($"F{i + 1}", refs[i + 1])))) : PdfDictionary.Empty;
                writer.WriteObject(refs[i], new PdfStream(
                    D(("Type", N("XObject")), ("Subtype", N("Form")), ("BBox", A(I(0), I(0), I(100), I(100))), ("Resources", resources)),
                    System.Text.Encoding.ASCII.GetBytes(body)));
            }

            return [("XObject", D(("F0", refs[0])))];
        }));

        Assert.True(ex.IsLimitExceeded);
        Assert.Contains("nested", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>A 2x2 gray image, a stencil, fonts and graphics states for the full-page fast path tests.</summary>
    private static (string Key, PdfObject Value)[] FastPathResources(PdfWriter writer)
    {
        PdfIndirectReference image = writer.WriteObject(new PdfStream(D([.. ImageHeader(2, 2, N("DeviceGray"), 8)]), new byte[] { 0, 64, 128, 255 }));
        PdfIndirectReference stencil = writer.WriteObject(new PdfStream(
            D(("Type", N("XObject")), ("Subtype", N("Image")), ("Width", I(2)), ("Height", I(2)), ("ImageMask", PdfBoolean.True)),
            new byte[] { 0x40, 0x80 }));
        return
        [
            .. StandardFonts(writer),
            ("XObject", D(("Im0", image), ("Stencil", stencil))),
            ("ExtGState", D(
                ("Norm", D(("BM", A(N("Normal"))), ("SMask", N("None")))),
                ("Half", D(("ca", new PdfReal(0.5)))),
                ("Multiply", D(("BM", N("Multiply")))),
                ("MultiplyArray", D(("BM", A(N("Multiply"), N("Normal"))))),
                ("Soft", D(("SMask", D(("Type", N("Mask")), ("S", N("Luminosity")))))))),
        ];
    }
}
