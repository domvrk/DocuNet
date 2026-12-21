using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

/// <summary>
/// <see cref="ColorSpaceConverter"/>: sRGB transfer function, the HSL / HSV / CMYK / XYZ / Lab / LCh / YCbCr conversions in
/// both directions at 8 and 16 bits, and the ΔE*76 and CIEDE2000 color differences (verified against the test data of
/// Sharma, Wu and Dalal, "The CIEDE2000 Color-Difference Formula", Color Research and Application 30(1), 2005).
/// </summary>
public sealed class ColorSpaceConverterTests
{
    private const double Tight = 1e-9;

    // ---------------------------------------------------------------- Transfer function

    [Theory]
    [InlineData(0.0, 0.0)]
    [InlineData(1.0, 1.0)]
    [InlineData(0.04045, 0.04045 / 12.92)]
    [InlineData(0.5, 0.21404114048223255)]
    [InlineData(0.2, 0.033104766570885055)]
    [InlineData(-0.5, -0.21404114048223255)] // mirrored for out-of-gamut values
    public void SrgbToLinear_Follows_IEC_61966_2_1(double encoded, double linear)
    {
        Assert.Equal(linear, ColorSpaceConverter.SrgbToLinear(encoded), Tight);
        Assert.Equal(encoded, ColorSpaceConverter.LinearToSrgb(linear), 1e-7); // the standard's two breakpoints differ by ~3e-8
    }

    [Fact]
    public void Transfer_Function_Is_Monotonic_And_Continuous()
    {
        double previous = -1;
        for (int i = 0; i <= 10000; i++)
        {
            double value = ColorSpaceConverter.SrgbToLinear(i / 10000.0);
            Assert.True(value > previous);
            previous = value;
            Assert.Equal(i / 10000.0, ColorSpaceConverter.LinearToSrgb(value), 1e-7);
        }

        // The two pieces meet at the breakpoint (to the ~1e-8 the IEC constants allow).
        Assert.Equal(ColorSpaceConverter.SrgbToLinear(0.04045), ColorSpaceConverter.SrgbToLinear(0.0404500001), 1e-8);
        Assert.Equal(ColorSpaceConverter.LinearToSrgb(0.0031308), ColorSpaceConverter.LinearToSrgb(0.0031308000001), 1e-7);
    }

    // ---------------------------------------------------------------- Known values

    [Fact]
    public void Primaries_Have_The_Expected_Hsl_Hsv_And_Cmyk()
    {
        AssertHsl(new HslColor(0, 1, 0.5), ColorSpaceConverter.ToHsl(new RgbaColor(255, 0, 0)));
        AssertHsl(new HslColor(120, 1, 0.5), ColorSpaceConverter.ToHsl(new RgbaColor(0, 255, 0)));
        AssertHsl(new HslColor(240, 1, 0.5), ColorSpaceConverter.ToHsl(new RgbaColor(0, 0, 255)));
        AssertHsl(new HslColor(60, 1, 0.5), ColorSpaceConverter.ToHsl(new RgbaColor(255, 255, 0)));
        AssertHsl(new HslColor(300, 1, 0.25), ColorSpaceConverter.ToHsl(new RgbaColor(128, 0, 128)), 0.002);
        AssertHsl(new HslColor(0, 0, 1), ColorSpaceConverter.ToHsl(RgbaColor.White));
        AssertHsl(new HslColor(0, 0, 0), ColorSpaceConverter.ToHsl(RgbaColor.Black));

        HsvColor orange = ColorSpaceConverter.ToHsv(new RgbaColor(255, 128, 0));
        Assert.Equal(30.117647058823529, orange.H, 1e-9);
        Assert.Equal(1, orange.S, Tight);
        Assert.Equal(1, orange.V, Tight);
        HsvColor gray = ColorSpaceConverter.ToHsv(new RgbaColor(51, 51, 51));
        Assert.Equal((0.0, 0.0, 0.2), (gray.H, gray.S, Math.Round(gray.V, 12)));

        Assert.Equal(new CmykColor(0, 0, 0, 1), ColorSpaceConverter.ToCmyk(RgbaColor.Black));
        Assert.Equal(new CmykColor(0, 0, 0, 0), ColorSpaceConverter.ToCmyk(RgbaColor.White));
        Assert.Equal(new CmykColor(0, 1, 1, 0), ColorSpaceConverter.ToCmyk(new RgbaColor(255, 0, 0)));
        CmykColor teal = ColorSpaceConverter.ToCmyk(new RgbaColor(0, 102, 153));
        Assert.Equal(1, teal.C, Tight);
        Assert.Equal(1 / 3.0, teal.M, Tight);
        Assert.Equal(0, teal.Y, Tight);
        Assert.Equal(0.4, teal.K, Tight);

        Assert.Equal(new RgbaColor(255, 0, 0), ColorSpaceConverter.ToRgba(new HslColor(360, 1, 0.5))); // hue wraps
        Assert.Equal(new RgbaColor(0, 0, 255), ColorSpaceConverter.ToRgba(new HsvColor(-120, 1, 1)));
        Assert.Equal(new RgbaColor(0, 102, 153, 7), ColorSpaceConverter.ToRgba(teal, 7));
    }

    [Fact]
    public void Xyz_And_Lab_Match_The_Reference_Values()
    {
        CieXyzColor white = ColorSpaceConverter.ToCieXyz(RgbaColor.White);
        Assert.Equal(CieXyzColor.D65White.X, white.X, 1e-4);
        Assert.Equal(1.0, white.Y, 1e-6);
        Assert.Equal(CieXyzColor.D65White.Z, white.Z, 1e-4);

        CieXyzColor red = ColorSpaceConverter.ToCieXyz(new RgbaColor(255, 0, 0));
        Assert.Equal(0.4124564, red.X, 1e-6);
        Assert.Equal(0.2126729, red.Y, 1e-6);
        Assert.Equal(0.0193339, red.Z, 1e-6);

        AssertLab(new CieLabColor(100, 0, 0), ColorSpaceConverter.ToCieLab(RgbaColor.White), 1e-3);
        AssertLab(new CieLabColor(0, 0, 0), ColorSpaceConverter.ToCieLab(RgbaColor.Black), 1e-9);
        AssertLab(new CieLabColor(53.24079, 80.09246, 67.20320), ColorSpaceConverter.ToCieLab(new RgbaColor(255, 0, 0)), 1e-3);
        AssertLab(new CieLabColor(87.73472, -86.18272, 83.17932), ColorSpaceConverter.ToCieLab(new RgbaColor(0, 255, 0)), 1e-3);
        AssertLab(new CieLabColor(32.29701, 79.18752, -107.86016), ColorSpaceConverter.ToCieLab(new RgbaColor(0, 0, 255)), 1e-3);

        CieLabColor gray = ColorSpaceConverter.ToCieLab(new RgbaColor(128, 128, 128));
        Assert.Equal(53.58502, gray.L, 1e-3);
        Assert.Equal(0, gray.A, 1e-3);
        Assert.Equal(0, gray.B, 1e-3);

        // The XYZ ↔ Lab pair is exact in floating point, including below the ε knee.
        foreach (CieXyzColor xyz in new CieXyzColor[] { new(0.3, 0.4, 0.5), new(0.001, 0.002, 0.0005), new(1.2, 1.1, 0.2) })
        {
            CieXyzColor back = ColorSpaceConverter.ToCieXyz(ColorSpaceConverter.ToCieLab(xyz));
            Assert.Equal(xyz.X, back.X, 1e-12);
            Assert.Equal(xyz.Y, back.Y, 1e-12);
            Assert.Equal(xyz.Z, back.Z, 1e-12);
        }

        LinearRgbColor linear = ColorSpaceConverter.ToLinearRgb(ColorSpaceConverter.ToCieXyz(new LinearRgbColor(0.2, 0.5, 0.9)));
        Assert.Equal(0.2, linear.R, 1e-12);
        Assert.Equal(0.5, linear.G, 1e-12);
        Assert.Equal(0.9, linear.B, 1e-12);
    }

    [Fact]
    public void Lch_Is_Lab_In_Polar_Form()
    {
        CieLchColor lch = ColorSpaceConverter.ToCieLch(new CieLabColor(50, 30, -40));
        Assert.Equal(50, lch.L, Tight);
        Assert.Equal(50, lch.C, Tight);
        Assert.Equal(360 - 53.13010235415598, lch.H, 1e-9); // hue in [0, 360)

        AssertLab(new CieLabColor(50, 30, -40), ColorSpaceConverter.ToCieLab(lch), 1e-12);
        AssertLab(new CieLabColor(70, 0, 25), ColorSpaceConverter.ToCieLab(new CieLchColor(70, 25, 90)), 1e-12);
        AssertLab(new CieLabColor(70, 0, 25), ColorSpaceConverter.ToCieLab(new CieLchColor(70, 25, 450)), 1e-12);

        CieLchColor neutral = ColorSpaceConverter.ToCieLch(new CieLabColor(40, 0, 0));
        Assert.Equal(new CieLchColor(40, 0, 0), neutral);

        CieLchColor red = ColorSpaceConverter.ToCieLch(new RgbaColor(255, 0, 0));
        Assert.Equal(104.55176, red.C, 1e-3);
        Assert.Equal(39.99901, red.H, 1e-3);
    }

    [Fact]
    public void YCbCr_Uses_Full_Range_Jfif_Coefficients()
    {
        Assert.Equal(new YCbCrColor(255, 128, 128), Round(ColorSpaceConverter.ToYCbCr(RgbaColor.White)));
        Assert.Equal(new YCbCrColor(0, 128, 128), Round(ColorSpaceConverter.ToYCbCr(RgbaColor.Black)));

        YCbCrColor red = ColorSpaceConverter.ToYCbCr(new RgbaColor(255, 0, 0));
        Assert.Equal(0.299 * 255, red.Y, 1e-9);
        Assert.Equal(128 - (0.299 * 255 / 1.772), red.Cb, 1e-9);
        Assert.Equal(255.5, red.Cr, 1e-9);

        YCbCrColor blue = ColorSpaceConverter.ToYCbCr(new RgbaColor(0, 0, 255));
        Assert.Equal(255.5, blue.Cb, 1e-9);

        // 16-bit input is on the same 0–255 scale.
        YCbCrColor wide = ColorSpaceConverter.ToYCbCr(new Rgba64Color(65535, 0, 0));
        Assert.Equal(red.Y, wide.Y, 1e-9);
        Assert.Equal(red.Cr, wide.Cr, 1e-9);

        Assert.Equal(new RgbaColor(255, 0, 0), ColorSpaceConverter.ToRgba(red));
        Assert.Equal(new RgbaColor(0, 255, 0), ColorSpaceConverter.ToRgba(new YCbCrColor(149.685, 43.5279, 21.2054)));
    }

    // ---------------------------------------------------------------- Round trips

    public static TheoryData<string> SpaceNames => new() { "Linear", "Hsl", "Hsv", "Cmyk", "Xyz", "Lab", "Lch", "YCbCr" };

    [Theory]
    [MemberData(nameof(SpaceNames))]
    public void Every_8_Bit_Color_Round_Trips_Exactly(string space)
    {
        foreach (RgbaColor color in SampleColors())
        {
            Assert.Equal(color, RoundTrip8(space, color));
        }
    }

    [Theory]
    [MemberData(nameof(SpaceNames))]
    public void Sixteen_Bit_Colors_Round_Trip_Exactly(string space)
    {
        var random = new Random(1234);
        for (int i = 0; i < 4000; i++)
        {
            var color = new Rgba64Color((ushort)random.Next(65536), (ushort)random.Next(65536), (ushort)random.Next(65536), (ushort)random.Next(65536));
            Assert.Equal(color, RoundTrip16(space, color));
        }

        foreach (ushort v in new ushort[] { 0, 1, 2, 255, 256, 257, 32767, 32768, 65534, 65535 })
        {
            var gray = new Rgba64Color(v, v, v, v);
            Assert.Equal(gray, RoundTrip16(space, gray));
        }
    }

    [Fact]
    public void Sixteen_And_8_Bit_Inputs_Agree()
    {
        foreach (RgbaColor color in SampleColors().Take(500))
        {
            Rgba64Color wide = Rgba64Color.FromRgbaColor(color);
            AssertLab(ColorSpaceConverter.ToCieLab(color), ColorSpaceConverter.ToCieLab(wide), 1e-9);
            Assert.Equal(ColorSpaceConverter.ToHsl(color), ColorSpaceConverter.ToHsl(wide));
            Assert.Equal(ColorSpaceConverter.ToCmyk(color), ColorSpaceConverter.ToCmyk(wide));
            YCbCrColor a = ColorSpaceConverter.ToYCbCr(color);
            YCbCrColor b = ColorSpaceConverter.ToYCbCr(wide);
            Assert.Equal(a.Y, b.Y, 1e-9);
            Assert.Equal(a.Cb, b.Cb, 1e-9);
            Assert.Equal(a.Cr, b.Cr, 1e-9);
        }
    }

    [Fact]
    public void Out_Of_Range_Values_Are_Clamped_And_NaN_Becomes_Zero()
    {
        Assert.Equal(new RgbaColor(255, 0, 255), ColorSpaceConverter.ToRgba(new LinearRgbColor(2, -1, double.PositiveInfinity)));
        Assert.Equal(new RgbaColor(0, 0, 0), ColorSpaceConverter.ToRgba(new LinearRgbColor(double.NaN, double.NaN, double.NaN)));
        Assert.Equal(new Rgba64Color(65535, 0, 0), ColorSpaceConverter.ToRgba64(new LinearRgbColor(5, double.NaN, -3)));
        Assert.Equal(RgbaColor.White, ColorSpaceConverter.ToRgba(new HslColor(double.NaN, 2, 1.5)));
        Assert.Equal(RgbaColor.Black, ColorSpaceConverter.ToRgba(new HsvColor(double.PositiveInfinity, 0.5, -1)));
        Assert.Equal(RgbaColor.Black, ColorSpaceConverter.ToRgba(new CmykColor(-1, 2, 0.5, 1)));
        Assert.Equal(RgbaColor.White, ColorSpaceConverter.ToRgba(new CieLabColor(150, 0, 0)));

        // Out-of-gamut Lab clips per channel (saturated green beyond sRGB).
        RgbaColor clipped = ColorSpaceConverter.ToRgba(new CieLabColor(80, -150, 100));
        Assert.Equal(0, clipped.R);
        Assert.True(clipped.G > 200);
        Assert.Equal(0, clipped.B);

        Assert.Equal(0.0, ColorSpaceConverter.SrgbToLinear(-0.0));
        Assert.True(double.IsNaN(ColorSpaceConverter.SrgbToLinear(double.NaN)));
    }

    // ---------------------------------------------------------------- Color differences

    [Fact]
    public void DeltaE76_Is_The_Euclidean_Lab_Distance()
    {
        Assert.Equal(0, ColorSpaceConverter.DeltaE76(new CieLabColor(50, 10, -10), new CieLabColor(50, 10, -10)));
        Assert.Equal(5, ColorSpaceConverter.DeltaE76(new CieLabColor(50, 0, 0), new CieLabColor(53, 4, 0)), Tight);
        Assert.Equal(Math.Sqrt(1 + 4 + 9), ColorSpaceConverter.DeltaE76(new CieLabColor(1, 2, 3), new CieLabColor(2, 4, 6)), Tight);
        Assert.Equal(100, ColorSpaceConverter.DeltaE76(ColorSpaceConverter.ToCieLab(RgbaColor.Black), ColorSpaceConverter.ToCieLab(RgbaColor.White)), 1e-3);
    }

    public static TheoryData<int, double, double, double, double, double, double, double> SharmaPairs => new()
    {
        { 1, 50.0000, 2.6772, -79.7751, 50.0000, 0.0000, -82.7485, 2.0425 },
        { 2, 50.0000, 3.1571, -77.2803, 50.0000, 0.0000, -82.7485, 2.8615 },
        { 3, 50.0000, 2.8361, -74.0200, 50.0000, 0.0000, -82.7485, 3.4412 },
        { 4, 50.0000, -1.3802, -84.2814, 50.0000, 0.0000, -82.7485, 1.0000 },
        { 5, 50.0000, -1.1848, -84.8006, 50.0000, 0.0000, -82.7485, 1.0000 },
        { 6, 50.0000, -0.9009, -85.5211, 50.0000, 0.0000, -82.7485, 1.0000 },
        { 7, 50.0000, 0.0000, 0.0000, 50.0000, -1.0000, 2.0000, 2.3669 },
        { 8, 50.0000, -1.0000, 2.0000, 50.0000, 0.0000, 0.0000, 2.3669 },
        { 9, 50.0000, 2.4900, -0.0010, 50.0000, -2.4900, 0.0009, 7.1792 },
        { 10, 50.0000, 2.4900, -0.0010, 50.0000, -2.4900, 0.0010, 7.1792 },
        { 11, 50.0000, 2.4900, -0.0010, 50.0000, -2.4900, 0.0011, 7.2195 },
        { 12, 50.0000, 2.4900, -0.0010, 50.0000, -2.4900, 0.0012, 7.2195 },
        { 13, 50.0000, -0.0010, 2.4900, 50.0000, 0.0009, -2.4900, 4.8045 },
        { 14, 50.0000, -0.0010, 2.4900, 50.0000, 0.0010, -2.4900, 4.8045 },
        { 15, 50.0000, -0.0010, 2.4900, 50.0000, 0.0011, -2.4900, 4.7461 },
        { 16, 50.0000, 2.5000, 0.0000, 50.0000, 0.0000, -2.5000, 4.3065 },
        { 17, 50.0000, 2.5000, 0.0000, 73.0000, 25.0000, -18.0000, 27.1492 },
        { 18, 50.0000, 2.5000, 0.0000, 61.0000, -5.0000, 29.0000, 22.8977 },
        { 19, 50.0000, 2.5000, 0.0000, 56.0000, -27.0000, -3.0000, 31.9030 },
        { 20, 50.0000, 2.5000, 0.0000, 58.0000, 24.0000, 15.0000, 19.4535 },
        { 21, 50.0000, 2.5000, 0.0000, 50.0000, 3.1736, 0.5854, 1.0000 },
        { 22, 50.0000, 2.5000, 0.0000, 50.0000, 3.2972, 0.0000, 1.0000 },
        { 23, 50.0000, 2.5000, 0.0000, 50.0000, 1.8634, 0.5757, 1.0000 },
        { 24, 50.0000, 2.5000, 0.0000, 50.0000, 3.2592, 0.3350, 1.0000 },
        { 25, 60.2574, -34.0099, 36.2677, 60.4626, -34.1751, 39.4387, 1.2644 },
        { 26, 63.0109, -31.0961, -5.8663, 62.8187, -29.7946, -4.0864, 1.2630 },
        { 27, 61.2901, 3.7196, -5.3901, 61.4292, 2.2480, -4.9620, 1.8731 },
        { 28, 35.0831, -44.1164, 3.7933, 35.0232, -40.0716, 1.5901, 1.8645 },
        { 29, 22.7233, 20.0904, -46.6940, 23.0331, 14.9730, -42.5619, 2.0373 },
        { 30, 36.4612, 47.8580, 18.3852, 36.2715, 50.5065, 21.2231, 1.4146 },
        { 31, 90.8027, -2.0831, 1.4410, 91.1528, -1.6435, 0.0447, 1.4441 },
        { 32, 90.9257, -0.5406, -0.9208, 88.6381, -0.8985, -0.7239, 1.5381 },
        { 33, 6.7747, -0.2908, -2.4247, 5.8714, -0.0985, -2.2286, 0.6377 },
        { 34, 2.0776, 0.0795, -1.1350, 0.9033, -0.0636, -0.5514, 0.9082 },
    };

    [Theory]
    [MemberData(nameof(SharmaPairs))]
    public void DeltaE2000_Matches_Sharma_2005_Test_Data(int pair, double l1, double a1, double b1, double l2, double a2, double b2, double expected)
    {
        var first = new CieLabColor(l1, a1, b1);
        var second = new CieLabColor(l2, a2, b2);
        double forward = ColorSpaceConverter.DeltaE2000(first, second);
        Assert.True(Math.Abs(forward - expected) <= 1e-4, $"pair {pair}: expected {expected}, got {forward}");
        Assert.Equal(forward, ColorSpaceConverter.DeltaE2000(second, first), 1e-12); // symmetric
        Assert.Equal(forward, ColorSpaceConverter.DeltaE2000(first, second, 1, 1, 1));
    }

    [Fact]
    public void DeltaE2000_Is_Zero_For_Identical_Colors_And_Scales_With_The_Weights()
    {
        foreach (RgbaColor color in SampleColors().Take(300))
        {
            CieLabColor lab = ColorSpaceConverter.ToCieLab(color);
            Assert.Equal(0, ColorSpaceConverter.DeltaE2000(lab, lab), 1e-12);
        }

        // A pure lightness difference divides by kL.
        var a = new CieLabColor(50, 0, 0);
        var b = new CieLabColor(60, 0, 0);
        double unit = ColorSpaceConverter.DeltaE2000(a, b);
        Assert.Equal(unit / 2, ColorSpaceConverter.DeltaE2000(a, b, 2, 1, 1), 1e-12);
        Assert.Equal(unit, ColorSpaceConverter.DeltaE2000(a, b, 1, 5, 5), 1e-12);
        Assert.True(ColorSpaceConverter.DeltaE2000(a, b) < ColorSpaceConverter.DeltaE76(a, b));
    }

    [Theory]
    [InlineData(0.0, 1.0, 1.0)]
    [InlineData(1.0, -1.0, 1.0)]
    [InlineData(1.0, 1.0, double.NaN)]
    [InlineData(double.PositiveInfinity, 1.0, 1.0)]
    public void DeltaE2000_Rejects_Invalid_Weights(double kL, double kC, double kH)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ColorSpaceConverter.DeltaE2000(new CieLabColor(50, 1, 1), new CieLabColor(51, 1, 1), kL, kC, kH));
    }

    // ---------------------------------------------------------------- Helpers

    /// <summary>Every gray level and alpha, plus a 16-level grid of every channel combination and random colors.</summary>
    private static IEnumerable<RgbaColor> SampleColors()
    {
        for (int v = 0; v < 256; v++)
        {
            yield return new RgbaColor((byte)v, (byte)v, (byte)v, (byte)(255 - v));
        }

        for (int r = 0; r < 256; r += 17)
        {
            for (int g = 0; g < 256; g += 17)
            {
                for (int b = 0; b < 256; b += 17)
                {
                    yield return new RgbaColor((byte)r, (byte)g, (byte)b);
                }
            }
        }

        var random = new Random(99);
        for (int i = 0; i < 3000; i++)
        {
            yield return new RgbaColor((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256));
        }
    }

    private static RgbaColor RoundTrip8(string space, RgbaColor c) => space switch
    {
        "Linear" => ColorSpaceConverter.ToRgba(ColorSpaceConverter.ToLinearRgb(c), c.A),
        "Hsl" => ColorSpaceConverter.ToRgba(ColorSpaceConverter.ToHsl(c), c.A),
        "Hsv" => ColorSpaceConverter.ToRgba(ColorSpaceConverter.ToHsv(c), c.A),
        "Cmyk" => ColorSpaceConverter.ToRgba(ColorSpaceConverter.ToCmyk(c), c.A),
        "Xyz" => ColorSpaceConverter.ToRgba(ColorSpaceConverter.ToCieXyz(c), c.A),
        "Lab" => ColorSpaceConverter.ToRgba(ColorSpaceConverter.ToCieLab(c), c.A),
        "Lch" => ColorSpaceConverter.ToRgba(ColorSpaceConverter.ToCieLch(c), c.A),
        "YCbCr" => ColorSpaceConverter.ToRgba(ColorSpaceConverter.ToYCbCr(c), c.A),
        _ => throw new ArgumentOutOfRangeException(nameof(space)),
    };

    private static Rgba64Color RoundTrip16(string space, Rgba64Color c) => space switch
    {
        "Linear" => ColorSpaceConverter.ToRgba64(ColorSpaceConverter.ToLinearRgb(c), c.A),
        "Hsl" => ColorSpaceConverter.ToRgba64(ColorSpaceConverter.ToHsl(c), c.A),
        "Hsv" => ColorSpaceConverter.ToRgba64(ColorSpaceConverter.ToHsv(c), c.A),
        "Cmyk" => ColorSpaceConverter.ToRgba64(ColorSpaceConverter.ToCmyk(c), c.A),
        "Xyz" => ColorSpaceConverter.ToRgba64(ColorSpaceConverter.ToCieXyz(c), c.A),
        "Lab" => ColorSpaceConverter.ToRgba64(ColorSpaceConverter.ToCieLab(c), c.A),
        "Lch" => ColorSpaceConverter.ToRgba64(ColorSpaceConverter.ToCieLch(c), c.A),
        "YCbCr" => ColorSpaceConverter.ToRgba64(ColorSpaceConverter.ToYCbCr(c), c.A),
        _ => throw new ArgumentOutOfRangeException(nameof(space)),
    };

    private static YCbCrColor Round(YCbCrColor c) => new(Math.Round(c.Y, 9), Math.Round(c.Cb, 9), Math.Round(c.Cr, 9));

    private static void AssertHsl(HslColor expected, HslColor actual, double tolerance = Tight)
    {
        Assert.Equal(expected.H, actual.H, tolerance * 360);
        Assert.Equal(expected.S, actual.S, tolerance);
        Assert.Equal(expected.L, actual.L, tolerance);
    }

    private static void AssertLab(CieLabColor expected, CieLabColor actual, double tolerance)
    {
        Assert.Equal(expected.L, actual.L, tolerance);
        Assert.Equal(expected.A, actual.A, tolerance);
        Assert.Equal(expected.B, actual.B, tolerance);
    }
}
