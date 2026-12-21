using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

public sealed class RasterImageBinarizeAndDitherTests
{
    public static TheoryData<PixelFormat> Formats => new() { PixelFormat.Rgba32, PixelFormat.Rgb24, PixelFormat.Gray8, PixelFormat.Mono1 };

    public static TheoryData<ThresholdMode> Modes => new() { ThresholdMode.Fixed, ThresholdMode.Otsu, ThresholdMode.Bradley, ThresholdMode.Sauvola };

    public static TheoryData<DitherMode> DitheringModes
    {
        get
        {
            var data = new TheoryData<DitherMode>();
            foreach (DitherMode mode in Enum.GetValues<DitherMode>())
            {
                if (mode != DitherMode.None)
                {
                    data.Add(mode);
                }
            }

            return data;
        }
    }

    // ---------------------------------------------------------------- Otsu

    [Fact]
    public void Otsu_Threshold_Of_Uniform_And_Two_Level_Images()
    {
        Assert.Equal(128, FilterTestSupport.Solid(5, 5, PixelFormat.Gray8, new RgbaColor(37, 37, 37)).ComputeOtsuThreshold());
        Assert.Equal(128, new RasterImage(3, 3, PixelFormat.Mono1).ComputeOtsuThreshold());

        // Two levels: every boundary between them ties; the middle of the run is taken, plus one.
        var twoLevel = new RasterImage(4, 1, PixelFormat.Gray8, [40, 200, 40, 200]);
        Assert.Equal(120, twoLevel.ComputeOtsuThreshold()); // boundaries 40 .. 199, middle 119
        Assert.Equal(128, new RasterImage(2, 1, PixelFormat.Gray8, [0, 255]).ComputeOtsuThreshold());

        RasterImage mono = RasterImageRotationTests.CreateRandom(30, 20, PixelFormat.Mono1, seed: 2);
        Assert.Equal(128, mono.ComputeOtsuThreshold());
    }

    [Theory]
    [InlineData(new byte[] { 0, 85, 85, 170 }, 85)] // boundaries 0 .. 169 tie (the run spans the occupied bin 85)
    [InlineData(new byte[] { 10, 50, 50, 90 }, 50)] // boundaries 10 .. 89
    [InlineData(new byte[] { 170, 85, 0, 85 }, 85)]
    [InlineData(new byte[] { 0, 0, 100, 100, 100, 100, 200, 200 }, 100)] // boundaries 0 .. 199
    public void Otsu_Threshold_Breaks_Exact_Ties_In_Symmetric_Three_Level_Histograms_At_The_Middle(byte[] pixels, int expected)
    {
        // Independently rounded class means made mathematically equal variances differ in the last bit, so the first
        // split won alone and [0, 85, 85, 170] gave 43 or 128 instead of the documented midpoint.
        var image = new RasterImage(pixels.Length, 1, PixelFormat.Gray8, pixels);
        Assert.Equal(expected, image.ComputeOtsuThreshold());

        // Scaling every count keeps the tie.
        var scaled = new RasterImage(pixels.Length, 1000, PixelFormat.Gray8);
        for (int y = 0; y < scaled.Height; y++)
        {
            pixels.CopyTo(scaled.GetRowSpan(y));
        }

        Assert.Equal(expected, scaled.ComputeOtsuThreshold());
    }

    [Fact]
    public void Otsu_Threshold_Maximizes_The_Between_Class_Variance()
    {
        var random = new Random(5);
        var image = new RasterImage(64, 48, PixelFormat.Gray8);
        for (int i = 0; i < image.Data.Length; i++)
        {
            image.Data[i] = (byte)Math.Clamp(random.Next(2) == 0 ? 60 + random.Next(-25, 26) : 190 + random.Next(-30, 31), 0, 255);
        }

        long[] histogram = new long[256];
        foreach (byte value in image.ReadOnlyData)
        {
            histogram[value]++;
        }

        double best = -1;
        int bestT = -1;
        for (int t = 0; t < 255; t++)
        {
            double w0 = 0, w1 = 0, s0 = 0, s1 = 0;
            for (int v = 0; v < 256; v++)
            {
                if (v <= t)
                {
                    w0 += histogram[v];
                    s0 += v * histogram[v];
                }
                else
                {
                    w1 += histogram[v];
                    s1 += v * histogram[v];
                }
            }

            if (w0 > 0 && w1 > 0)
            {
                double variance = w0 * w1 * Math.Pow((s0 / w0) - (s1 / w1), 2);
                if (variance > best + 1e-6)
                {
                    best = variance;
                    bestT = t;
                }
            }
        }

        byte threshold = image.ComputeOtsuThreshold();
        Assert.True(threshold - 1 >= bestT); // within the run of equivalent (empty-bin) boundaries that starts at bestT
        for (int v = bestT + 1; v < threshold; v++)
        {
            Assert.Equal(0, histogram[v]);
        }

        Assert.InRange(threshold, 86, 160);
        RasterImageRotationTests.AssertSameImage(image.ConvertTo(PixelFormat.Mono1, threshold), image.Binarize());
    }

    // ---------------------------------------------------------------- Binarize: contract

    [Theory]
    [MemberData(nameof(Formats))]
    public void Global_Modes_Equal_ConvertTo_Mono1(PixelFormat format)
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(21, 9, format, seed: 3);
        if (format == PixelFormat.Mono1)
        {
            RasterImageRotationTests.AssertSameImage(source, source.Binarize(ThresholdMode.Fixed, 200));
            RasterImageRotationTests.AssertSameImage(source, source.Binarize(ThresholdMode.Otsu));
            Assert.All(FilterTestSupport.Pixels(source.Binarize(ThresholdMode.Fixed, 0)), p => Assert.Equal(RgbaColor.White, p));
            RasterImageLayoutTests.AssertMono1PaddingIsZero(source.Binarize(ThresholdMode.Fixed, 0));
            return;
        }

        foreach (byte threshold in new byte[] { 0, 1, 77, 128, 255 })
        {
            RasterImageRotationTests.AssertSameImage(source.ConvertTo(PixelFormat.Mono1, threshold), source.Binarize(ThresholdMode.Fixed, threshold));
        }

        RasterImageRotationTests.AssertSameImage(source.ConvertTo(PixelFormat.Mono1, source.ComputeOtsuThreshold()), source.Binarize(ThresholdMode.Otsu));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Binarize_Keeps_Resolution_Exif_Xmp_And_Gray_Icc_Only(ThresholdMode mode)
    {
        foreach (PixelFormat format in Enum.GetValues<PixelFormat>())
        {
            RasterImage source = FilterTestSupport.Tagged(RasterImageRotationTests.CreateRandom(13, 6, format, seed: 4));
            RasterImage result = source.Binarize(mode);

            Assert.Equal((13, 6, PixelFormat.Mono1), (result.Width, result.Height, result.Format));
            Assert.Equal((150.0, 300.0), (result.DpiX, result.DpiY));
            Assert.Equal(source.ExifProfile.ToArray(), result.ExifProfile.ToArray());
            Assert.Equal(source.XmpProfile.ToArray(), result.XmpProfile.ToArray());
            Assert.Equal(format is PixelFormat.Gray8 or PixelFormat.Mono1, result.HasIccProfile);
            RasterImageLayoutTests.AssertMono1PaddingIsZero(result);
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Binarize_Handles_Degenerate_Sizes(ThresholdMode mode)
    {
        foreach (PixelFormat format in Enum.GetValues<PixelFormat>())
        {
            foreach ((int w, int h) in FilterTestSupport.EdgeSizes)
            {
                RasterImage result = RasterImageRotationTests.CreateRandom(w, h, format, seed: w * h).Binarize(mode, windowSize: 31);
                Assert.Equal((w, h, PixelFormat.Mono1), (result.Width, result.Height, result.Format));
                RasterImageLayoutTests.AssertMono1PaddingIsZero(result);
            }
        }
    }

    [Theory]
    [InlineData(ThresholdMode.Bradley, 0.01)]
    [InlineData(ThresholdMode.Bradley, 0.99)]
    [InlineData(ThresholdMode.Sauvola, 0.0)]
    [InlineData(ThresholdMode.Sauvola, 0.5)]
    [InlineData(ThresholdMode.Sauvola, 3.0)]
    public void Adaptive_Modes_Keep_Uniform_White_And_Black_Exact(ThresholdMode mode, double sensitivity)
    {
        RasterImage white = FilterTestSupport.Solid(17, 9, PixelFormat.Gray8, RgbaColor.White).Binarize(mode, windowSize: 5, sensitivity: sensitivity);
        RasterImage black = FilterTestSupport.Solid(17, 9, PixelFormat.Rgb24, RgbaColor.Black).Binarize(mode, windowSize: 5, sensitivity: sensitivity);
        Assert.All(FilterTestSupport.Pixels(white), p => Assert.Equal(RgbaColor.White, p));
        Assert.All(FilterTestSupport.Pixels(black), p => Assert.Equal(RgbaColor.Black, p));
    }

    [Fact]
    public void Binarize_Rejects_Invalid_Arguments()
    {
        var image = new RasterImage(4, 4, PixelFormat.Gray8);
        Assert.Equal("mode", Assert.Throws<ArgumentOutOfRangeException>(() => image.Binarize((ThresholdMode)4)).ParamName);
        foreach (ThresholdMode mode in new[] { ThresholdMode.Bradley, ThresholdMode.Sauvola })
        {
            foreach (int window in new[] { 2, 1, 0, -3, 16 })
            {
                Assert.Equal("windowSize", Assert.Throws<ArgumentOutOfRangeException>(() => image.Binarize(mode, windowSize: window)).ParamName);
            }

            foreach (double bad in new[] { double.NaN, double.PositiveInfinity, -0.1 })
            {
                Assert.Equal("sensitivity", Assert.Throws<ArgumentOutOfRangeException>(() => image.Binarize(mode, sensitivity: bad)).ParamName);
            }
        }

        Assert.Equal("sensitivity", Assert.Throws<ArgumentOutOfRangeException>(() => image.Binarize(ThresholdMode.Bradley, sensitivity: 0)).ParamName);
        Assert.Equal("sensitivity", Assert.Throws<ArgumentOutOfRangeException>(() => image.Binarize(ThresholdMode.Bradley, sensitivity: 1)).ParamName);
        image.Binarize(ThresholdMode.Sauvola, sensitivity: 0); // k = 0 is allowed

        // The global modes ignore (and do not validate) the adaptive parameters.
        image.Binarize(ThresholdMode.Fixed, windowSize: 2, sensitivity: double.NaN);
        image.Binarize(ThresholdMode.Otsu, windowSize: -1, sensitivity: 7);
    }

    // ---------------------------------------------------------------- Binarize: adaptive math

    [Theory]
    [InlineData(ThresholdMode.Bradley, 3, 0.15)]
    [InlineData(ThresholdMode.Bradley, 7, 0.3)]
    [InlineData(ThresholdMode.Sauvola, 5, 0.2)]
    [InlineData(ThresholdMode.Sauvola, 9, 0.5)]
    [InlineData(ThresholdMode.Sauvola, 41, 0.0)]
    public void Adaptive_Modes_Equal_A_Brute_Force_Window_Computation(ThresholdMode mode, int windowSize, double k)
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(23, 17, PixelFormat.Rgb24, seed: windowSize);
        RasterImage gray = source.ConvertTo(PixelFormat.Gray8);
        RasterImage result = source.Binarize(mode, windowSize: windowSize, sensitivity: k);
        int r = windowSize / 2;
        for (int y = 0; y < gray.Height; y++)
        {
            for (int x = 0; x < gray.Width; x++)
            {
                long sum = 0;
                long squares = 0;
                long count = 0;
                for (int wy = Math.Max(0, y - r); wy <= Math.Min(gray.Height - 1, y + r); wy++)
                {
                    for (int wx = Math.Max(0, x - r); wx <= Math.Min(gray.Width - 1, x + r); wx++)
                    {
                        int v = gray.Data[(wy * gray.Width) + wx];
                        sum += v;
                        squares += v * v;
                        count++;
                    }
                }

                double mean = (double)sum / count;
                double threshold = mode == ThresholdMode.Bradley
                    ? (double)sum / count * (1 - k)
                    : mean * (1 + (k * ((Math.Sqrt(Math.Max(0, ((double)squares / count) - (mean * mean))) / 128.0) - 1)));
                int value = gray.Data[(y * gray.Width) + x];
                bool white = value > threshold || (value >= threshold && value >= 128);
                Assert.Equal(white ? RgbaColor.White : RgbaColor.Black, result.GetPixel(x, y));
            }
        }
    }

    [Theory]
    [InlineData(ThresholdMode.Bradley, 0.15)]
    [InlineData(ThresholdMode.Sauvola, 0.2)]
    public void Adaptive_Modes_Beat_Global_Thresholds_On_An_Unevenly_Lit_Page(ThresholdMode mode, double sensitivity)
    {
        // A scanned page whose background fades from 240 on the left to 90 on the right (a shadow), with text strokes
        // 70 levels darker than the local background: no single global threshold separates them.
        const int Width = 480;
        const int Height = 160;
        var page = new RasterImage(Width, Height, PixelFormat.Gray8);
        bool[] isText = new bool[Width * Height];
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                int background = 240 - (150 * x / (Width - 1));
                int cx = x % 12;
                int cy = y % 32;
                bool text = cy < 16 && x >= 12 && x < Width - 12 && ((cx is >= 2 and <= 4) || (cy is >= 6 and <= 8 && cx < 9));
                isText[(y * Width) + x] = text;
                page.Data[(y * Width) + x] = (byte)Math.Max(0, background - (text ? 70 : 0));
            }
        }

        double ErrorRate(RasterImage binary)
        {
            int wrong = 0;
            for (int y = 0; y < Height; y++)
            {
                for (int x = 0; x < Width; x++)
                {
                    bool black = binary.GetPixel(x, y) == RgbaColor.Black;
                    if (black != isText[(y * Width) + x])
                    {
                        wrong++;
                    }
                }
            }

            return (double)wrong / (Width * Height);
        }

        double otsu = ErrorRate(page.Binarize(ThresholdMode.Otsu));
        double fixedMid = ErrorRate(page.Binarize(ThresholdMode.Fixed, 128));
        double adaptive = ErrorRate(page.Binarize(mode, windowSize: 31, sensitivity: sensitivity));

        Assert.True(otsu > 0.15, $"Otsu error {otsu:P1}");
        Assert.True(fixedMid > 0.15, $"Fixed error {fixedMid:P1}");
        Assert.True(adaptive < 0.03, $"{mode} error {adaptive:P1}");
    }

    [Fact]
    public void Adaptive_Binarization_Handles_Windows_Larger_Than_The_Image()
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(7, 5, PixelFormat.Gray8, seed: 9);
        double mean = source.ReadOnlyData.ToArray().Average(static b => (double)b);
        RasterImage result = source.Binarize(ThresholdMode.Bradley, windowSize: 1_000_001, sensitivity: 0.1);
        for (int y = 0; y < 5; y++)
        {
            for (int x = 0; x < 7; x++)
            {
                byte v = source.Data[(y * 7) + x];
                double threshold = mean * (1 - 0.1);
                Assert.Equal(v > threshold || (v >= threshold && v >= 128) ? RgbaColor.White : RgbaColor.Black, result.GetPixel(x, y));
            }
        }
    }

    // ---------------------------------------------------------------- Dithering

    [Fact]
    public void Dither_Mode_Values_Are_Stable()
    {
        Assert.Equal(0, (int)DitherMode.None);
        Assert.Equal(1, (int)DitherMode.FloydSteinberg);
        Assert.Equal(7, Enum.GetValues<DitherMode>().Length);
    }

    [Fact]
    public void Bayer_Matrices_Are_The_Standard_Ones()
    {
        Assert.Equal(new[] { 0, 8, 2, 10, 12, 4, 14, 6, 3, 11, 1, 9, 15, 7, 13, 5 }, RasterDither.BayerMatrix(2));
        int[] eight = RasterDither.BayerMatrix(3);
        Assert.Equal(Enumerable.Range(0, 64), eight.Order());
        Assert.Equal(new[] { 0, 32, 8, 40, 2, 34, 10, 42 }, eight.Take(8));
        Assert.Equal(new[] { 48, 16, 56, 24, 50, 18, 58, 26 }, eight.Skip(8).Take(8));
    }

    [Fact]
    public void Mono1_To_Mono1_Conversion_Clears_Dirty_Padding_For_Every_Dither_Mode()
    {
        // 5 × 2 Mono1: stride 1, 3 padding bits per row. Row 0 is all white with dirty padding (0xFF), row 1 all
        // black with dirty padding (0x07); the same-format fast path copied both bytes unchanged.
        foreach (DitherMode mode in Enum.GetValues<DitherMode>())
        {
            foreach (byte threshold in new byte[] { 0, 128, 255 })
            {
                var dirty = new RasterImage(5, 2, PixelFormat.Mono1, [0xFF, 0x07]);
                RasterImage converted = dirty.ConvertTo(PixelFormat.Mono1, mode, threshold);
                Assert.Equal(new byte[] { 0xF8, 0x00 }, converted.ReadOnlyData.ToArray());
            }
        }

        RasterImage plain = new RasterImage(5, 2, PixelFormat.Mono1, [0xFF, 0x07]).ConvertTo(PixelFormat.Mono1);
        Assert.Equal(new byte[] { 0xF8, 0x00 }, plain.ReadOnlyData.ToArray());
    }

    [Theory]
    [MemberData(nameof(DitheringModes))]
    public void Solid_White_And_Black_Stay_Exact(DitherMode mode)
    {
        RasterImage white = FilterTestSupport.Solid(13, 5, PixelFormat.Rgb24, RgbaColor.White);
        RasterImage black = FilterTestSupport.Solid(13, 5, PixelFormat.Gray8, RgbaColor.Black);
        foreach (byte threshold in new byte[] { 0, 1, 128, 255 })
        {
            RasterImage w = white.ConvertTo(PixelFormat.Mono1, mode, threshold);
            Assert.All(FilterTestSupport.Pixels(w), p => Assert.Equal(RgbaColor.White, p));
            RasterImageLayoutTests.AssertMono1PaddingIsZero(w);
            if (threshold > 0)
            {
                Assert.All(FilterTestSupport.Pixels(black.ConvertTo(PixelFormat.Mono1, mode, threshold)), p => Assert.Equal(RgbaColor.Black, p));
            }
        }
    }

    [Theory]
    [MemberData(nameof(DitheringModes))]
    public void Dithering_Keeps_The_Average_Brightness_Of_Flat_Grays(DitherMode mode)
    {
        foreach (byte level in new byte[] { 64, 128, 192 })
        {
            RasterImage gray = FilterTestSupport.Solid(64, 64, PixelFormat.Gray8, new RgbaColor(level, level, level));
            RasterImage dithered = gray.ConvertTo(PixelFormat.Mono1, mode);
            double fraction = FilterTestSupport.Pixels(dithered).Count(p => p == RgbaColor.White) / (64.0 * 64);
            // Atkinson passes on only 3/4 of the error by design, which pushes light and dark grays apart.
            double tolerance = mode == DitherMode.Atkinson && level != 128 ? 0.1 : 0.04;
            Assert.InRange(fraction, (level / 255.0) - tolerance, (level / 255.0) + tolerance);
            RasterImageLayoutTests.AssertMono1PaddingIsZero(dithered);
        }
    }

    [Theory]
    [MemberData(nameof(DitheringModes))]
    public void Dithering_Keeps_Metadata_Rules_And_Handles_Degenerate_Sizes(DitherMode mode)
    {
        foreach (PixelFormat format in Enum.GetValues<PixelFormat>())
        {
            foreach ((int w, int h) in FilterTestSupport.EdgeSizes)
            {
                RasterImage source = FilterTestSupport.Tagged(RasterImageRotationTests.CreateRandom(w, h, format, seed: w + h));
                RasterImage result = source.ConvertTo(PixelFormat.Mono1, mode);
                Assert.Equal((w, h, PixelFormat.Mono1), (result.Width, result.Height, result.Format));
                Assert.Equal(format is PixelFormat.Gray8 or PixelFormat.Mono1, result.HasIccProfile);
                Assert.Equal(source.ExifProfile.ToArray(), result.ExifProfile.ToArray());
                Assert.Equal(source.XmpProfile.ToArray(), result.XmpProfile.ToArray());
                Assert.Equal((150.0, 300.0), (result.DpiX, result.DpiY));
                RasterImageLayoutTests.AssertMono1PaddingIsZero(result);
                if (format == PixelFormat.Mono1)
                {
                    RasterImageRotationTests.AssertSameImage(source.ConvertTo(PixelFormat.Mono1), result);
                }
            }
        }
    }

    [Theory]
    [InlineData(DitherMode.FloydSteinberg, 16, new[] { 1, 0, 7, -1, 1, 3, 0, 1, 5, 1, 1, 1 })]
    [InlineData(DitherMode.Atkinson, 8, new[] { 1, 0, 1, 2, 0, 1, -1, 1, 1, 0, 1, 1, 1, 1, 1, 0, 2, 1 })]
    [InlineData(DitherMode.JarvisJudiceNinke, 48, new[] { 1, 0, 7, 2, 0, 5, -2, 1, 3, -1, 1, 5, 0, 1, 7, 1, 1, 5, 2, 1, 3, -2, 2, 1, -1, 2, 3, 0, 2, 5, 1, 2, 3, 2, 2, 1 })]
    [InlineData(DitherMode.Stucki, 42, new[] { 1, 0, 8, 2, 0, 4, -2, 1, 2, -1, 1, 4, 0, 1, 8, 1, 1, 4, 2, 1, 2, -2, 2, 1, -1, 2, 2, 0, 2, 4, 1, 2, 2, 2, 2, 1 })]
    public void Error_Diffusion_Matches_A_Reference_Implementation(DitherMode mode, int divisor, int[] taps)
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(37, 23, PixelFormat.Rgb24, seed: divisor);
        foreach (byte threshold in new byte[] { 1, 100, 128, 200 })
        {
            byte[] expected = ReferenceDiffusion(source.ConvertTo(PixelFormat.Gray8), threshold, divisor, taps);
            Assert.Equal(expected, source.ConvertTo(PixelFormat.Mono1, mode, threshold).ReadOnlyData.ToArray());
        }
    }

    [Theory]
    [InlineData(DitherMode.Bayer4x4, 4)]
    [InlineData(DitherMode.Bayer8x8, 8)]
    public void Ordered_Dithering_Compares_Each_Pixel_With_Its_Matrix_Cell(DitherMode mode, int n)
    {
        int[] matrix = RasterDither.BayerMatrix(n == 4 ? 2 : 3);
        RasterImage source = RasterImageRotationTests.CreateRandom(29, 19, PixelFormat.Gray8, seed: n);
        foreach (byte threshold in new byte[] { 0, 60, 128, 255 })
        {
            RasterImage result = source.ConvertTo(PixelFormat.Mono1, mode, threshold);
            for (int y = 0; y < source.Height; y++)
            {
                for (int x = 0; x < source.Width; x++)
                {
                    double u = (matrix[((y % n) * n) + (x % n)] + 0.5) / (n * n);
                    float cell = (float)(u < 0.5 ? 2 * u * threshold : threshold + (((2 * u) - 1) * (255 - threshold)));
                    bool white = source.Data[(y * source.Width) + x] >= cell;
                    Assert.Equal(white ? RgbaColor.White : RgbaColor.Black, result.GetPixel(x, y));
                }
            }
        }

        // Exactly a quarter of the cells of an 8 x 8 tile turn white for gray 64 at the default threshold.
        if (n == 8)
        {
            RasterImage quarter = FilterTestSupport.Solid(16, 16, PixelFormat.Gray8, new RgbaColor(64, 64, 64)).ConvertTo(PixelFormat.Mono1, mode);
            Assert.Equal(64, FilterTestSupport.Pixels(quarter).Count(p => p == RgbaColor.White));
        }
    }

    [Fact]
    public void Floyd_Steinberg_Is_Unchanged_From_The_Original_Implementation()
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(41, 29, PixelFormat.Rgba32, seed: 77);
        foreach (byte threshold in new byte[] { 0, 128, 255 })
        {
            Assert.Equal(OriginalFloydSteinberg(source, threshold), source.ConvertTo(PixelFormat.Mono1, DitherMode.FloydSteinberg, threshold).ReadOnlyData.ToArray());
        }
    }

    /// <summary>A plain error diffusion with (dx, dy, numerator) triples, scanning left to right.</summary>
    private static byte[] ReferenceDiffusion(RasterImage gray, byte threshold, int divisor, int[] taps)
    {
        int width = gray.Width;
        int height = gray.Height;
        float[,] error = new float[height + 2, width + 4];
        int stride = PixelFormat.Mono1.CalculateStride(width);
        byte[] result = new byte[stride * height];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                float value = gray.Data[(y * width) + x] + error[y, x + 2];
                float output = value >= threshold ? 255f : 0f;
                if (output > 0f)
                {
                    result[(y * stride) + (x >> 3)] |= (byte)(0x80 >> (x & 7));
                }

                float e = value - output;
                for (int t = 0; t < taps.Length; t += 3)
                {
                    error[y + taps[t + 1], x + 2 + taps[t]] += e * ((float)taps[t + 2] / divisor);
                }
            }
        }

        return result;
    }

    /// <summary>The Floyd–Steinberg loop as it was before the other diffusion modes were added.</summary>
    private static byte[] OriginalFloydSteinberg(RasterImage source, byte threshold)
    {
        int width = source.Width;
        int stride = PixelFormat.Mono1.CalculateStride(width);
        byte[] destination = new byte[stride * source.Height];
        RasterImage gray = source.ConvertTo(PixelFormat.Gray8);
        float[] current = new float[width + 2];
        float[] next = new float[width + 2];
        for (int y = 0; y < source.Height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                float value = gray.Data[(y * width) + x] + current[x + 1];
                float output = value >= threshold ? 255f : 0f;
                if (output > 0f)
                {
                    destination[(y * stride) + (x >> 3)] |= (byte)(0x80 >> (x & 7));
                }

                float error = value - output;
                current[x + 2] += error * (7f / 16f);
                next[x] += error * (3f / 16f);
                next[x + 1] += error * (5f / 16f);
                next[x + 2] += error * (1f / 16f);
            }

            (current, next) = (next, current);
            Array.Clear(next);
        }

        return destination;
    }
}
