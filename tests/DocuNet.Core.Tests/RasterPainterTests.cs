using System.Collections.Concurrent;
using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

/// <summary>
/// <see cref="RasterPath"/> hands <see cref="RasterPainter"/> cells and runs instead of whole rows, and the painters take
/// shortcuts for runs. Every shortcut must give the pixels that <see cref="RasterCompositor.CompositePixel"/> gives one by one.
/// </summary>
public sealed class RasterPainterTests
{
    private static readonly BlendMode[] BlendModes = Enum.GetValues<BlendMode>();

    public static TheoryData<PixelFormat> Formats => [.. Enum.GetValues<PixelFormat>()];

    [Theory]
    [MemberData(nameof(Formats))]
    public void Solid_Runs_Match_Single_Pixels_For_Every_Backdrop_Value_And_Blend_Mode(PixelFormat format)
    {
        // 256 columns, so every 8-bit channel has every value, and enough rows for the remembered results.
        RasterImage backdrop = Backdrop(format, 256, 6);
        foreach (BlendMode blendMode in BlendModes)
        {
            foreach (byte alpha in new byte[] { 0, 1, 96, 128, 254, 255 })
            {
                var color = new RgbaColor(200, 0, 77, alpha);
                AssertMatchesSinglePixels(backdrop, color, blendMode, _ => 1, c => c.FillRectangle(0, 0, 256, 6, color, blendMode));
                AssertMatchesSinglePixels(backdrop, color, blendMode, _ => 0.375, c =>
                {
                    for (int y = 0; y < 6; y++)
                    {
                        c.FillRectangle(0, y + 0.25, 256, 0.375, color, blendMode);
                    }
                });
            }
        }
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void One_Shape_With_Long_Runs_Of_Different_Coverage_Matches_Single_Pixels(PixelFormat format)
    {
        RasterImage backdrop = Backdrop(format, 700, 5);
        var color = new RgbaColor(10, 220, 130, 180);
        double[] coverage = [0, 0.5, 1, 1, 0.25];
        AssertMatchesSinglePixels(backdrop, color, BlendMode.Overlay, y => coverage[y], c => c.FillRectangle(0, 1.5, 700, 2.75, color, BlendMode.Overlay));
    }

    [Theory]
    [InlineData(BlendMode.Normal, 255)]
    [InlineData(BlendMode.Difference, 255)] // white inverts
    [InlineData(BlendMode.Multiply, 0)]
    public void Mono1_Runs_Start_And_End_At_Any_Bit(BlendMode blendMode, byte red)
    {
        RasterImage backdrop = Backdrop(PixelFormat.Mono1, 45, 3);
        var color = new RgbaColor(red, red, red);
        for (int left = 0; left < 18; left++)
        {
            for (int right = left + 1; right <= 45; right++)
            {
                RasterImage expected = backdrop.Crop(0, 0, 45, 3);
                for (int x = left; x < right; x++)
                {
                    double value = red / 255.0;
                    RasterCompositor.CompositePixel(expected.GetRowSpan(1), PixelFormat.Mono1, x, value, value, value, 1, blendMode, AlphaCompositionMode.SrcOver);
                }

                RasterImage actual = backdrop.Draw(c => c.FillRectangle(left, 1, right - left, 1, color, blendMode));
                Assert.Equal(Bytes(expected), Bytes(actual));
            }
        }
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Gradients_Match_Single_Pixels_On_Small_And_Large_Images(PixelFormat format)
    {
        GradientStop[] opaque = [new(0.1, new RgbaColor(250, 10, 0)), new(0.4, new RgbaColor(0, 200, 90)), new(1, new RgbaColor(9, 9, 255))];
        GradientStop[] translucent = [new(0, new RgbaColor(250, 10, 0, 40)), new(0.7, new RgbaColor(0, 200, 90)), new(1, new RgbaColor(9, 9, 255, 0))];
        foreach ((int width, int height) in new[] { (40, 20), (640, 420) }) // the second one is painted by several threads
        {
            RasterImage backdrop = Backdrop(format, width, height);
            foreach (GradientStop[] stops in new[] { opaque, translucent })
            {
                foreach (BlendMode blendMode in new[] { BlendMode.Normal, BlendMode.Screen })
                {
                    RasterImage expected = backdrop.Crop(0, 0, width, height);
                    var paint = new LinearGradientPaint(3, 5, width * 0.8, height, stops);
                    for (int y = 2; y < height; y++)
                    {
                        for (int x = 1; x < width - 3; x++)
                        {
                            paint.Sample(x + 0.5, y + 0.5, out double r, out double g, out double b, out double a);
                            double coverage = (x == 1 ? 0.5 : 1) * (y == 2 ? 0.25 : 1);
                            RasterCompositor.CompositePixel(expected.GetRowSpan(y), format, x, r, g, b, a * coverage, blendMode, AlphaCompositionMode.SrcOver);
                        }
                    }

                    RasterImage actual = backdrop.Draw(c => c.FillLinearGradient(
                        3, 5, width * 0.8, height, stops, 1.5, 2.75, width - 4.5, height, blendMode));
                    Assert.Equal(Bytes(expected), Bytes(actual));
                }
            }
        }
    }

    [Fact]
    public void Gradient_On_A_Small_Image_Stays_On_The_Calling_Thread()
    {
        var paint = new ThreadRecordingPaint();
        var image = new RasterImage(500, 500, PixelFormat.Rgb24);
        var path = new RasterPath(500, 500);
        path.AddRectangle(0, 0, 500, 500);
        path.Fill(FillRule.NonZero, new GradientPainter(image, paint, BlendMode.Normal));

        Assert.Equal([Environment.CurrentManagedThreadId], paint.ThreadIds.Keys);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(63)]
    [InlineData(64)]
    [InlineData(65)]
    [InlineData(200)]
    public void Whole_Pixel_Rectangles_Cover_Exactly_Their_Pixels(int width)
    {
        for (int left = 0; left < width; left++)
        {
            for (int right = left + 1; right <= width; right += right < 70 ? 1 : 29)
            {
                // A second span in the row, so that there is something to skip.
                var path = new RasterPath(width, 1);
                path.AddRectangle(left, 0, right - left, 1);
                path.AddRectangle(width - 0.5, 0, 4, 1);
                float[] coverage = Rasterize(path, FillRule.NonZero, width, 1);
                for (int x = 0; x < width; x++)
                {
                    float outside = x == width - 1 ? 0.5f : 0;
                    Assert.Equal(x >= left && x < right ? 1 : outside, coverage[x]);
                }
            }
        }
    }

    [Fact]
    public void Merged_Spans_Of_Shapes_Give_The_Same_Coverage_As_Sorted_Crossings()
    {
        var random = new Random(11);
        for (int round = 0; round < 150; round++)
        {
            int width = random.Next(1, 220);
            int height = random.Next(1, 40);
            int count = round % 10 == 0 ? 400 : random.Next(2, 30);
            double pen = random.NextDouble() * (round % 3 == 0 ? 12 : 1.5);
            var points = new (double X, double Y)[count];
            for (int i = 0; i < count; i++)
            {
                points[i] = i > 0 && random.Next(5) == 0
                    ? (random.Next(width), points[i - 1].Y)
                    : ((random.NextDouble() * 1.4 - 0.2) * width, (random.NextDouble() * 1.4 - 0.2) * height);
            }

            AssertSameAsSortedCrossings(width, height, path => path.AddStroke(points, pen, closed: false));
        }
    }

    [Fact]
    public void Many_Shapes_That_Start_On_One_Row_In_No_Order_Are_Merged()
    {
        AssertSameAsSortedCrossings(900, 9, path =>
        {
            for (int i = 0; i < 700; i++)
            {
                path.AddCircle((i * 397 % 700 * 1.3) + 0.37, 4.5, 0.3 + (i % 5 * 0.4));
            }
        });
    }

    [Fact]
    public void Shapes_That_Touch_Exactly_Are_Joined_As_Their_Sorted_Crossings_Are()
    {
        for (int i = 1; i < 100; i++)
        {
            double seam = 10 + (i / 100.0);
            AssertSameAsSortedCrossings(24, 12, path =>
            {
                path.AddRoundedRectangle(2, 1, seam - 2, 10, 2);
                path.AddRoundedRectangle(seam, 1.5, 8, 9, 2);
            });
            AssertSameAsSortedCrossings(24, 12, path =>
            {
                path.AddRoundedRectangle(2, 1.5, seam - 2, 9, 2);
                path.AddRoundedRectangle(seam, 1, 8, 10, 2);
            });
        }
    }

    [Fact]
    public void Gradient_Paints_Several_Runs_In_A_Row()
    {
        var expected = new RasterImage(640, 420, PixelFormat.Mono1);
        var actual = new RasterImage(640, 420, PixelFormat.Mono1);
        GradientStop[] white = [new(0, RgbaColor.White)];
        var path = new RasterPath(640, 420);
        for (int x = 3; x < 600; x += 100)
        {
            path.AddRectangle(x, 0, 62, 420);
            for (int y = 0; y < 420; y++)
            {
                for (int i = x; i < x + 62; i++)
                {
                    expected.SetPixel(i, y, RgbaColor.White);
                }
            }
        }

        path.Fill(FillRule.NonZero, new GradientPainter(actual, new LinearGradientPaint(0, 0, 1, 1, white), BlendMode.Normal));

        Assert.Equal(Bytes(expected), Bytes(actual));
    }

    [Theory]
    [InlineData(2, 500_000)]
    [InlineData(4, 200_000)]
    [InlineData(80, 100_000)] // wide enough for batches painted by several threads
    [InlineData(80, GradientPainter.MaxBatchedRuns)]
    [InlineData(80, GradientPainter.MaxBatchedRuns + 1)]
    public void Gradient_On_A_Tall_Image_Matches_Single_Pixels_With_Bounded_Memory(int width, int height)
    {
        GradientStop[] stops = [new(0, new RgbaColor(250, 10, 0)), new(0.4, new RgbaColor(0, 200, 90, 128)), new(1, new RgbaColor(9, 9, 255))];
        var paint = new LinearGradientPaint(0, 0, width, height, stops);
        var expected = new RasterImage(width, height, PixelFormat.Rgb24);
        for (int y = 0; y < height; y++)
        {
            Span<byte> row = expected.GetRowSpan(y);
            for (int x = 0; x < width; x++)
            {
                paint.Sample(x + 0.5, y + 0.5, out double r, out double g, out double b, out double a);
                RasterCompositor.CompositePixel(row, PixelFormat.Rgb24, x, r, g, b, a, BlendMode.Normal, AlphaCompositionMode.SrcOver);
            }
        }

        var actual = new RasterImage(width, height, PixelFormat.Rgb24);
        long before = GC.GetAllocatedBytesForCurrentThread();
        var path = new RasterPath(width, height);
        path.AddRectangle(0, 0, width, height);
        path.Fill(FillRule.NonZero, new GradientPainter(actual, paint, BlendMode.Normal));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // One list of all runs takes at least 16 bytes per row: 1.6 MB for the smallest of the tall images here.
        Assert.InRange(allocated, 0, 512 * 1024);
        for (int y = 0; y < height; y++)
        {
            Assert.True(expected.GetReadOnlyRowSpan(y).SequenceEqual(actual.GetReadOnlyRowSpan(y)), $"Row {y} differs.");
        }
    }

    [Fact]
    public void Gradient_Batches_May_End_Between_Two_Runs_Of_A_Row()
    {
        const int Height = (GradientPainter.MaxBatchedRuns * 2) + 100;
        var expected = new RasterImage(300, Height, PixelFormat.Mono1);
        var actual = new RasterImage(300, Height, PixelFormat.Mono1);
        GradientStop[] white = [new(0, RgbaColor.White)];
        var painter = new GradientPainter(actual, new LinearGradientPaint(0, 0, 1, 1, white), BlendMode.Normal);
        for (int y = 0; y < Height; y++)
        {
            foreach ((int x, int length) in new[] { (3, 98), (101, 90), (195, 100) }) // neighbors share a byte
            {
                painter.PaintRun(y, x, length, 1);
                for (int i = x; i < x + length; i++)
                {
                    expected.SetPixel(i, y, RgbaColor.White);
                }
            }
        }

        painter.Complete();

        Assert.True(Bytes(expected).AsSpan().SequenceEqual(Bytes(actual)));
    }

    private static void AssertSameAsSortedCrossings(int width, int height, Action<RasterPath> build)
    {
        var merged = new RasterPath(width, height);
        build(merged);
        var sorted = new RasterPath(width, height);
        build(sorted);
        sorted.AddRectangle(width + 5, 0, 1, height); // invisible, but edges take the general way

        Assert.Equal(Rasterize(sorted, FillRule.NonZero, width, height), Rasterize(merged, FillRule.NonZero, width, height));
    }

    private static float[] Rasterize(RasterPath path, FillRule rule, int width, int height)
    {
        var painter = new CoverageRecorder(width, height);
        path.Fill(rule, painter);
        return painter.Coverage;
    }

    private static void AssertMatchesSinglePixels(
        RasterImage backdrop, RgbaColor color, BlendMode blendMode, Func<int, double> coverage, Action<RasterCanvas> draw)
    {
        RasterImage expected = backdrop.Crop(0, 0, backdrop.Width, backdrop.Height);
        for (int y = 0; y < expected.Height; y++)
        {
            for (int x = 0; x < expected.Width && coverage(y) > 0; x++)
            {
                RasterCompositor.CompositePixel(
                    expected.GetRowSpan(y), expected.Format, x, color.R / 255.0, color.G / 255.0, color.B / 255.0, color.A / 255.0 * coverage(y),
                    blendMode, AlphaCompositionMode.SrcOver);
            }
        }

        Assert.Equal(Bytes(expected), Bytes(backdrop.Draw(draw)));
    }

    /// <summary>
    /// Channels that go through all their values, with rows of opaque pixels, of any alpha, of both in turns, and of
    /// neighbors that are alike.
    /// </summary>
    private static RasterImage Backdrop(PixelFormat format, int width, int height)
    {
        var image = new RasterImage(width, height, format);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                byte value = (byte)(y % 3 == 2 ? x / 20 * 20 : x);
                byte alpha = (y % 3) switch
                {
                    0 => 255,
                    1 => value,
                    _ => (byte)(x / 40 % 2 == 0 ? 255 : 254 - (x / 80 * 60)),
                };
                image.SetPixel64(x, y, new Rgba64Color(
                    (ushort)(value * 257), (ushort)(((value + 85) & 255) * 257), (ushort)((255 - value) * 257), (ushort)(alpha * 257)));
            }
        }

        return image;
    }

    private static byte[] Bytes(RasterImage image)
    {
        var bytes = new List<byte>();
        for (int y = 0; y < image.Height; y++)
        {
            bytes.AddRange(image.GetReadOnlyRowSpan(y));
        }

        return [.. bytes];
    }

    /// <summary>Records each pixel's coverage and fails when a pixel is painted twice.</summary>
    private sealed class CoverageRecorder(int width, int height) : RasterPainter
    {
        private readonly bool[] _painted = new bool[width * height];

        public float[] Coverage { get; } = new float[width * height];

        public override void PaintCells(int y, int x, ReadOnlySpan<float> coverage)
        {
            for (int i = 0; i < coverage.Length; i++)
            {
                PaintRun(y, x + i, 1, coverage[i]);
            }
        }

        public override void PaintRun(int y, int x, int length, float coverage)
        {
            Assert.InRange(length, 1, width - x);
            for (int i = (y * width) + x; i < (y * width) + x + length; i++)
            {
                Assert.False(_painted[i]);
                _painted[i] = true;
                Coverage[i] = coverage;
            }
        }
    }

    private sealed class ThreadRecordingPaint() : GradientPaint([new GradientStop(0, RgbaColor.Black), new GradientStop(1, RgbaColor.White)])
    {
        public ConcurrentDictionary<int, bool> ThreadIds { get; } = new();

        protected override double Parameter(double x, double y)
        {
            ThreadIds[Environment.CurrentManagedThreadId] = true;
            return x / 500;
        }
    }
}
