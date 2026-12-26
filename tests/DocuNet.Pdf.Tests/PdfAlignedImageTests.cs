using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;
using DocuNet.Pdf.Rendering;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// Images drawn parallel to the axes find the samples of a canvas column once for all rows. They must come out exactly as
/// when every pixel is sampled on its own, which <see cref="PaintPixelByPixel"/> does without using the renderer's code.
/// </summary>
public class PdfAlignedImageTests
{
    private const int CanvasWidth = 61;
    private const int CanvasHeight = 47;
    private static readonly RgbColor Fill = new(200, 30, 90);

    public static TheoryData<string> Placements => ["aligned", "turned", "nearly aligned", "nearly turned", "rotated", "sheared", "extreme"];

    [Theory]
    [MemberData(nameof(Placements))]
    public void Every_Pixel_Equals_One_Sampled_On_Its_Own(string placement)
    {
        var random = new Random(placement.Length * 7919);
        int painted = 0;
        for (int i = 0; i < 150; i++)
        {
            (int width, int height) = (Size(random), Size(random));
            bool stencil = random.Next(4) == 0;
            byte[] samples = new byte[stencil ? (width + 7) / 8 * height : width * height];
            random.NextBytes(samples);
            PdfImageXObject image = Image(width, height, samples, stencil, random);
            PdfMatrix matrix = Place(placement, random);
            double opacity = random.Next(3) == 0 ? random.NextDouble() : 1;

            RasterImage expected = Canvas();
            RasterImage actual = Canvas();
            var budget = new RenderBudget(ImageDecodeLimits.Default, CanvasWidth * CanvasHeight);
            RasterDevice device = Device(actual, image, budget);
            ClipRegion clip = Clip(device.FullClip, budget, random);

            PaintPixelByPixel(expected, Samples(image, stencil), matrix, clip, stencil, opacity);
            device.DrawImage(image, State(matrix, clip, opacity), isInline: random.Next(2) == 0);

            Assert.True(
                expected.ReadOnlyData.SequenceEqual(actual.ReadOnlyData),
                $"image {i}: {width} x {height}, {matrix}, stencil {stencil}, opacity {opacity}, clip {clip.Bounds}");
            painted += expected.ReadOnlyData.SequenceEqual(Canvas().ReadOnlyData) ? 0 : 1;
        }

        Assert.True(painted > (placement == "extreme" ? 15 : 75), $"only {painted} images painted anything");
    }

    [Theory]
    [InlineData(1, 0, 0, 1)] // scaled
    [InlineData(-1, 0, 0, 1)] // mirrored
    [InlineData(0, 1, -1, 0)] // turned by a quarter
    [InlineData(0, 1, 1, 0)] // turned and mirrored
    public void Images_Of_Different_Sizes_Share_One_Device(double a, double b, double c, double d)
    {
        // The device keeps its row buffers between images: a small image after a large one must not see the old contents.
        var random = new Random(5);
        RasterImage expected = Canvas();
        RasterImage actual = Canvas();
        byte[] samples = new byte[20 * 30];
        random.NextBytes(samples);
        PdfImageXObject image = Image(20, 30, samples, stencil: false, random);
        RasterDevice device = Device(actual, image, new RenderBudget(ImageDecodeLimits.Default, CanvasWidth * CanvasHeight));
        foreach (double size in new[] { 40, 3.5, 12.25, 0.75, 45 })
        {
            var matrix = new PdfMatrix(a * size, b * size, c * size, d * size, a + c < 0 ? size : 1.5, b + d < 0 ? size : 0.25);
            PaintPixelByPixel(expected, Samples(image, stencil: false), matrix, device.FullClip, stencil: false, opacity: 1);
            device.DrawImage(image, State(matrix, device.FullClip, 1), isInline: false);
            AssertPixelsEqual(expected, actual);
        }
    }

    [Theory]
    [InlineData(0, 255)] // the pixel centres of column 2 lie exactly on the edge between the two samples
    [InlineData(1e-9, 0)] // and here just right of it in the first five rows, just left of it in the others
    public void The_Slightest_Slant_Counts(double slant, int expectedInLastRows)
    {
        PdfImageXObject image = SingleImage(ImagePdf(ImageHeader(2, 1, N("DeviceGray"), 8), [0, 255]));
        RasterImage upright = Canvas();
        RasterDevice device = Device(upright, image, new RenderBudget(ImageDecodeLimits.Default, CanvasWidth * CanvasHeight));
        device.DrawImage(image, State(new PdfMatrix(5, 0, slant, 10, -slant / 2, 0), device.FullClip, 1), isInline: false);
        RasterImage turned = Canvas();
        device = Device(turned, image, new RenderBudget(ImageDecodeLimits.Default, CanvasWidth * CanvasHeight));
        device.DrawImage(image, State(new PdfMatrix(0, 5, 10, slant, 0, -slant / 2), device.FullClip, 1), isInline: false);

        for (int i = 0; i < 10; i++)
        {
            int expected = i < 5 ? 255 : expectedInLastRows;
            Assert.Equal(expected, upright.GetPixel(2, i).R);
            Assert.Equal(expected, turned.GetPixel(i, 2).R);
        }
    }

    [Theory]
    [InlineData(40, 0, 0, 30)] // magnified
    [InlineData(0, 30, 40, 0)]
    [InlineData(9.5, 0, 0, 7.25)] // averaged
    [InlineData(2, 0, 0, 2)] // reduced first
    [InlineData(20, 9, -9, 20)] // the general path
    public void Work_Charged_For_An_Image_Follows_Its_Area_And_Samples(double a, double b, double c, double d)
    {
        PdfImageXObject image = Image(20, 20, new byte[400], stencil: false, new Random(1));
        var matrix = new PdfMatrix(a, b, c, d, 10, 1);
        var budget = new RenderBudget(ImageDecodeLimits.Default, CanvasWidth * CanvasHeight);
        RasterDevice device = Device(Canvas(), image, budget);
        device.DrawImage(image, State(matrix, device.FullClip, 1), isInline: false);

        Assert.True(matrix.TryInvert(out PdfMatrix inverse));
        long area = Bounds(matrix).Intersect(device.FullClip.Bounds).Area;
        RasterImage samples = Samples(image, stencil: false);
        var sampler = new ImageSampler(samples, 1, 1, inverse);
        (int fx, int fy) = sampler.ReductionFactors;
        long expected = area;
        if (fx > 1 || fy > 1)
        {
            sampler = new ImageSampler(ImageSampler.Reduce(samples, fx, fy, default), fx, fy, inverse, 20, 20);
            expected += 400 / 16;
        }

        expected += (long)(area * (sampler.SamplesPerPixel / 16));
        budget.AddWork(budget.MaxWork - expected); // exactly what is left
        Assert.Throws<ImageCodecException>(() => budget.AddWork(1));
    }

    [Theory]
    [InlineData(4000, 0, 0, 4000)]
    [InlineData(0, 4000, 4000, 0)]
    public void Images_Over_The_Work_Budget_Are_Refused_Before_Painting(double a, double b, double c, double d)
    {
        PdfImageXObject image = Image(2, 2, new byte[4], stencil: false, new Random(1));
        RasterImage canvas = Canvas();
        var budget = new RenderBudget(ImageDecodeLimits.Default, CanvasWidth * CanvasHeight);
        RasterDevice device = Device(canvas, image, budget);
        budget.AddWork(budget.MaxWork - (CanvasWidth * CanvasHeight) + 1);

        ImageCodecException error = Assert.Throws<ImageCodecException>(
            () => device.DrawImage(image, State(new PdfMatrix(a, b, c, d, 0, 0), device.FullClip, 1), isInline: false));

        Assert.True(error.IsLimitExceeded);
        AssertPixelsEqual(Canvas(), canvas);
    }

    [Fact]
    public void A_Cancelled_Render_Paints_No_Image()
    {
        PdfImageXObject image = Image(2, 2, new byte[4], stencil: false, new Random(1));
        RasterImage canvas = Canvas();
        using var source = new CancellationTokenSource();
        RasterDevice device = Device(canvas, image, new RenderBudget(ImageDecodeLimits.Default, CanvasWidth * CanvasHeight, source.Token));
        source.Cancel();

        Assert.Throws<OperationCanceledException>(
            () => device.DrawImage(image, State(PdfMatrix.Scaling(40, 40), device.FullClip, 1), isInline: false));
        AssertPixelsEqual(Canvas(), canvas);
    }

    [Fact]
    public void Drawing_An_Image_Again_Reuses_The_Row_Buffers()
    {
        PdfImageXObject image = Image(8, 8, new byte[64], stencil: false, new Random(1));
        var canvas = new RasterImage(20_000, 4, PixelFormat.Rgb24);
        RasterDevice device = Device(canvas, image, new RenderBudget(ImageDecodeLimits.Default, 80_000));
        GraphicsState state = State(PdfMatrix.Scaling(20_000, 4), device.FullClip, 1);
        device.DrawImage(image, state, isInline: false);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10; i++)
        {
            device.DrawImage(image, state, isInline: false);
        }

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 20_000); // less than one byte per pixel of one row
    }

    [Theory]
    [InlineData(false)] // ever wider images
    [InlineData(true)] // one wide image in an ever wider clip
    public void Ever_Wider_Images_Do_Not_Reallocate_The_Row_Buffers_Each_Time(bool clipped)
    {
        const int Width = 2000;
        const int BytesPerPixel = 24 + 4; // a sample range and an RGBA pixel
        PdfImageXObject image = Image(1, 1, new byte[1], stencil: false, new Random(1));
        var canvas = new RasterImage(Width, 1, PixelFormat.Rgb24);
        var budget = new RenderBudget(ImageDecodeLimits.Default, Width);
        RasterDevice device = Device(canvas, image, budget);
        Draw(1); // decodes the image

        long growing = DrawAllWidths();
        long grown = DrawAllWidths(); // the same without growing the buffers

        // Doubling takes less than twice the final buffers in all, exact growth about a thousand times the final buffers.
        Assert.InRange(growing - grown, 0, 3L * Width * BytesPerPixel);

        long DrawAllWidths()
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int width = 1; width <= Width; width++)
            {
                Draw(width);
            }

            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        void Draw(int width)
        {
            ClipRegion clip = clipped ? device.FullClip.IntersectRectangle(new PixelRect(0, 0, width, 1), budget) : device.FullClip;
            device.DrawImage(image, State(PdfMatrix.Scaling(clipped ? Width : width, 1), clip, 1), isInline: false);
        }
    }

    // ---------------------------------------------------------------- the reference

    /// <summary>
    /// Paints an image one pixel at a time: the position in the unit square is stepped along each row, and a minified axis
    /// takes the opacity-weighted average of the area under the pixel.
    /// </summary>
    private static void PaintPixelByPixel(RasterImage canvas, RasterImage image, PdfMatrix matrix, ClipRegion clip, bool stencil, double opacity)
    {
        PixelRect area = Bounds(matrix).Intersect(clip.Bounds);
        if (!matrix.TryInvert(out PdfMatrix inverse) || area.IsEmpty)
        {
            return;
        }

        (int fx, int fy) = new ImageSampler(image, 1, 1, inverse).ReductionFactors;
        double fullWidth = (double)image.Width / fx;
        double fullHeight = (double)image.Height / fy;
        RasterImage source = fx > 1 || fy > 1 ? ImageSampler.Reduce(image, fx, fy, default) : image;
        for (int y = area.Y0; y < area.Y1; y++)
        {
            (double u, double v) = inverse.Apply(area.X0 + 0.5, y + 0.5);
            for (int x = area.X0; x < area.X1; x++, u += inverse.A, v += inverse.B)
            {
                if (u >= 0 && u < 1 && v >= 0 && v < 1)
                {
                    (RgbColor color, int alpha) = SamplePixel(source, fullWidth, fullHeight, inverse, u, v);
                    alpha = opacity < 1 ? (int)((alpha * opacity) + 0.5) : alpha;
                    alpha = ((alpha * Coverage(clip, x, y)) + 127) / 255;
                    color = stencil ? Fill : color;
                    RgbaColor below = canvas.GetPixel(x, y);
                    canvas.SetPixel(x, y, new RgbaColor(Mix(color.R, below.R, alpha), Mix(color.G, below.G, alpha), Mix(color.B, below.B, alpha)));
                }
            }
        }
    }

    /// <summary>The clip's coverage (0–255) of a pixel inside its bounds.</summary>
    private static byte Coverage(ClipRegion clip, int x, int y)
    {
        ReadOnlySpan<byte> mask = clip.MaskRow(y);
        return mask.IsEmpty ? (byte)255 : mask[x - clip.Bounds.X0];
    }

    private static byte Mix(byte color, byte below, int alpha) => (byte)(((color * alpha) + (below * (255 - alpha)) + 127) / 255);

    private static (RgbColor Color, int Alpha) SamplePixel(RasterImage image, double width, double height, PdfMatrix inverse, double u, double v)
    {
        double footprintX = Math.Min((Math.Abs(inverse.A) + Math.Abs(inverse.C)) * width, 2 * width);
        double footprintY = Math.Min((Math.Abs(inverse.B) + Math.Abs(inverse.D)) * height, 2 * height);
        double x = u * width;
        double y = (1 - v) * height;
        int nearestX = Math.Clamp((int)x, 0, image.Width - 1);
        int nearestY = Math.Clamp((int)y, 0, image.Height - 1);
        bool averageX = footprintX > 1.001;
        bool averageY = footprintY > 1.001;
        if (!averageX && !averageY)
        {
            RgbaColor sample = image.GetPixel(nearestX, nearestY);
            return (new RgbColor(sample.R, sample.G, sample.B), sample.A);
        }

        double left = averageX ? Math.Max(0, x - (footprintX / 2)) : nearestX;
        double right = averageX ? Math.Min(width, x + (footprintX / 2)) : nearestX + 1;
        double top = averageY ? Math.Max(0, y - (footprintY / 2)) : nearestY;
        double bottom = averageY ? Math.Min(height, y + (footprintY / 2)) : nearestY + 1;
        int x0 = Math.Clamp((int)left, 0, image.Width - 1);
        int x1 = Math.Clamp((int)Math.Ceiling(right), x0 + 1, image.Width);
        int y0 = Math.Clamp((int)top, 0, image.Height - 1);
        int y1 = Math.Clamp((int)Math.Ceiling(bottom), y0 + 1, image.Height);
        double weights = 0, alphas = 0, red = 0, green = 0, blue = 0;
        for (int sy = y0; sy < y1; sy++)
        {
            double weightY = Math.Min(bottom, sy + 1) - Math.Max(top, sy);
            for (int sx = x0; sx < x1; sx++)
            {
                RgbaColor sample = image.GetPixel(sx, sy);
                double weight = (Math.Min(right, sx + 1) - Math.Max(left, sx)) * weightY;
                double alpha = sample.A * weight;
                weights += weight;
                alphas += alpha;
                red += sample.R * alpha;
                green += sample.G * alpha;
                blue += sample.B * alpha;
            }
        }

        return alphas > 0 && weights > 0
            ? (new RgbColor(ToByte(red / alphas), ToByte(green / alphas), ToByte(blue / alphas)), ToByte(alphas / weights))
            : (RgbColor.Black, 0);

        static byte ToByte(double value) => (byte)Math.Clamp(value + 0.5, 0, 255);
    }

    private static PixelRect Bounds(PdfMatrix m)
    {
        (double X, double Y)[] corners = [m.Apply(0, 0), m.Apply(1, 0), m.Apply(0, 1), m.Apply(1, 1)];
        return corners.All(c => double.IsFinite(c.X) && double.IsFinite(c.Y))
            ? PixelRect.Enclosing(corners.Min(c => c.X), corners.Min(c => c.Y), corners.Max(c => c.X), corners.Max(c => c.Y))
            : default;
    }

    // ---------------------------------------------------------------- inputs

    private static int Size(Random random) => random.Next(5) == 0 ? random.Next(1, 4) : random.Next(1, 150);

    private static PdfMatrix Place(string placement, Random random)
    {
        double w = Length(CanvasWidth), h = Length(CanvasHeight), x = random.Next(-20, 40), y = random.Next(-20, 30);
        if (random.Next(3) > 0)
        {
            (w, h, x, y) = (w + random.NextDouble(), h + random.NextDouble(), x + random.NextDouble(), y + random.NextDouble());
        }

        (double a, double e) = random.Next(2) == 0 ? (w, x) : (-w, x + w);
        (double d, double f) = random.Next(2) == 0 ? (h, y) : (-h, y + h);
        double tiny = Math.Pow(10, -random.Next(5, 300));
        double angle = random.NextDouble() * 7;
        return placement switch
        {
            "aligned" => new PdfMatrix(a, 0, 0, d, e, f),
            "turned" => new PdfMatrix(0, d, a, 0, e, f),
            "nearly aligned" => new PdfMatrix(a, random.Next(2) * tiny, tiny, d, e, f),
            "nearly turned" => new PdfMatrix(tiny, d, a, random.Next(2) * tiny, e, f),
            "rotated" => new PdfMatrix(w * Math.Cos(angle), w * Math.Sin(angle), -h * Math.Sin(angle), h * Math.Cos(angle), x + 15, y + 15),
            "sheared" => random.Next(2) == 0 ? new PdfMatrix(a, random.Next(-20, 20), 0, d, e, f) : new PdfMatrix(a, 0, random.Next(-20, 20), d, e, f),
            _ => Extreme(),
        };

        double Length(int canvas) => random.Next(6) == 0 ? 1 : random.Next(1, canvas * 3 / 2);

        PdfMatrix Extreme()
        {
            double[] sizes = [0, tiny, 1e-5, w, 1e9, 1e30, 1e160, double.MaxValue];
            double[] offsets = [x, -1e9, -1e29, 1e12, double.NaN, double.PositiveInfinity];
            double p = sizes[random.Next(sizes.Length)], q = sizes[random.Next(sizes.Length)];
            double s = offsets[random.Next(3) == 0 ? random.Next(offsets.Length) : 0], t = offsets[random.Next(3) == 0 ? random.Next(offsets.Length) : 0];
            return random.Next(2) == 0 ? new PdfMatrix(p, 0, 0, q, s, t) : new PdfMatrix(0, q, p, 0, s, t);
        }
    }

    /// <summary>A gray image, half of the time with a color key that makes some of its samples transparent; or a stencil mask.</summary>
    private static PdfImageXObject Image(int width, int height, byte[] samples, bool stencil, Random random)
    {
        List<(string Key, PdfObject Value)> entries = stencil
            ? [("Type", N("XObject")), ("Subtype", N("Image")), ("Width", I(width)), ("Height", I(height)), ("ImageMask", PdfBoolean.True), ("BitsPerComponent", I(1))]
            : ImageHeader(width, height, N("DeviceGray"), 8);
        if (!stencil && random.Next(2) == 0)
        {
            entries.Add(("Mask", A(I(0), I(random.Next(256)))));
        }

        return SingleImage(ImagePdf(entries, samples));
    }

    /// <summary>The image as the renderer decodes it: RGBA, with a stencil's painted samples as its opacity.</summary>
    private static RasterImage Samples(PdfImageXObject image, bool stencil)
    {
        RasterImage rgba = image.ToRasterImage().ConvertTo(PixelFormat.Rgba32);
        Span<byte> pixels = rgba.Data;
        for (int i = 0; stencil && i < pixels.Length; i += 4)
        {
            pixels[i + 3] = pixels[i] < 128 ? (byte)255 : (byte)0;
        }

        return rgba;
    }

    /// <summary>No clip, a rectangle, or an oval with partly covered pixels.</summary>
    private static ClipRegion Clip(ClipRegion full, RenderBudget budget, Random random)
    {
        switch (random.Next(3))
        {
            case 0:
                return full;
            case 1:
                return full.IntersectRectangle(new PixelRect(random.Next(20), random.Next(20), random.Next(25, 80), random.Next(25, 80)), budget);
            default:
                var path = new PdfPath();
                path.MoveTo(3.3, 20);
                path.CurveTo(3.3, 60, 55.7, 60, 55.7, 20);
                path.CurveTo(55.7, -9, 3.3, -9, 3.3, 20);
                path.Close();
                return full.IntersectPath(path.Flatten(PdfMatrix.Identity, 0.2, budget), Rendering.FillRule.NonZero, new ScanlineRasterizer(), budget);
        }
    }

    private static RasterImage Canvas()
    {
        var canvas = new RasterImage(CanvasWidth, CanvasHeight, PixelFormat.Rgb24);
        canvas.Data.Fill(222);
        return canvas;
    }

    private static RasterDevice Device(RasterImage canvas, PdfImageXObject image, RenderBudget budget) =>
        new(canvas, PdfMatrix.Identity, budget, PdfWarnings.Strict, new PdfIccProfileCache(image.Document, budget.Limits));

    private static GraphicsState State(PdfMatrix matrix, ClipRegion clip, double opacity) =>
        new() { Clip = clip, Ctm = matrix, FillAlpha = opacity, FillColor = Fill };
}
