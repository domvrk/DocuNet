using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

public sealed class RasterImageFilterTests
{
    public static TheoryData<PixelFormat> Formats => new() { PixelFormat.Rgba32, PixelFormat.Rgb24, PixelFormat.Gray8, PixelFormat.Mono1 };

    public static TheoryData<PixelFormat, int, int> FormatsAndEdgeSizes => RasterImageColorTests.FormatsAndEdgeSizes;

    public static TheoryData<string> Operations => new() { "gauss", "box", "sharpen", "unsharp", "edge", "pixelate", "vignette", "convolve" };

    private static RasterImage Apply(RasterImage image, string operation) => operation switch
    {
        "gauss" => image.GaussianBlur(1.3),
        "box" => image.BoxBlur(2),
        "sharpen" => image.GaussianSharpen(),
        "unsharp" => image.UnsharpMask(1.5, 0.8, 4),
        "edge" => image.EdgeDetection(),
        "pixelate" => image.Pixelate(3),
        "vignette" => image.Vignette(),
        _ => image.Convolve([0, -1, 0, -1, 5, -1, 0, -1, 0], 3, 3),
    };

    // ---------------------------------------------------------------- Common contract

    [Theory]
    [MemberData(nameof(Operations))]
    public void Every_Filter_Keeps_Format_Size_Metadata_And_Zero_Padding(string operation)
    {
        foreach (PixelFormat format in Enum.GetValues<PixelFormat>())
        {
            RasterImage source = FilterTestSupport.Tagged(RasterImageRotationTests.CreateRandom(13, 7, format, seed: 21));
            byte[] before = source.ReadOnlyData.ToArray();
            RasterImage result = Apply(source, operation);

            Assert.Equal((13, 7, format), (result.Width, result.Height, result.Format));
            FilterTestSupport.AssertKeepsMetadata(source, result);
            RasterImageLayoutTests.AssertMono1PaddingIsZero(result);
            Assert.Equal(before, source.ReadOnlyData.ToArray()); // the source is never modified
        }
    }

    [Theory]
    [MemberData(nameof(FormatsAndEdgeSizes))]
    public void Every_Filter_Handles_Degenerate_Sizes(PixelFormat format, int width, int height)
    {
        RasterImage source = FilterTestSupport.Tagged(RasterImageRotationTests.CreateRandom(width, height, format, seed: 3));
        foreach (string operation in new[] { "gauss", "box", "sharpen", "unsharp", "edge", "pixelate", "vignette", "convolve" })
        {
            RasterImage result = Apply(source, operation);
            Assert.Equal((width, height, format), (result.Width, result.Height, result.Format));
            FilterTestSupport.AssertKeepsMetadata(source, result);
            RasterImageLayoutTests.AssertMono1PaddingIsZero(result);
        }

        // Kernels far larger than the image fold onto its edges.
        Assert.Equal((width, height), (source.GaussianBlur(25).Width, source.BoxBlur(40).Height));
        Assert.Equal(width, source.Pixelate(1000).Width);
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Uniform_Images_Are_Unchanged_By_Smoothing_And_Sharpening(PixelFormat format)
    {
        RasterImage source = RasterImageLayoutTests.Solid(9, 6, format, new RgbaColor(180, 60, 20, 140));
        RasterImageRotationTests.AssertSameImage(source, source.GaussianBlur(2));
        RasterImageRotationTests.AssertSameImage(source, source.BoxBlur(3));
        RasterImageRotationTests.AssertSameImage(source, source.UnsharpMask(1, 2));
        RasterImageRotationTests.AssertSameImage(source, source.Pixelate(4));
        RasterImageRotationTests.AssertSameImage(source, source.Convolve([0.25, 0.5, 0.25], 3, 1));
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Neutral_Parameters_Return_Clean_Copies(PixelFormat format)
    {
        RasterImage source = FilterTestSupport.Tagged(RasterImageRotationTests.CreateRandom(11, 4, format, seed: 8));
        foreach (RasterImage copy in new[] { source.GaussianBlur(0), source.BoxBlur(0), source.Pixelate(1), source.UnsharpMask(2, 0) })
        {
            RasterImageRotationTests.AssertSameImage(source, copy);
            Assert.NotSame(source, copy);
            FilterTestSupport.AssertKeepsMetadata(source, copy);
        }

        // The identity kernel: Rgba32 goes through premultiplied alpha, so invisible pixels lose their hidden color.
        RasterImage identity = source.Convolve([1], 1, 1);
        FilterTestSupport.AssertKeepsMetadata(source, identity);
        if (format == PixelFormat.Rgba32)
        {
            AssertSameVisiblePixels(source, identity);
        }
        else
        {
            RasterImageRotationTests.AssertSameImage(source, identity);
        }
    }

    [Fact]
    public void Filters_Reject_Invalid_Arguments()
    {
        var image = new RasterImage(4, 4, PixelFormat.Rgb24);
        foreach (double bad in new[] { -0.5, double.NaN, double.PositiveInfinity, RasterImage.MaxBlurSigma * 2 })
        {
            Assert.Equal("sigma", Assert.Throws<ArgumentOutOfRangeException>(() => image.GaussianBlur(bad)).ParamName);
            Assert.Equal("sigma", Assert.Throws<ArgumentOutOfRangeException>(() => image.UnsharpMask(bad)).ParamName);
            Assert.Equal("sigma", Assert.Throws<ArgumentOutOfRangeException>(() => image.GaussianSharpen(bad)).ParamName);
        }

        Assert.Equal("sigma", Assert.Throws<ArgumentOutOfRangeException>(() => image.UnsharpMask(0)).ParamName);
        foreach (double bad in new[] { -0.5, double.NaN, double.NegativeInfinity })
        {
            Assert.Equal("amount", Assert.Throws<ArgumentOutOfRangeException>(() => image.UnsharpMask(1, bad)).ParamName);
            Assert.Equal("amount", Assert.Throws<ArgumentOutOfRangeException>(() => image.GaussianSharpen(1, bad)).ParamName);
        }

        Assert.Equal("radius", Assert.Throws<ArgumentOutOfRangeException>(() => image.BoxBlur(-1)).ParamName);
        Assert.Equal("radius", Assert.Throws<ArgumentOutOfRangeException>(() => image.BoxBlur(RasterImage.MaxBoxBlurRadius + 1)).ParamName);
        Assert.Equal("blockSize", Assert.Throws<ArgumentOutOfRangeException>(() => image.Pixelate(0)).ParamName);
        Assert.Equal("blockSize", Assert.Throws<ArgumentOutOfRangeException>(() => image.Pixelate(-3)).ParamName);
        Assert.Equal("mode", Assert.Throws<ArgumentOutOfRangeException>(() => image.EdgeDetection((EdgeDetectorMode)9)).ParamName);

        foreach (double bad in new[] { 0.0, -1.0, double.NaN, double.PositiveInfinity })
        {
            Assert.Equal("radiusX", Assert.Throws<ArgumentOutOfRangeException>(() => image.Vignette(null, bad, 0.5)).ParamName);
            Assert.Equal("radiusY", Assert.Throws<ArgumentOutOfRangeException>(() => image.Vignette(null, 0.5, bad)).ParamName);
        }

        Assert.Equal("kernelWidth", Assert.Throws<ArgumentOutOfRangeException>(() => image.Convolve([1, 1], 2, 1)).ParamName);
        Assert.Equal("kernelWidth", Assert.Throws<ArgumentOutOfRangeException>(() => image.Convolve([], 0, 1)).ParamName);
        Assert.Equal("kernelWidth", Assert.Throws<ArgumentOutOfRangeException>(() => image.Convolve([1], -1, 1)).ParamName);
        Assert.Equal("kernelHeight", Assert.Throws<ArgumentOutOfRangeException>(() => image.Convolve([1, 1, 1, 1, 1, 1], 3, 2)).ParamName);
        Assert.Equal("kernel", Assert.Throws<ArgumentException>(() => image.Convolve([1, 1], 3, 1)).ParamName);
        Assert.Equal("kernel", Assert.Throws<ArgumentException>(() => image.Convolve([1, double.NaN, 1], 3, 1)).ParamName);
        Assert.Equal("kernel", Assert.Throws<ArgumentException>(() => image.Convolve([1, 1, double.PositiveInfinity], 1, 3)).ParamName);
    }

    // ---------------------------------------------------------------- Gaussian blur

    [Fact]
    public void Gaussian_Blur_Of_An_Impulse_Matches_The_Normalized_Kernel()
    {
        var image = new RasterImage(21, 21, PixelFormat.Gray8);
        image.SetPixel(10, 10, RgbaColor.White);

        RasterImage blurred = image.GaussianBlur(1.0);

        double[] g = new double[7];
        double sum = 0;
        for (int i = 0; i < 7; i++)
        {
            g[i] = Math.Exp(-((i - 3) * (i - 3)) / 2.0);
            sum += g[i];
        }

        for (int dy = -3; dy <= 3; dy++)
        {
            for (int dx = -3; dx <= 3; dx++)
            {
                double expected = 255 * g[dx + 3] / sum * g[dy + 3] / sum;
                Assert.InRange(blurred.GetPixel(10 + dx, 10 + dy).R - expected, -0.5001, 0.5001);
            }
        }

        Assert.Equal(0, blurred.GetPixel(10, 14).R); // outside ceil(3 sigma)
        Assert.Equal(0, blurred.GetPixel(14, 10).R);
    }

    [Fact]
    public void Gaussian_Blur_Is_Symmetric_Under_Mirroring_And_Transposition()
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(23, 17, PixelFormat.Rgb24, seed: 12);
        RasterImage blurred = source.GaussianBlur(1.7);

        FilterTestSupport.AssertNear(blurred.Flip(FlipMode.Horizontal), source.Flip(FlipMode.Horizontal).GaussianBlur(1.7), 1);
        FilterTestSupport.AssertNear(blurred.Rotate(RotationAngle.Clockwise90), source.Rotate(RotationAngle.Clockwise90).GaussianBlur(1.7), 1);
    }

    [Fact]
    public void Clamped_Borders_Treat_Outside_Pixels_As_The_Edge_Pixel()
    {
        // A 1-pixel-wide column: every horizontal tap folds onto the pixel itself, so a horizontal-only image is unchanged.
        var column = new RasterImage(1, 5, PixelFormat.Gray8, [0, 0, 255, 0, 0]);
        var wide = new RasterImage(9, 5, PixelFormat.Gray8);
        for (int y = 0; y < 5; y++)
        {
            for (int x = 0; x < 9; x++)
            {
                wide.SetPixel(x, y, column.GetPixel(0, y));
            }
        }

        RasterImage narrowBlur = column.GaussianBlur(1.2);
        RasterImage wideBlur = wide.GaussianBlur(1.2);
        for (int y = 0; y < 5; y++)
        {
            Assert.InRange(narrowBlur.GetPixel(0, y).R - wideBlur.GetPixel(4, y).R, -1, 1);
        }

        // A huge sigma on a tiny image approaches the edge-weighted mean, never leaving the value range.
        var pair = new RasterImage(2, 1, PixelFormat.Gray8, [0, 200]);
        RasterImage flattened = pair.GaussianBlur(500);
        Assert.InRange(flattened.Data[0], 99, 101);
        Assert.InRange(flattened.Data[1], 99, 101);
    }

    [Theory]
    [InlineData("gauss")]
    [InlineData("box")]
    [InlineData("pixelate")]
    [InlineData("unsharp")]
    [InlineData("convolve")]
    public void Opaque_Rgba32_Matches_Rgb24(string operation)
    {
        RasterImage rgb = RasterImageRotationTests.CreateRandom(15, 11, PixelFormat.Rgb24, seed: 30);
        RasterImage rgba = rgb.ConvertTo(PixelFormat.Rgba32);

        RasterImage expected = Apply(rgb, operation).ConvertTo(PixelFormat.Rgba32);
        FilterTestSupport.AssertNear(expected, Apply(rgba, operation), operation is "box" or "pixelate" ? 0 : 1);
    }

    [Theory]
    [InlineData("gauss")]
    [InlineData("box")]
    [InlineData("pixelate")]
    [InlineData("sharpen")]
    [InlineData("convolve")]
    public void Mono1_Is_Filtered_As_Gray_And_Thresholded_At_128(string operation)
    {
        RasterImage mono = RasterImageRotationTests.CreateRandom(19, 9, PixelFormat.Mono1, seed: 31);
        RasterImage viaGray = Apply(mono.ConvertTo(PixelFormat.Gray8), operation).ConvertTo(PixelFormat.Mono1);
        RasterImageRotationTests.AssertSameImage(viaGray, Apply(mono, operation));
    }

    [Theory]
    [InlineData("gauss")]
    [InlineData("box")]
    [InlineData("pixelate")]
    [InlineData("unsharp")]
    [InlineData("convolve")]
    public void Rgba32_Uses_Premultiplied_Alpha_So_Hidden_Colors_Do_Not_Bleed(string operation)
    {
        // Left: fully transparent but with a hidden pure red; right: opaque blue.
        var image = new RasterImage(12, 6, PixelFormat.Rgba32);
        for (int y = 0; y < 6; y++)
        {
            for (int x = 0; x < 12; x++)
            {
                image.SetPixel(x, y, x < 5 ? new RgbaColor(255, 0, 0, 0) : new RgbaColor(0, 0, 255, 255));
            }
        }

        RasterImage result = Apply(image, operation);
        foreach (RgbaColor pixel in FilterTestSupport.Pixels(result))
        {
            if (pixel.A == 0)
            {
                Assert.Equal(RgbaColor.Transparent, pixel);
            }
            else
            {
                Assert.Equal(0, pixel.R); // no red halo
                Assert.Equal(255, pixel.B); // visible pixels keep their straight color
            }
        }

        // The blur does spread alpha across the boundary.
        if (operation is "gauss" or "box" or "pixelate")
        {
            Assert.InRange(result.GetPixel(5, 3).A, 1, 254);
        }
    }

    // ---------------------------------------------------------------- Box blur

    [Theory]
    [InlineData(PixelFormat.Gray8, 1)]
    [InlineData(PixelFormat.Gray8, 4)]
    [InlineData(PixelFormat.Rgb24, 2)]
    [InlineData(PixelFormat.Rgba32, 1)]
    [InlineData(PixelFormat.Rgba32, 3)]
    [InlineData(PixelFormat.Rgb24, 25)]
    public void Box_Blur_Equals_The_Brute_Force_Clamped_Average(PixelFormat format, int radius)
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(14, 9, format, seed: radius);
        RasterImage blurred = source.BoxBlur(radius);
        int channels = format.GetBitsPerPixel() / 8;
        long count = ((2L * radius) + 1) * ((2L * radius) + 1);
        for (int y = 0; y < source.Height; y++)
        {
            for (int x = 0; x < source.Width; x++)
            {
                long[] sums = new long[4];
                for (int dy = -radius; dy <= radius; dy++)
                {
                    for (int dx = -radius; dx <= radius; dx++)
                    {
                        RgbaColor p = source.GetPixel(Math.Clamp(x + dx, 0, source.Width - 1), Math.Clamp(y + dy, 0, source.Height - 1));
                        int weight = channels == 4 ? p.A : 1;
                        sums[0] += p.R * weight;
                        sums[1] += p.G * weight;
                        sums[2] += p.B * weight;
                        sums[3] += p.A;
                    }
                }

                RgbaColor actual = blurred.GetPixel(x, y);
                if (channels == 4)
                {
                    byte alpha = (byte)((sums[3] + (count / 2)) / count);
                    RgbaColor expected = alpha == 0
                        ? RgbaColor.Transparent
                        : new RgbaColor(Divide(sums[0], sums[3]), Divide(sums[1], sums[3]), Divide(sums[2], sums[3]), alpha);
                    Assert.Equal(expected, actual);
                }
                else
                {
                    Assert.Equal(Divide(sums[0], count), actual.R);
                    Assert.Equal(Divide(sums[1], count), actual.G);
                    Assert.Equal(Divide(sums[2], count), actual.B);
                }
            }
        }

        static byte Divide(long sum, long count) => (byte)((sum + (count / 2)) / count);
    }

    [Fact]
    public void Box_Blur_Handles_Radii_Far_Beyond_The_Image()
    {
        // The sliding sums make this O(pixels); a per-window loop would need about 10^14 steps.
        RasterImage source = RasterImageRotationTests.CreateRandom(50, 40, PixelFormat.Rgba32, seed: 1);
        RasterImage flat = source.BoxBlur(100_000);
        RgbaColor first = flat.GetPixel(0, 0);
        foreach (RgbaColor pixel in FilterTestSupport.Pixels(flat))
        {
            Assert.InRange(pixel.R - first.R, -1, 1);
            Assert.InRange(pixel.A - first.A, -1, 1);
        }

        RasterImage single = new RasterImage(1, 1, PixelFormat.Gray8).BoxBlur(RasterImage.MaxBoxBlurRadius);
        Assert.Equal((1, 1), (single.Width, single.Height));
    }

    // ---------------------------------------------------------------- Sharpening

    [Fact]
    public void Unsharp_Mask_Raises_Edge_Contrast_And_Respects_The_Threshold()
    {
        var step = new RasterImage(20, 3, PixelFormat.Gray8);
        for (int y = 0; y < 3; y++)
        {
            for (int x = 0; x < 20; x++)
            {
                step.SetPixel(x, y, x < 10 ? new RgbaColor(100, 100, 100) : new RgbaColor(150, 150, 150));
            }
        }

        RasterImage sharp = step.UnsharpMask(1.0, 1.0);
        Assert.True(sharp.GetPixel(9, 1).R < 100);
        Assert.True(sharp.GetPixel(10, 1).R > 150);
        Assert.Equal(100, sharp.GetPixel(0, 1).R); // far from the edge nothing changes
        Assert.Equal(150, sharp.GetPixel(19, 1).R);

        RasterImageRotationTests.AssertSameImage(sharp, step.GaussianSharpen(1.0, 1.0));
        RasterImageRotationTests.AssertSameImage(step, step.UnsharpMask(1.0, 1.0, 255)); // no difference reaches 255
        Assert.True(step.UnsharpMask(1.0, 3.0).GetPixel(9, 1).R < sharp.GetPixel(9, 1).R); // a larger amount sharpens more
    }

    [Fact]
    public void Sharpening_Keeps_Alpha_Exactly()
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(16, 8, PixelFormat.Rgba32, seed: 4);
        RasterImage sharp = source.GaussianSharpen(1.2, 2.0);
        for (int y = 0; y < source.Height; y++)
        {
            for (int x = 0; x < source.Width; x++)
            {
                Assert.Equal(source.GetPixel(x, y).A, sharp.GetPixel(x, y).A);
            }
        }
    }

    // ---------------------------------------------------------------- Edge detection

    [Theory]
    [InlineData(EdgeDetectorMode.Sobel)]
    [InlineData(EdgeDetectorMode.Prewitt)]
    [InlineData(EdgeDetectorMode.Scharr)]
    [InlineData(EdgeDetectorMode.Laplacian)]
    public void Edge_Detection_Is_Zero_On_Flat_Areas_And_Bright_On_Edges(EdgeDetectorMode mode)
    {
        var image = new RasterImage(10, 5, PixelFormat.Rgba32);
        for (int y = 0; y < 5; y++)
        {
            for (int x = 0; x < 10; x++)
            {
                image.SetPixel(x, y, x < 5 ? new RgbaColor(0, 0, 0, 200) : new RgbaColor(255, 255, 255, 200));
            }
        }

        // Gradients are taken on premultiplied colors: the white side is 200 there. Sobel-type operators respond
        // with at least 4 × 200 (clamped to 255); the Laplacian with |200 − 0| on both sides of the step.
        byte response = mode == EdgeDetectorMode.Laplacian ? (byte)200 : (byte)255;
        RasterImage edges = image.EdgeDetection(mode);
        for (int y = 0; y < 5; y++)
        {
            Assert.Equal(new RgbaColor(0, 0, 0, 200), edges.GetPixel(1, y));
            Assert.Equal(new RgbaColor(0, 0, 0, 200), edges.GetPixel(8, y));
            Assert.Equal(new RgbaColor(response, response, response, 200), edges.GetPixel(4, y)); // alpha kept
            Assert.Equal(new RgbaColor(response, response, response, 200), edges.GetPixel(5, y));
        }

        RasterImage flat = RasterImageLayoutTests.Solid(6, 6, PixelFormat.Gray8, new RgbaColor(77, 77, 77));
        Assert.All(FilterTestSupport.Pixels(flat.EdgeDetection(mode)), p => Assert.Equal(RgbaColor.Black, p));
    }

    [Fact]
    public void Edge_Detection_Matches_The_Operator_Response()
    {
        // A gentle horizontal ramp of slope 10 per pixel: Sobel Gx = (1 + 2 + 1) * 20 = 80, Gy = 0.
        var ramp = new RasterImage(8, 4, PixelFormat.Gray8);
        for (int y = 0; y < 4; y++)
        {
            for (int x = 0; x < 8; x++)
            {
                ramp.Data[(y * 8) + x] = (byte)(50 + (10 * x));
            }
        }

        Assert.Equal(80, ramp.EdgeDetection(EdgeDetectorMode.Sobel).GetPixel(3, 2).R);
        Assert.Equal(60, ramp.EdgeDetection(EdgeDetectorMode.Prewitt).GetPixel(3, 2).R);
        Assert.Equal(255, ramp.EdgeDetection(EdgeDetectorMode.Scharr).GetPixel(3, 2).R); // 16 * 20 = 320, clamped
        Assert.Equal(0, ramp.EdgeDetection(EdgeDetectorMode.Laplacian).GetPixel(3, 2).R); // linear: no curvature
        Assert.Equal(10, ramp.EdgeDetection(EdgeDetectorMode.Laplacian).GetPixel(0, 2).R); // clamped border bends the ramp
        Assert.Equal(40, ramp.EdgeDetection(EdgeDetectorMode.Sobel).GetPixel(0, 2).R); // one-sided difference at the border
    }

    // ---------------------------------------------------------------- Pixelate

    [Fact]
    public void Pixelate_Fills_Each_Block_With_Its_Rounded_Average()
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(10, 7, PixelFormat.Gray8, seed: 13);
        RasterImage blocks = source.Pixelate(4);
        for (int by = 0; by < 7; by += 4)
        {
            for (int bx = 0; bx < 10; bx += 4)
            {
                int w = Math.Min(4, 10 - bx);
                int h = Math.Min(4, 7 - by);
                long sum = 0;
                for (int y = by; y < by + h; y++)
                {
                    for (int x = bx; x < bx + w; x++)
                    {
                        sum += source.GetPixel(x, y).R;
                    }
                }

                byte expected = (byte)((sum + (w * h / 2)) / (w * h));
                for (int y = by; y < by + h; y++)
                {
                    for (int x = bx; x < bx + w; x++)
                    {
                        Assert.Equal(expected, blocks.GetPixel(x, y).R);
                    }
                }
            }
        }

        // A block larger than the image averages everything.
        RasterImage whole = source.Pixelate(50);
        Assert.Single(FilterTestSupport.Pixels(whole).Distinct());
    }

    // ---------------------------------------------------------------- Vignette

    [Fact]
    public void Vignette_Darkens_The_Edges_And_Keeps_The_Center()
    {
        RasterImage white = RasterImageLayoutTests.Solid(41, 31, PixelFormat.Rgb24, RgbaColor.White);
        RasterImage vignetted = white.Vignette();

        Assert.Equal(RgbaColor.White, vignetted.GetPixel(20, 15));
        Assert.Equal(RgbaColor.Black, vignetted.GetPixel(0, 0)); // the corners are outside the ellipse
        Assert.Equal(RgbaColor.Black, vignetted.GetPixel(40, 30));
        Assert.True(vignetted.GetPixel(10, 15).R < 255 && vignetted.GetPixel(10, 15).R > 0);
        Assert.Equal(vignetted.GetPixel(10, 15), vignetted.GetPixel(30, 15)); // symmetric

        RasterImage tinted = RasterImageLayoutTests.Solid(9, 9, PixelFormat.Rgb24, RgbaColor.Black).Vignette(new RgbaColor(255, 0, 0), 0.25, 0.25);
        Assert.Equal(new RgbaColor(255, 0, 0), tinted.GetPixel(0, 4));
        Assert.Equal(RgbaColor.Black, tinted.GetPixel(4, 4));

        // Larger radii push the vignette out of the image.
        RasterImage gentle = white.Vignette(null, 5, 5);
        Assert.True(gentle.GetPixel(0, 0).R > 200);
    }

    [Fact]
    public void Vignette_Composites_Over_Transparency_And_Handles_Every_Format()
    {
        RasterImage clear = RasterImageLayoutTests.Solid(9, 9, PixelFormat.Rgba32, RgbaColor.Transparent);
        RasterImage result = clear.Vignette(new RgbaColor(0, 0, 255, 255));
        Assert.Equal(new RgbaColor(0, 0, 255, 255), result.GetPixel(0, 0));
        Assert.Equal(RgbaColor.Transparent, result.GetPixel(4, 4));

        RasterImage halfClear = clear.Vignette(new RgbaColor(0, 0, 255, 0)); // an invisible vignette changes nothing
        Assert.All(FilterTestSupport.Pixels(halfClear), p => Assert.Equal(RgbaColor.Transparent, p));

        RasterImage gray = RasterImageLayoutTests.Solid(9, 9, PixelFormat.Gray8, RgbaColor.White).Vignette(new RgbaColor(0, 255, 0));
        Assert.Equal(new RgbaColor(149, 149, 149), gray.GetPixel(0, 0)); // the color reduced with ToGray8

        RasterImage mono = RasterImageLayoutTests.Solid(9, 9, PixelFormat.Mono1, RgbaColor.White).Vignette();
        Assert.Equal(RgbaColor.Black, mono.GetPixel(0, 0));
        Assert.Equal(RgbaColor.White, mono.GetPixel(4, 4));
    }

    // ---------------------------------------------------------------- Convolve

    [Fact]
    public void Convolve_Applies_The_Kernel_Unflipped_With_Clamped_Borders()
    {
        var row = new RasterImage(5, 1, PixelFormat.Gray8, [10, 20, 30, 40, 50]);

        // The kernel reads the pixel to the right: out(x) = in(x + 1), clamped at the end.
        Assert.Equal(new byte[] { 20, 30, 40, 50, 50 }, row.Convolve([0, 0, 1], 3, 1).ReadOnlyData.ToArray());
        Assert.Equal(new byte[] { 10, 10, 20, 30, 40 }, row.Convolve([1, 0, 0], 3, 1).ReadOnlyData.ToArray());

        var column = new RasterImage(1, 3, PixelFormat.Gray8, [10, 20, 30]);
        Assert.Equal(new byte[] { 20, 30, 30 }, column.Convolve([0, 0, 1], 1, 3).ReadOnlyData.ToArray());

        // Results are clamped, not wrapped.
        Assert.Equal(new byte[] { 0, 0, 0, 0, 0 }, row.Convolve([-1], 1, 1).ReadOnlyData.ToArray());
        Assert.Equal(new byte[] { 255, 255, 255, 255, 255 }, row.Convolve([100], 1, 1).ReadOnlyData.ToArray());
    }

    [Fact]
    public void Convolve_With_A_Box_Kernel_Matches_Box_Blur()
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(17, 13, PixelFormat.Rgb24, seed: 41);
        double[] kernel = Enumerable.Repeat(1.0 / 9, 9).ToArray();
        FilterTestSupport.AssertNear(source.BoxBlur(1), source.Convolve(kernel, 3, 3), 1);

        double[] wide = Enumerable.Repeat(1.0 / 15, 15).ToArray();
        Assert.Equal((17, 13), (source.Convolve(wide, 5, 3).Width, source.Convolve(wide, 3, 5).Height));
    }

    // ---------------------------------------------------------------- Regression: numeric and alpha edge cases

    [Theory]
    [InlineData(64)]
    [InlineData(0)]
    public void Sharpening_A_Flat_Color_Across_An_Alpha_Edge_Does_Not_Halo(byte otherAlpha)
    {
        // Premultiplied sharpening turned (128, 128, 128) beside alpha 64 into 157 and 13.
        var image = new RasterImage(10, 4, PixelFormat.Rgba32);
        for (int y = 0; y < image.Height; y++)
        {
            for (int x = 0; x < image.Width; x++)
            {
                image.SetPixel(x, y, x < 5 ? new RgbaColor(128, 128, 128) : new RgbaColor(128, 128, 128, otherAlpha));
            }
        }

        foreach (RasterImage sharp in new[] { image.GaussianSharpen(1.0, 2.0), image.UnsharpMask(1.5, 0.8, 0), image.UnsharpMask(0.7, 5.0, 1) })
        {
            for (int y = 0; y < image.Height; y++)
            {
                for (int x = 0; x < image.Width; x++)
                {
                    RgbaColor expected = x < 5 || otherAlpha > 0 ? image.GetPixel(x, y) : default;
                    Assert.Equal(expected, sharp.GetPixel(x, y));
                }
            }
        }
    }

    [Fact]
    public void Sharpening_Ignores_The_Hidden_Color_Of_Transparent_Pixels()
    {
        var image = new RasterImage(8, 2, PixelFormat.Rgba32);
        for (int x = 0; x < 8; x++)
        {
            image.SetPixel(x, 0, x < 4 ? new RgbaColor(90, 140, 200) : new RgbaColor(255, 0, 13, 0));
            image.SetPixel(x, 1, x < 4 ? new RgbaColor(90, 140, 200) : new RgbaColor(0, 255, 77, 0));
        }

        RasterImage sharp = image.GaussianSharpen(1.0, 3.0);
        foreach (RgbaColor pixel in FilterTestSupport.Pixels(sharp))
        {
            Assert.True(pixel == new RgbaColor(90, 140, 200) || pixel == default, $"{pixel}");
        }
    }

    [Theory]
    [InlineData(PixelFormat.Rgba32)]
    [InlineData(PixelFormat.Gray8)]
    [InlineData(PixelFormat.Rgb24)]
    [InlineData(PixelFormat.Mono1)]
    public void Tiny_Positive_Sigmas_Give_An_Exact_Copy(PixelFormat format)
    {
        // 2σ² underflowed to 0, so the kernel became 0 / 0 = NaN and the image turned black or transparent.
        RasterImage source = RasterImageRotationTests.CreateRandom(9, 5, format, seed: 17);
        foreach (double sigma in new[] { 1e-200, double.Epsilon, 1e-7, 1e-6 })
        {
            RasterImageRotationTests.AssertSameImage(source, source.GaussianBlur(sigma));
            RasterImageRotationTests.AssertSameImage(source, source.GaussianSharpen(sigma, 3.0));
            RasterImageRotationTests.AssertSameImage(source, source.UnsharpMask(sigma, 3.0, 0));
        }
    }

    [Fact]
    public void Convolve_With_Huge_Weights_Keeps_Rgba32_Colors()
    {
        // Narrowing the sums to float overflowed to Infinity, and Infinity × 0 gave NaN black.
        var image = new RasterImage(3, 1, PixelFormat.Rgba32);
        image.SetPixel(0, 0, new RgbaColor(10, 20, 30, 128));
        image.SetPixel(1, 0, new RgbaColor(200, 100, 50, 255));
        image.SetPixel(2, 0, new RgbaColor(99, 99, 99, 0));

        RasterImage result = image.Convolve([1e40], 1, 1);
        Assert.Equal(new RgbaColor(10, 20, 30, 255), result.GetPixel(0, 0));
        Assert.Equal(new RgbaColor(200, 100, 50, 255), result.GetPixel(1, 0));
        Assert.Equal(default, result.GetPixel(2, 0));

        RasterImage gray = new RasterImage(2, 1, PixelFormat.Gray8, [0, 7]).Convolve([1e300], 1, 1);
        Assert.Equal(new byte[] { 0, 255 }, gray.ReadOnlyData.ToArray());
    }

    [Theory]
    [InlineData(EdgeDetectorMode.Sobel)]
    [InlineData(EdgeDetectorMode.Laplacian)]
    public void Edge_Detection_Leaves_Transparent_Pixels_Transparent_Black(EdgeDetectorMode mode)
    {
        var image = new RasterImage(6, 3, PixelFormat.Rgba32);
        for (int y = 0; y < 3; y++)
        {
            for (int x = 0; x < 6; x++)
            {
                image.SetPixel(x, y, x < 3 ? new RgbaColor(255, 255, 255) : new RgbaColor(255, 0, 0, 0));
            }
        }

        RasterImage edges = image.EdgeDetection(mode);
        for (int y = 0; y < 3; y++)
        {
            Assert.Equal(default, edges.GetPixel(3, y)); // beside the edge: a strong response, but invisible
            Assert.Equal(default, edges.GetPixel(5, y));
            Assert.NotEqual(0, edges.GetPixel(2, y).R);
        }
    }

    [Fact]
    public void Vignette_Over_Transparency_Keeps_Rounded_Transparent_Pixels_Black()
    {
        // Near the center the tint's opacity is positive but rounds to alpha 0: that must be transparent black, not
        // the tint color hidden behind alpha 0.
        var image = new RasterImage(301, 301, PixelFormat.Rgba32);
        RasterImage result = image.Vignette(new RgbaColor(255, 40, 10));
        int transparent = 0;
        foreach (RgbaColor pixel in FilterTestSupport.Pixels(result))
        {
            if (pixel.A == 0)
            {
                transparent++;
                Assert.Equal(default, pixel);
            }
        }

        Assert.True(transparent > 1, $"{transparent} transparent pixels");
        Assert.Equal(new RgbaColor(255, 40, 10), result.GetPixel(0, 0));
    }

    [Fact]
    public void Maximum_Radius_Blurs_And_Pixelation_Give_The_Expected_Pixels()
    {
        var pair = new RasterImage(2, 1, PixelFormat.Gray8, [0, 255]);

        // Window sums of r × 255 and (r + 1) × 255 over 2r + 1 taps: just below and just above 127.5.
        Assert.Equal(new byte[] { 127, 128 }, pair.BoxBlur(RasterImage.MaxBoxBlurRadius).ReadOnlyData.ToArray());
        Assert.Equal(new byte[] { 127, 128 }, pair.GaussianBlur(RasterImage.MaxBlurSigma).ReadOnlyData.ToArray());
        Assert.Equal(new byte[] { 128, 128 }, pair.Pixelate(int.MaxValue).ReadOnlyData.ToArray());
    }

    private static void AssertSameVisiblePixels(RasterImage expected, RasterImage actual)
    {
        for (int y = 0; y < expected.Height; y++)
        {
            for (int x = 0; x < expected.Width; x++)
            {
                RgbaColor e = expected.GetPixel(x, y);
                Assert.Equal(e.A == 0 ? RgbaColor.Transparent : e, actual.GetPixel(x, y));
            }
        }
    }
}
