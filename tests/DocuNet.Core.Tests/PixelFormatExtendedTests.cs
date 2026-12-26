using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

/// <summary>
/// The six pixel formats appended after <see cref="PixelFormat.Mono1"/> (<c>Bgra32</c>, <c>Bgr24</c>, <c>GrayAlpha16</c>,
/// <c>Rgb48</c>, <c>Rgba64</c>, <c>Gray16</c>): layout, exact 8 ↔ 16-bit conversion, 16-bit precision through every kind
/// of operation, BGR channel order and gray + alpha handling.
/// </summary>
public sealed class PixelFormatExtendedTests
{
    private static readonly PixelFormat[] AllFormats = Enum.GetValues<PixelFormat>();

    public static TheoryData<PixelFormat> SixteenBitFormats => new() { PixelFormat.Rgb48, PixelFormat.Rgba64, PixelFormat.Gray16 };

    public static TheoryData<PixelFormat, PixelFormat> FormatPairs
    {
        get
        {
            var data = new TheoryData<PixelFormat, PixelFormat>();
            foreach (PixelFormat source in AllFormats)
            {
                foreach (PixelFormat target in AllFormats)
                {
                    data.Add(source, target);
                }
            }

            return data;
        }
    }

    // ---------------------------------------------------------------- Enum and layout

    [Fact]
    public void Existing_Values_Are_Stable_And_New_Formats_Are_Appended()
    {
        Assert.Equal(0, (int)PixelFormat.Rgba32);
        Assert.Equal(1, (int)PixelFormat.Rgb24);
        Assert.Equal(2, (int)PixelFormat.Gray8);
        Assert.Equal(3, (int)PixelFormat.Mono1);
        Assert.Equal(4, (int)PixelFormat.Bgra32);
        Assert.Equal(5, (int)PixelFormat.Bgr24);
        Assert.Equal(6, (int)PixelFormat.GrayAlpha16);
        Assert.Equal(7, (int)PixelFormat.Rgb48);
        Assert.Equal(8, (int)PixelFormat.Rgba64);
        Assert.Equal(9, (int)PixelFormat.Gray16);
        Assert.Equal(10, AllFormats.Length);
    }

    [Theory]
    [InlineData(PixelFormat.Rgba32, 32, 4, false, true, false)]
    [InlineData(PixelFormat.Rgb24, 24, 3, false, false, false)]
    [InlineData(PixelFormat.Gray8, 8, 1, false, false, true)]
    [InlineData(PixelFormat.Mono1, 1, 1, false, false, true)]
    [InlineData(PixelFormat.Bgra32, 32, 4, false, true, false)]
    [InlineData(PixelFormat.Bgr24, 24, 3, false, false, false)]
    [InlineData(PixelFormat.GrayAlpha16, 16, 2, false, true, true)]
    [InlineData(PixelFormat.Rgb48, 48, 3, true, false, false)]
    [InlineData(PixelFormat.Rgba64, 64, 4, true, true, false)]
    [InlineData(PixelFormat.Gray16, 16, 1, true, false, true)]
    public void Layout_Helpers_Describe_Every_Format(PixelFormat format, int bits, int channels, bool is16Bit, bool hasAlpha, bool gray)
    {
        Assert.Equal(bits, format.GetBitsPerPixel());
        Assert.Equal(bits / 8, format.GetBytesPerPixel());
        Assert.Equal(channels, format.GetChannelCount());
        Assert.Equal(is16Bit, format.Is16Bit());
        Assert.Equal(hasAlpha, format.HasAlpha());
        Assert.Equal(gray, format.IsGrayFamily());

        int expectedStride = format == PixelFormat.Mono1 ? 2 : 13 * bits / 8;
        Assert.Equal(expectedStride, format.CalculateStride(13));
        Assert.Equal(expectedStride * 7, format.CalculateBufferSize(13, 7));
        var image = new RasterImage(13, 7, format);
        Assert.Equal(expectedStride, image.Stride);
        Assert.Equal(expectedStride * 7, image.ReadOnlyData.Length);
    }

    [Fact]
    public void Layout_Helpers_Reject_Undefined_Formats_And_Overflow()
    {
        var undefined = (PixelFormat)99;
        Assert.Throws<ArgumentOutOfRangeException>(() => undefined.GetBitsPerPixel());
        Assert.Throws<ArgumentOutOfRangeException>(() => undefined.GetChannelCount());
        Assert.Throws<ArgumentOutOfRangeException>(() => undefined.CalculateStride(4));
        Assert.False(undefined.Is16Bit());
        Assert.False(undefined.HasAlpha());
        Assert.False(undefined.IsGrayFamily());
        Assert.Throws<OverflowException>(() => PixelFormat.Rgba64.CalculateStride(int.MaxValue / 4));
        Assert.Throws<OverflowException>(() => PixelFormat.Rgb48.CalculateBufferSize(100_000, 100_000));
    }

    // ---------------------------------------------------------------- Rgba64Color

    [Fact]
    public void Rgba64Color_Scales_8_Bit_Values_Exactly_And_Rounds_Back()
    {
        for (int v = 0; v < 256; v++)
        {
            var color = new RgbaColor((byte)v, (byte)(255 - v), (byte)(v / 2), (byte)(v ^ 0x5A));
            Rgba64Color wide = Rgba64Color.FromRgbaColor(color);
            Assert.Equal(new Rgba64Color((ushort)(v * 257), (ushort)((255 - v) * 257), (ushort)(v / 2 * 257), (ushort)((v ^ 0x5A) * 257)), wide);
            Assert.Equal(color, wide.ToRgbaColor());
        }

        for (int v = 0; v <= 65535; v++)
        {
            byte expected = (byte)Math.Round(v / 257.0, MidpointRounding.AwayFromZero);
            Assert.Equal(expected, new Rgba64Color((ushort)v, 0, 0).ToRgbaColor().R);
            Assert.Equal(v, new Rgba64Color((ushort)v, (ushort)v, (ushort)v).ToGray16()); // gray maps to itself
        }
    }

    [Fact]
    public void Rgba64Color_Named_Colors_And_Luma()
    {
        Assert.Equal(new Rgba64Color(0, 0, 0, 0), Rgba64Color.Transparent);
        Assert.Equal(new Rgba64Color(0, 0, 0, 65535), Rgba64Color.Black);
        Assert.Equal(new Rgba64Color(65535, 65535, 65535, 65535), Rgba64Color.White);
        Assert.Equal(65535, new Rgba64Color(1, 2, 3).A); // opaque by default
        Assert.Equal(RgbaColor.White, Rgba64Color.White.ToRgbaColor());

        // Same integer weights as RgbaColor.ToGray8, so gray narrows consistently.
        var red = new RgbaColor(255, 0, 0);
        ushort redGray16 = Rgba64Color.FromRgbaColor(red).ToGray16();
        Assert.Equal(red.ToGray8(), new Rgba64Color(redGray16, redGray16, redGray16).ToRgbaColor().R);
        Assert.Equal(((77 * 40000) + (150 * 20000) + (29 * 1000) + 128) >> 8, new Rgba64Color(40000, 20000, 1000).ToGray16());
    }

    // ---------------------------------------------------------------- Pixel access

    [Fact]
    public void Sixteen_Bit_Channels_Are_Stored_Little_Endian_And_Read_Exactly()
    {
        var rgb = new RasterImage(2, 1, PixelFormat.Rgb48);
        rgb.SetPixel64(1, 0, new Rgba64Color(0x1234, 0x5678, 0x9ABC, 0x0001));
        Assert.Equal(new byte[] { 0, 0, 0, 0, 0, 0, 0x34, 0x12, 0x78, 0x56, 0xBC, 0x9A }, rgb.ReadOnlyData.ToArray());
        Assert.Equal(new Rgba64Color(0x1234, 0x5678, 0x9ABC, 65535), rgb.GetPixel64(1, 0)); // alpha dropped: opaque

        var rgba = new RasterImage(1, 1, PixelFormat.Rgba64);
        rgba.SetPixel64(0, 0, new Rgba64Color(1, 258, 65534, 32769));
        Assert.Equal(new byte[] { 1, 0, 2, 1, 0xFE, 0xFF, 0x01, 0x80 }, rgba.ReadOnlyData.ToArray());
        Assert.Equal(new Rgba64Color(1, 258, 65534, 32769), rgba.GetPixel64(0, 0));
        Assert.Equal(new RgbaColor(0, 1, 255, 128), rgba.GetPixel(0, 0));

        var gray = new RasterImage(1, 1, PixelFormat.Gray16);
        gray.SetPixel64(0, 0, new Rgba64Color(0xABCD, 0xABCD, 0xABCD));
        Assert.Equal(new byte[] { 0xCD, 0xAB }, gray.ReadOnlyData.ToArray());
        Assert.Equal(new Rgba64Color(0xABCD, 0xABCD, 0xABCD), gray.GetPixel64(0, 0));

        // An 8-bit color is widened exactly.
        gray.SetPixel(0, 0, new RgbaColor(77, 77, 77));
        Assert.Equal(77 * 257, gray.GetPixel64(0, 0).R);
    }

    [Fact]
    public void Bgr_Formats_Store_Blue_First_And_GrayAlpha16_Stores_Gray_Then_Alpha()
    {
        var color = new RgbaColor(10, 20, 30, 40);

        var bgra = new RasterImage(1, 1, PixelFormat.Bgra32);
        bgra.SetPixel(0, 0, color);
        Assert.Equal(new byte[] { 30, 20, 10, 40 }, bgra.ReadOnlyData.ToArray());
        Assert.Equal(color, bgra.GetPixel(0, 0));

        var bgr = new RasterImage(1, 1, PixelFormat.Bgr24);
        bgr.SetPixel(0, 0, color);
        Assert.Equal(new byte[] { 30, 20, 10 }, bgr.ReadOnlyData.ToArray());
        Assert.Equal(color with { A = 255 }, bgr.GetPixel(0, 0));

        var ga = new RasterImage(1, 1, PixelFormat.GrayAlpha16);
        ga.SetPixel(0, 0, color);
        byte gray = color.ToGray8();
        Assert.Equal(new byte[] { gray, 40 }, ga.ReadOnlyData.ToArray());
        Assert.Equal(new RgbaColor(gray, gray, gray, 40), ga.GetPixel(0, 0));
        Assert.Equal(new Rgba64Color((ushort)(gray * 257), (ushort)(gray * 257), (ushort)(gray * 257), 40 * 257), ga.GetPixel64(0, 0));
    }

    [Theory]
    [MemberData(nameof(PixelFormatsData))]
    public void GetPixel_And_SetPixel_Round_Trip_In_Every_Format(PixelFormat format)
    {
        RgbaColor[] colors = [RgbaColor.Black, RgbaColor.White, new(200, 100, 50, 255), new(1, 2, 3, 77), new(90, 90, 90, 0)];
        var image = new RasterImage(colors.Length, 1, format);
        for (int x = 0; x < colors.Length; x++)
        {
            image.SetPixel(x, 0, colors[x]);
            if (format == PixelFormat.Gray16)
            {
                // The 8-bit color is widened first, so the gray level keeps the fraction 8-bit luma rounds away.
                ushort gray = Rgba64Color.FromRgbaColor(colors[x]).ToGray16();
                Assert.Equal(new Rgba64Color(gray, gray, gray), image.GetPixel64(x, 0));
                Assert.Equal(new Rgba64Color(gray, gray, gray).ToRgbaColor(), image.GetPixel(x, 0));
                continue;
            }

            Assert.Equal(Expected8(colors[x], format), image.GetPixel(x, 0));
            Assert.Equal(Rgba64Color.FromRgbaColor(Expected8(colors[x], format)), image.GetPixel64(x, 0));
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => image.GetPixel64(colors.Length, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => image.SetPixel64(0, 1, Rgba64Color.White));
    }

    public static TheoryData<PixelFormat> PixelFormatsData => new(AllFormats);

    // ---------------------------------------------------------------- ConvertTo

    [Theory]
    [MemberData(nameof(FormatPairs))]
    public void ConvertTo_Every_Pair_Matches_The_Reference_Model(PixelFormat source, PixelFormat target)
    {
        RasterImage image = RasterImageRotationTests.CreateRandom(11, 5, source, seed: ((int)source * 10) + (int)target);
        RasterImage converted = image.ConvertTo(target);

        Assert.Equal((11, 5, target), (converted.Width, converted.Height, converted.Format));
        for (int y = 0; y < 5; y++)
        {
            for (int x = 0; x < 11; x++)
            {
                Assert.Equal(ReferenceConvert(image, x, y, target), converted.GetPixel64(x, y));
            }
        }

        RasterImageLayoutTests.AssertMono1PaddingIsZero(converted);
    }

    [Theory]
    [MemberData(nameof(FormatPairs))]
    public void ConvertTo_Keeps_The_Icc_Profile_Only_Within_The_Color_Family(PixelFormat source, PixelFormat target)
    {
        RasterImage image = new RasterImage(3, 2, source).WithIccProfile([1, 2, 3, 4]);
        RasterImage converted = image.ConvertTo(target);
        Assert.Equal(source.IsGrayFamily() == target.IsGrayFamily(), converted.HasIccProfile);
    }

    [Fact]
    public void ConvertTo_Widens_Exactly_And_Narrows_With_Rounding()
    {
        var rgb = new RasterImage(256, 1, PixelFormat.Rgb24);
        for (int v = 0; v < 256; v++)
        {
            rgb.SetPixel(v, 0, new RgbaColor((byte)v, (byte)(255 - v), (byte)(v * 3)));
        }

        foreach (PixelFormat wide in new[] { PixelFormat.Rgb48, PixelFormat.Rgba64 })
        {
            RasterImage widened = rgb.ConvertTo(wide);
            for (int v = 0; v < 256; v++)
            {
                RgbaColor c = rgb.GetPixel(v, 0);
                Assert.Equal(new Rgba64Color((ushort)(c.R * 257), (ushort)(c.G * 257), (ushort)(c.B * 257)), widened.GetPixel64(v, 0));
            }

            RasterImageRotationTests.AssertSameImage(rgb, widened.ConvertTo(PixelFormat.Rgb24)); // 8 → 16 → 8 is lossless
            RasterImageRotationTests.AssertSameImage(rgb, widened.ConvertTo(PixelFormat.Bgr24).ConvertTo(PixelFormat.Rgb24));
        }

        // Spot values: 16 → 8 rounds to nearest (v + 128) / 257.
        var deep = new RasterImage(4, 1, PixelFormat.Gray16);
        ushort[] samples = [128, 129, 385, 65535];
        for (int x = 0; x < samples.Length; x++)
        {
            deep.SetPixel64(x, 0, new Rgba64Color(samples[x], samples[x], samples[x]));
        }

        Assert.Equal(new byte[] { 0, 1, 1, 255 }, deep.ConvertTo(PixelFormat.Gray8).ReadOnlyData.ToArray());
    }

    [Fact]
    public void ConvertTo_Between_16_Bit_Formats_Is_Exact()
    {
        RasterImage rgba = RasterImageRotationTests.CreateRandom(9, 4, PixelFormat.Rgba64, seed: 3);
        RasterImage rgb = rgba.ConvertTo(PixelFormat.Rgb48);
        RasterImage gray = rgb.ConvertTo(PixelFormat.Gray16);
        for (int y = 0; y < 4; y++)
        {
            for (int x = 0; x < 9; x++)
            {
                Rgba64Color c = rgba.GetPixel64(x, y);
                Assert.Equal(c with { A = 65535 }, rgb.GetPixel64(x, y));
                ushort g = c.ToGray16();
                Assert.Equal(new Rgba64Color(g, g, g), gray.GetPixel64(x, y));
            }
        }

        RasterImageRotationTests.AssertSameImage(rgb, rgb.ConvertTo(PixelFormat.Rgba64).ConvertTo(PixelFormat.Rgb48));
    }

    [Fact]
    public void ConvertTo_Mono1_From_16_Bit_Thresholds_The_Rounded_Gray_Level()
    {
        var gray = new RasterImage(3, 1, PixelFormat.Gray16);
        gray.SetPixel64(0, 0, new Rgba64Color(127 * 257, 127 * 257, 127 * 257));
        gray.SetPixel64(1, 0, new Rgba64Color(128 * 257, 128 * 257, 128 * 257));
        gray.SetPixel64(2, 0, new Rgba64Color(65535, 65535, 65535));
        RasterImage mono = gray.ConvertTo(PixelFormat.Mono1);
        Assert.Equal((RgbaColor.Black, RgbaColor.White, RgbaColor.White), (mono.GetPixel(0, 0), mono.GetPixel(1, 0), mono.GetPixel(2, 0)));
        Assert.Equal(RgbaColor.Black, gray.ConvertTo(PixelFormat.Mono1, monoThreshold: 200).GetPixel(1, 0));

        RasterImage dithered = gray.ConvertTo(PixelFormat.Mono1, DitherMode.FloydSteinberg);
        Assert.Equal(PixelFormat.Mono1, dithered.Format);
        Assert.Equal(RgbaColor.White, dithered.GetPixel(2, 0));
    }

    // ---------------------------------------------------------------- 16-bit precision

    [Theory]
    [MemberData(nameof(SixteenBitFormats))]
    public void Lossless_Transforms_Keep_Every_16_Bit_Value(PixelFormat format)
    {
        RasterImage image = RasterImageRotationTests.CreateRandom(7, 5, format, seed: 11);

        AssertMapped(image, image.Rotate(RotationAngle.Clockwise90), (x, y) => (4 - y, x));
        AssertMapped(image, image.Rotate(RotationAngle.Clockwise180), (x, y) => (6 - x, 4 - y));
        AssertMapped(image, image.Rotate(RotationAngle.Clockwise270), (x, y) => (y, 6 - x));
        AssertMapped(image, image.Rotate(90.0), (x, y) => (4 - y, x));
        AssertMapped(image, image.Flip(FlipMode.Horizontal), (x, y) => (6 - x, y));
        AssertMapped(image, image.Flip(FlipMode.Vertical), (x, y) => (x, 4 - y));
        AssertMapped(image, image.Pad(11, 9, AnchorPosition.BottomRight), (x, y) => (x + 4, y + 4));
        AssertMapped(image, image.PadBorders(1, 2, 3, 4), (x, y) => (x + 1, y + 2));
        AssertMapped(image, image.Resize(14, 10, ResizeFilter.NearestNeighbor), (x, y) => (2 * x, 2 * y));

        RasterImage crop = image.Crop(2, 1, 4, 3);
        for (int y = 0; y < 3; y++)
        {
            for (int x = 0; x < 4; x++)
            {
                Assert.Equal(image.GetPixel64(x + 2, y + 1), crop.GetPixel64(x, y));
            }
        }

        RasterImage padded = image.Pad(9, 5, AnchorPosition.Left);
        Rgba64Color background = format == PixelFormat.Rgba64 ? Rgba64Color.Transparent : Rgba64Color.White;
        Assert.Equal(background, padded.GetPixel64(8, 0));
        RasterImageRotationTests.AssertSameImage(image, padded.Trim(0, format == PixelFormat.Rgba64 ? RgbaColor.Transparent : RgbaColor.White));
    }

    [Theory]
    [MemberData(nameof(SixteenBitFormats))]
    public void Resampling_And_Filters_Keep_A_Constant_16_Bit_Value_Exactly(PixelFormat format)
    {
        var value = new Rgba64Color(12345, 23457, 34567, format == PixelFormat.Rgba64 ? (ushort)45679 : (ushort)65535);
        RasterImage image = Solid64(24, 18, format, value);
        Rgba64Color expected = Expected64(value, format);

        foreach (ResizeFilter filter in Enum.GetValues<ResizeFilter>())
        {
            AssertAll(expected, image.Resize(37, 11, filter));
            AssertAll(expected, image.Resize(new ResizeOptions { Width = 10, Height = 10, Mode = ResizeMode.Crop, Filter = filter }));
        }

        AssertAll(expected, image.GaussianBlur(2.5));
        AssertAll(expected, image.BoxBlur(3));
        AssertAll(expected, image.UnsharpMask(1.5, 2.0));
        AssertAll(expected, image.Pixelate(5));
        AssertAll(expected, image.Convolve([0, 0, 0, 0, 1, 0, 0, 0, 0], 3, 3));
        AssertAll(expected, image.Brightness(1.0));
        AssertAll(expected, image.Gamma(1.0));

        // Rotation and skew sample the inside exactly; the corners show the background.
        Assert.Equal(expected, image.Rotate(30, ResizeFilter.Bicubic).GetPixel64(16, 14));
        Assert.Equal(expected, image.Skew(10, 0, ResizeFilter.Lanczos3).GetPixel64(12, 9));
        Assert.Equal(expected, image.Transform(AffineTransform.CreateScale(1.5, 1.5), 30, 20, ResizeFilter.Bilinear).GetPixel64(15, 10));
    }

    [Theory]
    [MemberData(nameof(SixteenBitFormats))]
    public void Resizing_A_Ramp_Produces_Values_Between_The_8_Bit_Levels(PixelFormat format)
    {
        var image = new RasterImage(64, 2, format);
        for (int x = 0; x < 64; x++)
        {
            ushort v = (ushort)(x * 1000);
            image.SetPixel64(x, 0, new Rgba64Color(v, v, v));
            image.SetPixel64(x, 1, new Rgba64Color(v, v, v));
        }

        RasterImage resized = image.Resize(253, 2, ResizeFilter.Bilinear);
        int notMultipleOf257 = 0;
        ushort previous = 0;
        for (int x = 0; x < 253; x++)
        {
            ushort r = resized.GetPixel64(x, 0).R;
            Assert.True(r >= previous, "a bilinear upscale of a ramp is monotonic");
            previous = r;
            if (r % 257 != 0)
            {
                notMultipleOf257++;
            }
        }

        Assert.True(notMultipleOf257 > 200, "16-bit resampling must not quantize to 8-bit levels");
    }

    [Theory]
    [MemberData(nameof(SixteenBitFormats))]
    public void Blurring_Keeps_Differences_Below_One_8_Bit_Step(PixelFormat format)
    {
        // 1000 and 1001 are the same 8-bit level (4): an 8-bit pipeline would output 1028 everywhere.
        var image = new RasterImage(16, 8, format);
        for (int y = 0; y < 8; y++)
        {
            for (int x = 0; x < 16; x++)
            {
                ushort v = x < 8 ? (ushort)1000 : (ushort)1001;
                image.SetPixel64(x, y, new Rgba64Color(v, v, v));
            }
        }

        foreach (RasterImage blurred in new[] { image.GaussianBlur(2), image.BoxBlur(2), image.Resize(8, 4, ResizeFilter.Box) })
        {
            for (int x = 0; x < blurred.Width; x++)
            {
                Assert.InRange(blurred.GetPixel64(x, 0).R, (ushort)1000, (ushort)1001);
            }

            Assert.Equal(1000, blurred.GetPixel64(0, 0).R);
            Assert.Equal(1001, blurred.GetPixel64(blurred.Width - 1, 0).R);
        }
    }

    [Fact]
    public void DrawImage_And_Draw_Composite_At_16_Bit_Precision()
    {
        RasterImage backdrop = Solid64(6, 4, PixelFormat.Rgb48, new Rgba64Color(1000, 2000, 3000));
        RasterImage overlay = Solid64(2, 2, PixelFormat.Rgba64, new Rgba64Color(3000, 3000, 3000, 32768));

        RasterImage composed = backdrop.DrawImage(overlay, 1, 1);
        double t = 32768 / 65535.0;
        Rgba64Color mixed = composed.GetPixel64(1, 1);
        Assert.InRange(mixed.R, (ushort)Math.Floor(1000 + (2000 * t)), (ushort)Math.Ceiling(1000 + (2000 * t)));
        Assert.InRange(mixed.G, (ushort)Math.Floor(2000 + (1000 * t)), (ushort)Math.Ceiling(2000 + (1000 * t)));
        Assert.Equal(3000, mixed.B);
        Assert.Equal(new Rgba64Color(1000, 2000, 3000), composed.GetPixel64(0, 0)); // untouched pixels keep their value

        RasterImage gray = Solid64(8, 2, PixelFormat.Gray16, new Rgba64Color(1001, 1001, 1001));
        RasterImage drawn = gray.Draw(c => c.FillRectangle(0, 0, 2.5, 2, RgbaColor.Black));
        Assert.Equal(0, drawn.GetPixel64(0, 0).R);
        Assert.InRange(drawn.GetPixel64(2, 0).R, (ushort)500, (ushort)501); // half coverage of 1001 over black
        Assert.Equal(1001, drawn.GetPixel64(5, 1).R);

        RasterImage cleared = gray.Draw(c => c.Clear(new RgbaColor(10, 10, 10)));
        Assert.Equal(2570, cleared.GetPixel64(7, 1).R);
    }

    [Fact]
    public void Color_Adjustments_Work_At_16_Bit_Precision()
    {
        var image = new RasterImage(4, 1, PixelFormat.Rgb48);
        ushort[] values = [0, 1001, 40000, 65535];
        for (int x = 0; x < 4; x++)
        {
            image.SetPixel64(x, 0, new Rgba64Color(values[x], values[x], (ushort)(65535 - values[x])));
        }

        RasterImage inverted = image.Invert();
        RasterImage gamma = image.Gamma(2.2);
        RasterImage levels = image.Levels(10, 200);
        for (int x = 0; x < 4; x++)
        {
            Rgba64Color source = image.GetPixel64(x, 0);
            Assert.Equal(new Rgba64Color((ushort)(65535 - source.R), (ushort)(65535 - source.G), (ushort)(65535 - source.B)), inverted.GetPixel64(x, 0));
            Assert.Equal((ushort)((Math.Pow(source.R / 65535.0, 1 / 2.2) * 65535) + 0.5), gamma.GetPixel64(x, 0).R);
            double level = Math.Clamp(((source.R / 257.0) - 10) / 190.0, 0, 1);
            Assert.Equal((ushort)Math.Round(level * 255 * 257, MidpointRounding.AwayFromZero), levels.GetPixel64(x, 0).R);
        }

        // Two levels one 16-bit step apart are spread to black and white.
        var twoLevels = new RasterImage(2, 1, PixelFormat.Gray16);
        twoLevels.SetPixel64(0, 0, new Rgba64Color(1000, 1000, 1000));
        twoLevels.SetPixel64(1, 0, new Rgba64Color(1001, 1001, 1001));
        RasterImage equalized = twoLevels.HistogramEqualize();
        Assert.Equal((0, 65535), (equalized.GetPixel64(0, 0).R, equalized.GetPixel64(1, 0).R));

        // Opacity scales 16-bit alpha.
        RasterImage translucent = Solid64(2, 2, PixelFormat.Rgba64, new Rgba64Color(100, 200, 300, 65535)).Opacity(0.5);
        Assert.Equal(new Rgba64Color(100, 200, 300, 32768), translucent.GetPixel64(1, 1));
    }

    [Fact]
    public void Trim_Distinguishes_16_Bit_Values_Within_One_8_Bit_Step()
    {
        RasterImage image = Solid64(10, 8, PixelFormat.Gray16, new Rgba64Color(1000, 1000, 1000));
        image.SetPixel64(4, 3, new Rgba64Color(1001, 1001, 1001));
        image.SetPixel64(6, 5, new Rgba64Color(1001, 1001, 1001));

        RasterImage trimmed = image.Trim();
        Assert.Equal((3, 3), (trimmed.Width, trimmed.Height));
        Assert.Equal(1001, trimmed.GetPixel64(0, 0).R);

        // 1 / 65535 is within a 0.01 % fuzz, so nothing is trimmed away from a uniform-looking image.
        Assert.Equal((10, 8), (image.Trim(0.01).Width, image.Trim(0.01).Height));
    }

    [Fact]
    public void Binarize_And_Otsu_Work_On_16_Bit_Gray()
    {
        var image = new RasterImage(8, 2, PixelFormat.Gray16);
        for (int x = 0; x < 8; x++)
        {
            ushort v = x < 4 ? (ushort)5000 : (ushort)60000;
            image.SetPixel64(x, 0, new Rgba64Color(v, v, v));
            image.SetPixel64(x, 1, new Rgba64Color(v, v, v));
        }

        byte threshold = image.ComputeOtsuThreshold();
        Assert.InRange(threshold, (byte)20, (byte)234);
        foreach (ThresholdMode mode in Enum.GetValues<ThresholdMode>())
        {
            RasterImage mono = image.Binarize(mode, windowSize: 3);
            Assert.Equal(PixelFormat.Mono1, mono.Format);
            Assert.Equal(RgbaColor.White, mono.GetPixel(7, 0));
        }

        Assert.Equal(RgbaColor.Black, image.Binarize(ThresholdMode.Otsu).GetPixel(0, 0));
    }

    // ---------------------------------------------------------------- GrayAlpha16

    [Fact]
    public void GrayAlpha16_Keeps_Alpha_Through_Operations()
    {
        var image = new RasterImage(6, 4, PixelFormat.GrayAlpha16);
        for (int y = 0; y < 4; y++)
        {
            for (int x = 0; x < 6; x++)
            {
                image.SetPixel(x, y, new RgbaColor((byte)(x * 40), (byte)(x * 40), (byte)(x * 40), (byte)(50 + (y * 60))));
            }
        }

        AssertMapped(image, image.Rotate(RotationAngle.Clockwise90), (x, y) => (3 - y, x));
        AssertMapped(image, image.Flip(FlipMode.Horizontal), (x, y) => (5 - x, y));
        Assert.Equal(image.GetPixel(4, 2), image.Crop(3, 1, 2, 2).GetPixel(1, 1));
        Assert.Equal(RgbaColor.Transparent, image.Pad(8, 4, AnchorPosition.Left).GetPixel(7, 0));

        RasterImage rgba = image.ConvertTo(PixelFormat.Rgba32);
        for (int y = 0; y < 4; y++)
        {
            for (int x = 0; x < 6; x++)
            {
                Assert.Equal(image.GetPixel(x, y), rgba.GetPixel(x, y));
            }
        }

        RasterImageRotationTests.AssertSameImage(image, rgba.ConvertTo(PixelFormat.GrayAlpha16));
        Assert.Equal(25, image.Opacity(0.5).GetPixel(0, 0).A);

        // A constant gray + alpha image survives resampling and blurring exactly (premultiplied in between).
        RasterImage constant = Solid64(9, 9, PixelFormat.GrayAlpha16, Rgba64Color.FromRgbaColor(new RgbaColor(77, 77, 77, 130)));
        var expected = new RgbaColor(77, 77, 77, 130);
        Assert.Equal(expected, constant.Resize(4, 13, ResizeFilter.Lanczos3).GetPixel(2, 6));
        Assert.Equal(expected, constant.GaussianBlur(1.5).GetPixel(4, 4));
        Assert.Equal(expected, constant.BoxBlur(2).GetPixel(0, 8));
        Assert.Equal(expected, constant.Rotate(17).GetPixel(5, 5));
    }

    // ---------------------------------------------------------------- Operations agree across layouts

    public static TheoryData<string> OperationNames => new(Operations.Keys);

    private static readonly Dictionary<string, Func<RasterImage, RasterImage>> Operations = new()
    {
        ["Resize Lanczos"] = i => i.Resize(17, 9, ResizeFilter.Lanczos3),
        ["Resize Box"] = i => i.Resize(5, 4, ResizeFilter.Box),
        ["Resize Crop"] = i => i.Resize(new ResizeOptions { Width = 6, Height = 6, Mode = ResizeMode.Crop }),
        ["Rotate 30"] = i => i.Rotate(30, ResizeFilter.Bicubic, new RgbaColor(10, 200, 30, 120)),
        ["Skew"] = i => i.Skew(12, -7, ResizeFilter.Bilinear),
        ["Projective"] = i => i.Transform(ProjectiveTransform.FromQuad((0, 0), (12, 0), (12, 8), (0, 8), (1, 0), (11, 2), (12, 8), (0, 7)), 12, 8),
        ["Rotate 90"] = i => i.Rotate(RotationAngle.Clockwise90),
        ["Flip"] = i => i.Flip(FlipMode.Vertical),
        ["Pad"] = i => i.PadBorders(2, 1, 0, 3, new RgbaColor(5, 6, 7, 8)),
        ["Trim"] = i => i.PadBorders(2, new RgbaColor(9, 8, 7, 255)).Trim(5),
        ["GaussianBlur"] = i => i.GaussianBlur(1.3),
        ["BoxBlur"] = i => i.BoxBlur(2),
        ["UnsharpMask"] = i => i.UnsharpMask(1.0, 1.5, 3),
        ["EdgeDetection"] = i => i.EdgeDetection(EdgeDetectorMode.Scharr),
        ["Pixelate"] = i => i.Pixelate(3),
        ["Convolve"] = i => i.Convolve([1, 2, 1, 0, 0, 0, -1, -2, -1], 3, 3),
        ["Vignette"] = i => i.Vignette(new RgbaColor(200, 40, 10, 200)),
        ["Sepia"] = i => i.Sepia(),
        ["Hue"] = i => i.Hue(70),
        ["Gamma"] = i => i.Gamma(0.6),
        ["Levels"] = i => i.Levels(20, 230, 1.3),
        ["HistogramEqualize"] = i => i.HistogramEqualize(),
        ["DrawImage"] = i => i.DrawImage(RasterImageRotationTests.CreateRandom(5, 4, PixelFormat.Rgba32, seed: 1), 3, 2, 0.8, BlendMode.Multiply),
        ["Draw"] = i => i.Draw(c => c.FillEllipse(6, 4, 4, 3, new RgbaColor(250, 20, 90, 180)).DrawLine(0, 0, 12, 8, new RgbaColor(0, 0, 255), 1.5)),
        ["Binarize Sauvola"] = i => i.Binarize(ThresholdMode.Sauvola, windowSize: 5),
        ["Dither"] = i => i.ConvertTo(PixelFormat.Mono1, DitherMode.Atkinson),
    };

    [Theory]
    [MemberData(nameof(OperationNames))]
    public void Bgr_Layouts_Give_The_Same_Pixels_As_Rgb_Layouts(string operation)
    {
        Func<RasterImage, RasterImage> op = Operations[operation];
        foreach ((PixelFormat rgb, PixelFormat bgr) in new[] { (PixelFormat.Rgba32, PixelFormat.Bgra32), (PixelFormat.Rgb24, PixelFormat.Bgr24) })
        {
            RasterImage source = RasterImageRotationTests.CreateRandom(12, 8, rgb, seed: 42);
            RasterImage expected = op(source);
            RasterImage actual = op(source.ConvertTo(bgr));
            Assert.Equal(expected.Format == rgb ? bgr : expected.Format, actual.Format);
            AssertClose(expected, actual.Format == bgr ? actual.ConvertTo(rgb) : actual, tolerance: 1, operation);
        }
    }

    [Theory]
    [MemberData(nameof(OperationNames))]
    public void Sixteen_Bit_Layouts_Agree_With_8_Bit_Layouts(string operation)
    {
        Func<RasterImage, RasterImage> op = Operations[operation];
        foreach ((PixelFormat narrow, PixelFormat wide) in new[]
        {
            (PixelFormat.Rgba32, PixelFormat.Rgba64), (PixelFormat.Rgb24, PixelFormat.Rgb48), (PixelFormat.Gray8, PixelFormat.Gray16),
        })
        {
            if (operation == "HistogramEqualize" && narrow != PixelFormat.Gray8)
            {
                // The 16-bit histogram bins the unrounded luma of each color, so its cumulative counts legitimately differ
                // from the 8-bit histogram's by up to a bin (several output levels on a small random image).
                continue;
            }

            RasterImage source = RasterImageRotationTests.CreateRandom(12, 8, narrow, seed: 7);
            RasterImage expected = op(source);
            RasterImage actual = op(source.ConvertTo(wide));
            Assert.Equal(expected.Format == narrow ? wide : expected.Format, actual.Format);

            // Binarization thresholds the same gray levels; for the rest each channel agrees within one 8-bit step
            // (16-bit results round once, at the end, instead of at 8 bits).
            int tolerance = expected.Format == PixelFormat.Mono1 ? 0 : 1;
            AssertClose(expected, actual.Format == wide ? actual.ConvertTo(narrow) : actual, tolerance, operation);
        }
    }

    [Fact]
    public void Analysis_Methods_Accept_Every_Format()
    {
        double? referenceAngle = null;
        foreach (PixelFormat format in AllFormats)
        {
            RasterImage page = RasterImageLayoutTests.Solid(120, 80, PixelFormat.Rgb24, RgbaColor.White)
                .Draw(c => c.FillRectangle(20, 30, 80, 4, RgbaColor.Black).FillRectangle(20, 50, 80, 4, RgbaColor.Black))
                .Rotate(3, ResizeFilter.Bilinear, RgbaColor.White, expandCanvas: false)
                .ConvertTo(format);

            double angle = page.DetectSkewAngle();
            Assert.InRange(Math.Abs(angle), 2.0, 4.0);
            referenceAngle ??= angle;
            Assert.Equal(referenceAngle.Value, angle, 0.25);
            Assert.Equal(format, page.Deskew().Format);
            RasterImage cropped = page.EntropyCrop();
            Assert.Equal(format, cropped.Format);
            Assert.True(cropped.Width < 120 && cropped.Height < 80);
            Assert.Equal(format, page.AutoOrient().Format);
        }
    }

    // ---------------------------------------------------------------- Helpers

    /// <summary>The value <paramref name="color"/> reads back as after <see cref="RasterImage.SetPixel"/> in <paramref name="format"/>.</summary>
    private static RgbaColor Expected8(RgbaColor color, PixelFormat format)
    {
        byte alpha = format.HasAlpha() ? color.A : (byte)255;
        if (!format.IsGrayFamily())
        {
            return color with { A = alpha };
        }

        byte gray = color.ToGray8();
        if (format == PixelFormat.Mono1)
        {
            gray = gray >= 128 ? (byte)255 : (byte)0;
        }

        return new RgbaColor(gray, gray, gray, alpha);
    }

    /// <summary>The value <paramref name="color"/> reads back as after <see cref="RasterImage.SetPixel64"/> in <paramref name="format"/>.</summary>
    private static Rgba64Color Expected64(Rgba64Color color, PixelFormat format)
    {
        var probe = new RasterImage(1, 1, format);
        probe.SetPixel64(0, 0, color);
        return probe.GetPixel64(0, 0);
    }

    /// <summary>
    /// The specified conversion of pixel (x, y) to <paramref name="target"/>, read back as 16-bit: through 16-bit values when
    /// either side is 16-bit (luma <see cref="Rgba64Color.ToGray16"/>), through 8-bit values otherwise (luma
    /// <see cref="RgbaColor.ToGray8"/>); alpha kept when both sides have it, opaque otherwise.
    /// </summary>
    private static Rgba64Color ReferenceConvert(RasterImage source, int x, int y, PixelFormat target)
    {
        bool wide = source.Format.Is16Bit() || target.Is16Bit();
        Rgba64Color c = source.GetPixel64(x, y);
        ushort alpha = target.HasAlpha() ? c.A : (ushort)65535;
        ushort r = c.R;
        ushort g = c.G;
        ushort b = c.B;

        if (!wide)
        {
            RgbaColor narrow = c.ToRgbaColor();
            if (target.IsGrayFamily())
            {
                byte gray = narrow.ToGray8();
                if (target == PixelFormat.Mono1)
                {
                    gray = gray >= 128 ? (byte)255 : (byte)0;
                }

                return Rgba64Color.FromRgbaColor(new RgbaColor(gray, gray, gray, Rgba64Color.To8(alpha)));
            }

            return Rgba64Color.FromRgbaColor(narrow with { A = Rgba64Color.To8(alpha) });
        }

        if (target.IsGrayFamily())
        {
            ushort gray = c.ToGray16();
            if (!target.Is16Bit())
            {
                byte gray8 = Rgba64Color.To8(gray);
                if (target == PixelFormat.Mono1)
                {
                    gray8 = gray8 >= 128 ? (byte)255 : (byte)0;
                }

                return Rgba64Color.FromRgbaColor(new RgbaColor(gray8, gray8, gray8, Rgba64Color.To8(alpha)));
            }

            r = g = b = gray;
        }

        var result = new Rgba64Color(r, g, b, alpha);
        return target.Is16Bit() ? result : Rgba64Color.FromRgbaColor(result.ToRgbaColor());
    }

    private static RasterImage Solid64(int width, int height, PixelFormat format, Rgba64Color color)
    {
        var image = new RasterImage(width, height, format);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                image.SetPixel64(x, y, color);
            }
        }

        return image;
    }

    private static void AssertAll(Rgba64Color expected, RasterImage image)
    {
        for (int y = 0; y < image.Height; y++)
        {
            for (int x = 0; x < image.Width; x++)
            {
                Assert.Equal(expected, image.GetPixel64(x, y));
            }
        }
    }

    /// <summary>Asserts that source pixel (x, y) is at <paramref name="map"/>(x, y) in <paramref name="result"/>, at full precision.</summary>
    private static void AssertMapped(RasterImage source, RasterImage result, Func<int, int, (int X, int Y)> map)
    {
        Assert.Equal(source.Format, result.Format);
        for (int y = 0; y < source.Height; y++)
        {
            for (int x = 0; x < source.Width; x++)
            {
                (int mx, int my) = map(x, y);
                Assert.Equal(source.GetPixel64(x, y), result.GetPixel64(mx, my));
            }
        }
    }

    /// <summary>
    /// Asserts equal sizes and formats, and every channel within <paramref name="tolerance"/> (8-bit); the colors of two
    /// (nearly) transparent pixels are not compared, since un-premultiplying a tiny alpha magnifies rounding.
    /// </summary>
    private static void AssertClose(RasterImage expected, RasterImage actual, int tolerance, string operation)
    {
        Assert.Equal((expected.Width, expected.Height, expected.Format), (actual.Width, actual.Height, actual.Format));
        for (int y = 0; y < expected.Height; y++)
        {
            for (int x = 0; x < expected.Width; x++)
            {
                RgbaColor e = expected.GetPixel(x, y);
                RgbaColor a = actual.GetPixel(x, y);
                Assert.True(Math.Abs(e.A - a.A) <= tolerance, $"{operation}: alpha at ({x}, {y}) {e} vs {a}");
                if (e.A <= 2 && a.A <= 2)
                {
                    continue;
                }

                bool close = Math.Abs(e.R - a.R) <= tolerance && Math.Abs(e.G - a.G) <= tolerance && Math.Abs(e.B - a.B) <= tolerance;
                Assert.True(close, $"{operation}: pixel ({x}, {y}) expected {e}, got {a}");
            }
        }
    }
}
