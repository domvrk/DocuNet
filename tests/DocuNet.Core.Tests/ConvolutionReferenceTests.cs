using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

/// <summary>
/// <see cref="RasterImage.Convolve"/>, <see cref="RasterImage.BoxBlur"/> and <see cref="RasterImage.Pixelate"/> against plain
/// reference loops.
/// </summary>
public sealed class ConvolutionReferenceTests
{
    public static TheoryData<PixelFormat> Formats => [.. Enum.GetValues<PixelFormat>()];

    /// <summary>Kernel shapes: a single tap, both axes, wider and taller than some of the images, and a two-dimensional one.</summary>
    private static readonly (int Width, int Height)[] KernelShapes = [(1, 1), (3, 1), (1, 3), (3, 3), (5, 7), (61, 1), (1, 61), (601, 1)];

    private static readonly (int Width, int Height)[] SmallSizes = [(1, 1), (1, 9), (9, 1), (2, 3), (7, 5), (33, 20)];

    [Theory]
    [MemberData(nameof(Formats))]
    public void Convolve_Matches_The_Reference_For_Small_Images(PixelFormat format)
    {
        foreach ((int width, int height) in SmallSizes)
        {
            RasterImage source = RasterImageRotationTests.CreateRandom(width, height, format, seed: width);
            foreach ((int kernelWidth, int kernelHeight) in KernelShapes)
            {
                foreach (double scale in new[] { 0.5, 1e307, 1e-310 })
                {
                    AssertMatchesReference(source, RandomKernel(kernelWidth, kernelHeight, scale), kernelWidth, kernelHeight);
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Convolve_Matches_The_Reference_For_Large_Images(PixelFormat format)
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(1031, 257, format, seed: 5);
        foreach ((int kernelWidth, int kernelHeight) in new[] { (3, 3), (5, 1), (1, 25) })
        {
            AssertMatchesReference(source, RandomKernel(kernelWidth, kernelHeight, 0.5), kernelWidth, kernelHeight);
        }
    }

    [Fact]
    public void Convolve_With_Only_Zero_Weights_Is_Black()
    {
        RasterImage result = RasterImageRotationTests.CreateRandom(40, 30, PixelFormat.Rgb24, seed: 1).Convolve([0.0, -0.0, 0.0], 3, 1);
        Assert.Equal(new byte[40 * 30 * 3], result.ReadOnlyData.ToArray());
    }

    [Fact]
    public void Convolve_Gives_The_Same_Image_To_Concurrent_Callers()
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(640, 480, PixelFormat.Rgba32, seed: 8);
        double[] kernel = RandomKernel(5, 5, 0.3);
        byte[] convolved = source.Convolve(kernel, 5, 5).ReadOnlyData.ToArray();
        byte[] blurred = source.BoxBlur(3).ReadOnlyData.ToArray();
        Parallel.For(0, 24, _ =>
        {
            Assert.Equal(convolved, source.Convolve(kernel, 5, 5).ReadOnlyData.ToArray());
            Assert.Equal(blurred, source.BoxBlur(3).ReadOnlyData.ToArray());
        });
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Every_Size_Up_To_40_By_40_Matches_The_Reference(PixelFormat format)
    {
        double[] square = RandomKernel(3, 3, 0.5);
        double[] line = RandomKernel(7, 1, 0.5);
        for (int width = 1; width <= 40; width++)
        {
            for (int height = 1; height <= 40; height++)
            {
                RasterImage source = RasterImageRotationTests.CreateRandom(width, height, format, seed: (width * 50) + height);
                AssertMatchesReference(source, square, 3, 3);
                AssertMatchesReference(source, line, 7, 1);
                int radius = 1 + ((width + height) % 4);
                AssertSame(ReferenceBoxBlur(source, radius), source.BoxBlur(radius), $"radius {radius}");
            }
        }
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Parts_Cut_From_A_Larger_Image_Match_The_Reference(PixelFormat format)
    {
        RasterImage image = RasterImageRotationTests.CreateRandom(90, 70, format, seed: 9);
        double[] kernel = RandomKernel(5, 5, 0.3);
        foreach (RasterImage part in new[] { image.Crop(3, 5, 67, 41), image.Crop(13, 7, 29, 11), image.Crop(89, 69, 1, 1) })
        {
            AssertMatchesReference(part, kernel, 5, 5);
            AssertSame(ReferenceBoxBlur(part, 2), part.BoxBlur(2), "radius 2");
        }
    }

    [Fact]
    public void Correlate_Hands_Over_Every_Row_In_Order()
    {
        var rows = new List<int>();
        RasterFilters.Correlate(new RasterImage(512, 600, PixelFormat.Gray8), [1, 2, 1], 1, 3, (y, row) =>
        {
            Assert.Equal(512, row.Length);
            rows.Add(y);
        });

        Assert.Equal(Enumerable.Range(0, 600), rows);
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Box_Blur_Matches_The_Reference(PixelFormat format)
    {
        foreach ((int width, int height) in SmallSizes)
        {
            RasterImage source = RasterImageRotationTests.CreateRandom(width, height, format, seed: height);
            foreach (int radius in new[] { 1, 4, 50 })
            {
                AssertSame(ReferenceBoxBlur(source, radius), source.BoxBlur(radius), $"radius {radius}");
            }
        }

        RasterImage large = RasterImageRotationTests.CreateRandom(1031, 257, format, seed: 6);
        foreach (int radius in new[] { 2, 20 })
        {
            AssertSame(ReferenceBoxBlur(large, radius), large.BoxBlur(radius), $"radius {radius}");
        }
    }

    [Theory]
    [InlineData(23_169)] // the largest window with fewer than 2^31 pixels, averaged in 64 bits
    [InlineData(23_170)]
    [InlineData(RasterImage.MaxBoxBlurRadius)]
    public void Box_Blur_Of_Rgba64_Is_Exact_On_Both_Sides_Of_The_64_Bit_Limit(int radius)
    {
        byte[] nearWhite = [0xFF, 0xFF, 0xFE, 0xFF, 0x01, 0x00, 0xFF, 0xFF];
        byte[] white = [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF];
        var source = new RasterImage(2, 1, PixelFormat.Rgba64, [.. nearWhite, .. white]);
        AssertSame(ReferenceBoxBlur(source, radius), source.BoxBlur(radius), $"radius {radius}");
    }

    [Fact]
    public void Pixelate_Of_Rgba64_Averages_Each_Block_Exactly()
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(9, 9, PixelFormat.Rgba64, seed: 4);
        RasterImage result = source.Pixelate(9);
        Rgba64Color expected = ReferenceBoxBlur(source, 4).GetPixel64(4, 4); // the window of the center pixel is the whole image
        Assert.Equal(expected, result.GetPixel64(0, 0));
        Assert.Equal(expected, result.GetPixel64(8, 8));
    }

    private static double[] RandomKernel(int width, int height, double scale)
    {
        var random = new Random((width * 1000) + height);
        double[] kernel = new double[width * height];
        for (int i = 0; i < kernel.Length; i++)
        {
            kernel[i] = random.Next(5) == 0 ? 0 : (random.NextDouble() - 0.4) * scale; // some zeros and negative weights
        }

        return kernel;
    }

    /// <summary>
    /// Clamps every tap and adds them one by one, in row-major order. The sums must match exactly, which they only do if
    /// they are added in the same order, without fused multiply-add.
    /// </summary>
    private static void AssertMatchesReference(RasterImage source, double[] kernel, int kernelWidth, int kernelHeight)
    {
        int channels = source.Format.GetChannelCount();
        float[][] rows = new float[source.Height][];
        for (int y = 0; y < source.Height; y++)
        {
            rows[y] = new float[source.Width * channels];
            RasterFilters.DecodeRow(source, y, rows[y]);
        }

        var expected = new RasterImage(source.Width, source.Height, source.Format);
        double[][] expectedSums = new double[source.Height][];
        for (int y = 0; y < source.Height; y++)
        {
            double[] sums = new double[source.Width * channels];
            expectedSums[y] = sums;
            for (int k = 0; k < kernel.Length; k++)
            {
                float[] row = rows[Math.Clamp(y + (k / kernelWidth) - (kernelHeight / 2), 0, source.Height - 1)];
                for (int i = 0; i < sums.Length; i++)
                {
                    int x = Math.Clamp((i / channels) + (k % kernelWidth) - (kernelWidth / 2), 0, source.Width - 1);
                    sums[i] += kernel[k] * row[(x * channels) + (i % channels)];
                }
            }

            RasterFilters.EncodeRow(sums, source.Format, expected.GetRowSpan(y), source.Width);
        }

        RasterFilters.Correlate(source, kernel, kernelWidth, kernelHeight, (y, row) =>
            Assert.True(row.SequenceEqual(expectedSums[y]), $"{source.Format} {source.Width}x{source.Height}, kernel {kernelWidth}x{kernelHeight}, row {y}"));
        AssertSame(expected, source.Convolve(kernel, kernelWidth, kernelHeight), $"kernel {kernelWidth}x{kernelHeight}");
    }

    /// <summary>Averages every window with 128-bit sums: colors weighted by alpha, all other channels by pixel count.</summary>
    private static RasterImage ReferenceBoxBlur(RasterImage source, int radius)
    {
        int width = source.Width;
        int height = source.Height;
        int channels = source.Format.GetChannelCount();
        int alphaChannel = source.Format.HasAlpha() ? channels - 1 : -1;
        var sums = new Int128[height, width, channels];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                for (int k = Math.Max(0, x - radius); k <= Math.Min(width - 1, x + radius); k++)
                {
                    long alpha = alphaChannel < 0 ? 1 : ReadChannel(source, k, y, alphaChannel, channels);
                    for (int c = 0; c < channels; c++)
                    {
                        long value = c == alphaChannel ? alpha : ReadChannel(source, k, y, c, channels) * alpha;
                        sums[y, x, c] += Occurrences(k, x, radius, width) * value;
                    }
                }
            }
        }

        var result = new RasterImage(width, height, source.Format);
        Int128 count = ((2L * radius) + 1) * ((2L * radius) + 1);
        var totals = new Int128[channels];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                Array.Clear(totals);
                for (int k = Math.Max(0, y - radius); k <= Math.Min(height - 1, y + radius); k++)
                {
                    for (int c = 0; c < channels; c++)
                    {
                        totals[c] += Occurrences(k, y, radius, height) * sums[k, x, c];
                    }
                }

                Int128 average = alphaChannel < 0 ? 1 : RoundedQuotient(totals[alphaChannel], count);
                for (int c = 0; c < channels && average != 0; c++)
                {
                    Int128 divisor = alphaChannel < 0 || c == alphaChannel ? count : totals[alphaChannel];
                    WriteChannel(result, x, y, c, channels, (int)RoundedQuotient(totals[c], divisor));
                }
            }
        }

        return result;
    }

    private static Int128 RoundedQuotient(Int128 sum, Int128 divisor) => (sum + (divisor / 2)) / divisor;

    /// <summary>How many positions of the window around <paramref name="center"/> clamp to <paramref name="index"/>.</summary>
    private static long Occurrences(int index, int center, int radius, int size) =>
        1 + (index == 0 ? Math.Max(0, radius - center) : 0) + (index == size - 1 ? Math.Max(0, center + radius - (size - 1)) : 0);

    private static int ReadChannel(RasterImage image, int x, int y, int channel, int channels)
    {
        ReadOnlySpan<byte> row = image.GetReadOnlyRowSpan(y);
        int i = (x * channels) + channel;
        if (image.Format == PixelFormat.Mono1)
        {
            return ((row[x / 8] >> (7 - (x % 8))) & 1) * 255;
        }

        return image.Format.Is16Bit() ? row[2 * i] | (row[(2 * i) + 1] << 8) : row[i];
    }

    private static void WriteChannel(RasterImage image, int x, int y, int channel, int channels, int value)
    {
        Span<byte> row = image.GetRowSpan(y);
        int i = (x * channels) + channel;
        if (image.Format == PixelFormat.Mono1)
        {
            row[x / 8] |= (byte)(value >= 128 ? 0x80 >> (x % 8) : 0);
        }
        else if (image.Format.Is16Bit())
        {
            row[2 * i] = (byte)value;
            row[(2 * i) + 1] = (byte)(value >> 8);
        }
        else
        {
            row[i] = (byte)value;
        }
    }

    private static void AssertSame(RasterImage expected, RasterImage actual, string operation) =>
        Assert.True(expected.ReadOnlyData.SequenceEqual(actual.ReadOnlyData), $"{expected.Format} {expected.Width}x{expected.Height}, {operation}");
}
