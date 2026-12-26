using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

/// <summary>Runs alone, because it measures the allocations of every thread of the process.</summary>
[CollectionDefinition(nameof(BinarizeAllocationTests), DisableParallelization = true)]
public sealed class BinarizeAllocationCollection;

/// <summary>The working memory of Otsu's threshold must not grow with the width of the image, nor with the number of row bands.</summary>
[Collection(nameof(BinarizeAllocationTests))]
public sealed class BinarizeAllocationTests
{
    public static TheoryData<PixelFormat> Formats => new(Enum.GetValues<PixelFormat>());

    [Theory]
    [MemberData(nameof(Formats))]
    public void Otsu_Of_A_Wide_Image_Allocates_Little_And_Counts_Every_Pixel(PixelFormat format)
    {
        // Enough rows and pixels for several bands, and a last chunk of 5 pixels.
        const int Width = (512 * 1024) + 5;
        const int Height = 16;
        byte[] data = new byte[format.CalculateBufferSize(Width, Height)];
        new Random(21).NextBytes(data);
        var source = new RasterImage(Width, Height, format, data);

        long[] expected = new long[256];
        for (int y = 0; y < Height; y++)
        {
            ReadOnlySpan<byte> row = source.GetReadOnlyRowSpan(y);
            for (int x = 0; x < Width; x++)
            {
                expected[PixelAccess.Gray8(row, format, x)]++;
            }
        }

        byte threshold = RasterImage.OtsuThreshold(expected);
        long allocated = long.MaxValue;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            long before = GC.GetTotalAllocatedBytes(precise: true);
            byte actual = source.ComputeOtsuThreshold();
            allocated = Math.Min(allocated, GC.GetTotalAllocatedBytes(precise: true) - before);
            Assert.Equal(threshold, actual);
        }

        Assert.Equal(expected, source.CountGrayLevels());

        // One row of gray levels would be 512 KB; the histogram and the scheduling of the bands take a few KB.
        Assert.InRange(allocated, 0, 64 * 1024);

        RasterImage result = source.Binarize();
        for (int y = 0; y < Height; y++)
        {
            ReadOnlySpan<byte> row = source.GetReadOnlyRowSpan(y);
            byte[] bits = new byte[result.Stride];
            for (int x = 0; x < Width; x++)
            {
                bits[x >> 3] |= PixelAccess.Gray8(row, format, x) >= threshold ? (byte)(0x80 >> (x & 7)) : (byte)0;
            }

            Assert.True(result.GetReadOnlyRowSpan(y).SequenceEqual(bits), $"row {y} differs");
        }
    }
}
