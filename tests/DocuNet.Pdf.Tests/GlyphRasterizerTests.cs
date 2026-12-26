using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Pdf.Rendering;
using Xunit;
using FillRule = DocuNet.Pdf.Rendering.FillRule;
using static DocuNet.Pdf.Tests.RenderTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// <see cref="GlyphRasterizer"/> must give every pixel the opacity, and charge the work, of filling the transformed outline
/// with <see cref="ScanlineRasterizer"/>, however often it reuses what it knows of a glyph.
/// </summary>
public sealed class GlyphRasterizerTests
{
    private const int Size = 96;

    private static readonly PixelRect Canvas = new(0, 0, Size, Size);

    private static readonly PixelRect[] Clips = [Canvas, new(12, 9, 31, 37), new(20, 30, 21, 31)];

    private static readonly float[] Opacities = [1f, 0.5f, 0.3f];

    /// <summary>Transforms without the horizontal offset, which the tests vary.</summary>
    private static readonly PdfMatrix[] Transforms =
    [
        new(0.012, 0, 0, -0.012, 0, 40.7),          // body text
        new(0.025, 0, 0, -0.025, 0, 40),            // on whole pixels: many exact ties
        new(0.003, 0, 0, -0.003, 0, 20.3),          // tiny
        new(0.09, 0, 0, -0.09, 0, 80.1),            // a title
        new(0.02, 0.008, 0.008, -0.02, 0, 35.5),    // rotated
        new(0, 0.02, 0.02, 0, 0, 20),               // a quarter turn
        new(-0.03, 0.001, 0.015, 0.04, 0, 12),      // mirrored and skewed
        new(0.2, 0, 0, -0.2, 0, 120),               // larger than the clip
        new(0.02, 0, 0, 0, 0, 5),                   // collapsed to a line
        new(1e-9, 0, 0, -0.03, 0, 50),              // collapsed to an upright line
        new(0.02, 0, 0, -1e-14, 0, 50.4),           // flatter than any edge
        new(0.012, 0, 0, -0.012, 0, 500),           // below the clip
        new(0.012, 0, 0, -0.012, 0, -3),            // partly above the clip
    ];

    [Theory]
    [InlineData((int)BuiltInFace.Sans)]
    [InlineData((int)BuiltInFace.SansBold)]
    [InlineData((int)BuiltInFace.Mono)]
    [InlineData((int)BuiltInFace.MonoBold)]
    public void Every_Glyph_Is_Filled_Like_Its_Transformed_Outline(int face)
    {
        var glyphs = new GlyphRasterizer(); // one for all, so stale data would show
        var random = new Random(face);
        int filled = 0;
        for (char c = '!'; c <= '~' + 1; c++)
        {
            GlyphOutline glyph = BuiltInFont.GetGlyph((BuiltInFace)face, c);
            foreach (PdfMatrix transform in Transforms)
            {
                foreach (double offset in (double[])[20, 20.25, (random.NextDouble() * 90) - 10, (random.NextDouble() * 90) - 10])
                {
                    PixelRect clip = Clips[random.Next(Clips.Length)];
                    float opacity = Opacities[random.Next(Opacities.Length)];
                    filled += AssertSame(glyphs, glyph, transform with { E = offset }, clip, opacity) ? 1 : 0;
                }
            }
        }

        Assert.True(filled > 4000, $"only {filled} glyphs were filled");
        Assert.True(glyphs.ExactRowCount > 100, $"only {glyphs.ExactRowCount} rows needed the exact order");
    }

    [Fact]
    public void Glyphs_On_One_Line_Share_A_Scan()
    {
        var glyphs = new GlyphRasterizer();
        GlyphOutline e = BuiltInFont.GetGlyph(BuiltInFace.Sans, 'e');
        for (int i = 0; i < 50; i++)
        {
            Assert.True(AssertSame(glyphs, e, Transforms[0] with { E = i * 1.37 }, Canvas, 1));
        }

        Assert.Equal(1, glyphs.ScanCount);
        PdfMatrix m = Transforms[0] with { E = 10 };
        AssertSame(glyphs, e, m, new PixelRect(5, 0, 50, Size), 1); // the same rows
        Assert.Equal(1, glyphs.ScanCount);

        AssertSame(glyphs, e, m, new PixelRect(0, 0, Size, 38), 1); // cuts the glyph
        AssertSame(glyphs, e, m with { F = Math.BitIncrement(m.F) }, Canvas, 1); // another line
        AssertSame(glyphs, e, m with { D = -0.013 }, Canvas, 1); // another size
        AssertSame(glyphs, e, m with { C = 0.001 }, Canvas, 1); // slanted
        AssertSame(glyphs, BuiltInFont.GetGlyph(BuiltInFace.SansBold, 'e'), m, Canvas, 1);
        Assert.Equal(6, glyphs.ScanCount);
    }

    [Fact]
    public void Glyphs_Beyond_The_Limits_Are_Refused_Untouched()
    {
        var glyphs = new GlyphRasterizer();
        GlyphOutline glyph = BuiltInFont.GetGlyph(BuiltInFace.Sans, 'g');
        var tall = new PixelRect(0, 0, Size, 4000);
        PdfMatrix[] refused =
        [
            new(0.012, 0, 0, -0.5, 10, 700),    // more rows than a scan keeps
            new(0.012, 0, 0, -0.012, 1e8, 40),  // too far right for its rounding
            new(0.012, 0, 0, -0.012, 10, -1e8), // too far up
            new(1e6, 0, 0, -0.012, 10, 40),     // too wide
            new(1e306, 0, 1e306, 0, 10, 40),    // infinite
        ];
        foreach (PdfMatrix m in refused)
        {
            RenderBudget budget = Budget();
            Assert.False(glyphs.TryFill(glyph, m, tall, budget, new Recorder(new byte[1], 1)), $"{m} was accepted");
            Assert.Equal(0, budget.Work);
        }

        Assert.True(AssertSame(glyphs, glyph, Transforms[0] with { E = 10 }, Canvas, 1)); // a refused scan leaves nothing behind
    }

    [Fact]
    public void A_Glyph_That_Ends_Before_The_Last_Row_Is_Refused()
    {
        // The clip cuts off the dot of the exclamation mark and leaves empty rows below its stem, which cost no work.
        var glyphs = new GlyphRasterizer();
        GlyphOutline glyph = BuiltInFont.GetGlyph(BuiltInFace.Sans, '!');
        PdfMatrix m = new(0.1, 0, 0, -0.1, 10, 80);

        Assert.True(AssertSame(glyphs, glyph, m, Canvas, 1));
        Assert.False(AssertSame(glyphs, glyph, m, new PixelRect(0, 0, Size, 70), 1));
        Assert.True(AssertSame(glyphs, glyph, m, new PixelRect(0, 0, Size, 60), 1));
    }

    [Fact]
    public void Glyphs_Beyond_The_Limits_Are_Still_Drawn()
    {
        RasterImage raster = RenderContent("BT /F1 900 Tf -200 -250 Td (H) Tj ET", StandardFonts);
        Assert.True(Count(raster, p => p.R < 128) > 500);

        raster = Render(PagePdf("BT /F1 900 Tf 10 10 Td (H) Tj ET", StandardFonts, 700, 700));
        Assert.True(Count(raster, p => p.R < 128) > 50_000);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(30)]
    [InlineData(2000)]
    [InlineData(4000)]
    [InlineData(6000)]
    public void The_Work_Limit_Is_Hit_At_The_Same_Row(long room)
    {
        GlyphOutline glyph = BuiltInFont.GetGlyph(BuiltInFace.Sans, '&');
        PdfMatrix m = Transforms[3] with { E = 10 };
        RenderBudget expectedBudget = Budget(), actualBudget = Budget();
        expectedBudget.AddWork(expectedBudget.MaxWork - room);
        actualBudget.AddWork(actualBudget.MaxWork - room);
        byte[] expected = new byte[Size * Size], actual = new byte[Size * Size];

        var expectedError = Assert.Throws<ImageCodecException>(() => FillOutline(glyph, m, Canvas, expectedBudget, new Recorder(expected, 1)));
        var actualError = Assert.Throws<ImageCodecException>(() => new GlyphRasterizer().TryFill(glyph, m, Canvas, actualBudget, new Recorder(actual, 1)));

        Assert.Equal(expectedError.Message, actualError.Message);
        Assert.Equal(expectedBudget.Work, actualBudget.Work);
        Assert.Equal(expected, actual);
        Assert.Equal(room == 6000, Array.Exists(actual, v => v > 0));
    }

    [Fact]
    public void Cancellation_Is_Seen_Between_Rows()
    {
        using var source = new CancellationTokenSource();
        var budget = new RenderBudget(ImageDecodeLimits.Default, Size * Size, source.Token);
        byte[] alphas = new byte[Size * Size];
        var glyphs = new GlyphRasterizer();
        GlyphOutline glyph = BuiltInFont.GetGlyph(BuiltInFace.Sans, 'H');
        PdfMatrix m = Transforms[3] with { E = 10 };

        Assert.Throws<OperationCanceledException>(() => glyphs.TryFill(glyph, m, Canvas, budget, new Recorder(alphas, 1, source)));

        Assert.Single(Enumerable.Range(0, Size), y => alphas.AsSpan(y * Size, Size).ContainsAnyExcept((byte)0));
        Assert.True(AssertSame(glyphs, glyph, m, Canvas, 1)); // the row left behind does not show in the next glyph
    }

    [Theory]
    [InlineData(-500)]
    [InlineData(500)]
    public void Glyphs_Beside_The_Clip_Are_Not_Scanned(double offset)
    {
        var glyphs = new GlyphRasterizer();
        GlyphOutline glyph = BuiltInFont.GetGlyph(BuiltInFace.Sans, '&');
        for (int i = 0; i < 50; i++)
        {
            Assert.True(AssertSame(glyphs, glyph, Transforms[3] with { E = offset, F = 80 + (i * 0.01) }, Canvas, 1)); // never the same scan
        }

        Assert.Equal(0, glyphs.ScanCount);
        PdfMatrix m = Transforms[3] with { E = offset };
        Assert.True(AssertSame(glyphs, glyph, m, Canvas, 1));
        Assert.True(AssertSame(glyphs, glyph, m with { E = 10 }, Canvas, 1)); // the placed glyph is not taken for a scanned one
        Assert.Equal(1, glyphs.ScanCount);
        Assert.True(AssertSame(glyphs, glyph, m, Canvas, 1)); // a scan that exists is kept
        Assert.True(AssertSame(glyphs, glyph, m with { E = 20 }, Canvas, 1));
        Assert.Equal(1, glyphs.ScanCount);
    }

    [Fact]
    public void Glyphs_Beside_The_Clip_Are_Charged_And_Cancelled()
    {
        var glyphs = new GlyphRasterizer();
        GlyphOutline glyph = BuiltInFont.GetGlyph(BuiltInFace.Sans, '&');
        PdfMatrix m = Transforms[3] with { E = 500 };
        var recorder = new Recorder(new byte[Size * Size], 1);

        RenderBudget budget = Budget();
        budget.AddWork(budget.MaxWork - (3 * glyph.Polygons.Count));
        for (int i = 0; i < 3; i++)
        {
            Assert.True(glyphs.TryFill(glyph, m with { F = 80 + i }, Canvas, budget, recorder));
        }

        Assert.Throws<ImageCodecException>(() => glyphs.TryFill(glyph, m, Canvas, budget, recorder));

        var cancelled = new RenderBudget(ImageDecodeLimits.Default, Size * Size, new CancellationToken(canceled: true));
        Assert.Throws<OperationCanceledException>(() => glyphs.TryFill(glyph, m, Canvas, cancelled, recorder));
        Assert.Equal(0, glyphs.ScanCount);
    }

    [Fact]
    public void A_Cancelled_Scan_Is_Not_Reused()
    {
        var builder = new GlyphScanBuilder();
        var scan = new GlyphScan();
        GlyphOutline glyph = BuiltInFont.GetGlyph(BuiltInFace.Sans, '&');
        PdfMatrix m = Transforms[3] with { E = 10 };

        Assert.True(builder.TryPlace(scan, glyph, m, Canvas));
        Assert.Throws<OperationCanceledException>(() => builder.TryBuild(scan, glyph, m, new CancellationToken(canceled: true)));
        Assert.False(scan.IsFor(glyph, m, Canvas));

        Assert.True(builder.TryPlace(scan, glyph, m, Canvas));
        Assert.True(builder.TryBuild(scan, glyph, m, CancellationToken.None));
        Assert.True(scan.IsFor(glyph, m, Canvas));
    }

    [Fact]
    public void A_Clip_Between_Disconnected_Components_Skips_Scanlines()
    {
        // A tall ':' whose two dots straddle a vertical clip band leaves no edges in the clip.
        var builder = new GlyphScanBuilder();
        var scan = new GlyphScan();
        GlyphOutline colon = BuiltInFont.GetGlyph(BuiltInFace.Sans, ':');
        var m = new PdfMatrix(0.2, 0, 0, -0.2, 10, 120);

        (double yMin, double yMax)[] ranges = colon.Polygons
            .Select(p =>
            {
                Polyline t = p.Transform(m);
                double minY = double.MaxValue, maxY = double.MinValue;
                for (int i = 0; i < t.Count; i++)
                {
                    minY = Math.Min(minY, t.Y(i));
                    maxY = Math.Max(maxY, t.Y(i));
                }

                return (minY, maxY);
            })
            .OrderBy(r => r.minY)
            .ToArray();

        Assert.Equal(2, ranges.Length);
        int gapTop = (int)Math.Ceiling(ranges[0].yMax) + 1;
        int gapBottom = (int)Math.Floor(ranges[1].yMin) - 1;
        Assert.True(gapBottom - gapTop >= 10, $"Expected a vertical gap between ':' dots, got [{gapTop}, {gapBottom})");
        var gapClip = new PixelRect(0, gapTop, Size, gapBottom);

        Assert.True(builder.TryPlace(scan, colon, m, gapClip));
        Assert.True(builder.TryBuild(scan, colon, m, CancellationToken.None));
        Assert.True(scan.Edges.IsEmpty);
        Assert.Equal(0, scan.LineCount);
        Assert.True(scan.IsFor(colon, m, gapClip));

        var glyphs = new GlyphRasterizer();
        Assert.True(AssertSame(glyphs, colon, m, gapClip, 1f));
    }

    [Fact]
    public void Drawing_Glyphs_Again_Allocates_Nothing()
    {
        var glyphs = new GlyphRasterizer();
        RenderBudget budget = Budget();
        var target = new Recorder(new byte[Size * Size], 1);
        DrawLines(glyphs, budget, target); // grows the buffers

        long before = GC.GetAllocatedBytesForCurrentThread();
        DrawLines(glyphs, budget, target);

        long perGlyph = (GC.GetAllocatedBytesForCurrentThread() - before) / (20 * 94);
        Assert.True(perGlyph < 16, $"{perGlyph} bytes allocated per glyph");
    }

    /// <summary>Draws the printable characters 20 times, at another place each time.</summary>
    private static void DrawLines(GlyphRasterizer glyphs, RenderBudget budget, Recorder target)
    {
        for (int i = 0; i < 20 * 94; i++)
        {
            PdfMatrix m = Transforms[0] with { E = 10 + (i * 0.017), F = 30 + (i / 94 % 4) };
            glyphs.TryFill(BuiltInFont.GetGlyph(BuiltInFace.Sans, (char)('!' + (i % 94))), m, Canvas, budget, target);
        }
    }

    /// <summary>Fills the glyph both ways. False when the glyph rasterizer refused it.</summary>
    private static bool AssertSame(GlyphRasterizer glyphs, GlyphOutline glyph, PdfMatrix m, PixelRect clip, float opacity)
    {
        byte[] expected = new byte[Size * Size], actual = new byte[Size * Size];
        RenderBudget expectedBudget = Budget(), actualBudget = Budget();
        if (!glyphs.TryFill(glyph, m, clip, actualBudget, new Recorder(actual, opacity)))
        {
            Assert.Equal(0, actualBudget.Work);
            Assert.DoesNotContain(actual, v => v != 0);
            return false;
        }

        FillOutline(glyph, m, clip, expectedBudget, new Recorder(expected, opacity));
        Assert.True(expected.AsSpan().SequenceEqual(actual), $"{m} in {clip} with opacity {opacity}: pixels differ");
        Assert.True(expectedBudget.Work == actualBudget.Work, $"{m} in {clip}: work {actualBudget.Work} instead of {expectedBudget.Work}");
        return true;
    }

    private static void FillOutline(GlyphOutline glyph, PdfMatrix m, PixelRect clip, RenderBudget budget, Recorder target)
    {
        budget.AddWork(glyph.Polygons.Count);
        new ScanlineRasterizer().Fill(glyph.Polygons.ConvertAll(p => p.Transform(m)), FillRule.NonZero, clip, budget, target);
    }

    private static RenderBudget Budget() => new(ImageDecodeLimits.Default, canvasPixels: Size * Size);

    /// <summary>Keeps the opacity of every pixel, and cancels <paramref name="Cancel"/> with the first row.</summary>
    private readonly record struct Recorder(byte[] Alphas, float Opacity, CancellationTokenSource? Cancel = null) : IGlyphCoverageSink
    {
        public int AlphaAt(int y, int x, float coverage) => (int)((coverage * Opacity * 255) + 0.5f);

        public void AddRow(int y, int x0, ReadOnlySpan<float> coverage)
        {
            for (int i = 0; i < coverage.Length; i++)
            {
                Alphas[(y * Size) + x0 + i] = (byte)AlphaAt(y, x0 + i, coverage[i]);
            }

            Cancel?.Cancel();
        }
    }
}
