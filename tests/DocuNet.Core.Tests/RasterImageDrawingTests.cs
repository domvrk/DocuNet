using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

public sealed class RasterImageDrawingTests
{
    private static readonly RgbaColor Red = new(255, 0, 0);
    private static readonly RgbaColor Blue = new(0, 0, 255);

    public static TheoryData<PixelFormat> Formats => new(Enum.GetValues<PixelFormat>());

    // ---------------------------------------------------------------- Draw & sealing

    [Fact]
    public void Draw_Returns_A_Copy_And_Leaves_The_Source_Unchanged()
    {
        RasterImage source = FilterTestSupport.Tagged(White(10, 8, PixelFormat.Rgba32));
        byte[] before = source.ReadOnlyData.ToArray();
        RasterImage result = source.Draw(c => c.FillRectangle(0, 0, 5, 5, Red));

        Assert.NotSame(source, result);
        Assert.Equal(before, source.ReadOnlyData.ToArray());
        Assert.Equal(Red, result.GetPixel(0, 0));
        FilterTestSupport.AssertKeepsMetadata(source, result);
    }

    [Fact]
    public void Canvas_Is_Sealed_After_Draw_Returns()
    {
        RasterCanvas? kept = null;
        RasterImage result = White(6, 6, PixelFormat.Rgb24).Draw(c =>
        {
            kept = c;
            Assert.Same(c, c.FillRectangle(0, 0, 1, 1, Red));
        });

        byte[] snapshot = result.ReadOnlyData.ToArray();
        Assert.NotNull(kept);
        Assert.Equal(6, kept.Width);
        Assert.Equal(PixelFormat.Rgb24, kept.Format);
        Assert.Throws<ObjectDisposedException>(() => kept.FillRectangle(0, 0, 6, 6, Blue));
        Assert.Throws<ObjectDisposedException>(() => kept.Clear(Blue));
        Assert.Throws<ObjectDisposedException>(() => kept.DrawLine(0, 0, 5, 5, Blue));
        Assert.Throws<ObjectDisposedException>(() => kept.DrawText("x", 0, 0, 10, Blue));
        Assert.Throws<ObjectDisposedException>(() => kept.DrawImage(result));
        Assert.Throws<ObjectDisposedException>(() => kept.FillLinearGradient(0, 0, 1, 1, [new GradientStop(0, Red)]));
        Assert.Equal(snapshot, result.ReadOnlyData.ToArray());
    }

    [Fact]
    public void Canvas_Is_Sealed_When_The_Callback_Throws()
    {
        RasterCanvas? kept = null;
        Assert.Throws<InvalidOperationException>(() => White(3, 3, PixelFormat.Gray8).Draw(c =>
        {
            kept = c;
            throw new InvalidOperationException("boom");
        }));
        Assert.Throws<ObjectDisposedException>(() => kept!.FillEllipse(1, 1, 1, 1, Red));
    }

    [Fact]
    public void Calls_Chain_On_The_Same_Canvas()
    {
        RasterImage result = White(20, 20, PixelFormat.Rgba32).Draw(c =>
        {
            RasterCanvas chained = c.Clear(Blue)
                .FillRectangle(1, 1, 2, 2, Red)
                .DrawRectangle(5, 5, 4, 4, Red)
                .FillRoundedRectangle(1, 10, 6, 6, 2, Red)
                .DrawRoundedRectangle(10, 10, 6, 6, 2, Red)
                .DrawLine(0, 19, 19, 19, Red)
                .DrawPolyline([(0, 0), (5, 5)], Red)
                .FillEllipse(15, 3, 2, 2, Red)
                .DrawEllipse(15, 3, 3, 3, Red)
                .FillCircle(3, 3, 1, Red)
                .DrawCircle(3, 3, 2, Red)
                .FillPolygon([(0, 0), (3, 0), (0, 3)], Red)
                .DrawPolygon([(0, 0), (3, 0), (0, 3)], Red)
                .FillLinearGradient(0, 0, 20, 0, [new GradientStop(0, Red), new GradientStop(1, Blue)], 0, 0, 2, 2)
                .FillRadialGradient(10, 10, 5, [new GradientStop(0, Red)], 9, 9, 2, 2)
                .DrawText("Hi", 2, 2, 8, Red)
                .DrawImage(White(2, 2, PixelFormat.Gray8), AnchorPosition.BottomRight);
            Assert.Same(c, chained);
        });
        Assert.Equal(RgbaColor.White, result.GetPixel(19, 19));
    }

    [Fact]
    public void Clear_Replaces_Every_Pixel_Without_Blending()
    {
        RasterImage rgba = White(5, 5, PixelFormat.Rgba32).Draw(c => c.Clear(new RgbaColor(10, 20, 30, 40)));
        Assert.All(FilterTestSupport.Pixels(rgba), p => Assert.Equal(new RgbaColor(10, 20, 30, 40), p));

        RasterImage transparent = White(5, 5, PixelFormat.Rgba32).Draw(c => c.Clear(new RgbaColor(10, 20, 30, 0)));
        Assert.All(transparent.ReadOnlyData.ToArray(), b => Assert.Equal(0, b));

        RasterImage mono = White(13, 3, PixelFormat.Mono1).Draw(c => c.Clear(RgbaColor.Black));
        Assert.All(FilterTestSupport.Pixels(mono), p => Assert.Equal(RgbaColor.Black, p));
        RasterImage monoWhite = mono.Draw(c => c.Clear(RgbaColor.White));
        Assert.All(FilterTestSupport.Pixels(monoWhite), p => Assert.Equal(RgbaColor.White, p));
        RasterImageLayoutTests.AssertMono1PaddingIsZero(monoWhite);
    }

    // ---------------------------------------------------------------- Rectangles

    [Fact]
    public void Integer_Rectangle_Covers_Exactly_Its_Pixels()
    {
        RasterImage result = White(12, 10, PixelFormat.Rgba32).Draw(c => c.FillRectangle(2, 3, 4, 5, Red));
        AssertRegion(result, (x, y) => x is >= 2 and < 6 && y is >= 3 and < 8 ? Red : RgbaColor.White);
    }

    [Fact]
    public void Half_Pixel_Rectangle_Edges_Are_Anti_Aliased()
    {
        RasterImage result = Transparent(6, 6).Draw(c => c.FillRectangle(1.5, 1, 3, 2, Red));
        Assert.Equal(new RgbaColor(255, 0, 0, 128), result.GetPixel(1, 1));
        Assert.Equal(Red, result.GetPixel(2, 1));
        Assert.Equal(Red, result.GetPixel(3, 2));
        Assert.Equal(new RgbaColor(255, 0, 0, 128), result.GetPixel(4, 2));
        Assert.Equal(RgbaColor.Transparent, result.GetPixel(5, 1));
        Assert.Equal(RgbaColor.Transparent, result.GetPixel(2, 3));

        // A quarter pixel vertically: 4 of 16 sample rows.
        RasterImage quarter = Transparent(3, 3).Draw(c => c.FillRectangle(0, 0.75, 3, 0.25, Red));
        Assert.Equal(new RgbaColor(255, 0, 0, 64), quarter.GetPixel(1, 0));
    }

    [Fact]
    public void Rectangle_Outline_Is_Centered_With_Square_Corners()
    {
        RasterImage result = White(12, 12, PixelFormat.Rgb24).Draw(c => c.DrawRectangle(2, 2, 8, 6, Red, strokeWidth: 2));
        // Outer edge 1..11 x 1..9, inner 3..9 x 3..7.
        AssertRegion(result, (x, y) =>
        {
            bool outer = x is >= 1 and < 11 && y is >= 1 and < 9;
            bool inner = x is >= 3 and < 9 && y is >= 3 and < 7;
            return outer && !inner ? Red : RgbaColor.White;
        });

        // A stroke wider than the rectangle fills it.
        RasterImage thick = White(12, 12, PixelFormat.Rgb24).Draw(c => c.DrawRectangle(4, 4, 2, 2, Red, strokeWidth: 4));
        AssertRegion(thick, (x, y) => x is >= 2 and < 8 && y is >= 2 and < 8 ? Red : RgbaColor.White);
    }

    [Fact]
    public void Rounded_Rectangle_Cuts_Its_Corners()
    {
        RasterImage result = Transparent(40, 30).Draw(c => c.FillRoundedRectangle(5, 5, 30, 20, 8, Red));
        Assert.Equal(RgbaColor.Transparent, result.GetPixel(5, 5));
        Assert.Equal(RgbaColor.Transparent, result.GetPixel(34, 24));
        Assert.Equal(Red, result.GetPixel(20, 15));
        Assert.Equal(Red, result.GetPixel(5, 15));
        Assert.Equal(Red, result.GetPixel(20, 5));

        double expected = (30 * 20) - ((4 - Math.PI) * 8 * 8);
        Assert.InRange(CoverageSum(result), expected - 1.5, expected + 1.5);

        // A zero radius is a plain rectangle; a huge radius is clamped to a stadium.
        RasterImage square = Transparent(10, 10).Draw(c => c.FillRoundedRectangle(2, 2, 6, 6, 0, Red));
        Assert.Equal(Transparent(10, 10).Draw(c => c.FillRectangle(2, 2, 6, 6, Red)).ReadOnlyData.ToArray(), square.ReadOnlyData.ToArray());
        RasterImage stadium = Transparent(30, 30).Draw(c => c.FillRoundedRectangle(5, 5, 20, 20, 1000, Red));
        Assert.InRange(CoverageSum(stadium), (Math.PI * 100) - 1.5, (Math.PI * 100) + 1.5);
    }

    [Fact]
    public void Rounded_Rectangle_Outline_Leaves_The_Inside()
    {
        RasterImage result = White(40, 30, PixelFormat.Gray8).Draw(c => c.DrawRoundedRectangle(5, 5, 30, 20, 6, RgbaColor.Black, 2));
        Assert.Equal(RgbaColor.White, result.GetPixel(20, 15));
        Assert.Equal(RgbaColor.Black, result.GetPixel(20, 5));
        Assert.Equal(RgbaColor.Black, result.GetPixel(5, 15));
        Assert.Equal(RgbaColor.White, result.GetPixel(4, 4));
        Assert.Equal(RgbaColor.White, result.GetPixel(20, 2));
    }

    // ---------------------------------------------------------------- Lines

    [Fact]
    public void Horizontal_Line_On_A_Pixel_Center_Covers_One_Row()
    {
        RasterImage result = Transparent(20, 20).Draw(c => c.DrawLine(5, 10.5, 15, 10.5, Red));
        for (int x = 5; x < 15; x++)
        {
            Assert.Equal(Red, result.GetPixel(x, 10));
            Assert.Equal(RgbaColor.Transparent, result.GetPixel(x, 9));
            Assert.Equal(RgbaColor.Transparent, result.GetPixel(x, 11));
        }

        // Round caps add half a disc of radius 0.5 at each end.
        Assert.InRange(result.GetPixel(4, 10).A, 60, 140);
        Assert.Equal(RgbaColor.Transparent, result.GetPixel(3, 10));
        Assert.InRange(CoverageSum(result), 10 + (Math.PI * 0.25) - 0.1, 10 + (Math.PI * 0.25) + 0.1);
    }

    [Fact]
    public void Diagonal_Line_Is_Anti_Aliased_And_Symmetric()
    {
        RasterImage result = Transparent(21, 21).Draw(c => c.DrawLine(2, 2, 19, 19, Red, 3));
        double length = Math.Sqrt(2) * 17;
        Assert.InRange(CoverageSum(result), (length * 3) + (Math.PI * 2.25) - 0.5, (length * 3) + (Math.PI * 2.25) + 0.5);
        Assert.Contains(FilterTestSupport.Pixels(result), p => p.A is > 0 and < 255);
        for (int row = 0; row < 21; row++)
        {
            for (int col = 0; col < 21; col++)
            {
                // Mirrored across the diagonal.
                Assert.InRange(result.GetPixel(col, row).A - result.GetPixel(row, col).A, -8, 8);
            }
        }
    }

    [Fact]
    public void Polyline_Joins_Are_Painted_Once()
    {
        var translucent = new RgbaColor(255, 0, 0, 128);
        RasterImage result = Transparent(30, 30).Draw(c => c.DrawPolyline([(5, 5), (25, 5), (25, 25), (5, 25)], translucent, 4));
        // The corner where two segments overlap has the same alpha as a plain stroke pixel.
        Assert.Equal(128, result.GetPixel(25, 5).A);
        Assert.Equal(128, result.GetPixel(15, 5).A);
        Assert.Equal(128, result.GetPixel(25, 15).A);
        Assert.Equal(0, result.GetPixel(5, 15).A); // open: no closing segment
        Assert.Equal(0, result.GetPixel(15, 15).A);

        RasterImage single = Transparent(10, 10).Draw(c => c.DrawPolyline([(5, 5)], Red, 4));
        Assert.Equal(Red, single.GetPixel(5, 5));
        RasterImage none = Transparent(10, 10).Draw(c => c.DrawPolyline([], Red, 4));
        Assert.All(none.ReadOnlyData.ToArray(), b => Assert.Equal(0, b));
    }

    [Fact]
    public void Polygon_Outline_Closes()
    {
        RasterImage result = Transparent(30, 30).Draw(c => c.DrawPolygon([(5, 5), (25, 5), (25, 25), (5, 25)], Red, 2));
        Assert.Equal(Red, result.GetPixel(5, 15));
        Assert.Equal(Red, result.GetPixel(15, 25));
        Assert.Equal(RgbaColor.Transparent, result.GetPixel(15, 15));
    }

    // ---------------------------------------------------------------- Ellipses

    [Fact]
    public void Ellipse_Has_The_Right_Area_And_Symmetry()
    {
        RasterImage result = Transparent(40, 30).Draw(c => c.FillEllipse(20, 15, 15, 10, Red));
        Assert.InRange(CoverageSum(result), Math.PI * 150 * 0.995, Math.PI * 150 * 1.005);
        Assert.Equal(Red, result.GetPixel(20, 15));
        Assert.Equal(RgbaColor.Transparent, result.GetPixel(6, 6));
        for (int y = 0; y < 30; y++)
        {
            for (int x = 0; x < 40; x++)
            {
                Assert.InRange(result.GetPixel(x, y).A - result.GetPixel(39 - x, y).A, -2, 2);
                Assert.InRange(result.GetPixel(x, y).A - result.GetPixel(x, 29 - y).A, -2, 2);
            }
        }

        RasterImage zero = Transparent(10, 10).Draw(c => c.FillEllipse(5, 5, 0, 4, Red));
        Assert.All(zero.ReadOnlyData.ToArray(), b => Assert.Equal(0, b));
    }

    [Fact]
    public void Ellipse_Outline_Is_A_Ring()
    {
        RasterImage result = Transparent(40, 40).Draw(c => c.DrawCircle(20, 20, 10, Red, 3));
        Assert.Equal(RgbaColor.Transparent, result.GetPixel(20, 20));
        Assert.Equal(Red, result.GetPixel(29, 20));
        Assert.Equal(Red, result.GetPixel(20, 10));
        Assert.Equal(RgbaColor.Transparent, result.GetPixel(33, 20));
        double expected = Math.PI * ((11.5 * 11.5) - (8.5 * 8.5));
        Assert.InRange(CoverageSum(result), expected - 1, expected + 1);

        // A stroke wider than the diameter is a filled disc.
        RasterImage disc = Transparent(20, 20).Draw(c => c.DrawEllipse(10, 10, 2, 2, Red, 10));
        Assert.Equal(Red, disc.GetPixel(10, 10));
    }

    // ---------------------------------------------------------------- Polygons

    [Fact]
    public void Triangle_And_Concave_Polygon_Areas()
    {
        RasterImage triangle = Transparent(30, 30).Draw(c => c.FillPolygon([(2, 2), (28, 2), (2, 28)], Red));
        Assert.InRange(CoverageSum(triangle), 338 - 1, 338 + 1);

        // An L shape (concave): 20x20 minus a 10x10 notch.
        (double, double)[] l = [(5, 5), (25, 5), (25, 15), (15, 15), (15, 25), (5, 25)];
        RasterImage concave = Transparent(30, 30).Draw(c => c.FillPolygon(l, Red));
        Assert.Equal(300, CoverageSum(concave), 3);
        Assert.Equal(RgbaColor.Transparent, concave.GetPixel(20, 20));
        Assert.Equal(Red, concave.GetPixel(10, 20));
    }

    [Fact]
    public void Self_Intersecting_Star_Respects_The_Fill_Rule()
    {
        (double X, double Y)[] star = new (double, double)[5];
        for (int i = 0; i < 5; i++)
        {
            double angle = (-Math.PI / 2) + (i * 4 * Math.PI / 5);
            star[i] = (30 + (25 * Math.Cos(angle)), 30 + (25 * Math.Sin(angle)));
        }

        RasterImage evenOdd = Transparent(60, 60).Draw(c => c.FillPolygon(star, Red, FillRule.EvenOdd));
        RasterImage nonZero = Transparent(60, 60).Draw(c => c.FillPolygon(star, Red, FillRule.NonZero));
        Assert.Equal(RgbaColor.Transparent, evenOdd.GetPixel(30, 30));
        Assert.Equal(Red, nonZero.GetPixel(30, 30));
        Assert.Equal(Red, evenOdd.GetPixel(29, 12));
        Assert.Equal(Red, nonZero.GetPixel(29, 12));
        Assert.True(CoverageSum(nonZero) > CoverageSum(evenOdd) + 100);
    }

    [Fact]
    public void Doubly_Wound_Square_Is_A_Hole_With_EvenOdd()
    {
        (double, double)[] twice = [(5, 5), (15, 5), (15, 15), (5, 15), (5, 5), (15, 5), (15, 15), (5, 15)];
        RasterImage evenOdd = Transparent(20, 20).Draw(c => c.FillPolygon(twice, Red, FillRule.EvenOdd));
        RasterImage nonZero = Transparent(20, 20).Draw(c => c.FillPolygon(twice, Red, FillRule.NonZero));
        Assert.Equal(0, CoverageSum(evenOdd), 3);
        Assert.Equal(100, CoverageSum(nonZero), 3);
    }

    [Fact]
    public void Degenerate_Polygons_Draw_Nothing()
    {
        RasterImage result = Transparent(10, 10).Draw(c => c
            .FillPolygon([], Red)
            .FillPolygon([(1, 1)], Red)
            .FillPolygon([(1, 1), (8, 8)], Red)
            .FillPolygon([(1, 1), (5, 5), (9, 9)], Red));
        Assert.All(result.ReadOnlyData.ToArray(), b => Assert.Equal(0, b));
    }

    [Fact]
    public void Shapes_Outside_Or_Across_The_Canvas_Are_Clipped()
    {
        RasterImage result = White(10, 10, PixelFormat.Rgba32).Draw(c => c
            .FillRectangle(-100, -100, 50, 50, Red)
            .FillEllipse(1e9, 1e9, 5, 5, Red)
            .DrawLine(-1e7, 5.5, 1e7, 5.5, Red)
            .FillPolygon([(-1e12, -1e12), (1e12, -1e12), (0, -1)], Red)
            .FillRectangle(8, 8, 1e6, 1e6, Blue));
        for (int x = 0; x < 10; x++)
        {
            Assert.Equal(Red, result.GetPixel(x, 5));
            Assert.Equal(x >= 8 ? Blue : RgbaColor.White, result.GetPixel(x, 9));
        }

        Assert.Equal(RgbaColor.White, result.GetPixel(0, 0));
    }

    [Fact]
    public void Blend_Modes_Apply_To_Shapes()
    {
        RasterImage result = RasterImageLayoutTests.Solid(4, 4, PixelFormat.Rgb24, new RgbaColor(200, 100, 50))
            .Draw(c => c.FillRectangle(0, 0, 4, 4, new RgbaColor(128, 255, 0), BlendMode.Multiply));
        Assert.Equal(new RgbaColor(100, 100, 0), result.GetPixel(2, 2));
    }

    // ---------------------------------------------------------------- Gradients

    [Fact]
    public void Linear_Gradient_Interpolates_Along_Its_Line_And_Pads()
    {
        GradientStop[] stops = [new(0, RgbaColor.Black), new(1, RgbaColor.White)];
        RasterImage full = White(256, 2, PixelFormat.Gray8).Draw(c => c.FillLinearGradient(0, 0, 256, 0, stops));
        for (int x = 0; x < 256; x++)
        {
            Assert.InRange(full.GetPixel(x, 1).R, x - 1, x + 1);
        }

        RasterImage padded = White(40, 1, PixelFormat.Rgb24).Draw(c => c.FillLinearGradient(10, 0, 20, 0, [new(0, Red), new(1, Blue)]));
        Assert.Equal(Red, padded.GetPixel(0, 0));
        Assert.Equal(Red, padded.GetPixel(9, 0));
        Assert.Equal(Blue, padded.GetPixel(20, 0));
        Assert.Equal(Blue, padded.GetPixel(39, 0));
        Assert.InRange(padded.GetPixel(14, 0).R, 135, 145); // t = 0.45
        Assert.InRange(padded.GetPixel(14, 0).B, 110, 120);
    }

    [Fact]
    public void Vertical_And_Diagonal_Linear_Gradients()
    {
        GradientStop[] stops = [new(0, RgbaColor.Black), new(1, RgbaColor.White)];
        RasterImage vertical = White(3, 100, PixelFormat.Gray8).Draw(c => c.FillLinearGradient(0, 0, 0, 100, stops));
        Assert.True(vertical.GetPixel(1, 10).R < vertical.GetPixel(1, 90).R);
        Assert.Equal(vertical.GetPixel(0, 50), vertical.GetPixel(2, 50));

        RasterImage diagonal = White(50, 50, PixelFormat.Gray8).Draw(c => c.FillLinearGradient(0, 0, 50, 50, stops));
        Assert.Equal(diagonal.GetPixel(10, 30), diagonal.GetPixel(30, 10));
    }

    [Fact]
    public void Multi_Stop_Gradients_And_Stop_Order()
    {
        GradientStop[] ordered = [new(0, Red), new(0.5, new RgbaColor(0, 255, 0)), new(1, Blue)];
        GradientStop[] shuffled = [ordered[2], ordered[0], ordered[1]];
        RasterImage a = White(101, 1, PixelFormat.Rgb24).Draw(c => c.FillLinearGradient(0.5, 0, 100.5, 0, ordered));
        RasterImage b = White(101, 1, PixelFormat.Rgb24).Draw(c => c.FillLinearGradient(0.5, 0, 100.5, 0, shuffled));
        Assert.Equal(a.ReadOnlyData.ToArray(), b.ReadOnlyData.ToArray());
        Assert.Equal(Red, a.GetPixel(0, 0));
        Assert.Equal(new RgbaColor(0, 255, 0), a.GetPixel(50, 0));
        Assert.Equal(Blue, a.GetPixel(100, 0));
        Assert.InRange(a.GetPixel(25, 0).R, 126, 129);
        Assert.InRange(a.GetPixel(25, 0).G, 126, 129);

        // Equal offsets make a hard step.
        RasterImage step = White(10, 1, PixelFormat.Rgb24).Draw(c => c.FillLinearGradient(0, 0, 10, 0, [new(0.5, Red), new(0.5, Blue)]));
        Assert.Equal(Red, step.GetPixel(4, 0));
        Assert.Equal(Blue, step.GetPixel(5, 0));

        // A single stop is a solid fill; a zero-length gradient paints its last stop.
        RasterImage solid = White(4, 4, PixelFormat.Rgb24).Draw(c => c.FillLinearGradient(0, 0, 4, 4, [new(0.3, Red)]));
        Assert.All(FilterTestSupport.Pixels(solid), p => Assert.Equal(Red, p));
        RasterImage degenerate = White(4, 4, PixelFormat.Rgb24).Draw(c => c.FillLinearGradient(2, 2, 2, 2, [new(0, Red), new(1, Blue)]));
        Assert.All(FilterTestSupport.Pixels(degenerate), p => Assert.Equal(Blue, p));
    }

    [Fact]
    public void Gradients_Interpolate_In_Premultiplied_Alpha()
    {
        RasterImage result = Transparent(11, 1).Draw(c => c.FillLinearGradient(0.5, 0, 10.5, 0, [new(0, Red), new(1, RgbaColor.Transparent)]));
        RgbaColor middle = result.GetPixel(5, 0);
        Assert.Equal(255, middle.R); // no darkening towards the transparent stop's black
        Assert.InRange(middle.A, 126, 129);
        Assert.Equal(RgbaColor.Transparent, result.GetPixel(10, 0));
    }

    [Fact]
    public void Gradient_Rectangle_Overload_Fills_Only_The_Rectangle()
    {
        RasterImage result = White(20, 20, PixelFormat.Rgba32).Draw(c => c
            .FillLinearGradient(0, 0, 20, 0, [new(0, Red), new(1, Blue)], 5, 5, 10, 10)
            .FillRadialGradient(10, 10, 5, [new(0, Red), new(1, Blue)], 0, 0, 3, 3));
        Assert.Equal(RgbaColor.White, result.GetPixel(4, 10));
        Assert.Equal(RgbaColor.White, result.GetPixel(10, 15));
        Assert.NotEqual(RgbaColor.White, result.GetPixel(10, 10));
        Assert.Equal(Blue, result.GetPixel(0, 0)); // radial: beyond the radius pads with the last stop
        Assert.Equal(RgbaColor.White, result.GetPixel(3, 3));
    }

    [Fact]
    public void Radial_Gradient_Grows_From_The_Center()
    {
        GradientStop[] stops = [new(0, RgbaColor.White), new(1, RgbaColor.Black)];
        RasterImage result = White(41, 41, PixelFormat.Gray8).Draw(c => c.FillRadialGradient(20.5, 20.5, 20, stops));
        Assert.Equal(255, result.GetPixel(20, 20).R);
        Assert.Equal(0, result.GetPixel(0, 0).R);
        int previous = 256;
        for (int x = 20; x < 41; x++)
        {
            int value = result.GetPixel(x, 20).R;
            Assert.True(value <= previous);
            previous = value;
        }

        Assert.Equal(result.GetPixel(10, 20), result.GetPixel(30, 20));
        Assert.Equal(result.GetPixel(20, 10), result.GetPixel(20, 30));
        RasterImage zero = White(5, 5, PixelFormat.Gray8).Draw(c => c.FillRadialGradient(2, 2, 0, stops));
        Assert.All(FilterTestSupport.Pixels(zero), p => Assert.Equal(RgbaColor.Black, p));
    }

    [Fact]
    public void Gradient_Stop_Validates_Its_Offset()
    {
        Assert.Equal(0.25, new GradientStop(0.25, Red).Offset);
        Assert.Equal((0.0, Red), (new GradientStop(0, Red).Offset, new GradientStop(0, Red).Color));
        foreach (double offset in new[] { -0.001, 1.001, double.NaN, double.PositiveInfinity })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new GradientStop(offset, Red));
            Assert.Throws<ArgumentOutOfRangeException>(() => new GradientStop(0.5, Red) with { Offset = offset });
        }

        (double o, RgbaColor color) = new GradientStop(1, Blue);
        Assert.Equal((1.0, Blue), (o, color));
    }

    // ---------------------------------------------------------------- Text

    [Fact]
    public void MeasureText_Uses_Advance_Widths_And_Line_Height()
    {
        Assert.Equal((0.0, 0.0), RasterCanvas.MeasureText("", 20));
        (double w, double h) = RasterCanvas.MeasureText("Hi", 100);
        Assert.Equal(72.2 + 22.2, w, 6); // H = 722, i = 222
        Assert.Equal(120, h, 6);

        (double w2, double h2) = RasterCanvas.MeasureText("ab\nlonger line\n", 10);
        Assert.Equal(RasterCanvas.MeasureText("longer line", 10).Width, w2, 9);
        Assert.Equal(36, h2, 9);
        Assert.Equal(RasterCanvas.MeasureText("a\nb", 10), RasterCanvas.MeasureText("a\r\nb", 10));
        Assert.Equal(55.6, RasterCanvas.MeasureText("\u00e9", 100).Width, 6); // unsupported characters use the box advance
    }

    [Fact]
    public void DrawText_Stays_Inside_Its_Measured_Box()
    {
        const string Text = "Hello, World!\nAg|{}~ 0123 @#$%";
        (double w, double h) = RasterCanvas.MeasureText(Text, 20);
        RasterImage result = Transparent(300, 80).Draw(c => c.DrawText(Text, 10, 10, 20, Red));
        Assert.True(CoverageSum(result) > 200);
        for (int y = 0; y < 80; y++)
        {
            for (int x = 0; x < 300; x++)
            {
                bool inBox = x >= 9 && x < 10 + w + 1 && y >= 9 && y < 10 + h + 1;
                if (!inBox)
                {
                    Assert.Equal(0, result.GetPixel(x, y).A);
                }
            }
        }
    }

    [Fact]
    public void DrawText_Is_Deterministic_And_Handles_Lines_And_Empty_Text()
    {
        RasterImage a = Transparent(120, 60).Draw(c => c.DrawText("Line 1\nLine 2", 5, 5, 16, Red));
        RasterImage b = Transparent(120, 60).Draw(c => c.DrawText("Line 1\r\nLine 2", 5, 5, 16, Red));
        Assert.Equal(a.ReadOnlyData.ToArray(), b.ReadOnlyData.ToArray());

        // The second line is the first one moved down by 1.2 em.
        RasterImage first = Transparent(120, 60).Draw(c => c.DrawText("Line", 5, 5, 20, Red));
        RasterImage second = Transparent(120, 60).Draw(c => c.DrawText("\nLine", 5, 5 - 24, 20, Red));
        FilterTestSupport.AssertNear(first, second, 1);

        RasterImage empty = Transparent(20, 20).Draw(c => c.DrawText("", 5, 5, 16, Red).DrawText("   ", 5, 5, 16, Red));
        Assert.All(empty.ReadOnlyData.ToArray(), v => Assert.Equal(0, v));

        RasterImage box = Transparent(30, 30).Draw(c => c.DrawText("\u20ac", 5, 5, 20, Red));
        Assert.True(CoverageSum(box) > 10);

        RasterImage bold = Transparent(120, 60).Draw(c => c.DrawText("Line", 5, 5, 20, Red, strokeWidth: 4));
        Assert.True(CoverageSum(bold) > CoverageSum(first) * 1.5);
    }

    [Fact]
    public void Every_Printable_Ascii_Glyph_Has_Ink_Except_Space()
    {
        for (char ch = '!'; ch <= '~'; ch++)
        {
            char c = ch;
            RasterImage glyph = Transparent(40, 40).Draw(canvas => canvas.DrawText(c.ToString(), 5, 5, 24, Red));
            Assert.True(CoverageSum(glyph) > 1, $"'{c}' has no ink");
        }
    }

    [Fact]
    public void Translucent_Text_Paints_Overlapping_Strokes_Once()
    {
        var color = new RgbaColor(0, 0, 0, 100);
        RasterImage result = Transparent(60, 60).Draw(c => c.DrawText("X", 5, 5, 50, color));
        Assert.All(FilterTestSupport.Pixels(result), p => Assert.True(p.A <= 100));
        Assert.Contains(FilterTestSupport.Pixels(result), p => p.A == 100);
    }

    // ---------------------------------------------------------------- Formats

    [Theory]
    [MemberData(nameof(Formats))]
    public void Shapes_Draw_On_Every_Format(PixelFormat format)
    {
        RasterImage source = FilterTestSupport.Tagged(White(13, 9, format));
        RasterImage result = source.Draw(c => c
            .FillRectangle(10, 2, 10, 3, RgbaColor.Black)
            .FillEllipse(4, 6, 2.5, 2.5, RgbaColor.Black)
            .DrawText("i", 0, 0, 6, RgbaColor.Black));

        Assert.Equal(format, result.Format);
        Assert.Equal(RgbaColor.Black, result.GetPixel(12, 3));
        Assert.Equal(RgbaColor.Black, result.GetPixel(4, 6));
        Assert.Equal(RgbaColor.White, result.GetPixel(8, 8));
        FilterTestSupport.AssertKeepsMetadata(source, result);
        RasterImageLayoutTests.AssertMono1PaddingIsZero(result);
    }

    [Fact]
    public void Mono1_Edges_Are_Thresholded()
    {
        RasterImage result = White(16, 4, PixelFormat.Mono1).Draw(c => c
            .FillRectangle(2.4, 0, 3, 4, RgbaColor.Black)   // pixel 2: 60 % coverage → black; pixel 5: 40 % → white
            .FillRectangle(13, 0, 5, 4, RgbaColor.Black));  // crosses the right edge (and the padding bits)
        Assert.Equal(RgbaColor.Black, result.GetPixel(2, 1));
        Assert.Equal(RgbaColor.Black, result.GetPixel(4, 1));
        Assert.Equal(RgbaColor.White, result.GetPixel(5, 1));
        Assert.Equal(RgbaColor.Black, result.GetPixel(15, 3));
        RasterImageLayoutTests.AssertMono1PaddingIsZero(White(13, 2, PixelFormat.Mono1).Draw(c => c.FillRectangle(0, 0, 100, 100, RgbaColor.White)));
    }

    [Fact]
    public void Canvas_DrawImage_Matches_RasterImage_DrawImage()
    {
        RasterImage baseImage = RasterImageCompositingTests.Gradient(9, 7, PixelFormat.Rgba32);
        RasterImage overlay = RasterImageCompositingTests.Gradient(4, 3, PixelFormat.Rgb24);
        Assert.Equal(
            baseImage.DrawImage(overlay, -1, 5, 0.6, BlendMode.Overlay, AlphaCompositionMode.SrcAtop).ReadOnlyData.ToArray(),
            baseImage.Draw(c => c.DrawImage(overlay, -1, 5, 0.6, BlendMode.Overlay, AlphaCompositionMode.SrcAtop)).ReadOnlyData.ToArray());
        Assert.Equal(
            baseImage.DrawImage(overlay, AnchorPosition.BottomLeft, 0.3, BlendMode.Screen).ReadOnlyData.ToArray(),
            baseImage.Draw(c => c.DrawImage(overlay, AnchorPosition.BottomLeft, 0.3, BlendMode.Screen)).ReadOnlyData.ToArray());
    }

    // ---------------------------------------------------------------- Validation

    [Fact]
    public void Validates_Arguments()
    {
        RasterImage image = White(4, 4, PixelFormat.Rgba32);
        Assert.Throws<ArgumentNullException>(() => image.Draw(null!));
        GradientStop[] stops = [new(0, Red)];
        image.Draw(c =>
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => c.FillRectangle(double.NaN, 0, 1, 1, Red));
            Assert.Throws<ArgumentOutOfRangeException>(() => c.FillRectangle(0, 0, -1, 1, Red));
            Assert.Throws<ArgumentOutOfRangeException>(() => c.FillRectangle(0, 0, 1, double.PositiveInfinity, Red));
            Assert.Throws<ArgumentOutOfRangeException>(() => c.FillRectangle(0, 0, 1, 1, Red, (BlendMode)77));
            Assert.Throws<ArgumentOutOfRangeException>(() => c.DrawRectangle(0, 0, 1, 1, Red, 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => c.DrawRectangle(0, 0, 1, 1, Red, double.NaN));
            Assert.Throws<ArgumentOutOfRangeException>(() => c.FillRoundedRectangle(0, 0, 1, 1, -1, Red));
            Assert.Throws<ArgumentOutOfRangeException>(() => c.DrawRoundedRectangle(0, 0, 1, 1, 1, Red, -2));
            Assert.Throws<ArgumentOutOfRangeException>(() => c.DrawLine(0, 0, double.NegativeInfinity, 0, Red));
            Assert.Throws<ArgumentOutOfRangeException>(() => c.DrawLine(0, 0, 1, 1, Red, 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => c.DrawPolyline([(0, double.NaN)], Red));
            Assert.Throws<ArgumentOutOfRangeException>(() => c.FillEllipse(0, 0, -1, 1, Red));
            Assert.Throws<ArgumentOutOfRangeException>(() => c.DrawEllipse(0, 0, 1, 1, Red, 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => c.FillCircle(0, 0, double.NaN, Red));
            Assert.Throws<ArgumentOutOfRangeException>(() => c.FillPolygon([(0, 0), (1, 1), (double.NaN, 0)], Red));
            Assert.Throws<ArgumentOutOfRangeException>(() => c.FillPolygon([(0, 0), (1, 1), (0, 1)], Red, (FillRule)5));
            Assert.Throws<ArgumentOutOfRangeException>(() => c.DrawPolygon([(0, 0), (1, 1)], Red, -1));
            Assert.Throws<ArgumentException>(() => c.FillLinearGradient(0, 0, 1, 1, []));
            Assert.Throws<ArgumentOutOfRangeException>(() => c.FillLinearGradient(0, double.NaN, 1, 1, stops));
            Assert.Throws<ArgumentOutOfRangeException>(() => c.FillLinearGradient(0, 0, 1, 1, stops, 0, 0, -1, 1));
            Assert.Throws<ArgumentException>(() => c.FillRadialGradient(0, 0, 1, []));
            Assert.Throws<ArgumentOutOfRangeException>(() => c.FillRadialGradient(0, 0, -1, stops));
            Assert.Throws<ArgumentNullException>(() => c.DrawText(null!, 0, 0, 10, Red));
            Assert.Throws<ArgumentOutOfRangeException>(() => c.DrawText("a", 0, 0, 0, Red));
            Assert.Throws<ArgumentOutOfRangeException>("strokeWidth", () => c.DrawText("a", 0, 0, 10, Red, 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => c.DrawText("a", double.NaN, 0, 10, Red));
            Assert.Throws<ArgumentNullException>(() => c.DrawImage(null!));
            Assert.Throws<ArgumentOutOfRangeException>(() => c.DrawImage(image, opacity: 2));
            Assert.Throws<ArgumentOutOfRangeException>(() => c.DrawImage(image, (AnchorPosition)99));
        });

        Assert.Throws<ArgumentNullException>(() => RasterCanvas.MeasureText(null!, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => RasterCanvas.MeasureText("a", -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => RasterCanvas.MeasureText("a", double.NaN));
    }

    // ---------------------------------------------------------------- Extreme geometry (memory and exactness)

    [Fact]
    public void Off_Canvas_Text_Allocates_Almost_Nothing_And_Paints_Nothing()
    {
        RasterImage source = RasterImageLayoutTests.Solid(8, 8, PixelFormat.Rgba32, Blue);
        string eights = new('8', 100);
        long used = 0;
        RasterImage result = source.Draw(c =>
        {
            c.DrawText("8", 100, 100, 10, Red); // builds the glyph table once, outside the measurement
            long start = GC.GetAllocatedBytesForCurrentThread();
            c.DrawText(eights, 9, 0, 10, Red);          // right of the canvas
            c.DrawText(eights, -10_000, 0, 10, Red);    // left of it (the text ends near x = -9444)
            c.DrawText(eights, 0, 20, 10, Red);         // below it
            c.DrawText(eights, 0, -30, 10, Red);        // above it
            c.DrawText("8", 9, 0, 1e15, Red);           // a gigantic glyph that misses the canvas
            c.DrawText("8", -1e16, -1e16, 1e15, Red);
            used = GC.GetAllocatedBytesForCurrentThread() - start;
        });

        Assert.InRange(used, 0, 256 * 1024);
        Assert.Equal(source.ReadOnlyData.ToArray(), result.ReadOnlyData.ToArray());
    }

    [Fact]
    public void Gigantic_Visible_Stroke_Is_Exact_And_Cheap()
    {
        // The stem of 'I' (x = 0.139 em, pen radius 0.042 em) at 1e15 px crosses the canvas: its 4.2e13 px pen covers it.
        long used = 0;
        RasterImage result = RasterImageLayoutTests.Solid(8, 8, PixelFormat.Rgba32, Blue).Draw(c =>
        {
            c.DrawText("I", 100, 100, 10, Red);
            long start = GC.GetAllocatedBytesForCurrentThread();
            c.DrawText("I", 4 - 1.39e14, -0.5e15, 1e15, Red);
            c.DrawLine(-1e300, 4.5, 1e300, 4.5, Red, 1e-3);
            c.DrawLine(-1.7e308, -1.7e308, 1.7e308, 1.7e308, Red, 1);
            used = GC.GetAllocatedBytesForCurrentThread() - start;
        });

        Assert.InRange(used, 0, 256 * 1024);
        Assert.All(FilterTestSupport.Pixels(result), p => Assert.Equal(Red, p));
    }

    [Fact]
    public void Huge_Lines_Clip_Exactly()
    {
        // A 1-pixel line across 2e300 px is still exactly one row; a diagonal one is still symmetric.
        RasterImage line = Transparent(8, 8).Draw(c => c.DrawLine(-1e300, 3.5, 1e300, 3.5, Red));
        AssertRegion(line, (_, y) => y == 3 ? Red : RgbaColor.Transparent);

        RasterImage diagonal = Transparent(8, 8).Draw(c => c.DrawLine(-1e200, -1e200, 1e200, 1e200, Red, 2));
        for (int row = 0; row < 8; row++)
        {
            Assert.Equal(Red, diagonal.GetPixel(row, row));
            for (int col = 0; col < 8; col++)
            {
                Assert.InRange(diagonal.GetPixel(col, row).A - diagonal.GetPixel(row, col).A, -2, 2); // mirrored
            }
        }

        Assert.Equal(0, diagonal.GetPixel(0, 7).A);
    }

    [Fact]
    public void Huge_Circles_Stay_Inside_Their_Mathematical_Bounds()
    {
        // The circle's leftmost point is x = 9: nothing on an 8 x 8 canvas.
        RasterImage source = RasterImageLayoutTests.Solid(8, 8, PixelFormat.Rgba32, Blue);
        Assert.Equal(source.ReadOnlyData.ToArray(), source.Draw(c => c.FillCircle(1e8 + 9, 0, 1e8, RgbaColor.White)).ReadOnlyData.ToArray());

        // Its edge at x = 4 (to within 1e-7 px over these rows): columns 4..7 filled, 0..3 untouched.
        RasterImage half = source.Draw(c => c.FillCircle(1e8 + 4, 4, 1e8, RgbaColor.White));
        AssertRegion(half, (x, _) => x >= 4 ? RgbaColor.White : Blue);

        // The same at 1e15, for ellipses, outlines and rounded rectangles.
        RasterImage ellipse = source.Draw(c => c.FillEllipse(4 - 1e15, 4, 1e15, 3e15, RgbaColor.White));
        AssertRegion(ellipse, (x, _) => x < 4 ? RgbaColor.White : Blue);
        RasterImage ring = source.Draw(c => c.DrawCircle(1e8 + 4, 4, 1e8, RgbaColor.White, 2));
        AssertRegion(ring, (x, _) => x is 3 or 4 ? RgbaColor.White : Blue);
        RasterImage rounded = source.Draw(c => c.FillRoundedRectangle(4, -1e8, 2e8, 2e8 + 4, 1e8, RgbaColor.White));
        AssertRegion(rounded, (x, _) => x >= 4 ? RgbaColor.White : Blue);
        RasterImage roundedOutline = source.Draw(c => c.DrawRoundedRectangle(4, -1e8, 2e8, 2e8 + 4, 1e8, RgbaColor.White, 2));
        AssertRegion(roundedOutline, (x, _) => x is 3 or 4 ? RgbaColor.White : Blue);
    }

    [Fact]
    public void Analytic_Circle_Matches_The_Exact_Area_Of_A_Small_Disc()
    {
        RasterImage result = Transparent(20, 20).Draw(c => c.FillCircle(10, 10, 6.3, Red));
        Assert.InRange(CoverageSum(result), (Math.PI * 6.3 * 6.3) - 0.5, (Math.PI * 6.3 * 6.3) + 0.5);
        RasterImage dot = Transparent(5, 5).Draw(c => c.FillCircle(2.5, 2.5, 0.01, Red));
        Assert.InRange(CoverageSum(dot), 0, 0.01);
    }

    // ---------------------------------------------------------------- Gradient numerics

    [Fact]
    public void Tiny_Linear_Gradients_Do_Not_Overflow()
    {
        RasterImage single = White(4, 4, PixelFormat.Rgb24).Draw(c => c.FillLinearGradient(0, 0, 1e-155, -1e-155, [new(0, RgbaColor.White)]));
        Assert.All(FilterTestSupport.Pixels(single), p => Assert.Equal(RgbaColor.White, p));

        // Direction (1, -1): pixels with x > y project far past the end, x < y far before the start, x = y onto it.
        RasterImage two = RasterImageLayoutTests.Solid(4, 4, PixelFormat.Rgb24, Blue)
            .Draw(c => c.FillLinearGradient(0, 0, 1e-155, -1e-155, [new(0, RgbaColor.Black), new(1, RgbaColor.White)]));
        AssertRegion(two, (x, y) => x > y ? RgbaColor.White : RgbaColor.Black);

        RasterImage subnormal = RasterImageLayoutTests.Solid(2, 2, PixelFormat.Rgb24, Blue)
            .Draw(c => c.FillLinearGradient(0, 0, double.Epsilon, 0, [new(0, RgbaColor.Black), new(1, RgbaColor.White)]));
        Assert.All(FilterTestSupport.Pixels(subnormal), p => Assert.Equal(RgbaColor.White, p));
    }

    [Fact]
    public void Enormous_Gradients_Do_Not_Overflow()
    {
        GradientStop[] stops = [new(0, RgbaColor.Black), new(1, RgbaColor.White)];
        RasterImage linear = White(1, 1, PixelFormat.Gray8).Draw(c => c.FillLinearGradient(-1e200, 0, 1e200, 0, stops));
        Assert.InRange(linear.GetPixel(0, 0).R, 127, 128);
        RasterImage widest = White(1, 1, PixelFormat.Gray8).Draw(c => c.FillLinearGradient(-double.MaxValue, 0, double.MaxValue, 0, stops));
        Assert.InRange(widest.GetPixel(0, 0).R, 127, 128);

        RasterImage radial = White(1, 1, PixelFormat.Gray8).Draw(c => c.FillRadialGradient(1e200, 0, 2e200, stops));
        Assert.InRange(radial.GetPixel(0, 0).R, 127, 128);
        RasterImage farRadial = White(1, 1, PixelFormat.Gray8).Draw(c => c.FillRadialGradient(double.MaxValue, 0, double.MaxValue, stops));
        Assert.InRange(farRadial.GetPixel(0, 0).R, 254, 255);
        RasterImage subnormalRadius = White(2, 2, PixelFormat.Gray8).Draw(c => c.FillRadialGradient(1, 1, double.Epsilon, stops));
        Assert.All(FilterTestSupport.Pixels(subnormalRadius), p => Assert.Equal(RgbaColor.White, p));
    }

    [Fact]
    public void Degenerate_Gradients_Use_The_Last_Of_Duplicate_Terminal_Stops()
    {
        GradientStop[] stops = [new(1, RgbaColor.White), new(1, RgbaColor.Black)];
        RasterImage radial = RasterImageLayoutTests.Solid(3, 3, PixelFormat.Rgb24, Blue).Draw(c => c.FillRadialGradient(1, 1, 0, stops));
        Assert.All(FilterTestSupport.Pixels(radial), p => Assert.Equal(RgbaColor.Black, p));
        RasterImage linear = RasterImageLayoutTests.Solid(3, 3, PixelFormat.Rgb24, Blue).Draw(c => c.FillLinearGradient(1, 1, 1, 1, stops));
        Assert.All(FilterTestSupport.Pixels(linear), p => Assert.Equal(RgbaColor.Black, p));

        // At exactly a shared offset the later stop wins; before the first offset, the first stop.
        RasterImage start = RasterImageLayoutTests.Solid(3, 1, PixelFormat.Rgb24, Blue)
            .Draw(c => c.FillLinearGradient(0.5, 0, 2.5, 0, [new(0, Red), new(0, RgbaColor.White), new(1, RgbaColor.Black)]));
        Assert.Equal(RgbaColor.White, start.GetPixel(0, 0));
    }

    [Fact]
    public void Many_Stop_Gradients_Find_The_Right_Stops()
    {
        // 33 alternating stops at k / 32; pixel k's center projects exactly onto stop k.
        var stops = new GradientStop[33];
        for (int k = 0; k < stops.Length; k++)
        {
            stops[k] = new GradientStop(k / 32.0, k % 2 == 0 ? RgbaColor.Black : RgbaColor.White);
        }

        GradientStop[] reversed = [.. stops.Reverse()];
        RasterImage a = RasterImageLayoutTests.Solid(33, 1, PixelFormat.Rgb24, Blue).Draw(c => c.FillLinearGradient(0.5, 0, 32.5, 0, stops));
        RasterImage b = RasterImageLayoutTests.Solid(33, 1, PixelFormat.Rgb24, Blue).Draw(c => c.FillLinearGradient(0.5, 0, 32.5, 0, reversed));
        Assert.Equal(a.ReadOnlyData.ToArray(), b.ReadOnlyData.ToArray());
        for (int x = 0; x < 33; x++)
        {
            Assert.Equal(x % 2 == 0 ? RgbaColor.Black : RgbaColor.White, a.GetPixel(x, 0));
        }

        // A hard step inside a long list: 10 black stops, red and blue at 0.5, then 10 white stops.
        var step = new List<GradientStop>();
        for (int k = 0; k < 10; k++)
        {
            step.Add(new GradientStop(k * 0.05, RgbaColor.Black));
            step.Add(new GradientStop(0.55 + (k * 0.05), RgbaColor.White));
        }

        step.Add(new GradientStop(0.5, Red));
        step.Add(new GradientStop(0.5, Blue));
        RasterImage hard = White(11, 1, PixelFormat.Rgb24).Draw(c => c.FillLinearGradient(0.5, 0, 10.5, 0, step.ToArray()));
        Assert.Equal(RgbaColor.Black, hard.GetPixel(4, 0));
        Assert.Equal(Blue, hard.GetPixel(5, 0));
        Assert.Equal(RgbaColor.White, hard.GetPixel(6, 0));
    }

    // ---------------------------------------------------------------- Degenerate shapes

    [Fact]
    public void Degenerate_Lines_Rectangles_And_Polygons()
    {
        RasterImage dot = Transparent(10, 10).Draw(c => c.DrawLine(5, 5, 5, 5, Red, 4));
        Assert.InRange(CoverageSum(dot), (Math.PI * 4) - 0.2, (Math.PI * 4) + 0.2);
        Assert.Equal(Red, dot.GetPixel(5, 5));

        RasterImage empty = Transparent(10, 10).Draw(c => c
            .FillRectangle(2, 2, 0, 5, Red)
            .FillRectangle(2, 2, 5, 0, Red)
            .FillRoundedRectangle(2, 2, 0, 0, 3, Red)
            .FillEllipse(5, 5, 3, 0, Red));
        Assert.All(empty.ReadOnlyData.ToArray(), v => Assert.Equal(0, v));

        // A zero-sized rectangle outline is the stroke's square; a zero-sized ellipse outline is its pen disc.
        RasterImage square = Transparent(10, 10).Draw(c => c.DrawRectangle(4, 4, 0, 0, Red, 2));
        AssertRegion(square, (x, y) => x is 3 or 4 && y is 3 or 4 ? Red : RgbaColor.Transparent);
        RasterImage disc = Transparent(10, 10).Draw(c => c.DrawCircle(5, 5, 0, Red, 4));
        Assert.InRange(CoverageSum(disc), (Math.PI * 4) - 0.2, (Math.PI * 4) + 0.2);

        // Repeated vertices change nothing.
        (double, double)[] plain = [(1, 1), (8, 1), (8, 8), (1, 8)];
        (double, double)[] repeated = [(1, 1), (1, 1), (8, 1), (8, 1), (8, 1), (8, 8), (1, 8), (1, 8), (1, 1)];
        Assert.Equal(
            Transparent(10, 10).Draw(c => c.FillPolygon(plain, Red)).ReadOnlyData.ToArray(),
            Transparent(10, 10).Draw(c => c.FillPolygon(repeated, Red)).ReadOnlyData.ToArray());
        FilterTestSupport.AssertNear(
            Transparent(10, 10).Draw(c => c.DrawPolygon(plain, Red, 1.5)),
            Transparent(10, 10).Draw(c => c.DrawPolygon(repeated, Red, 1.5)),
            1);
        FilterTestSupport.AssertNear(
            Transparent(10, 10).Draw(c => c.DrawPolyline([(1, 1), (8, 8)], Red, 1.5)),
            Transparent(10, 10).Draw(c => c.DrawPolyline([(1, 1), (1, 1), (4.5, 4.5), (4.5, 4.5), (8, 8)], Red, 1.5)),
            1);
    }

    [Fact]
    public void Very_Thin_Strokes_Keep_Their_Area()
    {
        // Vertical: exactly 0.05 of each pixel it crosses (5 % of 255 = 12.75).
        RasterImage vertical = Transparent(8, 8).Draw(c => c.DrawLine(4.5, -1, 4.5, 9, Red, 0.05));
        for (int y = 0; y < 8; y++)
        {
            Assert.Equal(13, vertical.GetPixel(4, y).A);
            Assert.Equal(0, vertical.GetPixel(3, y).A);
            Assert.Equal(0, vertical.GetPixel(5, y).A);
        }

        // Diagonal: area 0.05 x 8√2, only near the diagonal.
        RasterImage diagonal = Transparent(8, 8).Draw(c => c.DrawLine(-1, -1, 9, 9, Red, 0.05));
        Assert.InRange(CoverageSum(diagonal), (0.05 * 8 * Math.Sqrt(2)) - 0.1, (0.05 * 8 * Math.Sqrt(2)) + 0.1);
        for (int y = 0; y < 8; y++)
        {
            for (int x = 0; x < 8; x++)
            {
                if (Math.Abs(x - y) > 1)
                {
                    Assert.Equal(0, diagonal.GetPixel(x, y).A);
                }
            }
        }
    }

    [Fact]
    public void Control_Characters_Draw_As_Boxes_Except_Line_Breaks()
    {
        byte[] box = Transparent(30, 30).Draw(c => c.DrawText("\u20ac", 5, 5, 20, Red)).ReadOnlyData.ToArray();
        foreach (string control in new[] { "\t", "\0", "\u0007", "\u001b", "\u007f" })
        {
            Assert.Equal(box, Transparent(30, 30).Draw(c => c.DrawText(control, 5, 5, 20, Red)).ReadOnlyData.ToArray());
        }

        Assert.Equal(
            Transparent(60, 30).Draw(c => c.DrawText("A\tB", 5, 5, 20, Red)).ReadOnlyData.ToArray(),
            Transparent(60, 30).Draw(c => c.DrawText("A\u20acB", 5, 5, 20, Red)).ReadOnlyData.ToArray());
        Assert.Equal(RasterCanvas.MeasureText("A\u20acB", 20), RasterCanvas.MeasureText("A\tB", 20));
        Assert.All(Transparent(10, 10).Draw(c => c.DrawText("\r\r\n\n", 2, 2, 8, Red)).ReadOnlyData.ToArray(), v => Assert.Equal(0, v));
    }

    [Fact]
    public void Dirty_Mono1_Padding_Is_Cleared_And_Never_Painted()
    {
        RasterImage mono = White(13, 6, PixelFormat.Mono1);
        for (int y = 0; y < mono.Height; y++)
        {
            mono.GetRowSpan(y)[^1] |= 0b0000_0111; // padding bits of a 13-pixel row
        }

        GradientStop[] stops = [new(0, RgbaColor.Black), new(1, RgbaColor.White)];
        RasterImage result = mono.Draw(c => c
            .FillLinearGradient(0, 0, 40, 0, stops, 8, 0, 100, 2)
            .FillRadialGradient(12, 3, 1, [new(0, RgbaColor.Black)], 10, 2, 100, 2)
            .DrawLine(0, 4.5, 100, 4.5, RgbaColor.Black, 1)
            .DrawPolygon([(10, 0), (20, 0), (20, 6)], RgbaColor.Black, 2)
            .FillPolygon([(11, 0), (30, 0), (30, 30), (11, 30)], RgbaColor.Black)
            .DrawImage(RasterImageLayoutTests.Solid(8, 2, PixelFormat.Gray8, RgbaColor.Black), 9, 4));

        RasterImageLayoutTests.AssertMono1PaddingIsZero(result);
        Assert.Equal(RgbaColor.Black, result.GetPixel(12, 0));
        Assert.Equal(RgbaColor.Black, result.GetPixel(12, 5));
        Assert.Equal(RgbaColor.White, result.GetPixel(0, 0));
    }

    // ---------------------------------------------------------------- Threading

    [Fact]
    public void Canvas_Rejects_Use_From_Another_Thread()
    {
        RasterImage source = White(4, 4, PixelFormat.Rgba32);
        Exception? caught = null;
        RasterImage result = source.Draw(c =>
        {
            var thread = new Thread(() =>
            {
                try
                {
                    c.FillRectangle(0, 0, 4, 4, Red);
                }
                catch (Exception e)
                {
                    caught = e;
                }
            });
            thread.Start();
            thread.Join();
            c.FillRectangle(0, 0, 1, 1, Blue); // still usable on its own thread
        });

        InvalidOperationException error = Assert.IsType<InvalidOperationException>(caught);
        Assert.Contains("thread", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Blue, result.GetPixel(0, 0));
        Assert.Equal(RgbaColor.White, result.GetPixel(3, 3));
    }

    [Fact]
    public void MeasureText_Rejects_Sizes_That_Overflow()
    {
        Assert.Throws<ArgumentOutOfRangeException>("fontSize", () => RasterCanvas.MeasureText("WW", double.MaxValue));
        Assert.Throws<ArgumentOutOfRangeException>("fontSize", () => RasterCanvas.MeasureText("a\nb", double.MaxValue));
        Assert.Equal(0.944 * 1e300, RasterCanvas.MeasureText("W", 1e300).Width, 1e288);
    }

    // ---------------------------------------------------------------- Helpers

    private static RasterImage White(int width, int height, PixelFormat format) =>
        RasterImageLayoutTests.Solid(width, height, format, RgbaColor.White);

    private static RasterImage Transparent(int width, int height) => new(width, height, PixelFormat.Rgba32);

    /// <summary>The total alpha of an <see cref="PixelFormat.Rgba32"/> image, in pixels (the painted area for an opaque color).</summary>
    private static double CoverageSum(RasterImage image)
    {
        double sum = 0;
        foreach (RgbaColor p in FilterTestSupport.Pixels(image))
        {
            sum += p.A / 255.0;
        }

        return sum;
    }

    private static void AssertRegion(RasterImage image, Func<int, int, RgbaColor> expected)
    {
        for (int y = 0; y < image.Height; y++)
        {
            for (int x = 0; x < image.Width; x++)
            {
                Assert.Equal(expected(x, y), image.GetPixel(x, y));
            }
        }
    }
}
