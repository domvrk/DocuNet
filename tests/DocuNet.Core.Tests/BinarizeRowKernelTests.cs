using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

/// <summary>
/// Compares the vector code and the row bands of <see cref="RasterImage.Binarize"/>, <see cref="RasterImage.ComputeOtsuThreshold"/>
/// and the conversion to <see cref="PixelFormat.Mono1"/> with plain code for single pixels, for images on both sides of the
/// size limits.
/// </summary>
public sealed class BinarizeRowKernelTests
{
    public static TheoryData<PixelFormat> Formats => new(Enum.GetValues<PixelFormat>());

    public static TheoryData<ThresholdMode, int, double> AdaptiveSettings => new()
    {
        { ThresholdMode.Bradley, 3, 0.15 },
        { ThresholdMode.Bradley, 15, 0.5 },
        { ThresholdMode.Bradley, 101, 1e-17 },
        { ThresholdMode.Bradley, 449, 0.25 },
        { ThresholdMode.Bradley, 1199, 0.15 },
        { ThresholdMode.Bradley, int.MaxValue, 0.99 },
        { ThresholdMode.Sauvola, 3, 0.0 },
        { ThresholdMode.Sauvola, 15, 0.2 },
        { ThresholdMode.Sauvola, 301, 1e-300 },
        { ThresholdMode.Sauvola, 451, 0.5 },
        { ThresholdMode.Sauvola, 1201, 3.0 },
        { ThresholdMode.Sauvola, int.MaxValue, double.MaxValue },
    };

    [Theory]
    [MemberData(nameof(AdaptiveSettings))]
    public void Adaptive_Modes_Equal_Plain_Code_For_Large_Images(ThresholdMode mode, int windowSize, double sensitivity)
    {
        AssertAdaptive(Noise(603, 450, PixelFormat.Gray8, 1), mode, windowSize, sensitivity);
        AssertAdaptive(Strokes(601, 450), mode, windowSize, sensitivity);
        AssertAdaptive(Noise(38, 21, PixelFormat.Gray8, 2), mode, windowSize, sensitivity);
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Adaptive_Modes_Equal_Plain_Code_For_Every_Format(PixelFormat format)
    {
        AssertAdaptive(Noise(602, 450, format, 3), ThresholdMode.Bradley, 15, 0.15);
        AssertAdaptive(Noise(605, 450, format, 4), ThresholdMode.Sauvola, 31, 0.2);
        AssertAdaptive(Noise(271, 20, format, 5), ThresholdMode.Sauvola, 9, 0.3);
    }

    [Fact]
    public void Adaptive_Modes_Equal_Plain_Code_At_The_Size_Limit_And_For_Every_Row_End()
    {
        for (int width = 511; width <= 529; width++)
        {
            AssertAdaptive(Noise(width, 512, PixelFormat.Gray8, width), ThresholdMode.Sauvola, 15, 0.2);
        }

        // Few columns or few rows: more bands than windows, and rows without a vector's worth of pixels.
        AssertAdaptive(Noise(1, 300_000, PixelFormat.Gray8, 6), ThresholdMode.Sauvola, 5, 0.1);
        AssertAdaptive(Noise(9, 70_000, PixelFormat.Gray8, 7), ThresholdMode.Bradley, 200_001, 0.1);
        AssertAdaptive(Noise(300_000, 1, PixelFormat.Gray8, 8), ThresholdMode.Bradley, 7, 0.1);
        AssertAdaptive(Noise(17_000, 16, PixelFormat.Gray8, 9), ThresholdMode.Sauvola, 31, 0.1);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(127)]
    [InlineData(128)]
    [InlineData(255)]
    public void A_Pixel_At_Its_Threshold_Is_White_From_128(byte level)
    {
        foreach ((int width, int height) in new[] { (20, 10), (613, 450) })
        {
            // Sauvola with k = 0 thresholds at the mean, which is the level itself here.
            var source = new RasterImage(width, height, PixelFormat.Gray8);
            source.Data.Fill(level);
            RasterImage result = source.Binarize(ThresholdMode.Sauvola, windowSize: 15, sensitivity: 0);
            AssertBits(result, (_, _) => level >= 128);
        }

        // Half of the window has twice the level of the other half: Bradley's threshold is 4/3 of the level times 3/4.
        var stripes = new RasterImage(600, 450, PixelFormat.Gray8);
        for (int i = 0; i < stripes.Data.Length; i++)
        {
            stripes.Data[i] = (byte)(i % 600 % 3 == 0 ? level & 0xFE : (level & 0xFE) / 2);
        }

        AssertAdaptive(stripes, ThresholdMode.Bradley, 3, 0.25);
    }

    [Fact]
    public void Thresholds_That_Differ_From_The_Gray_Level_By_A_Rounding_Error_Only_Are_Exact()
    {
        // Bradley, window 3 over columns a, b, b: the threshold (1 - k)(a + 2b) / 3 is a itself without rounding errors.
        foreach ((int a, int b, double k) in new[] { (6, 7, 0.1), (1, 2, 0.4), (2, 9, 0.7), (8, 11, 0.2), (14, 23, 0.3) })
        {
            AssertAdaptive(Columns(x => (x % 3 == 0 ? a : b) * (1 + (x / 12 % (255 / b)))), ThresholdMode.Bradley, 3, k);
        }

        // Sauvola, window 5 over columns a, a, a, a, a + 5s: the mean is a + s and the deviation 2s.
        foreach ((int a, int s) in new[] { (62, 3), (1, 4), (1, 5), (7, 5) })
        {
            double k = (double)s / (a + s) / (1 - (s / 64.0));
            AssertAdaptive(Columns(x => x % 5 == 0 ? a + (5 * s) : a), ThresholdMode.Sauvola, 5, k);
        }
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Fixed_And_Otsu_Equal_Plain_Code_For_Every_Row_Length(PixelFormat format)
    {
        foreach (int width in (int[])[.. Enumerable.Range(1, 34), .. Enumerable.Range(255, 20), .. Enumerable.Range(1023, 20), 2049])
        {
            RasterImage source = Noise(width, 3, format, width);
            byte[] gray = GrayLevels(source);
            foreach (byte threshold in (byte[])[0, 1, 127, 128, 255])
            {
                AssertBits(source.Binarize(ThresholdMode.Fixed, threshold), (x, y) => gray[(y * width) + x] >= threshold);
                if (format != PixelFormat.Mono1)
                {
                    AssertBits(source.ConvertTo(PixelFormat.Mono1, threshold), (x, y) => gray[(y * width) + x] >= threshold);
                }
            }

            Assert.Equal(PlainOtsu(gray), source.ComputeOtsuThreshold());
        }

        RasterImage large = Noise(1031, 300, format, 10);
        byte[] levels = GrayLevels(large);
        byte otsu = PlainOtsu(levels);
        Assert.Equal(otsu, large.ComputeOtsuThreshold());
        AssertBits(large.Binarize(), (x, y) => levels[(y * 1031) + x] >= otsu);
    }

    [Fact]
    public void Gray_Levels_Of_Every_Color_Are_Exact()
    {
        const int Count = 1 << 16;
        byte[] row = new byte[Count * 3];
        byte[] gray = new byte[Count];
        for (int first = 0; first < 256; first++)
        {
            for (int i = 0; i < Count; i++)
            {
                row[i * 3] = (byte)first;
                row[(i * 3) + 1] = (byte)(i >> 8);
                row[(i * 3) + 2] = (byte)i;
            }

            RasterGray.Read(row, PixelFormat.Rgb24, 0, gray);
            bool rgb = true;
            for (int i = 0; i < Count; i++)
            {
                rgb &= gray[i] == new RgbaColor((byte)first, (byte)(i >> 8), (byte)i).ToGray8();
            }

            RasterGray.Read(row, PixelFormat.Bgr24, 0, gray);
            bool bgr = true;
            for (int i = 0; i < Count; i++)
            {
                bgr &= gray[i] == new RgbaColor((byte)i, (byte)(i >> 8), (byte)first).ToGray8();
            }

            Assert.True(rgb && bgr, $"first channel {first}");
        }
    }

    [Fact]
    public void Every_16_Bit_Gray_Level_Is_Rounded_To_8_Bits()
    {
        var source = new RasterImage(1 << 16, 1, PixelFormat.Gray16);
        for (int x = 0; x < source.Width; x++)
        {
            source.Data[2 * x] = (byte)x;
            source.Data[(2 * x) + 1] = (byte)(x >> 8);
        }

        foreach (byte threshold in (byte[])[1, 77, 128, 255])
        {
            AssertBits(source.ConvertTo(PixelFormat.Mono1, threshold), (x, _) => (x + 128) / 257 >= threshold);
        }
    }

    [Fact]
    public void Levels_Are_Read_From_Any_Column()
    {
        foreach (PixelFormat format in Enum.GetValues<PixelFormat>())
        {
            RasterImage source = Noise(700, 1, format, 11);
            byte[] gray = GrayLevels(source);
            foreach (int start in (int[])[0, 1, 7, 8, 13, 300])
            {
                byte[] part = new byte[700 - start];
                RasterGray.Read(source.GetReadOnlyRowSpan(0), format, start, part);
                Assert.Equal(gray[start..], part);
            }
        }
    }

    [Fact]
    public void Many_Callers_And_The_Mutator_Get_The_Same_Result()
    {
        RasterImage source = Noise(640, 480, PixelFormat.Rgb24, 12);
        byte[] expected = source.Binarize(ThresholdMode.Sauvola, sensitivity: 0.2).Data.ToArray();
        byte[] expectedOtsu = source.Binarize().Data.ToArray();
        Parallel.For(0, 24, _ =>
        {
            Assert.Equal(expected, source.Binarize(ThresholdMode.Sauvola, sensitivity: 0.2).Data.ToArray());
            Assert.Equal(expectedOtsu, source.Binarize().Data.ToArray());
        });
        Assert.Equal(expected, source.Mutate(static m => m.Binarize(ThresholdMode.Sauvola, sensitivity: 0.2)).Data.ToArray());
    }

    private static RasterImage Noise(int width, int height, PixelFormat format, int seed)
    {
        // Random padding bits and a buffer longer than needed must not matter.
        byte[] data = new byte[format.CalculateBufferSize(width, height) + 5];
        new Random(seed).NextBytes(data);
        return new RasterImage(width, height, format, data);
    }

    private static RasterImage Columns(Func<int, int> level)
    {
        var image = new RasterImage(610, 450, PixelFormat.Gray8);
        for (int i = 0; i < image.Data.Length; i++)
        {
            image.Data[i] = (byte)level(i % 610);
        }

        return image;
    }

    /// <summary>White paper with black strokes, where many windows have a single gray level.</summary>
    private static RasterImage Strokes(int width, int height)
    {
        var image = new RasterImage(width, height, PixelFormat.Gray8);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                image.Data[(y * width) + x] = y % 40 < 20 && x % 37 < 6 ? (byte)0 : (byte)255;
            }
        }

        return image;
    }

    private static byte[] GrayLevels(RasterImage image)
    {
        byte[] gray = new byte[image.Width * image.Height];
        for (int y = 0; y < image.Height; y++)
        {
            ReadOnlySpan<byte> row = image.GetReadOnlyRowSpan(y);
            for (int x = 0; x < image.Width; x++)
            {
                gray[(y * image.Width) + x] = PixelAccess.Gray8(row, image.Format, x);
            }
        }

        return gray;
    }

    private static byte PlainOtsu(byte[] gray)
    {
        long[] histogram = new long[256];
        foreach (byte value in gray)
        {
            histogram[value]++;
        }

        return RasterImage.OtsuThreshold(histogram);
    }

    /// <summary>
    /// Compares with window sums from an integral image. The sums are integers, and the floating-point operations are those of
    /// the documented formulas in the library's order.
    /// </summary>
    private static void AssertAdaptive(RasterImage source, ThresholdMode mode, int windowSize, double k)
    {
        int width = source.Width;
        int height = source.Height;
        byte[] gray = GrayLevels(source);
        int stride = width + 1;
        long[] sums = new long[stride * (height + 1)];
        long[] squares = new long[sums.Length];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int at = ((y + 1) * stride) + x + 1;
                long value = gray[(y * width) + x];
                sums[at] = value + sums[at - 1] + sums[at - stride] - sums[at - stride - 1];
                squares[at] = (value * value) + squares[at - 1] + squares[at - stride] - squares[at - stride - 1];
            }
        }

        long radius = windowSize / 2;
        AssertBits(source.Binarize(mode, windowSize: windowSize, sensitivity: k), (x, y) =>
        {
            int left = (int)Math.Max(0, x - radius);
            int right = (int)Math.Min(width, x + radius + 1);
            int top = (int)Math.Max(0, y - radius) * stride;
            int bottom = (int)Math.Min(height, y + radius + 1) * stride;
            long count = (long)(right - left) * ((bottom - top) / stride);
            double mean = (double)(sums[bottom + right] - sums[bottom + left] - sums[top + right] + sums[top + left]) / count;
            double threshold;
            if (mode == ThresholdMode.Sauvola)
            {
                double meanSquare = (double)(squares[bottom + right] - squares[bottom + left] - squares[top + right] + squares[top + left]) / count;
                double variance = Math.Max(0.0, meanSquare - (mean * mean));
                threshold = mean * (1 + (k * ((Math.Sqrt(variance) / 128.0) - 1)));
            }
            else
            {
                threshold = mean * (1 - k);
            }

            int value = gray[(y * width) + x];
            return value > threshold || (value >= threshold && value >= 128);
        });
    }

    private static void AssertBits(RasterImage result, Func<int, int, bool> white)
    {
        Assert.Equal(PixelFormat.Mono1, result.Format);
        for (int y = 0; y < result.Height; y++)
        {
            byte[] expected = new byte[result.Stride];
            for (int x = 0; x < result.Width; x++)
            {
                expected[x >> 3] |= white(x, y) ? (byte)(0x80 >> (x & 7)) : (byte)0;
            }

            if (!result.GetReadOnlyRowSpan(y).SequenceEqual(expected))
            {
                Assert.Fail($"{result.Width}x{result.Height}: row {y} differs");
            }
        }
    }
}
