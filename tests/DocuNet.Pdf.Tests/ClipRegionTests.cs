using System.Globalization;
using System.Text;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Pdf.Rendering;
using Xunit;
using FillRule = DocuNet.Pdf.Rendering.FillRule;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;
using static DocuNet.Pdf.Tests.RenderTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// Rectangular clips with fractional edges share their equal rows. Their coverage must be what scan-converting the whole
/// area gives; adding a redundant vertex to one side of the rectangle selects that general path without changing its shape.
/// </summary>
public sealed class ClipRegionTests
{
    private static readonly PixelRect Canvas = new(0, 0, 90, 70);

    [Fact]
    public void Fractional_Rectangles_Have_The_Coverage_Of_The_General_Path()
    {
        var random = new Random(1);
        for (int i = 0; i < 400; i++)
        {
            ClipRegion shared = ClipRegion.FromRectangle(Canvas);
            ClipRegion general = shared;
            if (i % 4 == 0)
            {
                // Inside a region that has a plain mask already.
                List<Polyline> triangle = Polygon((-5, -9), (140, 3), (2, 95));
                shared = Intersect(shared, triangle);
                general = Intersect(general, triangle);
            }

            for (int depth = 0; depth < 4; depth++)
            {
                (double x0, double x1) = Side(random, Canvas.X1);
                (double y0, double y1) = Side(random, Canvas.Y1);
                FillRule rule = random.Next(2) == 0 ? FillRule.NonZero : FillRule.EvenOdd;
                shared = Intersect(shared, Rectangle(x0, y0, x1, y1, random.Next(3)), rule);
                general = Intersect(general, WithRedundantVertex(x0, y0, x1, y1), rule);
                AssertSameCoverage(general, shared);

                if (random.Next(3) == 0)
                {
                    var pixels = new PixelRect(random.Next(20), random.Next(20), random.Next(40, 95), random.Next(40, 75));
                    shared = shared.IntersectRectangle(pixels, NewBudget());
                    general = general.IntersectRectangle(pixels, NewBudget());
                    AssertSameCoverage(general, shared);
                }
            }
        }
    }

    [Fact]
    public void Slightly_Slanted_Rectangles_Are_Scan_Converted_Row_By_Row()
    {
        // The right side drifts by a third of a pixel, so its coverage changes from the top to the bottom.
        ClipRegion region = Intersect(ClipRegion.FromRectangle(Canvas), Polygon((10.5, 5.5), (60.4, 5.5), (60.7, 65.5), (10.5, 65.5)));
        Assert.True(region.Coverage(60, 10) < region.Coverage(60, 60));
        Assert.Equal(128, region.Coverage(10, 30));

        // Too little to see, but still not the same coverage in every row.
        (double, double)[] corners = [(10.5, 5.5), (60.498, 5.5), (60.506, 65.5), (10.5, 65.5)];
        ClipRegion general = Intersect(ClipRegion.FromRectangle(Canvas), Polygon([.. corners, (10.5, 40)]));
        AssertSameCoverage(general, Intersect(ClipRegion.FromRectangle(Canvas), Polygon(corners)));
        Assert.NotEqual(general.Coverage(60, 6), general.Coverage(60, 64));
    }

    [Fact]
    public void A_Rectangle_That_Covers_The_Region_Returns_It_Unchanged_And_Uncharged()
    {
        var budget = new RenderBudget(new ImageDecodeLimits { MaxTotalPixelBytes = 1 }, canvasPixels: 1);
        ClipRegion canvas = ClipRegion.FromRectangle(Canvas);
        ClipRegion triangle = Intersect(canvas, Polygon((3, 3), (80, 9), (9, 60)));
        foreach (ClipRegion region in new[] { canvas, triangle })
        {
            Assert.Same(region, region.IntersectPath(Rectangle(-0.5, 0, 90.25, 70, 0), FillRule.EvenOdd, new ScanlineRasterizer(), budget));
        }
    }

    [Fact]
    public void Empty_And_Outside_Rectangles_Hide_Everything()
    {
        ClipRegion canvas = ClipRegion.FromRectangle(Canvas);
        Assert.True(Intersect(canvas, Rectangle(90.5, 10.5, 200.5, 60.5, 0)).IsEmpty);
        Assert.True(Intersect(canvas, Rectangle(10.5, -80.5, 60.5, -0.5, 0)).IsEmpty);

        ClipRegion line = Intersect(canvas, Rectangle(10.5, 5.5, 10.5, 60.5, 0)); // no width
        for (int y = 0; y < Canvas.Y1; y++)
        {
            Assert.Equal(0, line.Coverage(10, y));
        }
    }

    [Fact]
    public void The_Charge_Follows_The_Rows_That_Are_Computed()
    {
        var page = new PixelRect(0, 0, 1000, 1000);
        List<Polyline> rectangle = Rectangle(10.3, 10.3, 980.6, 980.6, 0);

        // One clip is far cheaper than its area, in memory as in work.
        var small = new RenderBudget(new ImageDecodeLimits { MaxTotalPixelBytes = 20_000 }, canvasPixels: 1);
        Assert.False(ClipRegion.FromRectangle(page).IntersectPath(rectangle, FillRule.NonZero, new ScanlineRasterizer(), small).IsRectangular);

        // It is not free: endless clips still exhaust the work budget, after at least the thousands a real page may have.
        // The memory limit is lifted here so that only the work can stop the loop.
        int simple = CountUntilLimit(ClipRegion.FromRectangle(page), rectangle);
        Assert.InRange(simple, 10_000, 100_000);

        // A region with a plain mask is still charged for its whole area.
        ClipRegion triangle = Intersect(ClipRegion.FromRectangle(page), Polygon((0, 0), (1000, 3), (3, 1000)));
        Assert.InRange(CountUntilLimit(triangle, rectangle), 50, 500);
    }

    [Fact]
    public void Sharing_Rows_Honours_Cancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var budget = new RenderBudget(ImageDecodeLimits.Default, canvasPixels: 1, cancellation.Token);
        Assert.ThrowsAny<OperationCanceledException>(() => ClipRegion.FromRectangle(Canvas).IntersectPath(
            Rectangle(10.5, 10.5, 60.5, 60.5, 0), FillRule.NonZero, new ScanlineRasterizer(), budget));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(270)]
    public void Pages_Look_The_Same_Through_Shared_And_Plain_Masks(int rotation)
    {
        // {0}..{2}: rectangles written as "re", or with a redundant vertex.
        const string Content =
            "q {0} W n 0 0 100 100 re f Q " +
            "q {1} W* n {2} W n 1 0 0 rg 0 0 100 100 re f Q " +
            "q 0 1 -1 0 100 0 cm {1} W n 0 0 1 rg 3 3 90 90 re f Q " +
            "q {2} W n BT 7 Tr /F1 60 Tf 12 30 Td (HO) Tj ET {1} W n 0 1 0 rg 0 0 100 100 re f Q " +
            "q {0} W n BT 0 Tr /F1 30 Tf 5 50 Td (clip) Tj ET Q";
        (double X, double Y, double Width, double Height)[] rectangles = [(5.3, 60.2, 88.9, 33.3), (90.7, 88.1, -70.3, -60.9), (-4.1, 20.6, 80.2, 55.5)];
        RasterImage shared = RenderPage(r => Format($"{r.X} {r.Y} {r.Width} {r.Height} re"));
        RasterImage plain = RenderPage(r => Format(
            $"{r.X} {r.Y} m {r.X + (r.Width / 2)} {r.Y} l {r.X + r.Width} {r.Y} l {r.X + r.Width} {r.Y + r.Height} l {r.X} {r.Y + r.Height} l h"));
        Assert.True(plain.ReadOnlyData.SequenceEqual(shared.ReadOnlyData));
        Assert.True(Count(shared, c => c.R != c.G) > 1000);

        RasterImage RenderPage(Func<(double X, double Y, double Width, double Height), string> path)
        {
            object[] paths = [.. rectangles.Select(path)];
            string content = string.Format(CultureInfo.InvariantCulture, Content, paths);
            return Render(PagePdf(content, StandardFonts, pageEntries: ("Rotate", I(rotation))), 110);
        }
    }

    [Fact]
    public void A_Page_Sized_Clip_Around_Every_Object_Stays_Within_The_Work_Budget()
    {
        // 300 full-area masks of 1001 x 1001 pixels would exceed the budget.
        var content = new StringBuilder();
        for (int i = 0; i < 300; i++)
        {
            content.Append(CultureInfo.InvariantCulture, $"q 0.000008871 0 1000.32 1000.32 re W* n {i * 3} 500 2 2 re f Q\n");
        }

        RasterImage raster = Render(PagePdf(content.ToString(), width: 1000.32, height: 1000.32));
        Assert.Equal(300 * 4, Count(raster, IsDark));
    }

    private static int CountUntilLimit(ClipRegion region, List<Polyline> rectangle)
    {
        var budget = new RenderBudget(new ImageDecodeLimits { MaxTotalPixelBytes = long.MaxValue }, canvasPixels: 1);
        var rasterizer = new ScanlineRasterizer();
        int count = 0;
        ImageCodecException ex = Assert.Throws<ImageCodecException>(() =>
        {
            for (; count < 1_000_000; count++)
            {
                region.IntersectPath(rectangle, FillRule.NonZero, rasterizer, budget);
            }
        });
        Assert.Contains("cumulative page render work", ex.Message, StringComparison.Ordinal);
        return count;
    }

    private static RenderBudget NewBudget() => new(ImageDecodeLimits.Default, canvasPixels: 1);

    private static ClipRegion Intersect(ClipRegion region, List<Polyline> polygons, FillRule rule = FillRule.NonZero) =>
        region.IntersectPath(polygons, rule, new ScanlineRasterizer(), NewBudget());

    /// <summary>Two coordinates in any order: mostly fractional, some whole, some outside the canvas.</summary>
    private static (double A, double B) Side(Random random, int size)
    {
        double a = (random.NextDouble() * size * 0.6) - (size * 0.1);
        double b = a + (random.NextDouble() * size);
        a = random.Next(4) == 0 ? Math.Round(a) : a;
        b = random.Next(4) == 0 ? Math.Round(b) : b;
        return random.Next(2) == 0 ? (a, b) : (b, a);
    }

    private static List<Polyline> Rectangle(double x0, double y0, double x1, double y1, int form) => form switch
    {
        0 => Polygon((x0, y0), (x1, y0), (x1, y1), (x0, y1)),
        1 => Polygon((x0, y0), (x0, y1), (x1, y1), (x1, y0)),
        _ => Polygon((x0, y0), (x0, y1), (x1, y1), (x1, y0), (x0, y0)),
    };

    private static List<Polyline> WithRedundantVertex(double x0, double y0, double x1, double y1) =>
        Polygon((x0, y0), ((x0 + x1) / 2, y0), (x1, y0), (x1, y1), (x0, y1));

    private static List<Polyline> Polygon(params (double X, double Y)[] points)
    {
        var polygon = new Polyline { Closed = true };
        foreach ((double x, double y) in points)
        {
            polygon.Add(x, y);
        }

        return [polygon];
    }

    private static void AssertSameCoverage(ClipRegion expected, ClipRegion actual)
    {
        for (int y = Canvas.Y0; y < Canvas.Y1; y++)
        {
            for (int x = Canvas.X0; x < Canvas.X1; x++)
            {
                Assert.True(expected.Coverage(x, y) == actual.Coverage(x, y), $"({x}, {y}): {expected.Coverage(x, y)} != {actual.Coverage(x, y)}");
            }
        }
    }

    private static string Format(FormattableString value) => FormattableString.Invariant(value);
}

/// <summary>Reads single pixels of a region, which only tests need.</summary>
file static class ClipRegionPixels
{
    /// <summary>The coverage (0–255) of pixel <c>(x, y)</c>.</summary>
    public static byte Coverage(this ClipRegion region, int x, int y)
    {
        PixelRect bounds = region.Bounds;
        if (x < bounds.X0 || x >= bounds.X1 || y < bounds.Y0 || y >= bounds.Y1)
        {
            return 0;
        }

        return region.IsRectangular ? (byte)255 : region.MaskRow(y)[x - bounds.X0];
    }
}
