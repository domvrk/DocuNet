using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

/// <summary>
/// Regressions from the review of the extended pixel formats and color spaces: exact premultiplied integer averaging of
/// translucent <c>Rgba64</c>, midpoint rounding that does not depend on the layout, and neutral / periodic LCh hues.
/// </summary>
public sealed class ExtendedFormatRegressionTests
{
    // ---------------------------------------------------------------- Rgba64 integer averaging

    public static TheoryData<ushort> Alphas => new() { 1, 2, 12345, 32768, 65534, 65535 };

    private static RasterImage Constant64(int width, int height, Rgba64Color color)
    {
        var image = new RasterImage(width, height, PixelFormat.Rgba64);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                image.SetPixel64(x, y, color);
            }
        }

        return image;
    }

    private static void AssertAll64(RasterImage image, Rgba64Color expected)
    {
        for (int y = 0; y < image.Height; y++)
        {
            for (int x = 0; x < image.Width; x++)
            {
                Assert.Equal(expected, image.GetPixel64(x, y));
            }
        }
    }

    [Theory]
    [MemberData(nameof(Alphas))]
    public void BoxBlur_Keeps_A_Constant_Translucent_Rgba64_Color_Exactly(ushort alpha)
    {
        var color = new Rgba64Color(12345, 23456, 34567, alpha);
        AssertAll64(Constant64(5, 4, color).BoxBlur(1), color);
        AssertAll64(Constant64(3, 2, color).BoxBlur(7), color); // window far wider than the image (clamp-to-edge)
    }

    [Theory]
    [MemberData(nameof(Alphas))]
    public void Pixelate_Keeps_A_Constant_Translucent_Rgba64_Color_Exactly(ushort alpha)
    {
        var color = new Rgba64Color(12345, 23456, 34567, alpha);
        AssertAll64(Constant64(5, 5, color).Pixelate(2), color); // full and partial blocks
    }

    [Fact]
    public void BoxBlur_At_The_Maximum_Radius_Does_Not_Overflow_For_Rgba64()
    {
        var color = new Rgba64Color(65535, 1, 65534, 65535);
        AssertAll64(Constant64(2, 2, color).BoxBlur(RasterImage.MaxBoxBlurRadius), color);
    }

    [Fact]
    public void Rgba64_Averages_Weight_Colors_By_Exact_Alpha()
    {
        // A nearly transparent red next to an opaque blue: Σ(C·A) / Σ A, not the premultiplied values rounded first.
        var image = new RasterImage(2, 1, PixelFormat.Rgba64);
        image.SetPixel64(0, 0, new Rgba64Color(65535, 0, 0, 1));
        image.SetPixel64(1, 0, new Rgba64Color(0, 0, 65535, 65535));
        Rgba64Color block = image.Pixelate(2).GetPixel64(0, 0);
        Assert.Equal(new Rgba64Color(1, 0, 65534, 32768), block); // 65535/65536 → 1, 65535²/65536 → 65534; alpha 32768
    }

    // ---------------------------------------------------------------- Midpoint rounding across layouts

    [Theory]
    [InlineData(PixelFormat.Rgba32)]
    [InlineData(PixelFormat.Bgra32)]
    [InlineData(PixelFormat.GrayAlpha16)]
    public void Opacity_Rounds_An_Exact_Alpha_Midpoint_Up_In_Every_Layout(PixelFormat format)
    {
        var image = new RasterImage(1, 1, format);
        image.SetPixel(0, 0, new RgbaColor(200, 200, 200, 33));
        Assert.Equal(17, image.Opacity(0.5).GetPixel(0, 0).A); // 16.5 → 17
    }

    [Fact]
    public void Opacity_Gives_The_Same_Alpha_For_Rgba32_And_Bgra32()
    {
        for (int alpha = 0; alpha < 256; alpha++)
        {
            var rgba = new RasterImage(1, 1, PixelFormat.Rgba32);
            var bgra = new RasterImage(1, 1, PixelFormat.Bgra32);
            rgba.SetPixel(0, 0, new RgbaColor(10, 20, 30, (byte)alpha));
            bgra.SetPixel(0, 0, new RgbaColor(10, 20, 30, (byte)alpha));
            Assert.Equal(rgba.Opacity(0.5).GetPixel(0, 0), bgra.Opacity(0.5).GetPixel(0, 0));
        }
    }

    [Fact]
    public void Gray16_Box_Resize_Rounds_An_Exact_Midpoint_Up()
    {
        var image = new RasterImage(2, 1, PixelFormat.Gray16);
        image.SetPixel64(0, 0, new Rgba64Color(66, 66, 66, 65535));
        image.SetPixel64(1, 0, new Rgba64Color(67, 67, 67, 65535));
        Assert.Equal(67, image.Resize(1, 1, ResizeFilter.Box).GetPixel64(0, 0).R); // 66.5 → 67
    }

    [Fact]
    public void Gray16_Box_Resize_Rounds_Every_Adjacent_Midpoint_Up()
    {
        for (int v = 0; v < 65535; v += 251)
        {
            var image = new RasterImage(2, 1, PixelFormat.Gray16);
            image.SetPixel64(0, 0, new Rgba64Color((ushort)v, (ushort)v, (ushort)v, 65535));
            image.SetPixel64(1, 0, new Rgba64Color((ushort)(v + 1), (ushort)(v + 1), (ushort)(v + 1), 65535));
            Assert.Equal(v + 1, image.Resize(1, 1, ResizeFilter.Box).GetPixel64(0, 0).R);
        }
    }

    // ---------------------------------------------------------------- LCh

    [Fact]
    public void Lch_Of_Neutral_Colors_Has_Zero_Chroma_And_Hue()
    {
        foreach (RgbaColor color in new[] { RgbaColor.White, RgbaColor.Black, new RgbaColor(128, 128, 128), new RgbaColor(1, 1, 1) })
        {
            CieLchColor lch = ColorSpaceConverter.ToCieLch(color);
            Assert.Equal(0.0, lch.C);
            Assert.Equal(0.0, lch.H);
        }

        CieLchColor white = ColorSpaceConverter.ToCieLch(RgbaColor.White);
        Assert.Equal(100.0, white.L, 1e-6);
        Assert.Equal(0.0, ColorSpaceConverter.ToCieLch(new Rgba64Color(65535, 65535, 65535, 65535)).C);
    }

    [Fact]
    public void Lch_With_Zero_Chroma_Ignores_The_Hue_Even_NaN()
    {
        CieLabColor lab = ColorSpaceConverter.ToCieLab(new CieLchColor(50, 0, double.NaN));
        Assert.Equal(new CieLabColor(50, 0, 0), lab);

        RgbaColor gray = ColorSpaceConverter.ToRgba(new CieLchColor(50, 0, double.NaN));
        Assert.Equal(gray.R, gray.G);
        Assert.Equal(gray.G, gray.B);
        Assert.Equal(ColorSpaceConverter.ToRgba(new CieLabColor(50, 0, 0)), gray);
        Assert.Equal(new CieLabColor(50, 0, 0), ColorSpaceConverter.ToCieLab(new CieLchColor(50, -3, 123)));
    }

    [Theory]
    [InlineData(30.0)]
    [InlineData(200.0)]
    [InlineData(-45.0)]
    public void Lch_Hue_Is_Periodic_For_Large_Finite_Angles(double hue)
    {
        CieLabColor expected = ColorSpaceConverter.ToCieLab(new CieLchColor(60, 40, hue));
        foreach (double turns in new[] { 1.0, -7.0, 1e6, -1e6 })
        {
            CieLabColor actual = ColorSpaceConverter.ToCieLab(new CieLchColor(60, 40, hue + (360.0 * turns)));
            Assert.Equal(expected.L, actual.L, 1e-9);
            Assert.Equal(expected.A, actual.A, 1e-6);
            Assert.Equal(expected.B, actual.B, 1e-6);
        }
    }
}
