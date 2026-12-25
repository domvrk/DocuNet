using DocuNet.Core.Imaging;
using Xunit;
using DiffusionKernel = DocuNet.Core.Imaging.RasterDither.DiffusionKernel;
using DiffusionTap = DocuNet.Core.Imaging.RasterDither.DiffusionTap;

namespace DocuNet.Core.Tests;

/// <summary>Compares every way of dithering with plain loops that handle one pixel after the other.</summary>
public sealed class RasterDitherVectorTests
{
    private static readonly byte[] Thresholds = [0, 1, 77, 128, 254, 255];

    public static TheoryData<DitherMode> DiffusionModes =>
        [DitherMode.FloydSteinberg, DitherMode.Atkinson, DitherMode.JarvisJudiceNinke, DitherMode.Stucki];

    /// <summary>What a test image shows.</summary>
    private enum Content
    {
        Noise,
        Gradient,
        Black,
        White,
        Flat,

        /// <summary>Single dark gray pixels on black, whose errors fade out over many rows.</summary>
        FaintDots,

        /// <summary>Single light gray pixels on white.</summary>
        LightDots,
    }

    [Theory]
    [MemberData(nameof(DiffusionModes))]
    public void Bands_Of_Any_Size_Match_The_Reference(DitherMode mode)
    {
        // Every number of rows in the last band, and every width around the steps, the bytes and the words of the vector loops.
        var random = new Random(1);
        int[] heights = [1, 2, 3, 7, 8, 9, 15, 16, 17, 26];
        for (int width = 1; width <= 75; width++)
        {
            foreach (int height in heights)
            {
                AssertVectorsMatch(Create(width, height, PixelFormat.Gray8, NextContent(random), random), NextThreshold(random), mode);
            }
        }
    }

    [Theory]
    [MemberData(nameof(DiffusionModes))]
    public void Every_Content_And_Threshold_Matches_The_Reference(DitherMode mode)
    {
        var random = new Random(2);
        foreach (Content content in Enum.GetValues<Content>())
        {
            foreach (byte threshold in Thresholds)
            {
                RasterImage image = Create(131, 200, PixelFormat.Gray8, content, random);
                AssertVectorsMatch(image, threshold, mode);
                AssertPublicMatches(image, threshold, mode);
            }
        }
    }

    /// <summary>
    /// In these flat images some pixels come so close to the threshold that the last bit of their error decides. Together they
    /// give another result when the errors are added in another order, before or after the gray level, or with a fused
    /// multiply-add.
    /// </summary>
    [Theory]
    [InlineData(DitherMode.FloydSteinberg, 123, 223)]
    [InlineData(DitherMode.FloydSteinberg, 207, 228)]
    [InlineData(DitherMode.Atkinson, 82, 234)]
    [InlineData(DitherMode.Atkinson, 131, 42)]
    [InlineData(DitherMode.JarvisJudiceNinke, 77, 1)]
    [InlineData(DitherMode.JarvisJudiceNinke, 220, 252)]
    [InlineData(DitherMode.JarvisJudiceNinke, 238, 189)]
    [InlineData(DitherMode.Stucki, 243, 130)]
    [InlineData(DitherMode.Stucki, 217, 7)]
    public void Rounding_Of_Every_Sum_Matches_The_Reference(DitherMode mode, byte level, byte threshold)
    {
        var image = new RasterImage(48, 48, PixelFormat.Gray8);
        image.Data.Fill(level);
        AssertVectorsMatch(image, threshold, mode);
        Assert.False(RasterDither.UseVectors(image.Width, image.Height));
        AssertPublicMatches(image, threshold, mode);
    }

    [Theory]
    [MemberData(nameof(DiffusionModes))]
    public void Small_Images_Match_The_Reference(DitherMode mode)
    {
        var random = new Random(3);
        for (int width = 1; width <= 40; width++)
        {
            for (int height = 1; height <= 6; height++)
            {
                RasterImage image = Create(width, height, PixelFormat.Gray8, NextContent(random), random);
                Assert.False(RasterDither.UseVectors(width, height));
                AssertPublicMatches(image, NextThreshold(random), mode);
            }
        }
    }

    [Theory]
    [MemberData(nameof(DiffusionModes))]
    public void All_Formats_Match_The_Reference_On_Both_Sides_Of_The_Size_Limit(DitherMode mode)
    {
        var random = new Random(4);
        const int Width = 517;
        int height = (RasterDither.MinVectorPixels + Width - 1) / Width;
        Assert.False(RasterDither.UseVectors(Width, height - 1));
        foreach (PixelFormat format in Enum.GetValues<PixelFormat>())
        {
            if (format != PixelFormat.Mono1)
            {
                AssertPublicMatches(Create(Width, height - 1, format, Content.Noise, random), 128, mode);
                AssertPublicMatches(Create(Width, height, format, Content.Noise, random), 128, mode);
            }
        }
    }

    [Theory]
    [MemberData(nameof(DiffusionModes))]
    public void Wide_And_Flat_Or_Narrow_And_Tall_Images_Match_The_Reference(DitherMode mode)
    {
        var random = new Random(5);
        foreach ((int width, int height) in new[] { (RasterDither.MinVectorPixels, 7), (RasterDither.MinVectorPixels, 9), (1, RasterDither.MinVectorPixels), (3, RasterDither.MinVectorPixels) })
        {
            AssertPublicMatches(Create(width, height, PixelFormat.Gray8, Content.Noise, random), 128, mode);
        }
    }

    [Fact]
    public void The_Widest_Images_Match_The_Reference()
    {
        var random = new Random(7);
        Assert.False(RasterDither.UseVectors(RasterDither.MaxVectorWidth + 1, 8));
        foreach (int width in new[] { RasterDither.MaxVectorWidth, RasterDither.MaxVectorWidth + 1 })
        {
            AssertPublicMatches(Create(width, 8, PixelFormat.Gray8, Content.Noise, random), 128, DitherMode.FloydSteinberg);
        }
    }

    [Theory]
    [InlineData(DitherMode.Bayer4x4, 2)]
    [InlineData(DitherMode.Bayer8x8, 3)]
    public void Ordered_Dithering_Compares_Every_Gray_Level_With_Every_Cell(DitherMode mode, int order)
    {
        // Each row holds all gray levels, and moves them by one column, so that each level meets each cell.
        const int Width = 261;
        var image = new RasterImage(Width, (RasterDither.MinVectorPixels / Width) + 1, PixelFormat.Gray8);
        for (int i = 0; i < image.Data.Length; i++)
        {
            image.Data[i] = (byte)((i % Width) + (i / Width / 8));
        }

        for (int threshold = 0; threshold <= 255; threshold++)
        {
            byte[] actual = image.ConvertTo(PixelFormat.Mono1, mode, (byte)threshold).ReadOnlyData.ToArray();
            Assert.True(ReferenceOrdered(image, (byte)threshold, RasterDither.BayerMatrix(order)).AsSpan().SequenceEqual(actual), $"threshold {threshold}");
        }
    }

    [Theory]
    [InlineData(DitherMode.Bayer4x4, 2)]
    [InlineData(DitherMode.Bayer8x8, 3)]
    public void Ordered_Dithering_Of_Any_Width_And_Format_Matches_The_Reference(DitherMode mode, int order)
    {
        var random = new Random(6);
        int[] matrix = RasterDither.BayerMatrix(order);
        PixelFormat[] formats = [PixelFormat.Gray8, PixelFormat.Rgb24, PixelFormat.Rgba32, PixelFormat.Gray16];
        for (int width = 1; width <= 70; width++)
        {
            foreach (int height in new[] { 5, (RasterDither.MinVectorPixels / width) + 1 })
            {
                byte threshold = NextThreshold(random);
                RasterImage image = Create(width, height, formats[width % formats.Length], Content.Noise, random);
                byte[] actual = image.ConvertTo(PixelFormat.Mono1, mode, threshold).ReadOnlyData.ToArray();
                Assert.True(ReferenceOrdered(image.ConvertTo(PixelFormat.Gray8), threshold, matrix).AsSpan().SequenceEqual(actual), $"{width}x{height}, threshold {threshold}");
            }
        }
    }

    [Fact]
    public void Scratch_Memory_Does_Not_Grow_With_The_Height()
    {
        foreach (int width in new[] { 5, 400 })
        {
            var image = new RasterImage(width, 4000, PixelFormat.Gray8);
            foreach (DitherMode mode in new[] { DitherMode.FloydSteinberg, DitherMode.Stucki, DitherMode.Bayer8x8 })
            {
                _ = image.ConvertTo(PixelFormat.Mono1, mode);
                long before = GC.GetAllocatedBytesForCurrentThread();
                RasterImage result = image.ConvertTo(PixelFormat.Mono1, mode);
                Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, result.ReadOnlyData.Length, result.ReadOnlyData.Length + (32 * width) + 8192);
            }
        }
    }

    private static void AssertVectorsMatch(RasterImage image, byte threshold, DitherMode mode)
    {
        DiffusionKernel kernel = DiffusionKernel.For(mode);
        Assert.True(
            ReferenceDiffusion(image, threshold, kernel).AsSpan().SequenceEqual(RasterDither.DiffuseInBands(image, threshold, kernel)),
            $"{image.Width}x{image.Height}, threshold {threshold}");
    }

    private static void AssertPublicMatches(RasterImage image, byte threshold, DitherMode mode)
    {
        byte[] expected = ReferenceDiffusion(image.ConvertTo(PixelFormat.Gray8), threshold, DiffusionKernel.For(mode));
        Assert.True(
            expected.AsSpan().SequenceEqual(image.ConvertTo(PixelFormat.Mono1, mode, threshold).ReadOnlyData),
            $"{image.Width}x{image.Height} {image.Format}, threshold {threshold}");
    }

    private static Content NextContent(Random random) => (Content)random.Next(Enum.GetValues<Content>().Length);

    private static byte NextThreshold(Random random) => random.Next(2) == 0 ? Thresholds[random.Next(Thresholds.Length)] : (byte)random.Next(256);

    private static RasterImage Create(int width, int height, PixelFormat format, Content content, Random random)
    {
        var image = new RasterImage(width, height, format);
        byte flat = (byte)random.Next(256);
        for (int i = 0; i < image.Data.Length; i++)
        {
            image.Data[i] = content switch
            {
                Content.Noise => (byte)random.Next(256),
                Content.Gradient => (byte)(i % width * 255 / width),
                Content.Black => 0,
                Content.White => 255,
                Content.Flat => flat,
                Content.FaintDots => random.Next(500) == 0 ? (byte)3 : (byte)0,
                _ => random.Next(500) == 0 ? (byte)252 : (byte)255,
            };
        }

        return image;
    }

    /// <summary>The definition of error diffusion: every pixel adds a part of its error to each neighbor of the kernel.</summary>
    private static byte[] ReferenceDiffusion(RasterImage gray, byte threshold, DiffusionKernel kernel)
    {
        int width = gray.Width;
        int stride = PixelFormat.Mono1.CalculateStride(width);
        byte[] result = new byte[stride * gray.Height];
        float[][] rows = [new float[width + 4], new float[width + 4], new float[width + 4]];
        for (int y = 0; y < gray.Height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                float value = gray.Data[(y * width) + x] + rows[0][x + 2];
                float output = value >= threshold ? 255f : 0f;
                if (output > 0f)
                {
                    result[(y * stride) + (x >> 3)] |= (byte)(0x80 >> (x & 7));
                }

                float error = value - output;
                foreach (DiffusionTap tap in kernel.Taps)
                {
                    rows[tap.Dy][x + 2 + tap.Dx] += error * tap.Weight;
                }
            }

            (rows[0], rows[1], rows[2]) = (rows[1], rows[2], rows[0]);
            Array.Clear(rows[2]);
        }

        return result;
    }

    /// <summary>The definition of ordered dithering, with the threshold of each cell as a <see langword="float"/>.</summary>
    private static byte[] ReferenceOrdered(RasterImage gray, byte threshold, int[] matrix)
    {
        int n = matrix.Length == 16 ? 4 : 8;
        int stride = PixelFormat.Mono1.CalculateStride(gray.Width);
        byte[] result = new byte[stride * gray.Height];
        for (int y = 0; y < gray.Height; y++)
        {
            for (int x = 0; x < gray.Width; x++)
            {
                double u = (matrix[((y % n) * n) + (x % n)] + 0.5) / matrix.Length;
                float cell = (float)(u < 0.5 ? 2 * u * threshold : threshold + (((2 * u) - 1) * (255 - threshold)));
                if (gray.Data[(y * gray.Width) + x] >= cell)
                {
                    result[(y * stride) + (x >> 3)] |= (byte)(0x80 >> (x & 7));
                }
            }
        }

        return result;
    }
}
