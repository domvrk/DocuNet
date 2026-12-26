using System.Globalization;
using System.Text;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Rendering;
using Xunit;
using FillRule = DocuNet.Pdf.Rendering.FillRule;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;
using static DocuNet.Pdf.Tests.RenderTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// Filled rectangles are painted without scan-converting a polygon, and the empty inside of an outline is skipped. Pixels
/// and charged work must be what the general path gives. A subpath of one point on a corner of the rectangle selects that
/// general path without adding any area.
/// </summary>
public sealed class SolidFillTests
{
    private const int Width = 90;
    private const int Height = 70;

    /// <summary>What <see cref="PdfPath.Flatten"/> charges for the extra point of the general path.</summary>
    private const int ExtraPointWork = 1;

    private static readonly PdfDocument Document = PdfDocument.Open(PagePdf(string.Empty));

    private static readonly double[] Special =
        [0, 0.5, 0.125, 0.875, -3, 12, 45, Width, Height, -1e300, 1e300, 1e9, double.MaxValue, 1e-300, 1e-13, double.NaN, double.PositiveInfinity];

    [Fact]
    public void Rectangles_Have_The_Pixels_And_The_Work_Of_The_General_Path()
    {
        var random = new Random(1);
        for (int i = 0; i < 6000; i++)
        {
            double x = Coordinate(random, Width), y = Coordinate(random, Height);
            double width = Extent(random, Width), height = Extent(random, Height);
            PdfMatrix ctm = Matrix(random);
            double alpha = random.Next(3) switch { 0 => random.NextDouble(), 1 => random.Next(2) == 0 ? 0.998 : 0.0019, _ => 1 };
            PdfPath? clip = Clip(random);
            FillRule rule = random.Next(2) == 0 ? FillRule.NonZero : FillRule.EvenOdd;

            (byte[] actual, long work) = Fill(Rectangle(x, y, width, height, general: false), rule, ctm, alpha, clip);
            (byte[] expected, long expectedWork) = Fill(Rectangle(x, y, width, height, general: true), rule, ctm, alpha, clip);

            Assert.True(expected.AsSpan().SequenceEqual(actual), $"case {i}: {x} {y} {width} {height}, {ctm}, alpha {alpha}");
            Assert.Equal(expectedWork - ExtraPointWork, work);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0.004)]
    [InlineData(0.4)]
    public void Four_And_Five_Point_Outlines_That_Are_Nearly_Rectangles_Match_The_General_Path(double slant)
    {
        (double X, double Y)[][] outlines =
        [
            [(10.3, 5.2), (70.7, 5.2), (70.7 + slant, 60.9), (10.3, 60.9)],
            [(10.3, 5.2), (10.3, 60.9), (70.7, 60.9 + slant), (70.7, 5.2)],
            [(10.3, 5.2), (10.3, 60.9), (70.7, 60.9), (70.7, 5.2), (10.3 + slant, 5.2)],
            [(10.3, 5.2), (70.7, 60.9), (70.7, 5.2), (10.3, 60.9 + slant)], // crosses itself
            [(10.3, 5.2), (10.3, 60.9), (10.3 + slant, 5.2), (70.7, 5.2)],  // folds back on itself
        ];
        foreach ((double X, double Y)[] outline in outlines)
        {
            (byte[] actual, _) = Fill(Polygon(outline), FillRule.NonZero, PdfMatrix.Identity, 0.7, clip: null);
            PdfPath general = Polygon(outline);
            general.MoveTo(outline[0].X, outline[0].Y);
            general.Close();
            (byte[] expected, _) = Fill(general, FillRule.NonZero, PdfMatrix.Identity, 0.7, clip: null);
            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public void Edges_Between_Pixels_Are_Anti_Aliased()
    {
        RasterDevice device = Device(Width, Height, out RasterImage canvas, out _);
        device.FillPath(Rectangle(10.25, 20.5, 30.5, 10, general: false), State(device), FillRule.NonZero);
        byte[] pixels = canvas.ReadOnlyData.ToArray();

        Assert.Equal(255 - 191, Red(pixels, 10, 25));  // three quarters of the pixel
        Assert.Equal(255 - 191, Red(pixels, 40, 25));
        Assert.Equal(0, Red(pixels, 11, 25));
        Assert.Equal(0, Red(pixels, 39, 25));
        Assert.Equal(255 - 128, Red(pixels, 25, 20));  // two of the four sub-scanlines
        Assert.Equal(255 - 128, Red(pixels, 25, 30));
        Assert.Equal(255, Red(pixels, 9, 25));
        Assert.Equal(255, Red(pixels, 41, 25));
        Assert.Equal(255, Red(pixels, 25, 19));
        Assert.Equal(255, Red(pixels, 25, 31));
    }

    [Fact]
    public void Shapes_Far_Apart_In_One_Path_Look_Like_Shapes_Painted_One_By_One()
    {
        // The rows of the combined path have gaps of every width around the smallest one that is skipped.
        var random = new Random(2);
        for (int i = 0; i < 400; i++)
        {
            const int CanvasWidth = 900;
            var together = new PdfPath();
            var parts = new List<PdfPath>();
            double x = random.NextDouble() * 40;
            while (x < CanvasWidth)
            {
                double width = random.Next(3) switch { 0 => random.NextDouble(), 1 => random.Next(1, 4), _ => random.NextDouble() * 60 };
                double y = random.NextDouble() * 6, height = random.NextDouble() * 8;
                PdfPath part = Rectangle(x, y, width, height, general: true);
                together.Rectangle(x, y, width, height);
                parts.Add(part);

                // The next shape starts in another pixel, so no pixel is painted twice.
                double gap = random.Next(3) == 0 ? random.NextDouble() * 300 : random.NextDouble() * 24;
                x = Math.Floor(x + width) + 1 + gap;
            }

            RasterDevice expected = Device(CanvasWidth, 16, out RasterImage expectedCanvas, out _);
            parts.ForEach(part => expected.FillPath(part, State(expected), FillRule.NonZero));
            RasterDevice actual = Device(CanvasWidth, 16, out RasterImage actualCanvas, out _);
            actual.FillPath(together, State(actual), FillRule.NonZero);

            Assert.True(expectedCanvas.ReadOnlyData.SequenceEqual(actualCanvas.ReadOnlyData), $"case {i} differs");
        }
    }

    [Fact]
    public void A_Frame_Is_Its_Four_Sides()
    {
        var frame = new PdfPath();
        frame.Rectangle(5.3, 4, 500.4, 60);
        frame.Rectangle(8.6, 7, 493.1, 54);
        RasterDevice actual = Device(520, 70, out RasterImage actualCanvas, out _);
        actual.FillPath(frame, State(actual), FillRule.EvenOdd);

        RasterDevice expected = Device(520, 70, out RasterImage expectedCanvas, out _);
        (double, double, double, double)[] sides = [(5.3, 4, 500.4, 3), (5.3, 61, 500.4, 3), (5.3, 7, 3.3, 54), (501.7, 7, 4, 54)];
        foreach ((double x, double y, double width, double height) in sides)
        {
            expected.FillPath(Rectangle(x, y, width, height, general: true), State(expected), FillRule.NonZero);
        }

        Assert.Equal(expectedCanvas.ReadOnlyData.ToArray(), actualCanvas.ReadOnlyData.ToArray());
    }

    [Fact]
    public void Skipped_Gaps_Are_Still_Charged()
    {
        // Two edges per rectangle; sorting n of them is charged n * (1 + log2(n + 1)).
        var frame = new PdfPath();
        frame.Rectangle(2, 1, 80, 50);
        frame.Rectangle(4, 1, 76, 50);
        RasterDevice device = Device(Width, Height, out _, out RenderBudget budget);
        device.FillPath(frame, State(device), FillRule.EvenOdd);

        const int Sort = 4 * (1 + 2);
        Assert.Equal(8 + Sort + (50 * (80 + (4 * (Sort + 4)))), budget.Work);
    }

    [Fact]
    public void Repeated_Page_Fills_Still_Exhaust_The_Work_Budget()
    {
        RasterDevice device = Device(1000, 20, out _, out RenderBudget budget);
        PdfPath page = Rectangle(0, 0, 1000, 20, general: false);
        long affordable = budget.MaxWork / (4 + 4 + (20 * (1000 + 24)));
        for (long i = 0; i < affordable; i++)
        {
            device.FillPath(page, State(device), FillRule.NonZero);
        }

        ImageCodecException error = Assert.Throws<ImageCodecException>(() => device.FillPath(page, State(device), FillRule.NonZero));
        Assert.True(error.IsLimitExceeded);
    }

    [Fact]
    public void A_Shape_Cut_Off_By_The_Budget_Leaves_Nothing_Behind()
    {
        ClipRegion page = ClipRegion.FromRectangle(new PixelRect(0, 0, Width, Height));
        List<Polyline> large = Polygon((3.3, 1.2), (80.1, 5.7), (60.4, 66.6)).Flatten(PdfMatrix.Identity, 0.2, Budget());
        List<Polyline> small = Polygon((20.5, 10.2), (70.3, 30.1), (25.2, 50.9)).Flatten(PdfMatrix.Identity, 0.2, Budget());
        byte[] expected = Coverage(page.IntersectPath(small, FillRule.NonZero, new ScanlineRasterizer(), Budget()));

        RenderBudget whole = Budget();
        page.IntersectPath(large, FillRule.NonZero, new ScanlineRasterizer(), whole);
        for (long affordable = 0; affordable < whole.Work; affordable += 97)
        {
            var rasterizer = new ScanlineRasterizer();
            RenderBudget budget = Budget();
            budget.AddWork(budget.MaxWork - affordable);
            Assert.Throws<ImageCodecException>(() => page.IntersectPath(large, FillRule.NonZero, rasterizer, budget));
            Assert.Equal(expected, Coverage(page.IntersectPath(small, FillRule.NonZero, rasterizer, Budget())));
        }
    }

    [Fact]
    public void A_Cancelled_Render_Stops_Before_The_Next_Row()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var canvas = new RasterImage(Width, Height, PixelFormat.Rgb24);
        var device = new RasterDevice(
            canvas,
            PdfMatrix.Identity,
            new RenderBudget(ImageDecodeLimits.Default, Width * Height, cancellation.Token),
            PdfWarnings.Strict,
            new PdfIccProfileCache(Document, ImageDecodeLimits.Default));
        var white = new GraphicsState { Clip = device.FullClip, FillColor = new RgbColor(255, 255, 255) };

        Assert.Throws<OperationCanceledException>(() => device.FillPath(Rectangle(0, 0, Width, Height, general: false), white, FillRule.NonZero));
        Assert.True(canvas.ReadOnlyData.IndexOfAnyExcept((byte)0) < 0);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(90, 1)]
    [InlineData(180, 1.7)]
    [InlineData(270, 0.6)]
    public void Pages_Of_Rectangles_Match_The_General_Path(int rotation, double userUnit)
    {
        var random = new Random(3);
        var direct = new StringBuilder();
        var general = new StringBuilder();
        for (int i = 0; i < 60; i++)
        {
            string color = string.Create(CultureInfo.InvariantCulture, $"{random.NextDouble():F3} {random.NextDouble():F3} 0.4 rg ");
            string clip = i % 3 == 0 ? "50 95 m 110 20 l -10 5 l h W n " : string.Empty;
            string turn = i % 4 == 0 ? "0 1 -1 0 100 0 cm " : string.Empty;
            string corner = string.Create(CultureInfo.InvariantCulture, $"{random.NextDouble() * 90:F3} {random.NextDouble() * 90:F3}");
            string rectangle = string.Create(CultureInfo.InvariantCulture, $"{corner} {random.NextDouble() * 70:F3} {random.NextDouble() * 70:F3} re");
            direct.Append(CultureInfo.InvariantCulture, $"q {color}{clip}{turn}{rectangle} f Q\n");
            general.Append(CultureInfo.InvariantCulture, $"q {color}{clip}{turn}{rectangle} {corner} m h f Q\n");
        }

        byte[] RenderPage(StringBuilder content) => Render(
            PagePdf(content.ToString(), null, 100, 100, ("Rotate", I(rotation)), ("UserUnit", new PdfReal(userUnit))), 97).ReadOnlyData.ToArray();

        Assert.Equal(RenderPage(general), RenderPage(direct));
    }

    [Fact]
    public void Shapes_Look_Like_Shapes_Painted_Through_Narrow_Strips()
    {
        // No strip has enough pixels to be painted as a run, so every pixel is blended on its own.
        const int Strip = 15;
        const int CanvasWidth = 300;
        var random = new Random(4);
        for (int i = 0; i < 250; i++)
        {
            PdfPath shape = Blob(random, CanvasWidth);
            PdfPath? clip = random.Next(3) switch { 0 => Blob(random, CanvasWidth), 1 => Clip(random), _ => null };
            FillRule rule = random.Next(2) == 0 ? FillRule.NonZero : FillRule.EvenOdd;
            var color = new RgbColor((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256));
            double alpha = random.Next(3) == 0 ? 1 : random.NextDouble();

            RasterDevice whole = Device(CanvasWidth, Height, out RasterImage actual, out _);
            RasterDevice strips = Device(CanvasWidth, Height, out RasterImage expected, out _);
            for (int k = 0; k < actual.Data.Length; k++)
            {
                actual.Data[k] = expected.Data[k] = (byte)random.Next(256);
            }

            GraphicsState StateOf(RasterDevice device)
            {
                GraphicsState state = State(device);
                state.Clip = clip is null ? state.Clip : device.IntersectClip(clip, state, FillRule.NonZero);
                state.FillColor = color;
                state.FillAlpha = alpha;
                return state;
            }

            whole.FillPath(shape, StateOf(whole), rule);
            for (int x = 0; x < CanvasWidth; x += Strip)
            {
                GraphicsState state = StateOf(strips);
                state.Clip = strips.IntersectClip(Rectangle(x, 0, Strip, Height, general: false), state, FillRule.NonZero);
                strips.FillPath(shape, state, rule);
            }

            Assert.True(expected.ReadOnlyData.SequenceEqual(actual.ReadOnlyData), $"case {i} differs");
        }
    }

    [Fact]
    public void Every_Opacity_Blends_A_Run_Like_Single_Pixels()
    {
        // Every combination of an opacity and a value underneath, for a few colours, in runs with every remainder of a block.
        foreach (byte value in (ReadOnlySpan<byte>)[0, 1, 127, 128, 254, 255])
        {
            for (int alpha = 0; alpha <= 255; alpha++)
            {
                int width = 256 + (alpha % 16);
                RasterDevice device = Device(width, 1, out RasterImage canvas, out _);
                for (int i = 0; i < canvas.Data.Length; i++)
                {
                    canvas.Data[i] = (byte)(i / 3);
                }

                GraphicsState state = State(device);
                state.FillColor = new RgbColor(value, (byte)(255 - value), 77);
                state.FillAlpha = alpha / 255.0;
                device.FillPath(Rectangle(0, 0, width, 1, general: true), state, FillRule.NonZero);

                for (int i = 0; i < canvas.Data.Length; i++)
                {
                    int color = (i % 3) switch { 0 => value, 1 => 255 - value, _ => 77 };
                    Assert.Equal(((color * alpha) + ((byte)(i / 3) * (255 - alpha)) + 127) / 255, canvas.Data[i]);
                }
            }
        }
    }

    [Fact]
    public void Rows_Without_Corners_Match_Rows_Followed_One_Sub_Scanline_At_A_Time()
    {
        // A zigzag beside the page adds a corner to every row but no coverage.
        const int Outside = 5000;
        var random = new Random(5);
        for (int i = 0; i < 400; i++)
        {
            var plain = new PdfPath();
            var zigzag = new PdfPath();
            int lines = random.Next(4) == 0 ? random.Next(1, 40) : random.Next(1, 5);
            for (int k = 0; k < lines; k++)
            {
                // Some sides coincide, whose order decides how the spans are split.
                double left = random.Next(3) == 0 ? 30 : random.NextDouble() * Width, right = random.Next(3) == 0 ? 60 : random.NextDouble() * Width;
                (double X, double Y)[] corners = [(left, -5), (right, -5), (random.Next(3) == 0 ? right : random.NextDouble() * Width, Height + 5), (left, Height + 5)];
                foreach (PdfPath path in (PdfPath[])[plain, zigzag])
                {
                    path.MoveTo(corners[0].X, corners[0].Y);
                    path.LineTo(corners[1].X, corners[1].Y);
                    path.LineTo(corners[2].X, corners[2].Y);
                    path.LineTo(corners[3].X, corners[3].Y);
                    path.Close();
                }
            }

            zigzag.MoveTo(Outside, -5);
            for (int y = -5; y < Height + 5; y++)
            {
                zigzag.LineTo(Outside + (y & 1), y + 0.5);
            }

            zigzag.LineTo(Outside + 9, Height + 5);
            zigzag.Close();
            FillRule rule = random.Next(2) == 0 ? FillRule.NonZero : FillRule.EvenOdd;
            (byte[] expected, _) = Fill(zigzag, rule, PdfMatrix.Identity, 0.6, clip: null);
            (byte[] actual, _) = Fill(plain, rule, PdfMatrix.Identity, 0.6, clip: null);
            Assert.True(expected.AsSpan().SequenceEqual(actual), $"case {i} differs");
        }
    }

    // ---------------------------------------------------------------- helpers

    private static double Coordinate(Random random, int size) => random.Next(8) switch
    {
        0 => Special[random.Next(Special.Length)],
        1 or 2 => random.Next(-5, size + 5),
        3 => (random.Next(-20, 4 * size) / 4.0) + 0.125, // on a sub-scanline
        _ => (random.NextDouble() * (size + 30)) - 15,
    };

    private static double Extent(Random random, int size) => random.Next(8) switch
    {
        0 => Special[random.Next(Special.Length)],
        1 => random.NextDouble() * 0.3, // thinner than a sub-scanline
        2 => random.Next(size),
        3 => -random.NextDouble() * size,
        _ => random.NextDouble() * size,
    };

    private static PdfMatrix Matrix(Random random) => random.Next(9) switch
    {
        0 => new PdfMatrix(0, 1, -1, 0, Width, 0),
        1 => new PdfMatrix(0, -1.3, 0.7, 0, 3.3, Height),
        2 => new PdfMatrix(-1, 0, 0, -1, Width, Height),
        3 => new PdfMatrix(0.9, 0.2, -0.2, 0.9, 5, 0),
        4 => new PdfMatrix(1, 0.00001, 0, 1, 0, 0), // slanted too little to see
        5 => new PdfMatrix(1.3, 0, 0, 0, 0, 20.5),  // collapsed to a line
        6 => new PdfMatrix(1.77, 0, 0, 0.61, -7.3, 4.9),
        _ => PdfMatrix.Identity,
    };

    private static PdfPath? Clip(Random random)
    {
        switch (random.Next(4))
        {
            case 0:
                return Rectangle(random.NextDouble() * 30, random.NextDouble() * 30, 45.5, 33.25, general: false);
            case 1:
                return Polygon((45, -30), (130, 60), (-20, 90));
            case 2:
                // Stripes: full, partial and no coverage from pixel to pixel.
                var stripes = new PdfPath();
                for (int i = 0; i < 30; i++)
                {
                    stripes.Rectangle(i * 3.2, 0, 2.1, Height);
                }

                return stripes;
            default:
                return null;
        }
    }

    /// <summary>A closed shape of lines and curves on eighths of a pixel, wider than the page at times.</summary>
    private static PdfPath Blob(Random random, int width)
    {
        double X() => random.Next(-80, (8 * width) + 80) / 8.0;
        double Y() => random.Next(-80, (8 * Height) + 80) / 8.0;
        var path = new PdfPath();
        path.MoveTo(X(), Y());
        for (int corners = random.Next(2, 9); corners > 0; corners--)
        {
            if (random.Next(3) == 0)
            {
                path.CurveTo(X(), Y(), X(), Y(), X(), Y());
            }
            else
            {
                path.LineTo(X(), Y());
            }
        }

        path.Close();
        return path;
    }

    private static PdfPath Rectangle(double x, double y, double width, double height, bool general)
    {
        var path = new PdfPath();
        path.Rectangle(x, y, width, height);
        if (general)
        {
            path.MoveTo(x, y);
            path.Close();
        }

        return path;
    }

    private static PdfPath Polygon(params (double X, double Y)[] points)
    {
        var path = new PdfPath();
        path.MoveTo(points[0].X, points[0].Y);
        foreach ((double x, double y) in points.AsSpan(1))
        {
            path.LineTo(x, y);
        }

        path.Close();
        return path;
    }

    private static RasterDevice Device(int width, int height, out RasterImage canvas, out RenderBudget budget)
    {
        canvas = new RasterImage(width, height, PixelFormat.Rgb24);
        canvas.Data.Fill(255);
        budget = new RenderBudget(ImageDecodeLimits.Default, (long)width * height);
        return new RasterDevice(canvas, PdfMatrix.Identity, budget, PdfWarnings.Strict, new PdfIccProfileCache(Document, ImageDecodeLimits.Default));
    }

    private static RenderBudget Budget() => new(ImageDecodeLimits.Default, Width * Height);

    /// <summary>The clip's coverage (0 to 255) of every pixel of the page.</summary>
    private static byte[] Coverage(ClipRegion region)
    {
        byte[] page = new byte[Width * Height];
        PixelRect bounds = region.Bounds;
        for (int y = bounds.Y0; y < bounds.Y1; y++)
        {
            Span<byte> row = page.AsSpan((y * Width) + bounds.X0, bounds.Width);
            ReadOnlySpan<byte> mask = region.MaskRow(y);
            if (mask.IsEmpty)
            {
                row.Fill(255);
            }
            else
            {
                mask.CopyTo(row);
            }
        }

        return page;
    }

    private static GraphicsState State(RasterDevice device) => new() { Clip = device.FullClip };

    private static (byte[] Pixels, long Work) Fill(PdfPath path, FillRule rule, PdfMatrix ctm, double alpha, PdfPath? clip)
    {
        RasterDevice device = Device(Width, Height, out RasterImage canvas, out RenderBudget budget);
        var state = new GraphicsState { Clip = device.FullClip, FillAlpha = 0.8, FillColor = new RgbColor(30, 200, 90) };
        device.FillPath(Polygon((0, 0), (Width, 20), (30, Height)), state, FillRule.NonZero); // something to blend with
        if (clip is not null)
        {
            state.Clip = device.IntersectClip(clip, state, FillRule.NonZero);
        }

        state.FillColor = alpha is 1 ? RgbColor.Black : new RgbColor(200, 10, 130);
        state.FillAlpha = alpha;
        state.Ctm = ctm;
        long before = budget.Work;
        device.FillPath(path, state, rule);
        return (canvas.ReadOnlyData.ToArray(), budget.Work - before);
    }

    private static int Red(byte[] pixels, int x, int y) => pixels[((y * Width) + x) * 3];
}
