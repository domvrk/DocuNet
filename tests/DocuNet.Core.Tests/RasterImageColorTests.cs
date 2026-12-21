using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

public sealed class RasterImageColorTests
{
    public static TheoryData<PixelFormat> Formats => new() { PixelFormat.Rgba32, PixelFormat.Rgb24, PixelFormat.Gray8, PixelFormat.Mono1 };

    public static TheoryData<PixelFormat, int, int> FormatsAndEdgeSizes
    {
        get
        {
            var data = new TheoryData<PixelFormat, int, int>();
            foreach (PixelFormat format in Enum.GetValues<PixelFormat>())
            {
                foreach ((int w, int h) in FilterTestSupport.EdgeSizes)
                {
                    data.Add(format, w, h);
                }
            }

            return data;
        }
    }

    // ---------------------------------------------------------------- ColorMatrix algebra

    [Fact]
    public void Identity_Is_The_Neutral_Element_And_Default_Is_Zero()
    {
        ColorMatrix m = SampleMatrix();
        Assert.Equal(m, ColorMatrix.Identity * m);
        Assert.Equal(m, m * ColorMatrix.Identity);
        Assert.Equal(m, m.Then(ColorMatrix.Identity));
        Assert.NotEqual(ColorMatrix.Identity, default);
        Assert.Equal(0, default(ColorMatrix).M11);
        Assert.True(ColorMatrix.Identity.IsFinite);
    }

    [Fact]
    public void Then_Applies_The_First_Matrix_First()
    {
        // Brightness 0 then a +0.25 offset gives 0.25; the other order gives 0.
        ColorMatrix black = ColorMatrix.CreateBrightness(0);
        ColorMatrix offset = ColorMatrix.Identity with { M51 = 0.25, M52 = 0.25, M53 = 0.25 };
        var image = FilterTestSupport.Solid(2, 2, PixelFormat.Rgb24, new RgbaColor(200, 100, 50));

        Assert.Equal(new RgbaColor(64, 64, 64), image.ApplyColorMatrix(black.Then(offset)).GetPixel(0, 0));
        Assert.Equal(RgbaColor.Black, image.ApplyColorMatrix(offset.Then(black)).GetPixel(0, 0));
        Assert.Equal(black.Then(offset), black * offset);
    }

    [Fact]
    public void Composition_Is_Associative_And_Matches_Sequential_Application()
    {
        ColorMatrix a = ColorMatrix.CreateBrightness(0.8);
        ColorMatrix b = ColorMatrix.CreateHue(40);
        ColorMatrix c = ColorMatrix.CreateContrast(0.7);

        AssertMatrixNear((a * b) * c, a * (b * c), 1e-12);

        // Without intermediate clamping (each step stays inside [0, 1]), one pass equals the sequence up to rounding.
        ColorMatrix desaturate = ColorMatrix.CreateSaturation(0.6);
        RasterImage image = RasterImageRotationTests.CreateRandom(9, 7, PixelFormat.Rgba32, seed: 3);
        RasterImage combined = image.ApplyColorMatrix(a.Then(desaturate).Then(c));
        RasterImage sequential = image.ApplyColorMatrix(a).ApplyColorMatrix(desaturate).ApplyColorMatrix(c);
        FilterTestSupport.AssertNear(sequential, combined, 2);
    }

    [Fact]
    public void Factories_At_Their_Neutral_Values_Are_The_Identity()
    {
        Assert.Equal(ColorMatrix.Identity, ColorMatrix.CreateBrightness(1));
        Assert.Equal(ColorMatrix.Identity, ColorMatrix.CreateContrast(1));
        Assert.Equal(ColorMatrix.Identity, ColorMatrix.CreateSaturation(1));
        Assert.Equal(ColorMatrix.Identity, ColorMatrix.CreateHue(0));
        Assert.Equal(ColorMatrix.Identity, ColorMatrix.CreateHue(360));
        Assert.Equal(ColorMatrix.Identity, ColorMatrix.CreateHue(-720));
        Assert.Equal(ColorMatrix.Identity, ColorMatrix.CreateLightness(1));
        Assert.Equal(ColorMatrix.Identity, ColorMatrix.CreateSepia(0));
        Assert.Equal(ColorMatrix.Identity, ColorMatrix.CreateOpacity(1));
        Assert.Equal(ColorMatrix.Identity, ColorMatrix.CreateInvert() * ColorMatrix.CreateInvert());
    }

    [Fact]
    public void Hue_Rotations_Compose_And_Keep_Grays()
    {
        AssertMatrixNear(ColorMatrix.CreateHue(90), ColorMatrix.CreateHue(450), 1e-12);
        AssertMatrixNear(ColorMatrix.CreateHue(-90), ColorMatrix.CreateHue(270), 1e-12);

        ColorMatrix hue = ColorMatrix.CreateHue(73);
        foreach (double gray in new[] { 0.0, 0.3, 1.0 })
        {
            Assert.Equal(gray, (gray * (hue.M11 + hue.M21 + hue.M31)) + hue.M51, 3);
            Assert.Equal(gray, (gray * (hue.M12 + hue.M22 + hue.M32)) + hue.M52, 3);
            Assert.Equal(gray, (gray * (hue.M13 + hue.M23 + hue.M33)) + hue.M53, 3);
        }
    }

    [Fact]
    public void IsFinite_Detects_NaN_And_Infinity_Anywhere()
    {
        Assert.False((ColorMatrix.Identity with { M34 = double.NaN }).IsFinite);
        Assert.False((ColorMatrix.Identity with { M54 = double.PositiveInfinity }).IsFinite);
        Assert.False((ColorMatrix.Identity with { M11 = double.NegativeInfinity }).IsFinite);
    }

    [Fact]
    public void Factories_Reject_Out_Of_Range_Arguments()
    {
        foreach (double bad in new[] { -0.01, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => ColorMatrix.CreateBrightness(bad));
            Assert.Throws<ArgumentOutOfRangeException>(() => ColorMatrix.CreateContrast(bad));
            Assert.Throws<ArgumentOutOfRangeException>(() => ColorMatrix.CreateSaturation(bad));
            Assert.Throws<ArgumentOutOfRangeException>(() => ColorMatrix.CreateLightness(bad));
            Assert.Throws<ArgumentOutOfRangeException>(() => ColorMatrix.CreateSepia(bad));
            Assert.Throws<ArgumentOutOfRangeException>(() => ColorMatrix.CreateOpacity(bad));
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => ColorMatrix.CreateSepia(1.01));
        Assert.Throws<ArgumentOutOfRangeException>(() => ColorMatrix.CreateOpacity(1.01));
        Assert.Throws<ArgumentOutOfRangeException>(() => ColorMatrix.CreateHue(double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => ColorMatrix.CreateHue(double.PositiveInfinity));
        Assert.Equal("mode", Assert.Throws<ArgumentOutOfRangeException>(() => ColorMatrix.CreateGrayscale((GrayscaleMode)7)).ParamName);

        var image = new RasterImage(2, 2, PixelFormat.Rgb24);
        Assert.Equal("amount", Assert.Throws<ArgumentOutOfRangeException>(() => image.Brightness(-1)).ParamName);
        Assert.Equal("degrees", Assert.Throws<ArgumentOutOfRangeException>(() => image.Hue(double.NaN)).ParamName);
        Assert.Throws<ArgumentOutOfRangeException>(() => image.Grayscale((GrayscaleMode)2));
    }

    // ---------------------------------------------------------------- ApplyColorMatrix

    [Theory]
    [MemberData(nameof(Formats))]
    public void Identity_Matrix_Keeps_Pixels_And_Metadata(PixelFormat format)
    {
        RasterImage source = FilterTestSupport.Tagged(RasterImageRotationTests.CreateRandom(13, 5, format, seed: 1));
        RasterImage result = source.ApplyColorMatrix(ColorMatrix.Identity);

        RasterImageRotationTests.AssertSameImage(source, result);
        FilterTestSupport.AssertKeepsMetadata(source, result);
        Assert.NotSame(source, result);
    }

    [Fact]
    public void Non_Finite_Matrix_Is_Rejected()
    {
        var image = new RasterImage(1, 1, PixelFormat.Rgba32);
        Assert.Equal("matrix", Assert.Throws<ArgumentException>(() => image.ApplyColorMatrix(ColorMatrix.Identity with { M42 = double.NaN })).ParamName);
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Invert_Is_Exact_And_Its_Own_Inverse(PixelFormat format)
    {
        RasterImage source = FilterTestSupport.Tagged(RasterImageRotationTests.CreateRandom(11, 4, format, seed: 2));
        RasterImage inverted = source.Invert();

        RasterImageRotationTests.AssertSameImage(source, inverted.Invert());
        FilterTestSupport.AssertKeepsMetadata(source, inverted);
        RasterImageLayoutTests.AssertMono1PaddingIsZero(inverted);
        for (int y = 0; y < source.Height; y++)
        {
            for (int x = 0; x < source.Width; x++)
            {
                RgbaColor s = source.GetPixel(x, y);
                RgbaColor d = inverted.GetPixel(x, y);
                Assert.Equal(new RgbaColor((byte)(255 - s.R), (byte)(255 - s.G), (byte)(255 - s.B), s.A), d);
            }
        }
    }

    [Fact]
    public void Brightness_Contrast_And_Lightness_Hit_Their_Documented_Extremes()
    {
        var image = FilterTestSupport.Solid(3, 2, PixelFormat.Rgba32, new RgbaColor(200, 90, 30, 77));

        Assert.Equal(new RgbaColor(0, 0, 0, 77), image.Brightness(0).GetPixel(1, 1));
        Assert.Equal(new RgbaColor(100, 45, 15, 77), image.Brightness(0.5).GetPixel(1, 1));
        Assert.Equal(new RgbaColor(255, 180, 60, 77), image.Brightness(2).GetPixel(1, 1));
        Assert.Equal(new RgbaColor(128, 128, 128, 77), image.Contrast(0).GetPixel(0, 0));
        Assert.Equal(new RgbaColor(0, 0, 0, 77), image.Lightness(0).GetPixel(0, 0));
        Assert.Equal(new RgbaColor(255, 255, 255, 77), image.Lightness(2).GetPixel(0, 0));
        Assert.Equal(new RgbaColor(255, 255, 255, 77), image.Lightness(5).GetPixel(0, 0));
        Assert.Equal(new RgbaColor(222, 156, 120, 77), image.Lightness(1.4).GetPixel(0, 0)); // c × 0.6 + 0.4
        Assert.Equal(new RgbaColor(200, 90, 30, 0), image.Opacity(0).GetPixel(0, 0));
        Assert.Equal(new RgbaColor(200, 90, 30, 39), image.Opacity(0.5).GetPixel(0, 0));

        // Contrast stretches around mid-gray.
        var gray = FilterTestSupport.Solid(1, 1, PixelFormat.Gray8, new RgbaColor(64, 64, 64));
        Assert.Equal(0, gray.Contrast(3).GetPixel(0, 0).R); // (0.251 - 0.5) * 3 + 0.5 < 0
        Assert.Equal(48, gray.Contrast(1.25).GetPixel(0, 0).R); // (0.251 - 0.5) * 1.25 + 0.5 = 0.1887
    }

    [Theory]
    [InlineData(PixelFormat.Rgb24)]
    [InlineData(PixelFormat.Gray8)]
    [InlineData(PixelFormat.Mono1)]
    public void Opacity_Leaves_Formats_Without_Alpha_Unchanged(PixelFormat format)
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(9, 3, format, seed: 5);
        RasterImageRotationTests.AssertSameImage(source, source.Opacity(0));
    }

    [Fact]
    public void Saturation_Zero_Equals_Bt709_Grayscale_And_Grayscale_Is_Neutral()
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(17, 6, PixelFormat.Rgba32, seed: 7);

        RasterImageRotationTests.AssertSameImage(source.Grayscale(), source.Saturation(0));
        RasterImage gray601 = source.Grayscale(GrayscaleMode.Bt601);
        for (int y = 0; y < source.Height; y++)
        {
            for (int x = 0; x < source.Width; x++)
            {
                RgbaColor c = gray601.GetPixel(x, y);
                Assert.Equal(c.R, c.G);
                Assert.Equal(c.R, c.B);
                Assert.Equal(source.GetPixel(x, y).A, c.A);
                Assert.InRange(c.R - source.GetPixel(x, y).ToGray8(), -1, 1);

                RgbaColor c709 = source.Grayscale().GetPixel(x, y);
                RgbaColor s = source.GetPixel(x, y);
                Assert.InRange(c709.R - ((0.2126 * s.R) + (0.7152 * s.G) + (0.0722 * s.B)), -0.51, 0.51);
            }
        }

        // Oversaturation pushes channels apart.
        var muted = FilterTestSupport.Solid(1, 1, PixelFormat.Rgb24, new RgbaColor(150, 120, 110));
        RgbaColor vivid = muted.Saturation(2).GetPixel(0, 0);
        Assert.True(vivid.R - vivid.B > 40);
    }

    [Fact]
    public void Hue_Rotates_Primaries_And_Keeps_Grays()
    {
        var red = FilterTestSupport.Solid(1, 1, PixelFormat.Rgb24, new RgbaColor(255, 0, 0));
        RgbaColor turned = red.Hue(120).GetPixel(0, 0);
        Assert.True(turned.G > turned.R && turned.G > turned.B, $"{turned}");
        Assert.Equal(new RgbaColor(255, 0, 0), red.Hue(360).GetPixel(0, 0));

        var gray = FilterTestSupport.Solid(4, 4, PixelFormat.Rgb24, new RgbaColor(90, 90, 90));
        FilterTestSupport.AssertNear(gray, gray.Hue(200), 1);
    }

    [Fact]
    public void Sepia_Gives_Warm_Tones_And_Zero_Is_Unchanged()
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(8, 8, PixelFormat.Rgb24, seed: 9);
        RasterImageRotationTests.AssertSameImage(source, source.Sepia(0));

        var gray = FilterTestSupport.Solid(1, 1, PixelFormat.Rgb24, new RgbaColor(128, 128, 128));
        RgbaColor sepia = gray.Sepia().GetPixel(0, 0);
        Assert.True(sepia.R > sepia.G && sepia.G > sepia.B, $"{sepia}");
        Assert.Equal(new RgbaColor(173, 154, 120), sepia);
    }

    [Fact]
    public void Gray_Formats_Reduce_The_Matrix_Output_With_ToGray8()
    {
        // Every Gray8 level through a color matrix equals the Rgb24 gray pixel through it, reduced with ToGray8.
        var gray = new RasterImage(256, 1, PixelFormat.Gray8);
        var rgb = new RasterImage(256, 1, PixelFormat.Rgb24);
        for (int v = 0; v < 256; v++)
        {
            gray.SetPixel(v, 0, new RgbaColor((byte)v, (byte)v, (byte)v));
            rgb.SetPixel(v, 0, new RgbaColor((byte)v, (byte)v, (byte)v));
        }

        ColorMatrix matrix = ColorMatrix.CreateSepia(0.7).Then(ColorMatrix.CreateContrast(1.3)).Then(ColorMatrix.CreateHue(33));
        RasterImage g = gray.ApplyColorMatrix(matrix);
        RasterImage c = rgb.ApplyColorMatrix(matrix);
        for (int v = 0; v < 256; v++)
        {
            Assert.Equal(c.GetPixel(v, 0).ToGray8(), g.GetPixel(v, 0).R);
        }
    }

    [Fact]
    public void Mono1_Matrices_Threshold_The_Output_At_128_And_Zero_Padding()
    {
        RasterImage mono = FilterTestSupport.Tagged(RasterImageRotationTests.CreateRandom(13, 3, PixelFormat.Mono1, seed: 4));

        RasterImage black = mono.Brightness(0);
        Assert.All(FilterTestSupport.Pixels(black), p => Assert.Equal(RgbaColor.Black, p));
        RasterImage white = mono.Lightness(2);
        Assert.All(FilterTestSupport.Pixels(white), p => Assert.Equal(RgbaColor.White, p));
        RasterImageLayoutTests.AssertMono1PaddingIsZero(white);
        FilterTestSupport.AssertKeepsMetadata(mono, white);
        RasterImageRotationTests.AssertSameImage(mono, mono.Contrast(1.5));
    }

    // ---------------------------------------------------------------- Gamma / Levels

    [Theory]
    [MemberData(nameof(Formats))]
    public void Gamma_One_Is_A_Copy_And_Keeps_Metadata(PixelFormat format)
    {
        RasterImage source = FilterTestSupport.Tagged(RasterImageRotationTests.CreateRandom(9, 4, format, seed: 11));
        RasterImage result = source.Gamma(1.0);

        RasterImageRotationTests.AssertSameImage(source, result);
        FilterTestSupport.AssertKeepsMetadata(source, result);
        FilterTestSupport.AssertKeepsMetadata(source, source.Gamma(2.2));
        FilterTestSupport.AssertKeepsMetadata(source, source.Levels(10, 240));
        FilterTestSupport.AssertKeepsMetadata(source, source.HistogramEqualize());
    }

    [Fact]
    public void Gamma_Follows_The_Power_Law_And_Keeps_Extremes_And_Alpha()
    {
        var image = new RasterImage(4, 1, PixelFormat.Rgba32);
        image.SetPixel(0, 0, new RgbaColor(0, 0, 0, 10));
        image.SetPixel(1, 0, new RgbaColor(255, 255, 255, 20));
        image.SetPixel(2, 0, new RgbaColor(64, 128, 192, 30));
        image.SetPixel(3, 0, new RgbaColor(1, 2, 3, 0));

        RasterImage brighter = image.Gamma(2);
        Assert.Equal(new RgbaColor(0, 0, 0, 10), brighter.GetPixel(0, 0));
        Assert.Equal(new RgbaColor(255, 255, 255, 20), brighter.GetPixel(1, 0));
        Assert.Equal(new RgbaColor(Expected(64), Expected(128), Expected(192), 30), brighter.GetPixel(2, 0));
        Assert.True(image.Gamma(0.5).GetPixel(2, 0).G < 128);

        static byte Expected(int v) => (byte)Math.Round(255 * Math.Sqrt(v / 255.0), MidpointRounding.AwayFromZero);

        RasterImage mono = RasterImageRotationTests.CreateRandom(11, 2, PixelFormat.Mono1, seed: 2);
        RasterImageRotationTests.AssertSameImage(mono, mono.Gamma(3));
    }

    [Fact]
    public void Levels_Stretches_Clamps_And_Can_Invert()
    {
        var ramp = new RasterImage(256, 1, PixelFormat.Gray8);
        for (int v = 0; v < 256; v++)
        {
            ramp.Data[v] = (byte)v;
        }

        RasterImage stretched = ramp.Levels(50, 200);
        Assert.Equal(0, stretched.Data[0]);
        Assert.Equal(0, stretched.Data[50]);
        Assert.Equal(128, stretched.Data[125]); // 75 / 150 * 255 = 127.5, rounded away from zero
        Assert.Equal(255, stretched.Data[200]);
        Assert.Equal(255, stretched.Data[255]);
        for (int v = 1; v < 256; v++)
        {
            Assert.True(stretched.Data[v] >= stretched.Data[v - 1]);
        }

        RasterImageRotationTests.AssertSameImage(ramp, ramp.Levels(0, 255));
        RasterImage outputRange = ramp.Levels(0, 255, 1.0, 100, 150);
        Assert.Equal(100, outputRange.Data[0]);
        Assert.Equal(150, outputRange.Data[255]);

        RasterImage rgb = RasterImageRotationTests.CreateRandom(13, 7, PixelFormat.Rgb24, seed: 8);
        RasterImageRotationTests.AssertSameImage(rgb.Invert(), rgb.Levels(0, 255, 1.0, 255, 0));
        FilterTestSupport.AssertNear(rgb.Gamma(1.8), rgb.Levels(0, 255, 1.8), 0);
    }

    [Fact]
    public void Gamma_And_Levels_Reject_Invalid_Arguments()
    {
        var image = new RasterImage(2, 2, PixelFormat.Gray8);
        foreach (double bad in new[] { 0.0, -1.0, double.NaN, double.PositiveInfinity })
        {
            Assert.Equal("gamma", Assert.Throws<ArgumentOutOfRangeException>(() => image.Gamma(bad)).ParamName);
            Assert.Equal("gamma", Assert.Throws<ArgumentOutOfRangeException>(() => image.Levels(0, 255, bad)).ParamName);
        }

        Assert.Equal("inputWhite", Assert.Throws<ArgumentOutOfRangeException>(() => image.Levels(100, 100)).ParamName);
        Assert.Equal("inputWhite", Assert.Throws<ArgumentOutOfRangeException>(() => image.Levels(200, 100)).ParamName);
    }

    // ---------------------------------------------------------------- HistogramEqualize

    [Theory]
    [MemberData(nameof(Formats))]
    public void Histogram_Equalization_Of_A_Uniform_Image_Is_An_Unchanged_Copy(PixelFormat format)
    {
        RasterImage source = FilterTestSupport.Solid(7, 3, format, new RgbaColor(90, 90, 90, 200));
        RasterImage result = source.HistogramEqualize();
        RasterImageRotationTests.AssertSameImage(source, result);
        Assert.NotSame(source, result);
    }

    [Fact]
    public void Histogram_Equalization_Spreads_Levels_Over_The_Full_Range()
    {
        var image = new RasterImage(4, 1, PixelFormat.Gray8, [50, 100, 50, 100]);
        Assert.Equal(new byte[] { 0, 255, 0, 255 }, image.HistogramEqualize().ReadOnlyData.ToArray());

        // A narrow ramp: every level appears once, so the result is evenly spaced from 0 to 255 and monotonic.
        var ramp = new RasterImage(52, 1, PixelFormat.Gray8);
        for (int x = 0; x < 52; x++)
        {
            ramp.Data[x] = (byte)(100 + x);
        }

        RasterImage spread = ramp.HistogramEqualize();
        Assert.Equal(0, spread.Data[0]);
        Assert.Equal(255, spread.Data[51]);
        for (int x = 0; x < 52; x++)
        {
            Assert.Equal((byte)Math.Round(x * 255.0 / 51, MidpointRounding.AwayFromZero), spread.Data[x]);
        }
    }

    [Fact]
    public void Histogram_Equalization_Rounds_Exact_Midpoints_Up()
    {
        // 0 .. 50, once each: level 25 maps to 25 × 255 / 50 = 127.5, which in floating point (25 × 5.1) fell just
        // below the midpoint and rounded to 127.
        var ramp = new RasterImage(51, 1, PixelFormat.Gray8);
        for (int x = 0; x < 51; x++)
        {
            ramp.Data[x] = (byte)x;
        }

        RasterImage spread = ramp.HistogramEqualize();
        Assert.Equal(128, spread.Data[25]);
        for (int x = 0; x < 51; x++)
        {
            Assert.Equal(ExactLevel(x, 50), spread.Data[x]);
        }
    }

    [Theory]
    [InlineData(PixelFormat.Rgb24)]
    [InlineData(PixelFormat.Rgba32)]
    public void Histogram_Equalization_Of_Color_Images_Applies_The_Gray_Table_To_Each_Channel(PixelFormat format)
    {
        RgbaColor[] colors =
        [
            new(100, 50, 20), new(40, 120, 200), new(180, 170, 90), new(30, 60, 10),
            new(220, 30, 140), new(90, 200, 60), new(10, 20, 250, 77), new(250, 240, 5, 0),
        ];

        var image = new RasterImage(colors.Length, 1, format);
        for (int x = 0; x < colors.Length; x++)
        {
            image.SetPixel(x, 0, colors[x]);
        }

        // Reference: histogram of the BT.601 gray of the visible pixels, exact rounded table.
        long[] histogram = new long[256];
        for (int x = 0; x < colors.Length; x++)
        {
            RgbaColor stored = image.GetPixel(x, 0);
            if (stored.A > 0)
            {
                histogram[stored.ToGray8()]++;
            }
        }

        long cdfMin = histogram.First(c => c > 0);
        long span = histogram.Sum() - cdfMin;
        byte[] lut = new byte[256];
        long cdf = 0;
        for (int v = 0; v < 256; v++)
        {
            cdf += histogram[v];
            lut[v] = ExactLevel(Math.Max(0, cdf - cdfMin), span);
        }

        RasterImage result = image.HistogramEqualize();
        for (int x = 0; x < colors.Length; x++)
        {
            RgbaColor before = image.GetPixel(x, 0);
            RgbaColor after = result.GetPixel(x, 0);
            Assert.Equal(before.A, after.A);
            if (before.A > 0)
            {
                Assert.Equal(new RgbaColor(lut[before.R], lut[before.G], lut[before.B], before.A), after);
            }
        }

        // The colors really change: not a gray-only or identity mapping.
        Assert.NotEqual(image.GetPixel(0, 0), result.GetPixel(0, 0));
    }

    private static byte ExactLevel(long numerator, long span) => (byte)Math.Min(255, ((numerator * 255 * 2) + span) / (2 * span));

    [Fact]
    public void Histogram_Equalization_Ignores_Transparent_Pixels_And_Keeps_Alpha()
    {
        var image = new RasterImage(3, 1, PixelFormat.Rgba32);
        image.SetPixel(0, 0, new RgbaColor(100, 100, 100, 255));
        image.SetPixel(1, 0, new RgbaColor(200, 200, 200, 128));
        image.SetPixel(2, 0, new RgbaColor(0, 0, 0, 0)); // invisible: must not count as a third level

        RasterImage result = image.HistogramEqualize();
        Assert.Equal(new RgbaColor(0, 0, 0, 255), result.GetPixel(0, 0));
        Assert.Equal(new RgbaColor(255, 255, 255, 128), result.GetPixel(1, 0));
        Assert.Equal(0, result.GetPixel(2, 0).A);

        // Fully transparent images have no visible level at all.
        var invisible = FilterTestSupport.Solid(3, 3, PixelFormat.Rgba32, new RgbaColor(10, 200, 30, 0));
        RasterImageRotationTests.AssertSameImage(invisible, invisible.HistogramEqualize());
    }

    [Fact]
    public void Histogram_Equalization_Leaves_Mono1_Unchanged()
    {
        RasterImage mono = RasterImageRotationTests.CreateRandom(19, 5, PixelFormat.Mono1, seed: 6);
        RasterImageRotationTests.AssertSameImage(mono, mono.HistogramEqualize());
    }

    // ---------------------------------------------------------------- Edge sizes

    [Theory]
    [MemberData(nameof(FormatsAndEdgeSizes))]
    public void Every_Adjustment_Handles_Degenerate_Sizes(PixelFormat format, int width, int height)
    {
        RasterImage source = FilterTestSupport.Tagged(RasterImageRotationTests.CreateRandom(width, height, format, seed: width + height));
        foreach (RasterImage result in new[]
        {
            source.Brightness(0.7), source.Contrast(1.4), source.Saturation(0.3), source.Hue(45), source.Lightness(1.2),
            source.Opacity(0.4), source.Invert(), source.Sepia(), source.Grayscale(), source.Gamma(1.7),
            source.Levels(20, 230, 0.8), source.HistogramEqualize(),
        })
        {
            Assert.Equal((width, height, format), (result.Width, result.Height, result.Format));
            FilterTestSupport.AssertKeepsMetadata(source, result);
            RasterImageLayoutTests.AssertMono1PaddingIsZero(result);
        }
    }

    private static ColorMatrix SampleMatrix() => new(
        0.9, 0.1, 0.0, 0.05,
        0.2, 0.8, 0.1, 0.0,
        0.0, 0.3, 0.7, 0.0,
        0.1, 0.0, 0.0, 0.9,
        0.01, 0.02, 0.03, 0.04);

    private static void AssertMatrixNear(ColorMatrix expected, ColorMatrix actual, double tolerance)
    {
        double[] e = Entries(expected);
        double[] a = Entries(actual);
        for (int i = 0; i < e.Length; i++)
        {
            Assert.InRange(a[i] - e[i], -tolerance, tolerance);
        }

        static double[] Entries(ColorMatrix m) =>
        [
            m.M11, m.M12, m.M13, m.M14, m.M21, m.M22, m.M23, m.M24, m.M31, m.M32, m.M33, m.M34,
            m.M41, m.M42, m.M43, m.M44, m.M51, m.M52, m.M53, m.M54,
        ];
    }
}

/// <summary>Helpers shared by the color, filter and binarization tests.</summary>
internal static class FilterTestSupport
{
    public static readonly byte[] Icc = [1, 2, 3, 4, 5];

    public static readonly byte[] Xmp = "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"/>"u8.ToArray();

    public static readonly (int Width, int Height)[] EdgeSizes = [(1, 1), (1, 9), (9, 1), (2, 3), (17, 2)];

    /// <summary>The image with an ICC profile, an EXIF profile, an XMP packet and an unusual resolution.</summary>
    public static RasterImage Tagged(RasterImage image) =>
        image.WithResolution(150, 300)
            .WithIccProfile(Icc)
            .WithExifProfile(RasterImageFlipAndOrientationTests.ExifWithMakeTag(null, bigEndian: false))
            .WithXmpProfile(Xmp);

    public static void AssertKeepsMetadata(RasterImage source, RasterImage result)
    {
        Assert.Equal(source.DpiX, result.DpiX);
        Assert.Equal(source.DpiY, result.DpiY);
        Assert.Equal(source.GetIccProfileBytes(), result.GetIccProfileBytes());
        Assert.Equal(source.ExifProfile.ToArray(), result.ExifProfile.ToArray());
        Assert.Equal(source.XmpProfile.ToArray(), result.XmpProfile.ToArray());
    }

    public static RasterImage Solid(int width, int height, PixelFormat format, RgbaColor color) =>
        RasterImageLayoutTests.Solid(width, height, format, color);

    public static IEnumerable<RgbaColor> Pixels(RasterImage image)
    {
        for (int y = 0; y < image.Height; y++)
        {
            for (int x = 0; x < image.Width; x++)
            {
                yield return image.GetPixel(x, y);
            }
        }
    }

    /// <summary>Asserts equal shape and every channel of every pixel within <paramref name="tolerance"/> levels.</summary>
    public static void AssertNear(RasterImage expected, RasterImage actual, int tolerance)
    {
        Assert.Equal((expected.Width, expected.Height, expected.Format), (actual.Width, actual.Height, actual.Format));
        for (int y = 0; y < expected.Height; y++)
        {
            for (int x = 0; x < expected.Width; x++)
            {
                RgbaColor e = expected.GetPixel(x, y);
                RgbaColor a = actual.GetPixel(x, y);
                int difference = Math.Max(Math.Max(Math.Abs(e.R - a.R), Math.Abs(e.G - a.G)), Math.Max(Math.Abs(e.B - a.B), Math.Abs(e.A - a.A)));
                Assert.True(difference <= tolerance, $"Pixel ({x}, {y}): expected {e}, got {a}.");
            }
        }
    }
}
