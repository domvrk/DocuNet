using System.Buffers.Binary;
using System.Numerics;
using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

/// <summary>Compares <see cref="RasterImage.EdgeDetection"/> with a plain loop over the definition, byte for byte.</summary>
public sealed class RasterEdgeDetectorTests
{
    public static TheoryData<PixelFormat, EdgeDetectorMode> FormatsAndModes
    {
        get
        {
            var data = new TheoryData<PixelFormat, EdgeDetectorMode>();
            foreach (PixelFormat format in Enum.GetValues<PixelFormat>())
            {
                foreach (EdgeDetectorMode mode in Enum.GetValues<EdgeDetectorMode>())
                {
                    data.Add(format, mode);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(FormatsAndModes))]
    public void Every_Small_Size_Matches_The_Definition(PixelFormat format, EdgeDetectorMode mode)
    {
        // Too small for the vector loops.
        for (int width = 1; width <= 40; width++)
        {
            for (int height = 1; height <= 40; height++)
            {
                AssertMatchesDefinition(CreateNoise(width, height, format, seed: (width * 50) + height), mode);
            }
        }

        // Around the 64-pixel words of Mono1.
        for (int width = 41; width <= 130; width++)
        {
            AssertMatchesDefinition(CreateNoise(width, 3, format, seed: width), mode);
        }

        AssertMatchesDefinition(CreateNoise(1, 60, format, seed: 1), mode);
        AssertMatchesDefinition(CreateNoise(2, 60, format, seed: 2), mode);
    }

    [Theory]
    [MemberData(nameof(FormatsAndModes))]
    public void Parts_Cut_From_A_Larger_Image_Match_The_Definition(PixelFormat format, EdgeDetectorMode mode)
    {
        RasterImage image = CreateNoise(300, 200, format, seed: 9);
        AssertMatchesDefinition(image.Crop(3, 5, 131, 129), mode); // with vectors
        AssertMatchesDefinition(image.Crop(13, 7, 29, 11), mode);
        AssertMatchesDefinition(image.Crop(299, 199, 1, 1), mode);
    }

    [Theory]
    [MemberData(nameof(FormatsAndModes))]
    public void Every_Narrow_Width_Matches_The_Definition_With_Vectors(PixelFormat format, EdgeDetectorMode mode)
    {
        for (int width = 1; width <= 35; width++)
        {
            int height = (RasterEdgeDetector.MinVectorPixels / width) + 1;
            AssertMatchesDefinition(CreateNoise(width, height, format, seed: width), mode);
        }
    }

    [Theory]
    [MemberData(nameof(FormatsAndModes))]
    public void Wide_Rows_Match_The_Definition(PixelFormat format, EdgeDetectorMode mode)
    {
        foreach (int width in new[] { 127, 128, 129, 1023, 2049 })
        {
            AssertMatchesDefinition(CreateNoise(width, 3, format, seed: width), mode);
            AssertMatchesDefinition(CreateNoise(width, (RasterEdgeDetector.MinVectorPixels / width) + 1, format, seed: width), mode);
        }

        AssertMatchesDefinition(CreateNoise(1031, 300, format, seed: 7), mode);
    }

    [Theory]
    [InlineData(PixelFormat.Gray8)]
    [InlineData(PixelFormat.Rgb24)]
    public void Every_Pair_Of_Byte_Gradients_Rounds_As_The_Definition(PixelFormat format)
    {
        // In a 3 x 3 cell that is black except for its right and bottom neighbors, those are the two Prewitt gradients of
        // the center. Larger gradients than 255 saturate. Everything around the centers is compared too.
        var image = new RasterImage(256 * 3, 256 * 3, format);
        int channels = format.GetChannelCount();
        for (int gy = 0; gy < 256; gy++)
        {
            for (int gx = 0; gx < 256; gx++)
            {
                for (int c = 0; c < channels; c++)
                {
                    image.GetRowSpan((gy * 3) + 1)[(((gx * 3) + 2) * channels) + c] = (byte)gx;
                    image.GetRowSpan((gy * 3) + 2)[(((gx * 3) + 1) * channels) + c] = (byte)gy;
                }
            }
        }

        AssertMatchesDefinition(image, EdgeDetectorMode.Prewitt);
        RasterImage edges = image.EdgeDetection(EdgeDetectorMode.Prewitt);
        Assert.Equal(5, edges.GetPixel((3 * 3) + 1, (4 * 3) + 1).R);
        Assert.Equal(255, edges.GetPixel((255 * 3) + 1, (255 * 3) + 1).R);
    }

    [Theory]
    [InlineData(EdgeDetectorMode.Sobel)]
    [InlineData(EdgeDetectorMode.Prewitt)]
    [InlineData(EdgeDetectorMode.Scharr)]
    [InlineData(EdgeDetectorMode.Laplacian)]
    public void Every_Mono_Neighborhood_Matches_The_Definition(EdgeDetectorMode mode)
    {
        var image = new RasterImage(512 * 3, 3, PixelFormat.Mono1);
        for (int neighborhood = 0; neighborhood < 512; neighborhood++)
        {
            for (int bit = 0; bit < 9; bit++)
            {
                PixelAccess.SetMonoBit(image.GetRowSpan(bit / 3), (neighborhood * 3) + (bit % 3), ((neighborhood >> bit) & 1) != 0);
            }
        }

        AssertMatchesDefinition(image, mode);
    }

    [Theory]
    [InlineData(PixelFormat.GrayAlpha16, EdgeDetectorMode.Sobel)]
    [InlineData(PixelFormat.GrayAlpha16, EdgeDetectorMode.Laplacian)]
    [InlineData(PixelFormat.Rgba32, EdgeDetectorMode.Sobel)]
    [InlineData(PixelFormat.Rgba32, EdgeDetectorMode.Laplacian)]
    public void Every_Color_And_Alpha_Matches_The_Definition(PixelFormat format, EdgeDetectorMode mode)
    {
        var image = new RasterImage(256, 256, format);
        int channels = format.GetChannelCount();
        for (int color = 0; color < 256; color++)
        {
            Span<byte> row = image.GetRowSpan(color);
            for (int x = 0; x < 256; x++)
            {
                row.Slice(x * channels, channels).Fill((byte)color);
                row[(x * channels) + channels - 1] = (byte)(x * 77); // every alpha once, in jumps
            }
        }

        AssertMatchesDefinition(image, mode);
    }

    [Fact]
    public void Every_Word_Matches_The_Definition()
    {
        var gray = new RasterImage(256, 256, PixelFormat.Gray16);
        var alpha = new RasterImage(256, 256, PixelFormat.Rgba64);
        for (int i = 0; i < 65536; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(gray.Data[(i * 2)..], (ushort)(i * 40503)); // odd factor: every word once
            BinaryPrimitives.WriteUInt64LittleEndian(alpha.Data[(i * 8)..], ((ulong)i << 48) | ((ulong)(ushort)(i * 40503) << 16) | 0xFFFF);
        }

        foreach (EdgeDetectorMode mode in Enum.GetValues<EdgeDetectorMode>())
        {
            AssertMatchesDefinition(gray, mode);
            AssertMatchesDefinition(alpha, mode);
        }
    }

    [Fact]
    public void Magnitudes_Next_To_A_Half_Round_As_The_Scalar_Encoders()
    {
        var values = new List<float> { 0f, float.Epsilon, 255f, 256f, 1e6f };
        for (int k = 0; k < 255; k++)
        {
            values.AddRange([k, k + 0.5f, MathF.BitDecrement(k + 0.5f), MathF.BitIncrement(k + 0.5f), MathF.BitDecrement(k + 1f)]);
        }

        for (int k = 0; k < 65535; k++)
        {
            float half = (float)((k + 0.5) / 257.0);
            values.AddRange([half, MathF.BitDecrement(half), MathF.BitIncrement(half)]);
        }

        float[] magnitudes = [.. values];
        byte[] bytes = new byte[magnitudes.Length];
        byte[] words = new byte[magnitudes.Length * 2];
        RasterEdgeDetector.EncodeBytes(magnitudes, bytes, useVectors: Vector.IsHardwareAccelerated);
        RasterEdgeDetector.EncodeWords(magnitudes, words, useVectors: Vector.IsHardwareAccelerated);

        byte[] expectedWords = new byte[words.Length];
        for (int i = 0; i < magnitudes.Length; i++)
        {
            PixelAccess.WriteU16(expectedWords, i * 2, PixelAccess.ScaledToU16(magnitudes[i]));
        }

        Assert.Equal(magnitudes.Select(m => PixelAccess.ScaledToU8(m)), bytes);
        Assert.Equal(expectedWords, words);
    }

    [Fact]
    public void Concurrent_Callers_Get_The_Same_Bytes()
    {
        foreach (PixelFormat format in new[] { PixelFormat.Rgb24, PixelFormat.Rgba32, PixelFormat.Rgba64 })
        {
            RasterImage image = CreateNoise(700, 400, format, seed: 5);
            RasterImage expected = Reference(image, EdgeDetectorMode.Sobel);
            var results = new RasterImage[24];
            Parallel.For(0, results.Length, i => results[i] = image.EdgeDetection());
            Assert.All(results, result => Assert.True(expected.ReadOnlyData.SequenceEqual(result.ReadOnlyData)));
        }
    }

    [Theory]
    [MemberData(nameof(FormatsAndModes))]
    public void Mutator_Gives_The_Same_Image(PixelFormat format, EdgeDetectorMode mode)
    {
        RasterImage image = CreateNoise(75, 20, format, seed: 11);
        RasterImage expected = Reference(image, mode);
        RasterImageRotationTests.AssertSameImage(expected, image.Mutate(m => m.EdgeDetection(mode)));
    }

    private static void AssertMatchesDefinition(RasterImage image, EdgeDetectorMode mode)
    {
        RasterImage expected = Reference(image, mode);
        RasterImage actual = image.EdgeDetection(mode);
        int difference = expected.ReadOnlyData.CommonPrefixLength(actual.ReadOnlyData);
        Assert.True(
            difference == expected.ReadOnlyData.Length && actual.ReadOnlyData.Length == difference,
            $"{image.Format} {mode} {image.Width}x{image.Height} differs from byte {difference} of {expected.ReadOnlyData.Length}.");
    }

    /// <summary>Random bytes, padding bits included. Half of the bytes are 0, 1, 254 or 255, so that extreme alphas are common.</summary>
    private static RasterImage CreateNoise(int width, int height, PixelFormat format, int seed)
    {
        byte[] data = new byte[format.CalculateBufferSize(width, height)];
        var random = new Random(seed);
        random.NextBytes(data);
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (data[i] & 7) switch
            {
                0 or 1 => (byte)(data[i] & 1),
                2 or 3 => (byte)(252 + (data[i] & 3)),
                _ => (byte)random.Next(256),
            };
        }

        return new RasterImage(width, height, format, data);
    }

    /// <summary>
    /// The definition of the filter: one sample at a time, in single precision and in this order of operations, on the
    /// channels of <see cref="RasterFilters.DecodeRow"/>.
    /// </summary>
    private static RasterImage Reference(RasterImage source, EdgeDetectorMode mode)
    {
        (float side, float center) = mode switch
        {
            EdgeDetectorMode.Prewitt => (1f, 1f),
            EdgeDetectorMode.Scharr => (3f, 10f),
            _ => (1f, 2f),
        };

        int width = source.Width;
        var result = new RasterImage(width, source.Height, source.Format);
        int channels = source.Format.GetChannelCount();
        float[] above = new float[width * channels];
        float[] current = new float[width * channels];
        float[] below = new float[width * channels];
        double[] straight = new double[width * channels];
        double[] output = new double[width * channels];
        for (int y = 0; y < source.Height; y++)
        {
            RasterFilters.DecodeRow(source, Math.Max(y - 1, 0), above);
            RasterFilters.DecodeRow(source, y, current);
            RasterFilters.DecodeRow(source, Math.Min(y + 1, source.Height - 1), below);
            for (int m = 0; m < output.Length; m++)
            {
                int l = m < channels ? m : m - channels;
                int r = m + channels < output.Length ? m + channels : m;
                if (mode == EdgeDetectorMode.Laplacian)
                {
                    output[m] = Math.Abs(above[m] + below[m] + current[l] + current[r] - (4 * current[m]));
                    continue;
                }

                float gx = (side * (above[r] - above[l])) + (center * (current[r] - current[l])) + (side * (below[r] - below[l]));
                float gy = (side * (below[l] - above[l])) + (center * (below[m] - above[m])) + (side * (below[r] - above[r]));
                output[m] = MathF.Sqrt((gx * gx) + (gy * gy));
            }

            if (source.Format.HasAlpha())
            {
                RasterFilters.DecodeStraightRow(source, y, straight);
                for (int i = channels - 1; i < output.Length; i += channels)
                {
                    output[i] = straight[i];
                }
            }

            RasterFilters.EncodeStraightRow(output, source.Format, result.GetRowSpan(y), width);
        }

        return result;
    }
}
