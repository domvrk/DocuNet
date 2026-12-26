using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

/// <summary>Compares quarter turns, half turns, mirrors and transposes with a plain pixel-by-pixel reference.</summary>
public sealed class RasterTransposeTests
{
    /// <summary>
    /// Sizes on both sides of a block (8 pixels, and 10 for 3-byte vectors), of a band (512 columns) and of a tile row
    /// (256 to 2048 pixels, depending on the pixel size).
    /// </summary>
    private static readonly (int Width, int Height)[] Sizes =
    [
        (1, 1), (7, 9), (8, 8), (9, 10), (10, 9), (11, 17), (16, 16), (18, 18), (23, 41), (64, 32),
        (1, 2100), (2100, 1), (9, 2057), (2057, 9), (511, 11), (512, 10), (513, 12), (522, 18),
        (11, 255), (10, 257), (12, 337), (10, 681), (18, 690), (17, 1025), (1031, 13),
    ];

    public static TheoryData<PixelFormat> AllFormats() => [.. Enum.GetValues<PixelFormat>()];

    [Theory]
    [MemberData(nameof(AllFormats))]
    public void Every_Orientation_Matches_The_Reference_At_Block_Band_And_Tile_Edges(PixelFormat format)
    {
        foreach ((int width, int height) in Sizes)
        {
            AssertAllOrientations(CreateNoise(width, height, format));
        }
    }

    [Theory]
    [MemberData(nameof(AllFormats))]
    public void Every_Orientation_Matches_The_Reference_On_An_Image_Large_Enough_For_Threads(PixelFormat format) =>
        AssertAllOrientations(CreateNoise(2003, 1001, format));

    [Theory]
    [InlineData(100_003, 21)]
    [InlineData(21, 100_003)]
    public void Long_Thin_Images_Large_Enough_For_Threads_Match_The_Reference(int width, int height) =>
        AssertAllOrientations(CreateNoise(width, height, PixelFormat.Rgb24));

    [Fact]
    public void Concurrent_Turns_Of_One_Large_Image_Do_Not_Disturb_Each_Other()
    {
        RasterImage source = CreateNoise(2003, 1001, PixelFormat.Rgb24);
        byte[] expected = Reference(source, ExifOrientation.RightTop);
        var matches = new bool[12];

        Parallel.For(0, matches.Length, i =>
            matches[i] = source.Rotate(RotationAngle.Clockwise90).ReadOnlyData.SequenceEqual(expected));

        Assert.All(matches, Assert.True);
    }

    [Theory]
    [MemberData(nameof(AllFormats))]
    public void A_Quarter_Turn_Allocates_Little_More_Than_The_Result(PixelFormat format)
    {
        RasterImage source = CreateNoise(320, 200, format);
        source.Rotate(RotationAngle.Clockwise90);

        long before = GC.GetAllocatedBytesForCurrentThread();
        RasterImage rotated = source.Rotate(RotationAngle.Clockwise90);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.InRange(allocated, rotated.ReadOnlyData.Length, rotated.ReadOnlyData.Length + 1024);
    }

    private static void AssertAllOrientations(RasterImage source)
    {
        byte[] before = source.ReadOnlyData.ToArray();
        foreach (ExifOrientation orientation in Enum.GetValues<ExifOrientation>())
        {
            RasterImage upright = source.WithOrientation(orientation).AutoOrient();
            Assert.True(
                upright.ReadOnlyData.SequenceEqual(Reference(source, orientation)),
                $"{source.Width}x{source.Height} {source.Format} {orientation} differs from the reference.");
        }

        Assert.True(source.ReadOnlyData.SequenceEqual(before), "The source changed.");
    }

    /// <summary>Random bytes, including the padding bits of <see cref="PixelFormat.Mono1"/>, in a buffer longer than needed.</summary>
    private static RasterImage CreateNoise(int width, int height, PixelFormat format)
    {
        byte[] pixels = new byte[format.CalculateBufferSize(width, height) + 5];
        new Random((width * 7919) + height).NextBytes(pixels);
        return new RasterImage(width, height, format, pixels);
    }

    /// <summary>Looks up the source of every destination pixel, one bit or one byte at a time; padding bits stay zero.</summary>
    private static byte[] Reference(RasterImage source, ExifOrientation orientation)
    {
        (int width, int height, PixelFormat format) = (source.Width, source.Height, source.Format);
        bool swap = orientation >= ExifOrientation.LeftTop;
        int dstWidth = swap ? height : width;
        int dstHeight = swap ? width : height;
        int dstStride = format.CalculateStride(dstWidth);
        int bits = format.GetBitsPerPixel();
        ReadOnlySpan<byte> src = source.ReadOnlyData;
        byte[] dst = new byte[format.CalculateBufferSize(dstWidth, dstHeight)];
        for (int y = 0; y < dstHeight; y++)
        {
            for (int x = 0; x < dstWidth; x++)
            {
                (int sx, int sy) = orientation switch
                {
                    ExifOrientation.TopRight => (width - 1 - x, y),
                    ExifOrientation.BottomRight => (width - 1 - x, height - 1 - y),
                    ExifOrientation.BottomLeft => (x, height - 1 - y),
                    ExifOrientation.LeftTop => (y, x),
                    ExifOrientation.RightTop => (y, height - 1 - x),
                    ExifOrientation.RightBottom => (width - 1 - y, height - 1 - x),
                    ExifOrientation.LeftBottom => (width - 1 - y, x),
                    _ => (x, y),
                };

                if (bits == 1)
                {
                    int bit = (src[(sy * source.Stride) + (sx / 8)] >> (7 - (sx % 8))) & 1;
                    dst[(y * dstStride) + (x / 8)] |= (byte)(bit << (7 - (x % 8)));
                    continue;
                }

                int bytes = bits / 8;
                for (int i = 0; i < bytes; i++)
                {
                    dst[(y * dstStride) + (x * bytes) + i] = src[(sy * source.Stride) + (sx * bytes) + i];
                }
            }
        }

        return dst;
    }
}
