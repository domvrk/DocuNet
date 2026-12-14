using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

public sealed class RasterImageRotationTests
{
    public static TheoryData<PixelFormat, RotationAngle, int, int> AllFormatsAnglesAndSizes()
    {
        var data = new TheoryData<PixelFormat, RotationAngle, int, int>();
        (int Width, int Height)[] sizes = [(1, 1), (1, 5), (5, 1), (3, 2), (7, 3), (8, 2), (9, 4), (13, 5), (17, 3), (16, 16), (31, 9)];
        foreach (PixelFormat format in Enum.GetValues<PixelFormat>())
        {
            foreach (RotationAngle angle in Enum.GetValues<RotationAngle>())
            {
                foreach ((int width, int height) in sizes)
                {
                    data.Add(format, angle, width, height);
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(AllFormatsAnglesAndSizes))]
    public void Rotate_Matches_The_Clockwise_Coordinate_Mapping(PixelFormat format, RotationAngle angle, int width, int height)
    {
        RasterImage source = CreateRandom(width, height, format, seed: (width * 31) + height);

        RasterImage rotated = source.Rotate(angle);

        bool swap = angle is RotationAngle.Clockwise90 or RotationAngle.Clockwise270;
        Assert.Equal(format, rotated.Format);
        Assert.Equal(swap ? height : width, rotated.Width);
        Assert.Equal(swap ? width : height, rotated.Height);
        Assert.Equal(format.CalculateStride(rotated.Width), rotated.Stride);
        Assert.Equal(format.CalculateBufferSize(rotated.Width, rotated.Height), rotated.ReadOnlyData.Length);

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                (int tx, int ty) = angle switch
                {
                    RotationAngle.None => (x, y),
                    RotationAngle.Clockwise90 => (height - 1 - y, x),
                    RotationAngle.Clockwise180 => (width - 1 - x, height - 1 - y),
                    _ => (y, width - 1 - x),
                };

                Assert.Equal(RawPixel(source, x, y), RawPixel(rotated, tx, ty));
            }
        }

        AssertMono1PaddingIsZero(rotated);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(13)]
    [InlineData(17)]
    public void Mono1_Rotation_Keeps_Padding_Bits_Zero_For_Widths_Not_Divisible_By_Eight(int width)
    {
        // All-white images: every real pixel bit is 1, so any stray padding bit would show up.
        foreach (int height in new[] { 1, 3, 7, 8, 9, 13, 17 })
        {
            var source = new RasterImage(width, height, PixelFormat.Mono1);
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    source.SetPixel(x, y, RgbaColor.White);
                }
            }

            foreach (RotationAngle angle in Enum.GetValues<RotationAngle>())
            {
                RasterImage rotated = source.Rotate(angle);
                AssertMono1PaddingIsZero(rotated);
                for (int y = 0; y < rotated.Height; y++)
                {
                    for (int x = 0; x < rotated.Width; x++)
                    {
                        Assert.Equal(RgbaColor.White, rotated.GetPixel(x, y));
                    }
                }
            }
        }
    }

    [Fact]
    public void Mono1_Rotation_Ignores_Garbage_In_Source_Padding_Bits()
    {
        // 5x2, rows 0b10100_111 and 0b01011_111: the trailing three bits of each byte are padding.
        var source = new RasterImage(5, 2, PixelFormat.Mono1, [0b1010_0111, 0b0101_1111]);

        foreach (RotationAngle angle in Enum.GetValues<RotationAngle>())
        {
            RasterImage rotated = source.Rotate(angle);
            AssertMono1PaddingIsZero(rotated);
        }

        RasterImage half = source.Rotate(RotationAngle.Clockwise180);
        Assert.Equal(0b1101_0000, half.ReadOnlyData[0]);
        Assert.Equal(0b0010_1000, half.ReadOnlyData[1]);
        Assert.Equal(new byte[] { 0b1010_0000, 0b0101_1000 }, source.Rotate(RotationAngle.None).ReadOnlyData.ToArray());
    }

    [Fact]
    public void Rotate_Known_3x2_Rgb24_Layout()
    {
        // A B C        90°: D A     180°: F E D     270°: C F
        // D E F             E B           C B A           B E
        //                   F C                           A D
        var source = new RasterImage(3, 2, PixelFormat.Rgb24);
        byte value = 0;
        for (int y = 0; y < 2; y++)
        {
            for (int x = 0; x < 3; x++)
            {
                value += 10;
                source.SetPixel(x, y, new RgbaColor(value, (byte)(value + 1), (byte)(value + 2), 255));
            }
        }

        byte A = 10, B = 20, C = 30, D = 40, E = 50, F = 60;
        AssertRedChannel(source.Rotate(RotationAngle.Clockwise90), [[D, A], [E, B], [F, C]]);
        AssertRedChannel(source.Rotate(RotationAngle.Clockwise180), [[F, E, D], [C, B, A]]);
        AssertRedChannel(source.Rotate(RotationAngle.Clockwise270), [[C, F], [B, E], [A, D]]);
        AssertRedChannel(source.Rotate(RotationAngle.None), [[A, B, C], [D, E, F]]);
        Assert.Equal(new RgbaColor(D, (byte)(D + 1), (byte)(D + 2), 255), source.Rotate(RotationAngle.Clockwise90).GetPixel(0, 0));
    }

    [Fact]
    public void Rotate_Preserves_Rgba32_Alpha()
    {
        var source = new RasterImage(2, 1, PixelFormat.Rgba32);
        source.SetPixel(0, 0, new RgbaColor(1, 2, 3, 4));
        source.SetPixel(1, 0, new RgbaColor(5, 6, 7, 8));

        RasterImage rotated = source.Rotate(RotationAngle.Clockwise90);

        Assert.Equal(new RgbaColor(1, 2, 3, 4), rotated.GetPixel(0, 0));
        Assert.Equal(new RgbaColor(5, 6, 7, 8), rotated.GetPixel(0, 1));
    }

    [Theory]
    [InlineData(RotationAngle.None, 300.0, 150.0)]
    [InlineData(RotationAngle.Clockwise90, 150.0, 300.0)]
    [InlineData(RotationAngle.Clockwise180, 300.0, 150.0)]
    [InlineData(RotationAngle.Clockwise270, 150.0, 300.0)]
    public void Rotate_Swaps_Dpi_And_Physical_Size_For_Quarter_Turns(RotationAngle angle, double expectedDpiX, double expectedDpiY)
    {
        var source = new RasterImage(600, 300, PixelFormat.Gray8, dpiX: 300.0, dpiY: 150.0);

        RasterImage rotated = source.Rotate(angle);

        Assert.Equal(expectedDpiX, rotated.DpiX);
        Assert.Equal(expectedDpiY, rotated.DpiY);
        bool swap = angle is RotationAngle.Clockwise90 or RotationAngle.Clockwise270;
        Assert.Equal(swap ? source.HeightPoints : source.WidthPoints, rotated.WidthPoints, 9);
        Assert.Equal(swap ? source.WidthPoints : source.HeightPoints, rotated.HeightPoints, 9);
    }

    [Theory]
    [InlineData(RotationAngle.None)]
    [InlineData(RotationAngle.Clockwise90)]
    [InlineData(RotationAngle.Clockwise180)]
    [InlineData(RotationAngle.Clockwise270)]
    public void Rotate_Preserves_The_Icc_Profile(RotationAngle angle)
    {
        byte[] profile = [1, 2, 3, 4, 5];
        RasterImage source = new RasterImage(3, 2, PixelFormat.Rgb24).WithIccProfile(profile);

        RasterImage rotated = source.Rotate(angle);

        Assert.True(rotated.HasIccProfile);
        Assert.Equal(profile, rotated.IccProfile.ToArray());
        Assert.False(new RasterImage(3, 2, PixelFormat.Gray8).Rotate(angle).HasIccProfile);
    }

    [Theory]
    [InlineData(PixelFormat.Rgba32, RotationAngle.None)]
    [InlineData(PixelFormat.Rgb24, RotationAngle.None)]
    [InlineData(PixelFormat.Gray8, RotationAngle.None)]
    [InlineData(PixelFormat.Mono1, RotationAngle.None)]
    [InlineData(PixelFormat.Gray8, RotationAngle.Clockwise90)]
    [InlineData(PixelFormat.Mono1, RotationAngle.Clockwise180)]
    [InlineData(PixelFormat.Rgba32, RotationAngle.Clockwise270)]
    public void Rotate_Returns_An_Independent_Buffer(PixelFormat format, RotationAngle angle)
    {
        RasterImage source = CreateRandom(4, 4, format, seed: 7);
        byte[] before = source.ReadOnlyData.ToArray();

        RasterImage rotated = source.Rotate(angle);
        Assert.NotSame(source, rotated);
        rotated.Data.Fill(0xFF);
        Assert.Equal(before, source.ReadOnlyData.ToArray());

        source.Data.Clear();
        Assert.All(rotated.ReadOnlyData.ToArray(), b => Assert.Equal(0xFF, b));
    }

    [Theory]
    [InlineData(PixelFormat.Rgba32)]
    [InlineData(PixelFormat.Rgb24)]
    [InlineData(PixelFormat.Gray8)]
    [InlineData(PixelFormat.Mono1)]
    public void Rotations_Compose_Algebraically(PixelFormat format)
    {
        RasterImage source = CreateRandom(13, 6, format, seed: 42, dpiX: 200, dpiY: 100);

        RasterImage fourQuarterTurns = source
            .Rotate(RotationAngle.Clockwise90).Rotate(RotationAngle.Clockwise90)
            .Rotate(RotationAngle.Clockwise90).Rotate(RotationAngle.Clockwise90);
        AssertSameImage(source, fourQuarterTurns);
        AssertSameImage(source, source.Rotate(RotationAngle.Clockwise180).Rotate(RotationAngle.Clockwise180));
        AssertSameImage(source, source.Rotate(RotationAngle.Clockwise90).Rotate(RotationAngle.Clockwise270));
        AssertSameImage(source, source.Rotate(RotationAngle.Clockwise270).Rotate(RotationAngle.Clockwise90));
        AssertSameImage(source.Rotate(RotationAngle.Clockwise270), source.Rotate(RotationAngle.Clockwise90).Rotate(RotationAngle.Clockwise180));
        AssertSameImage(source.Rotate(RotationAngle.Clockwise180), source.Rotate(RotationAngle.Clockwise90).Rotate(RotationAngle.Clockwise90));
        AssertSameImage(source, source.Rotate(RotationAngle.None));
    }

    [Theory]
    [InlineData(-90)]
    [InlineData(1)]
    [InlineData(45)]
    [InlineData(360)]
    [InlineData(450)]
    public void Rotate_Rejects_Undefined_Angles(int degrees)
    {
        var source = new RasterImage(2, 2, PixelFormat.Gray8);
        var exception = Assert.Throws<ArgumentOutOfRangeException>(() => source.Rotate((RotationAngle)degrees));
        Assert.Equal("angle", exception.ParamName);
    }

    [Fact]
    public void RotationAngle_Values_Are_Degrees()
    {
        Assert.Equal(0, (int)RotationAngle.None);
        Assert.Equal(90, (int)RotationAngle.Clockwise90);
        Assert.Equal(180, (int)RotationAngle.Clockwise180);
        Assert.Equal(270, (int)RotationAngle.Clockwise270);
    }

    [Theory]
    [InlineData(PixelFormat.Rgb24, RotationAngle.None)]
    [InlineData(PixelFormat.Rgb24, RotationAngle.Clockwise90)]
    [InlineData(PixelFormat.Mono1, RotationAngle.None)]
    [InlineData(PixelFormat.Mono1, RotationAngle.Clockwise90)]
    public void Rotate_Handles_Oversized_Caller_Buffer_And_Clears_Mono1_Padding(PixelFormat format, RotationAngle angle)
    {
        const int width = 5;
        const int height = 3;
        int logicalSize = format.CalculateBufferSize(width, height);
        byte[] oversized = new byte[logicalSize + 19];
        Array.Fill(oversized, (byte)0xFF); // includes dirty Mono1 padding bits and trailing slack bytes

        var source = new RasterImage(width, height, format, oversized);
        RasterImage rotated = source.Rotate(angle);

        int expectedSize = format.CalculateBufferSize(rotated.Width, rotated.Height);
        Assert.Equal(expectedSize, rotated.ReadOnlyData.Length);
        AssertMono1PaddingIsZero(rotated);

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                (int tx, int ty) = angle == RotationAngle.Clockwise90
                    ? (height - 1 - y, x)
                    : (x, y);
                Assert.Equal(RawPixel(source, x, y), RawPixel(rotated, tx, ty));
            }
        }
    }

    internal static RasterImage CreateRandom(int width, int height, PixelFormat format, int seed, double dpiX = 72.0, double dpiY = 72.0)
    {
        var image = new RasterImage(width, height, format, dpiX, dpiY);
        new Random(seed).NextBytes(image.Data);
        if (format == PixelFormat.Mono1)
        {
            // Keep the source well-formed (zero padding) so byte-level comparisons are meaningful.
            int padBits = (image.Stride * 8) - width;
            for (int y = 0; y < height; y++)
            {
                image.GetRowSpan(y)[^1] &= (byte)(0xFF << padBits);
            }
        }

        return image;
    }

    internal static void AssertSameImage(RasterImage expected, RasterImage actual)
    {
        Assert.Equal(expected.Format, actual.Format);
        Assert.Equal(expected.Width, actual.Width);
        Assert.Equal(expected.Height, actual.Height);
        Assert.Equal(expected.DpiX, actual.DpiX);
        Assert.Equal(expected.DpiY, actual.DpiY);
        Assert.Equal(expected.ReadOnlyData.ToArray(), actual.ReadOnlyData.ToArray());
    }

    private static string RawPixel(RasterImage image, int x, int y)
    {
        ReadOnlySpan<byte> row = image.GetReadOnlyRowSpan(y);
        return image.Format switch
        {
            PixelFormat.Mono1 => ((row[x >> 3] >> (7 - (x & 7))) & 1).ToString(),
            _ => Convert.ToHexString(row.Slice(x * image.Format.GetBitsPerPixel() / 8, image.Format.GetBitsPerPixel() / 8)),
        };
    }

    private static void AssertMono1PaddingIsZero(RasterImage image)
    {
        if (image.Format != PixelFormat.Mono1)
        {
            return;
        }

        int padBits = (image.Stride * 8) - image.Width;
        byte padMask = (byte)((1 << padBits) - 1);
        for (int y = 0; y < image.Height; y++)
        {
            Assert.Equal(0, image.GetReadOnlyRowSpan(y)[^1] & padMask);
        }
    }

    private static void AssertRedChannel(RasterImage image, byte[][] expectedRows)
    {
        Assert.Equal(expectedRows.Length, image.Height);
        for (int y = 0; y < expectedRows.Length; y++)
        {
            Assert.Equal(expectedRows[y].Length, image.Width);
            for (int x = 0; x < expectedRows[y].Length; x++)
            {
                Assert.Equal(expectedRows[y][x], image.GetPixel(x, y).R);
            }
        }
    }
}
