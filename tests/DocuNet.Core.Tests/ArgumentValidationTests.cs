using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

/// <summary>
/// Resolutions, page sizes and encode options reject zero, negative, NaN and infinite values up front, and the
/// <see cref="RasterImage"/> buffer constructor aliases (does not copy) the caller's array, as documented.
/// </summary>
public sealed class ArgumentValidationTests
{
    public static TheoryData<double> InvalidPositiveValues => new()
    {
        0.0,
        -1.0,
        double.NaN,
        double.PositiveInfinity,
        double.NegativeInfinity,
    };

    [Theory]
    [MemberData(nameof(InvalidPositiveValues))]
    public void RasterImage_Rejects_Non_Finite_Or_Non_Positive_Dpi(double dpi)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RasterImage(1, 1, PixelFormat.Gray8, dpi, 72));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RasterImage(1, 1, PixelFormat.Gray8, 72, dpi));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RasterImage(1, 1, PixelFormat.Gray8, new byte[1], dpi, 72));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RasterImage(1, 1, PixelFormat.Gray8) { DpiX = dpi });
        Assert.Throws<ArgumentOutOfRangeException>(() => new RasterImage(1, 1, PixelFormat.Gray8) { DpiY = dpi });
    }

    [Theory]
    [MemberData(nameof(InvalidPositiveValues))]
    public void DocumentPage_Rejects_Non_Finite_Or_Non_Positive_Sizes_And_Dpi(double value)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => DocumentPage.FromVector(value, 10, _ => new RasterImage(1, 1, PixelFormat.Gray8)));
        Assert.Throws<ArgumentOutOfRangeException>(() => DocumentPage.FromVector(10, value, _ => new RasterImage(1, 1, PixelFormat.Gray8)));

        bool rendered = false;
        DocumentPage vector = DocumentPage.FromVector(10, 10, _ =>
        {
            rendered = true;
            return new RasterImage(1, 1, PixelFormat.Gray8);
        });
        Assert.Throws<ArgumentOutOfRangeException>(() => vector.RenderToRaster(value));
        Assert.False(rendered); // rejected before the rasterizer runs

        DocumentPage raster = DocumentPage.FromRaster(new RasterImage(1, 1, PixelFormat.Gray8));
        Assert.Throws<ArgumentOutOfRangeException>(() => raster.RenderToRaster(value));
    }

    [Theory]
    [MemberData(nameof(InvalidPositiveValues))]
    public void EncodeOptions_Rejects_Non_Finite_Or_Non_Positive_Render_Dpi(double dpi) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new EncodeOptions { RenderDpi = dpi });

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(101)]
    [InlineData(int.MinValue)]
    public void EncodeOptions_Rejects_Quality_Outside_1_To_100(int quality) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new EncodeOptions { Quality = quality });

    [Fact]
    public void EncodeOptions_Quality_Defaults_To_Null_So_Codecs_Use_Their_Own_Setting()
    {
        Assert.Null(EncodeOptions.Default.Quality);
        Assert.Null(new EncodeOptions().Quality);
        Assert.Equal(1, new EncodeOptions { Quality = 1 }.Quality);
        Assert.Equal(100, new EncodeOptions { Quality = 100 }.Quality);
        Assert.Null((new EncodeOptions { Quality = 50 } with { Quality = null }).Quality);
        Assert.Equal(300, new EncodeOptions { RenderDpi = 300 }.RenderDpi);
        Assert.Equal(150, EncodeOptions.Default.RenderDpi);
    }

    [Fact]
    public void RasterImage_Buffer_Constructor_Aliases_The_Callers_Array()
    {
        byte[] pixels = new byte[4];
        var image = new RasterImage(2, 2, PixelFormat.Gray8, pixels);

        pixels[0] = 200; // the caller's later write is visible through the image...
        Assert.Equal(200, image.GetPixel(0, 0).R);

        image.SetPixel(1, 1, RgbaColor.White); // ...and the image's writes land in the caller's array
        Assert.Equal(255, pixels[3]);
    }
}
