using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

/// <summary>
/// Compares rotations, skews and transforms with a plain sampler that computes every pixel tap by tap: the vectorized
/// paths of the library must give the same bytes.
/// </summary>
public sealed class RasterWarperTests
{
    private const double MaxFilterScale = 8.0;
    private const int MaxTaps = 52;

    private static readonly ResizeFilter[] Filters = [ResizeFilter.Bilinear, ResizeFilter.Bicubic, ResizeFilter.Lanczos3];

    private static readonly RgbaColor Background = new(200, 30, 90, 128);

    public static TheoryData<PixelFormat, ResizeFilter> FormatsAndFilters
    {
        get
        {
            var data = new TheoryData<PixelFormat, ResizeFilter>();
            foreach (PixelFormat format in Enum.GetValues<PixelFormat>())
            {
                foreach (ResizeFilter filter in Filters)
                {
                    data.Add(format, filter);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(FormatsAndFilters))]
    public void Turns_Match_The_Plain_Sampler(PixelFormat format, ResizeFilter filter)
    {
        foreach (string content in new[] { "noise", "checker", "flat", "blocks" })
        {
            RasterImage source = Create(101, 87, format, content);
            foreach (double degrees in new[] { 1e-9, 2.5, 45, 89.999, 200 })
            {
                AffineTransform turn = AffineTransform.CreateTranslation(-50.5, -43.5)
                    .Then(AffineTransform.CreateRotation(degrees))
                    .Then(AffineTransform.CreateTranslation(55, 48));
                AssertMatches(source, ProjectiveTransform.FromAffine(turn), 110, 96, filter);
            }
        }
    }

    [Theory]
    [MemberData(nameof(FormatsAndFilters))]
    public void Enlargements_And_Shrinks_Match_The_Plain_Sampler(PixelFormat format, ResizeFilter filter)
    {
        RasterImage source = Create(300, 260, format, "noise");
        foreach (double shrink in new[] { 0.3, 1.0000001, 1.4, 2.9, 7.9, 9.5 })
        {
            // The x axis shrinks less than the y axis, so the two windows differ.
            AffineTransform transform = AffineTransform.CreateTranslation(-150, -130)
                .Then(new AffineTransform(1.3 / shrink, 0, 0, 1 / shrink, 0, 0))
                .Then(AffineTransform.CreateRotation(17))
                .Then(AffineTransform.CreateTranslation(50, 50));
            AssertMatches(source, ProjectiveTransform.FromAffine(transform), 101, 100, filter);
        }
    }

    [Theory]
    [MemberData(nameof(FormatsAndFilters))]
    public void Points_On_And_Halfway_Between_Pixels_Match_The_Plain_Sampler(PixelFormat format, ResizeFilter filter)
    {
        // Sums of two-level content at half steps fall exactly on rounding boundaries.
        foreach (string content in new[] { "checker", "noise" })
        {
            RasterImage source = Create(110, 95, format, content);
            foreach ((double scale, double dx, double dy) in new[] { (1.0, 0.5, 0.5), (1.0, 3.0, 0.5), (2.0, 0.0, 0.25), (0.5, 0.5, 1.0), (1.0, 1.0 / 1024, 1 - (1.0 / 1024)) })
            {
                AssertMatches(source, ProjectiveTransform.FromAffine(new AffineTransform(scale, 0, 0, scale, dx, dy)), 112, 97, filter);
            }
        }
    }

    [Theory]
    [MemberData(nameof(FormatsAndFilters))]
    public void Perspective_Matches_The_Plain_Sampler(PixelFormat format, ResizeFilter filter)
    {
        RasterImage source = Create(130, 120, format, "noise");
        ProjectiveTransform rectify = ProjectiveTransform.FromQuad((9, 4), (125, 11), (119, 116), (3, 98), (0, 0), (110, 0), (110, 100), (0, 100));
        AssertMatches(source, rectify, 110, 100, filter);

        // The horizon crosses this output: some of it has no preimage, and points near the horizon map to infinity.
        var horizon = new ProjectiveTransform(1, 0.1, 0.02, 0.05, 1, 0.01, 5, 5, 1);
        AssertMatches(source, horizon, 110, 100, filter);
    }

    [Theory]
    [MemberData(nameof(FormatsAndFilters))]
    public void Unusual_Inverse_Mappings_Match_The_Plain_Sampler(PixelFormat format, ResizeFilter filter)
    {
        RasterImage checker = Create(130, 120, format, "checker");
        RasterImage noise = Create(130, 120, format, "noise");

        // The scale changes from row to row only.
        AssertInverseMatches(noise, new ProjectiveTransform(1, 0, 0, 0.1, 1.5, 0.006, 8, 8, 1), 110, 100, filter);

        // A shift by half a pixel with a constant weight of 49, whose reciprocal is not exact.
        AssertInverseMatches(checker, new ProjectiveTransform(49, 0, 0, 0, 49, 0, 24.5, 24.5, 49), 110, 100, filter);

        // The horizon lies between two neighboring pixels that both map into the source: the right one has no preimage.
        AssertInverseMatches(noise, new ProjectiveTransform(-240, -200, -4, 1, 1, 0, 12_000, 10_000, 200), 110, 100, filter);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 40)]
    [InlineData(40, 1)]
    [InlineData(3, 3)]
    [InlineData(6, 5)]
    [InlineData(9, 8)]
    public void Tiny_Images_Match_The_Plain_Sampler(int width, int height)
    {
        AffineTransform turn = AffineTransform.CreateTranslation(-width / 2.0, -height / 2.0)
            .Then(AffineTransform.CreateRotation(3))
            .Then(AffineTransform.CreateTranslation(55, 50));
        foreach (PixelFormat format in Enum.GetValues<PixelFormat>())
        {
            foreach (ResizeFilter filter in Filters)
            {
                AssertMatches(Create(width, height, format, "noise"), ProjectiveTransform.FromAffine(turn), 110, 100, filter);
            }
        }
    }

    [Theory]
    [InlineData(PixelFormat.Rgb24, ResizeFilter.Bicubic)]
    [InlineData(PixelFormat.Rgba32, ResizeFilter.Lanczos3)]
    [InlineData(PixelFormat.Gray8, ResizeFilter.Lanczos3)]
    [InlineData(PixelFormat.Mono1, ResizeFilter.Bicubic)]
    public void Images_Large_Enough_For_Threads_Match_The_Plain_Sampler(PixelFormat format, ResizeFilter filter)
    {
        AffineTransform turn = AffineTransform.CreateRotation(1.7).Then(AffineTransform.CreateTranslation(9, -6));
        AssertMatches(Create(601, 503, format, "noise"), ProjectiveTransform.FromAffine(turn), 610, 500, filter);
    }

    [Theory]
    [MemberData(nameof(FormatsAndFilters))]
    public void Small_And_Large_Outputs_Hold_The_Same_Pixels(PixelFormat format, ResizeFilter filter)
    {
        // The smaller output is just below the size from which the vectorized paths are used.
        const int Width = 100;
        const int Rows = (RasterWarpKernel.MinPixels / Width) - 1;
        RasterImage source = Create(120, 110, format, "noise");
        AffineTransform turn = AffineTransform.CreateRotation(3).Then(AffineTransform.CreateTranslation(3, -2));

        RasterImage small = source.Transform(turn, Width, Rows, filter);
        RasterImage large = source.Transform(turn, Width, Rows * 2, filter);

        Assert.Equal(small.ReadOnlyData.ToArray(), large.ReadOnlyData[..(Rows * large.Stride)].ToArray());
    }

    [Theory]
    [InlineData(PixelFormat.Rgba32)]
    [InlineData(PixelFormat.Bgra32)]
    public void Faint_And_Transparent_Pixels_Match_The_Plain_Sampler(PixelFormat format)
    {
        // Alpha sums near zero and near one half, where un-premultiplying is most sensitive.
        RasterImage source = Create(120, 100, format, "noise");
        Span<byte> data = source.Data;
        for (int i = 3; i < data.Length; i += 4)
        {
            data[i] = (byte)(data[i] % 3);
        }

        AffineTransform turn = AffineTransform.CreateRotation(5).Then(AffineTransform.CreateTranslation(4, 0));
        foreach (ResizeFilter filter in Filters)
        {
            AssertMatches(source, ProjectiveTransform.FromAffine(turn), 120, 100, filter);
        }
    }

    private static void AssertMatches(RasterImage source, ProjectiveTransform transform, int width, int height, ResizeFilter filter)
    {
        Assert.True(transform.TryInvert(out ProjectiveTransform inverse));
        AssertInverseMatches(source, inverse, width, height, filter);
    }

    private static void AssertInverseMatches(RasterImage source, ProjectiveTransform inverse, int width, int height, ResizeFilter filter)
    {
        byte[] actual = RasterWarper.Warp(source, inverse, width, height, filter, Background);

        Assert.Equal(PlainWarp(source, inverse, width, height, filter), actual);
    }

    private static RasterImage Create(int width, int height, PixelFormat format, string content)
    {
        RasterImage image = RasterImageRotationTests.CreateRandom(width, height, format, seed: 5);
        if (content == "noise")
        {
            return image;
        }

        var colors = new RasterImage(width, height, PixelFormat.Rgba32);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                // "blocks" has flat areas of different colors and alphas, one of them fully transparent.
                byte level = content == "checker" ? (byte)(((x + y) & 1) * 255) : (byte)201;
                colors.SetPixel(x, y, content == "blocks"
                    ? new RgbaColor((byte)(x / 20 * 40), (byte)(y / 20 * 50), 7, (byte)(((x / 20) + (y / 20)) % 4 * 85))
                    : new RgbaColor(level, level, level));
            }
        }

        return colors.ConvertTo(format);
    }

    private static byte[] PlainWarp(RasterImage source, ProjectiveTransform inverse, int width, int height, ResizeFilter filter)
    {
        PixelFormat format = source.Format;
        int channels = format.GetChannelCount();
        int stride = format.CalculateStride(width);
        byte[] result = new byte[stride * height];
        Span<double> background = stackalloc double[4];
        Span<double> pixel = stackalloc double[4];
        Span<double> decoded = stackalloc double[4];
        Span<double> rowSum = stackalloc double[4];
        RasterWarper.DecodeColor(Background, format, background);
        for (int dy = 0; dy < height; dy++)
        {
            for (int dx = 0; dx < width; dx++)
            {
                double x = dx + 0.5;
                double y = dy + 0.5;
                double w = (x * inverse.M13) + (y * inverse.M23) + inverse.M33;
                double u = ((x * inverse.M11) + (y * inverse.M21) + inverse.M31) / w;
                double v = ((x * inverse.M12) + (y * inverse.M22) + inverse.M32) / w;
                background.CopyTo(pixel);
                if (w > 0 && double.IsFinite(u) && double.IsFinite(v))
                {
                    double scaleU = Scale((inverse.M11 - (u * inverse.M13)) / w, (inverse.M21 - (u * inverse.M23)) / w);
                    double scaleV = Scale((inverse.M12 - (v * inverse.M13)) / w, (inverse.M22 - (v * inverse.M23)) / w);
                    double radiusU = RasterResizer.FilterSupport(filter) * scaleU;
                    double radiusV = RasterResizer.FilterSupport(filter) * scaleV;
                    if (u - 0.5 + radiusU > -1 && v - 0.5 + radiusV > -1 && u - 0.5 - radiusU < source.Width && v - 0.5 - radiusV < source.Height)
                    {
                        (int x0, double[] wx) = Weights(filter, u - 0.5, radiusU, scaleU);
                        (int y0, double[] wy) = Weights(filter, v - 0.5, radiusV, scaleV);
                        pixel.Clear();
                        for (int j = 0; j < wy.Length; j++)
                        {
                            if ((uint)(y0 + j) >= (uint)source.Height)
                            {
                                // The library adds a row outside the source at once. Its weights sum to 1 only up to the last
                                // bit, so adding it tap by tap could land on the other side of a rounding boundary.
                                for (int c = 0; c < channels; c++)
                                {
                                    pixel[c] += wy[j] * background[c];
                                }

                                continue;
                            }

                            rowSum.Clear();
                            for (int i = 0; i < wx.Length; i++)
                            {
                                bool inside = (uint)(x0 + i) < (uint)source.Width;
                                if (inside)
                                {
                                    RasterResizer.DecodePixel(source.ReadOnlyData.Slice((y0 + j) * source.Stride, source.Stride), format, x0 + i, decoded);
                                }

                                if (inside && format == PixelFormat.Rgba32)
                                {
                                    // The library multiplies weight, color and alpha of this format in that order.
                                    ReadOnlySpan<byte> rgba = source.ReadOnlyData.Slice(((y0 + j) * source.Stride) + ((x0 + i) * 4), 4);
                                    double alpha = rgba[3];
                                    for (int c = 0; c < 3; c++)
                                    {
                                        rowSum[c] += wx[i] * rgba[c] * alpha;
                                    }

                                    rowSum[3] += wx[i] * alpha;
                                    continue;
                                }

                                for (int c = 0; c < channels; c++)
                                {
                                    rowSum[c] += wx[i] * (inside ? decoded : background)[c];
                                }
                            }

                            for (int c = 0; c < channels; c++)
                            {
                                pixel[c] += wy[j] * rowSum[c];
                            }
                        }
                    }
                }

                RasterResizer.EncodePixel(pixel[..channels], format, dx, result.AsSpan(dy * stride, stride), 1.0);
            }
        }

        return result;
    }

    private static double Scale(double a, double b)
    {
        double scale = Math.Clamp(Math.Sqrt((a * a) + (b * b)), 1.0, MaxFilterScale);
        return double.IsNaN(scale) ? 1.0 : scale;
    }

    private static (int First, double[] Weights) Weights(ResizeFilter filter, double center, double radius, double scale)
    {
        int first = (int)Math.Ceiling(center - radius);
        double[] weights = new double[Math.Clamp((int)Math.Floor(center + radius) - first + 1, 1, MaxTaps)];
        double sum = 0;
        for (int k = 0; k < weights.Length; k++)
        {
            weights[k] = RasterResizer.FilterWeight(filter, (first + k - center) / scale);
            sum += weights[k];
        }

        for (int k = 0; k < weights.Length; k++)
        {
            weights[k] /= sum;
        }

        return (first, weights);
    }
}
