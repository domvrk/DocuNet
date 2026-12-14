using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

public sealed class RasterImageTests
{
    [Theory]
    [InlineData(PixelFormat.Rgba32, 10, 40)]
    [InlineData(PixelFormat.Rgb24, 10, 30)]
    [InlineData(PixelFormat.Gray8, 10, 10)]
    [InlineData(PixelFormat.Mono1, 1, 1)]
    [InlineData(PixelFormat.Mono1, 8, 1)]
    [InlineData(PixelFormat.Mono1, 9, 2)]
    [InlineData(PixelFormat.Mono1, 16, 2)]
    public void CalculateStride_HandlesByteAndBitPackedFormats(PixelFormat format, int width, int expectedStride)
    {
        Assert.Equal(expectedStride, format.CalculateStride(width));
    }

    [Fact]
    public void SetAndGetPixel_RoundTripsAcrossAllFormats()
    {
        var rgba = new RasterImage(4, 2, PixelFormat.Rgba32);
        var color = new RgbaColor(120, 180, 240, 200);
        rgba.SetPixel(2, 1, color);
        Assert.Equal(color, rgba.GetPixel(2, 1));

        var mono = new RasterImage(10, 1, PixelFormat.Mono1);
        mono.SetPixel(0, 0, RgbaColor.White);
        mono.SetPixel(7, 0, RgbaColor.White);
        mono.SetPixel(8, 0, RgbaColor.White);
        mono.SetPixel(9, 0, RgbaColor.Black);

        Assert.Equal(RgbaColor.White, mono.GetPixel(0, 0));
        Assert.Equal(RgbaColor.Black, mono.GetPixel(1, 0));
        Assert.Equal(RgbaColor.White, mono.GetPixel(7, 0));
        Assert.Equal(RgbaColor.White, mono.GetPixel(8, 0));
        Assert.Equal(RgbaColor.Black, mono.GetPixel(9, 0));
        Assert.Equal(0b1000_0001, mono.ReadOnlyData[0]);
        Assert.Equal(0b1000_0000, mono.ReadOnlyData[1]);
    }

    [Fact]
    public void ConvertTo_ConvertsRgb24ToRgba32AndGray8AndMono1()
    {
        var rgb = new RasterImage(2, 1, PixelFormat.Rgb24, dpiX: 144.0, dpiY: 144.0);
        rgb.SetPixel(0, 0, RgbaColor.Black);
        rgb.SetPixel(1, 0, RgbaColor.White);

        RasterImage rgba = rgb.ConvertTo(PixelFormat.Rgba32);
        Assert.Equal(144.0, rgba.DpiX);
        Assert.Equal(new RgbaColor(0, 0, 0, 255), rgba.GetPixel(0, 0));
        Assert.Equal(new RgbaColor(255, 255, 255, 255), rgba.GetPixel(1, 0));

        RasterImage gray = rgba.ConvertTo(PixelFormat.Gray8);
        Assert.Equal(0, gray.ReadOnlyData[0]);
        Assert.Equal(255, gray.ReadOnlyData[1]);

        RasterImage mono = gray.ConvertTo(PixelFormat.Mono1);
        Assert.Equal(RgbaColor.Black, mono.GetPixel(0, 0));
        Assert.Equal(RgbaColor.White, mono.GetPixel(1, 0));
    }

    [Fact]
    public void PhysicalDimensionsInPoints_RespectDpi()
    {
        // 300 pixels at 150 DPI = 2 inches = 144 PDF points
        var img = new RasterImage(300, 150, PixelFormat.Rgb24, dpiX: 150.0, dpiY: 150.0);
        Assert.Equal(144.0, img.WidthPoints, precision: 6);
        Assert.Equal(72.0, img.HeightPoints, precision: 6);
    }
}
