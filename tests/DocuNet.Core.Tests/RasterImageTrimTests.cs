using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

/// <summary>Compares <see cref="RasterImage.Trim"/> with a plain reference written from its documented rule.</summary>
public sealed class RasterImageTrimTests
{
    /// <summary>Widths below, at and above the 48-byte blocks of every format, and whole and partial bytes of 1-bit rows.</summary>
    private static readonly int[] Widths = [1, 5, 6, 7, 8, 9, 11, 12, 13, 15, 16, 17, 23, 24, 25, 31, 32, 33, 47, 48, 49, 63, 64, 65, 95, 96, 97, 150];

    /// <summary>The pixels from which Trim skips blocks; smaller images take the plain path.</summary>
    private const int SkipPixels = 1 << 16;

    /// <summary>Every format, with small images and with images that are large enough to skip blocks.</summary>
    public static TheoryData<PixelFormat, bool> Formats => Data(_ => true);

    public static TheoryData<PixelFormat, bool> ColorFormats => Data(format => !format.IsGrayFamily());

    public static TheoryData<PixelFormat, bool> AlphaFormats => Data(format => format.HasAlpha());

    [Theory]
    [MemberData(nameof(Formats))]
    public void Random_Borders_Match_The_Reference(PixelFormat format, bool large)
    {
        var random = new Random(41);
        double[] fuzzes = [0, 1e-9, 0.4, 5, 5.0 / 255 * 100, 100];
        int next = 0;
        foreach (int width in Widths)
        {
            for (int i = 0; i < 2; i++)
            {
                double fuzz = fuzzes[next++ % fuzzes.Length];
                var background = new RgbaColor((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256), (byte)(random.Next(3) * 255 / 2));
                RasterImage image = NoisyBorder(width, Height(width, large), format, background, maxNoise: random.Next(12), random);
                for (int spots = random.Next(4); spots > 0; spots--)
                {
                    image.SetPixel(random.Next(width), random.Next(image.Height), new RgbaColor((byte)random.Next(256), (byte)random.Next(256), 0, 255));
                }

                AssertMatchesReference(image, fuzz, null);
                AssertMatchesReference(image, fuzz, background);
                AssertMatchesReference(image, fuzz, RgbaColor.Transparent);
            }
        }
    }

    [Theory]
    [InlineData(0, 16, 100, 16)]
    [InlineData(90, 16, 100, 100)]
    [InlineData(100, 16, 100, 100)]
    [InlineData(int.MaxValue - 1024, 1024, int.MaxValue, int.MaxValue)]
    [InlineData(int.MaxValue - 1025, 1024, int.MaxValue, int.MaxValue - 1)]
    [InlineData(int.MaxValue - 7, 16, int.MaxValue, int.MaxValue)] // the last partial byte of the widest 1-bit row
    [InlineData(int.MaxValue - 7, 1024, int.MaxValue - 3, int.MaxValue - 3)]
    [InlineData(int.MaxValue, 1024, int.MaxValue, int.MaxValue)]
    public void The_End_Of_A_Run_Does_Not_Overflow(int x, int run, int limit, int expected) =>
        Assert.Equal(expected, RasterImage.TrimRunEnd(x, run, limit));

    [Theory]
    [MemberData(nameof(Formats))]
    public void A_Single_Content_Pixel_Is_Found_In_Every_Column(PixelFormat format, bool large)
    {
        foreach (int width in Widths)
        {
            RasterImage image = Solid(width, Height(width, large), format, RgbaColor.White);
            for (int x = 0; x < width; x++)
            {
                image.SetPixel(x, 1, RgbaColor.Black);

                RasterImage trimmed = image.Trim(3, RgbaColor.White);

                Assert.Equal((1, 1), (trimmed.Width, trimmed.Height));
                Assert.Equal(RgbaColor.Black, trimmed.GetPixel(0, 0));
                image.SetPixel(x, 1, RgbaColor.White);
            }
        }
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Content_In_The_Corners_Keeps_The_Whole_Image(PixelFormat format, bool large)
    {
        int height = Height(100, large);
        foreach ((int top, int bottom) in new[] { (0, 99), (99, 0) })
        {
            RasterImage image = Solid(100, height, format, RgbaColor.White);
            image.SetPixel(top, 0, RgbaColor.Black);
            image.SetPixel(bottom, height - 1, RgbaColor.Black);

            RasterImageRotationTests.AssertSameImage(image, image.Trim(5, RgbaColor.White));
        }
    }

    [Theory]
    [MemberData(nameof(ColorFormats))]
    public void Pixels_That_Differ_In_One_Channel_Are_Measured_By_Their_Distance(PixelFormat format, bool large)
    {
        // A difference of 20 in one channel is further from the background than any single channel may be when all differ,
        // but its distance, 20 / (sqrt(channels) * 255), is what counts.
        var background = new RgbaColor(200, 200, 200, 255);
        double distance = 100 * 20 / (Math.Sqrt(format.GetChannelCount()) * 255);
        for (int channel = 0; channel < 3; channel++)
        {
            RasterImage image = Solid(120, Height(120, large), format, new RgbaColor(
                (byte)(channel == 0 ? 180 : 200), (byte)(channel == 1 ? 180 : 200), (byte)(channel == 2 ? 180 : 200), 255));
            image.SetPixel(50, 2, RgbaColor.Black);

            Assert.Equal((1, 1), Size(image.Trim(distance, background))); // the exact distance still matches
            Assert.Equal(Size(image), Size(image.Trim(distance * 0.9999, background)));
        }
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void The_Tolerance_Is_Exact_When_Every_Channel_Differs(PixelFormat format, bool large)
    {
        if (format == PixelFormat.Mono1)
        {
            return; // no pixel is near another
        }

        int max = format.Is16Bit() ? 65535 : 255;
        int unit = 65535 / max;
        foreach (int difference in new[] { 1, 2, 3, 7, 50, 100 })
        {
            ushort level = (ushort)(120 * 257);
            ushort noisy = (ushort)(level - (difference * unit));
            var image = new RasterImage(120, Height(120, large), format);
            for (int y = 0; y < image.Height; y++)
            {
                for (int x = 0; x < image.Width; x++)
                {
                    image.SetPixel64(x, y, new Rgba64Color(noisy, noisy, noisy, noisy));
                }
            }

            image.SetPixel(50, 2, RgbaColor.White);
            double distance = 100.0 * difference / max;

            Assert.Equal((1, 1), Size(image.Trim(distance, new RgbaColor(120, 120, 120, 120))));
            Assert.Equal(Size(image), Size(image.Trim(distance * (1 - 1e-9), new RgbaColor(120, 120, 120, 120))));
        }
    }

    [Theory]
    [MemberData(nameof(AlphaFormats))]
    public void Transparent_Pixels_Of_Any_Color_Match_A_Transparent_Background(PixelFormat format, bool large)
    {
        var random = new Random(5);
        var image = new RasterImage(130, Height(130, large), format);
        for (int y = 0; y < image.Height; y++)
        {
            for (int x = 0; x < image.Width; x++)
            {
                image.SetPixel(x, y, new RgbaColor((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256), 0));
            }
        }

        image.SetPixel(60, 3, new RgbaColor(9, 9, 9, 1)); // hardly visible, but not transparent
        image.SetPixel(70, 5, new RgbaColor(9, 9, 9, 255));

        Assert.Equal((11, 3), Size(image.Trim()));
        Assert.Equal((11, 3), Size(image.Trim(0, RgbaColor.Transparent)));
        AssertMatchesReference(image, 2, RgbaColor.Transparent);
        AssertMatchesReference(image, 2, new RgbaColor(9, 9, 9, 1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Mono1_Padding_Bits_Are_Not_Content(bool large)
    {
        for (int width = 1; width <= 40; width++)
        {
            foreach (byte background in new byte[] { 0x00, 0xFF })
            {
                var image = new RasterImage(width, Height(width, large), PixelFormat.Mono1);
                image.Data.Fill(background);
                for (int y = 0; y < image.Height; y++)
                {
                    int padBits = (image.Stride * 8) - width;
                    image.GetRowSpan(y)[^1] ^= (byte)((1 << padBits) - 1);
                }

                Assert.Equal(Size(image), Size(image.Trim()));

                image.SetPixel(width / 2, 2, background == 0 ? RgbaColor.White : RgbaColor.Black);
                Assert.Equal((1, 1), Size(image.Trim(0, background == 0 ? RgbaColor.Black : RgbaColor.White)));
            }
        }
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Bytes_After_The_Last_Row_Are_Ignored(PixelFormat format, bool large)
    {
        RasterImage source = Solid(53, Height(53, large), format, RgbaColor.White);
        byte[] buffer = [.. source.ReadOnlyData, .. new byte[70]];
        var image = new RasterImage(53, source.Height, format, buffer);
        image.SetPixel(20, 4, RgbaColor.Black);

        Assert.Equal((1, 1), Size(image.Trim()));
    }

    private static TheoryData<PixelFormat, bool> Data(Func<PixelFormat, bool> includes)
    {
        var data = new TheoryData<PixelFormat, bool>();
        foreach (PixelFormat format in Enum.GetValues<PixelFormat>().Where(includes))
        {
            data.Add(format, false);
            data.Add(format, true);
        }

        return data;
    }

    private static int Height(int width, bool large) => large ? (SkipPixels / width) + 1 : 7;

    private static (int Width, int Height) Size(RasterImage image) => (image.Width, image.Height);

    private static RasterImage Solid(int width, int height, PixelFormat format, RgbaColor color) =>
        NoisyBorder(width, height, format, color, maxNoise: 0, new Random(0));

    /// <summary>An image of one color whose channels are off by up to <paramref name="maxNoise"/> in about a fifth of the pixels.</summary>
    private static RasterImage NoisyBorder(int width, int height, PixelFormat format, RgbaColor color, int maxNoise, Random random)
    {
        var image = new RasterImage(width, height, format);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                bool noisy = random.Next(5) == 0;
                image.SetPixel(x, y, new RgbaColor(Channel(color.R), Channel(color.G), Channel(color.B), Channel(color.A)));

                byte Channel(byte value) => noisy ? (byte)Math.Clamp(value + random.Next(-maxNoise, maxNoise + 1), 0, 255) : value;
            }
        }

        return image;
    }

    private static void AssertMatchesReference(RasterImage image, double fuzz, RgbaColor? background)
    {
        var backgroundPixel = new RasterImage(1, 1, image.Format);
        if (background is { } color)
        {
            backgroundPixel.SetPixel(0, 0, color);
        }
        else
        {
            backgroundPixel.SetPixel64(0, 0, image.GetPixel64(0, 0));
        }

        int[] reference = Channels(backgroundPixel, 0, 0);
        int left = image.Width;
        int right = -1;
        int top = image.Height;
        int bottom = -1;
        for (int y = 0; y < image.Height; y++)
        {
            for (int x = 0; x < image.Width; x++)
            {
                if (!MatchesByTheDocumentedRule(Channels(image, x, y), reference, image.Format, fuzz))
                {
                    left = Math.Min(left, x);
                    right = Math.Max(right, x);
                    top = Math.Min(top, y);
                    bottom = Math.Max(bottom, y);
                }
            }
        }

        RasterImage expected = right < 0
            ? image.Crop(0, 0, image.Width, image.Height)
            : image.Crop(left, top, right - left + 1, bottom - top + 1);
        RasterImageRotationTests.AssertSameImage(expected, image.Trim(fuzz, background));
    }

    private static bool MatchesByTheDocumentedRule(int[] pixel, int[] background, PixelFormat format, double fuzz)
    {
        if (format.HasAlpha() && pixel[^1] == 0 && background[^1] == 0)
        {
            return true;
        }

        double max = format.Is16Bit() ? 65535 : 255;
        double sum = 0;
        for (int i = 0; i < pixel.Length; i++)
        {
            sum += Math.Pow(pixel[i] - background[i], 2);
        }

        return Math.Sqrt(sum / (pixel.Length * max * max)) <= fuzz / 100 * (1 + 1e-12);
    }

    /// <summary>The channels that the distance counts, on the format's own scale.</summary>
    private static int[] Channels(RasterImage image, int x, int y)
    {
        PixelFormat format = image.Format;
        if (format.Is16Bit())
        {
            Rgba64Color wide = image.GetPixel64(x, y);
            return Counted(format, wide.R, wide.G, wide.B, wide.A);
        }

        RgbaColor narrow = image.GetPixel(x, y);
        return Counted(format, narrow.R, narrow.G, narrow.B, narrow.A);

        static int[] Counted(PixelFormat format, int r, int g, int b, int a) => format.GetChannelCount() switch
        {
            1 => [r],
            2 => [r, a],
            3 => [r, g, b],
            _ => [r, g, b, a],
        };
    }
}
