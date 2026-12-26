using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

public sealed class RasterImageTransformTests
{
    private static readonly byte[] Icc = [1, 2, 3, 4, 5];

    public static TheoryData<PixelFormat> Formats => new() { PixelFormat.Rgba32, PixelFormat.Rgb24, PixelFormat.Gray8, PixelFormat.Mono1 };

    public static TheoryData<PixelFormat, ResizeFilter> FormatsAndFilters
    {
        get
        {
            var data = new TheoryData<PixelFormat, ResizeFilter>();
            foreach (PixelFormat format in Enum.GetValues<PixelFormat>())
            {
                foreach (ResizeFilter filter in Enum.GetValues<ResizeFilter>())
                {
                    data.Add(format, filter);
                }
            }

            return data;
        }
    }

    // ---------------------------------------------------------------- Resize

    [Theory]
    [MemberData(nameof(FormatsAndFilters))]
    public void Resize_Produces_The_Requested_Size_And_Keeps_Metadata(PixelFormat format, ResizeFilter filter)
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(13, 9, format, seed: 1, dpiX: 150, dpiY: 300).WithIccProfile(Icc);

        foreach ((int w, int h) in new[] { (27, 20), (5, 4), (1, 1), (13, 9), (40, 3) })
        {
            RasterImage resized = source.Resize(w, h, filter);

            Assert.Equal(w, resized.Width);
            Assert.Equal(h, resized.Height);
            Assert.Equal(format, resized.Format);
            Assert.Equal(150, resized.DpiX);
            Assert.Equal(300, resized.DpiY);
            Assert.Equal(Icc, resized.GetIccProfileBytes());
            Assert.Equal(format.CalculateBufferSize(w, h), resized.ReadOnlyData.Length);
            AssertMono1PaddingIsZero(resized);
        }
    }

    [Theory]
    [MemberData(nameof(FormatsAndFilters))]
    public void Resize_To_The_Same_Size_Is_Lossless(PixelFormat format, ResizeFilter filter)
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(11, 7, format, seed: 2);
        if (format == PixelFormat.Rgba32)
        {
            // Make alpha opaque: un-premultiplying cannot recover the color of a (nearly) transparent pixel.
            for (int i = 3; i < source.Data.Length; i += 4)
            {
                source.Data[i] = 255;
            }
        }

        RasterImage resized = source.Resize(11, 7, filter);

        Assert.NotSame(source, resized);
        Assert.Equal(source.ReadOnlyData.ToArray(), resized.ReadOnlyData.ToArray());
    }

    [Theory]
    [MemberData(nameof(FormatsAndFilters))]
    public void Resize_Of_A_Solid_Image_Stays_Solid(PixelFormat format, ResizeFilter filter)
    {
        var color = new RgbaColor(200, 60, 30, 255);
        RasterImage source = Solid(10, 6, format, color);
        RgbaColor expected = source.GetPixel(0, 0);

        foreach ((int w, int h) in new[] { (23, 17), (3, 2), (7, 11) })
        {
            RasterImage resized = source.Resize(w, h, filter);
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    Assert.Equal(expected, resized.GetPixel(x, y));
                }
            }
        }
    }

    [Theory]
    [InlineData(ResizeFilter.Box)]
    [InlineData(ResizeFilter.Bilinear)]
    [InlineData(ResizeFilter.Bicubic)]
    [InlineData(ResizeFilter.Lanczos3)]
    public void Downscaling_A_Checkerboard_Averages_Instead_Of_Aliasing(ResizeFilter filter)
    {
        // A 1-pixel checkerboard shrunk 4x must turn mid gray everywhere: an aliasing resampler would pick black or white.
        var source = new RasterImage(64, 64, PixelFormat.Gray8);
        for (int y = 0; y < 64; y++)
        {
            for (int x = 0; x < 64; x++)
            {
                source.GetRowSpan(y)[x] = ((x + y) & 1) == 0 ? (byte)0 : (byte)255;
            }
        }

        RasterImage resized = source.Resize(16, 16, filter);

        foreach (byte value in resized.ReadOnlyData)
        {
            Assert.InRange(value, 118, 138);
        }
    }

    [Fact]
    public void Box_Downscale_Is_An_Exact_Area_Average()
    {
        var source = new RasterImage(4, 2, PixelFormat.Gray8);
        byte[] values = [0, 100, 200, 40, 20, 60, 80, 120];
        values.CopyTo(source.Data);

        RasterImage resized = source.Resize(2, 1, ResizeFilter.Box);

        Assert.Equal([45, 110], resized.ReadOnlyData.ToArray()); // (0+100+20+60)/4, (200+40+80+120)/4
    }

    [Fact]
    public void NearestNeighbor_Upscale_Replicates_Pixels()
    {
        var source = new RasterImage(2, 2, PixelFormat.Gray8);
        byte[] values = [10, 20, 30, 40];
        values.CopyTo(source.Data);

        RasterImage resized = source.Resize(4, 4, ResizeFilter.NearestNeighbor);

        Assert.Equal(
            [10, 10, 20, 20, 10, 10, 20, 20, 30, 30, 40, 40, 30, 30, 40, 40],
            resized.ReadOnlyData.ToArray());
    }

    [Fact]
    public void NearestNeighbor_Mono1_Copies_Bits()
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(9, 5, PixelFormat.Mono1, seed: 3);

        RasterImage resized = source.Resize(18, 10, ResizeFilter.NearestNeighbor);

        for (int y = 0; y < 10; y++)
        {
            for (int x = 0; x < 18; x++)
            {
                Assert.Equal(source.GetPixel(x / 2, y / 2), resized.GetPixel(x, y));
            }
        }

        AssertMono1PaddingIsZero(resized);
    }

    [Theory]
    [InlineData(ResizeFilter.Bilinear)]
    [InlineData(ResizeFilter.Bicubic)]
    [InlineData(ResizeFilter.Lanczos3)]
    [InlineData(ResizeFilter.Box)]
    public void Upscaling_Interpolates_Smoothly_Between_Neighbors(ResizeFilter filter)
    {
        var source = new RasterImage(2, 1, PixelFormat.Gray8);
        source.Data[0] = 0;
        source.Data[1] = 200;

        RasterImage resized = source.Resize(8, 1, filter);
        ReadOnlySpan<byte> pixels = resized.ReadOnlyData;

        // Transitions smoothly from dark on the left to bright on the right.
        Assert.True(pixels[0] < 50);
        Assert.True(pixels[7] > 150);
        if (filter == ResizeFilter.Box)
        {
            // A radius-0.5 box kernel at an integer 4x upscale replicates each source pixel exactly.
            Assert.Equal(new byte[] { 0, 0, 0, 0, 200, 200, 200, 200 }, pixels.ToArray());
        }
        else
        {
            // Interpolating filters must produce genuinely blended intermediate values between 0 and 200.
            Assert.InRange(pixels[3], 1, 199);
            Assert.InRange(pixels[4], 1, 199);
            Assert.True(pixels[4] > pixels[3]);
            if (filter == ResizeFilter.Bilinear)
            {
                for (int i = 1; i < 8; i++)
                {
                    Assert.True(pixels[i] >= pixels[i - 1]);
                }

                Assert.True(pixels[2] > 0 && pixels[5] < 200);
            }
        }
    }

    [Theory]
    [InlineData(ResizeFilter.Bilinear)]
    [InlineData(ResizeFilter.Bicubic)]
    [InlineData(ResizeFilter.Lanczos3)]
    [InlineData(ResizeFilter.Box)]
    public void Rgba32_Resizing_Uses_Premultiplied_Alpha(ResizeFilter filter)
    {
        // Opaque red next to fully transparent green: the green must not bleed into the red's color.
        var source = new RasterImage(8, 4, PixelFormat.Rgba32);
        for (int y = 0; y < 4; y++)
        {
            for (int x = 0; x < 8; x++)
            {
                source.SetPixel(x, y, x < 4 ? new RgbaColor(255, 0, 0, 255) : new RgbaColor(0, 255, 0, 0));
            }
        }

        foreach ((int w, int h) in new[] { (3, 2), (16, 8), (5, 4) })
        {
            RasterImage resized = source.Resize(w, h, filter);
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    RgbaColor pixel = resized.GetPixel(x, y);
                    if (pixel.A == 0)
                    {
                        Assert.Equal(RgbaColor.Transparent, pixel);
                    }
                    else
                    {
                        Assert.Equal(0, pixel.G);
                        Assert.Equal(0, pixel.B);
                        Assert.True(pixel.R >= 250, $"{filter} {w}x{h} at ({x},{y}) gave {pixel}");
                    }
                }
            }

            // The edge was blended: some pixels are partially transparent (a box upscale replicates pixels instead).
            if (filter != ResizeFilter.Box || w < 8)
            {
                Assert.Contains(Enumerable.Range(0, w), x => resized.GetPixel(x, 0).A is > 0 and < 255);
            }
        }
    }

    [Fact]
    public void Mono1_Filtered_Resize_Thresholds_The_Resampled_Gray()
    {
        // Left half white, right half black: a smooth downscale keeps the halves and the padding stays zero.
        var source = new RasterImage(20, 6, PixelFormat.Mono1);
        for (int y = 0; y < 6; y++)
        {
            for (int x = 0; x < 10; x++)
            {
                source.SetPixel(x, y, RgbaColor.White);
            }
        }

        foreach (ResizeFilter filter in new[] { ResizeFilter.Bilinear, ResizeFilter.Bicubic, ResizeFilter.Lanczos3, ResizeFilter.Box })
        {
            RasterImage resized = source.Resize(5, 3, filter);
            for (int y = 0; y < 3; y++)
            {
                Assert.Equal(RgbaColor.White, resized.GetPixel(0, y));
                Assert.Equal(RgbaColor.White, resized.GetPixel(1, y));
                Assert.Equal(RgbaColor.Black, resized.GetPixel(3, y));
                Assert.Equal(RgbaColor.Black, resized.GetPixel(4, y));
            }

            AssertMono1PaddingIsZero(resized);
        }
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Resize_By_Scale_Rounds_Away_From_Zero(PixelFormat format)
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(15, 9, format, seed: 4, dpiX: 96, dpiY: 96);

        RasterImage half = source.Resize(0.5);
        Assert.Equal(8, half.Width); // 7.5 -> 8
        Assert.Equal(5, half.Height); // 4.5 -> 5
        Assert.Equal(96, half.DpiX);

        RasterImage doubled = source.Resize(2.0, ResizeFilter.Bilinear);
        Assert.Equal(30, doubled.Width);
        Assert.Equal(18, doubled.Height);

        RasterImage tiny = source.Resize(0.0001, ResizeFilter.Box);
        Assert.Equal(1, tiny.Width);
        Assert.Equal(1, tiny.Height);
    }

    [Fact]
    public void Resize_Rejects_Invalid_Arguments()
    {
        var image = new RasterImage(4, 4, PixelFormat.Rgb24);

        Assert.Equal("width", Assert.Throws<ArgumentOutOfRangeException>(() => image.Resize(0, 4)).ParamName);
        Assert.Equal("height", Assert.Throws<ArgumentOutOfRangeException>(() => image.Resize(4, -1)).ParamName);
        Assert.Equal("filter", Assert.Throws<ArgumentOutOfRangeException>(() => image.Resize(4, 4, (ResizeFilter)99)).ParamName);
        Assert.Equal("filter", Assert.Throws<ArgumentOutOfRangeException>(() => image.Resize(2.0, (ResizeFilter)(-1))).ParamName);
        foreach (double scale in new[] { 0.0, -1.0, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            Assert.Equal("scale", Assert.Throws<ArgumentOutOfRangeException>(() => image.Resize(scale)).ParamName);
        }

        // Sizes whose pixel buffer would overflow are rejected up front, before allocating anything.
        Assert.Throws<ArgumentOutOfRangeException>(() => image.Resize(int.MaxValue, int.MaxValue));
        Assert.Throws<ArgumentOutOfRangeException>(() => image.Resize(1 << 20, 1 << 20));
        Assert.Equal("scale", Assert.Throws<ArgumentOutOfRangeException>(() => image.Resize(1e300)).ParamName);
        Assert.Throws<ArgumentOutOfRangeException>(() => image.Resize(1e9));
    }

    // ---------------------------------------------------------------- ResizeToFit

    [Theory]
    [MemberData(nameof(Formats))]
    public void ResizeToFit_Keeps_The_Aspect_Ratio(PixelFormat format)
    {
        RasterImage landscape = RasterImageRotationTests.CreateRandom(400, 200, format, seed: 5).WithIccProfile(Icc);
        RasterImage portrait = RasterImageRotationTests.CreateRandom(90, 300, format, seed: 6);

        RasterImage fitLandscape = landscape.ResizeToFit(100, 100);
        Assert.Equal((100, 50), (fitLandscape.Width, fitLandscape.Height));
        Assert.Equal(Icc, fitLandscape.GetIccProfileBytes());

        RasterImage fitPortrait = portrait.ResizeToFit(100, 100, ResizeFilter.Bilinear);
        Assert.Equal((30, 100), (fitPortrait.Width, fitPortrait.Height));

        // Height-limited landscape box.
        RasterImage box = landscape.ResizeToFit(1000, 50, ResizeFilter.Box);
        Assert.Equal((100, 50), (box.Width, box.Height));

        // An extreme ratio still keeps at least one pixel on the short side.
        RasterImage sliver = landscape.ResizeToFit(3, 3);
        Assert.Equal((3, 2), (sliver.Width, sliver.Height));
        RasterImage line = RasterImageRotationTests.CreateRandom(1000, 2, format, seed: 7).ResizeToFit(10, 10);
        Assert.Equal((10, 1), (line.Width, line.Height));
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void ResizeToFit_Only_Upscales_When_Allowed(PixelFormat format)
    {
        RasterImage small = RasterImageRotationTests.CreateRandom(40, 20, format, seed: 8, dpiX: 200, dpiY: 100).WithIccProfile(Icc);

        RasterImage copy = small.ResizeToFit(100, 100);
        Assert.NotSame(small, copy);
        RasterImageRotationTests.AssertSameImage(small, copy);
        Assert.Equal(Icc, copy.GetIccProfileBytes());
        copy.Data[0] ^= 0xFF;
        Assert.NotEqual(small.ReadOnlyData[0], copy.ReadOnlyData[0]);

        RasterImage enlarged = small.ResizeToFit(100, 100, ResizeFilter.Bicubic, allowUpscale: true);
        Assert.Equal((100, 50), (enlarged.Width, enlarged.Height));
        Assert.Equal(200, enlarged.DpiX);

        RasterImage exact = small.ResizeToFit(40, 20, allowUpscale: true);
        Assert.Equal((40, 20), (exact.Width, exact.Height));
    }

    [Fact]
    public void ResizeToFit_Rejects_Invalid_Arguments()
    {
        var image = new RasterImage(4, 4, PixelFormat.Gray8);

        Assert.Equal("maxWidth", Assert.Throws<ArgumentOutOfRangeException>(() => image.ResizeToFit(0, 4)).ParamName);
        Assert.Equal("maxHeight", Assert.Throws<ArgumentOutOfRangeException>(() => image.ResizeToFit(4, -3)).ParamName);
        Assert.Equal("filter", Assert.Throws<ArgumentOutOfRangeException>(() => image.ResizeToFit(4, 4, (ResizeFilter)42)).ParamName);
    }

    // ---------------------------------------------------------------- Crop

    [Theory]
    [MemberData(nameof(Formats))]
    public void Crop_Copies_The_Region_And_Keeps_Metadata(PixelFormat format)
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(23, 11, format, seed: 9, dpiX: 120, dpiY: 240).WithIccProfile(Icc);

        foreach ((int x, int y, int w, int h) in new[] { (0, 0, 23, 11), (3, 2, 10, 5), (1, 0, 22, 11), (22, 10, 1, 1), (5, 4, 17, 7), (8, 1, 8, 3) })
        {
            RasterImage cropped = source.Crop(x, y, w, h);

            Assert.Equal((w, h), (cropped.Width, cropped.Height));
            Assert.Equal(format, cropped.Format);
            Assert.Equal(120, cropped.DpiX);
            Assert.Equal(240, cropped.DpiY);
            Assert.Equal(Icc, cropped.GetIccProfileBytes());
            for (int cy = 0; cy < h; cy++)
            {
                for (int cx = 0; cx < w; cx++)
                {
                    Assert.Equal(source.GetPixel(x + cx, y + cy), cropped.GetPixel(cx, cy));
                }
            }

            AssertMono1PaddingIsZero(cropped);
        }
    }

    [Fact]
    public void Mono1_Crop_Handles_Every_Bit_Offset_And_Zeroes_Padding()
    {
        // All-white source with garbage in its own padding: the crop must still leave the result's padding zero.
        var source = new RasterImage(37, 3, PixelFormat.Mono1);
        source.Data.Fill(0xFF);
        RasterImage noisy = RasterImageRotationTests.CreateRandom(37, 3, PixelFormat.Mono1, seed: 10);

        for (int x = 0; x < 37; x++)
        {
            for (int w = 1; x + w <= 37; w += 3)
            {
                RasterImage cropped = source.Crop(x, 1, w, 2);
                AssertMono1PaddingIsZero(cropped);
                Assert.Equal(RgbaColor.White, cropped.GetPixel(w - 1, 1));

                RasterImage noisyCrop = noisy.Crop(x, 0, w, 3);
                AssertMono1PaddingIsZero(noisyCrop);
                for (int cy = 0; cy < 3; cy++)
                {
                    for (int cx = 0; cx < w; cx++)
                    {
                        Assert.Equal(noisy.GetPixel(x + cx, cy), noisyCrop.GetPixel(cx, cy));
                    }
                }
            }
        }
    }

    [Fact]
    public void Crop_Rejects_Regions_Outside_The_Image()
    {
        var image = new RasterImage(10, 8, PixelFormat.Rgba32);

        Assert.Equal("x", Assert.Throws<ArgumentOutOfRangeException>(() => image.Crop(-1, 0, 1, 1)).ParamName);
        Assert.Equal("y", Assert.Throws<ArgumentOutOfRangeException>(() => image.Crop(0, -1, 1, 1)).ParamName);
        Assert.Equal("x", Assert.Throws<ArgumentOutOfRangeException>(() => image.Crop(10, 0, 1, 1)).ParamName);
        Assert.Equal("y", Assert.Throws<ArgumentOutOfRangeException>(() => image.Crop(0, 8, 1, 1)).ParamName);
        Assert.Equal("width", Assert.Throws<ArgumentOutOfRangeException>(() => image.Crop(0, 0, 0, 1)).ParamName);
        Assert.Equal("height", Assert.Throws<ArgumentOutOfRangeException>(() => image.Crop(0, 0, 1, 0)).ParamName);
        Assert.Equal("width", Assert.Throws<ArgumentOutOfRangeException>(() => image.Crop(5, 0, 6, 1)).ParamName);
        Assert.Equal("height", Assert.Throws<ArgumentOutOfRangeException>(() => image.Crop(0, 3, 1, 6)).ParamName);

        // x + width would overflow int: still rejected cleanly.
        Assert.Equal("width", Assert.Throws<ArgumentOutOfRangeException>(() => image.Crop(9, 0, int.MaxValue, 1)).ParamName);
        Assert.Equal("height", Assert.Throws<ArgumentOutOfRangeException>(() => image.Crop(0, 7, 1, int.MaxValue)).ParamName);
    }

    // ---------------------------------------------------------------- Trim

    [Theory]
    [MemberData(nameof(Formats))]
    public void Trim_Removes_A_Uniform_Border(PixelFormat format)
    {
        RasterImage image = Solid(20, 15, format, RgbaColor.White, dpiX: 300, dpiY: 150).WithIccProfile(Icc);
        image.SetPixel(4, 3, RgbaColor.Black);
        image.SetPixel(12, 9, RgbaColor.Black);

        RasterImage trimmed = image.Trim();

        Assert.Equal((9, 7), (trimmed.Width, trimmed.Height));
        Assert.Equal(format, trimmed.Format);
        Assert.Equal(300, trimmed.DpiX);
        Assert.Equal(150, trimmed.DpiY);
        Assert.Equal(Icc, trimmed.GetIccProfileBytes());
        Assert.Equal(RgbaColor.Black, trimmed.GetPixel(0, 0));
        Assert.Equal(RgbaColor.Black, trimmed.GetPixel(8, 6));
        Assert.Equal(image.GetPixel(5, 3), trimmed.GetPixel(1, 0));
        AssertMono1PaddingIsZero(trimmed);
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Trim_Of_A_Uniform_Image_Returns_A_Copy(PixelFormat format)
    {
        RasterImage image = Solid(6, 4, format, new RgbaColor(255, 255, 255, 255)).WithIccProfile(Icc);

        RasterImage trimmed = image.Trim();

        Assert.NotSame(image, trimmed);
        RasterImageRotationTests.AssertSameImage(image, trimmed);
        Assert.Equal(Icc, trimmed.GetIccProfileBytes());

        // A background that matches nothing removes nothing either.
        RasterImageRotationTests.AssertSameImage(image, image.Trim(0, RgbaColor.Black));
    }

    [Fact]
    public void Trim_Uses_A_Custom_Background_Color()
    {
        RasterImage image = Solid(10, 10, PixelFormat.Rgb24, new RgbaColor(0, 0, 255));
        for (int y = 0; y < 10; y++)
        {
            for (int x = 0; x < 3; x++)
            {
                image.SetPixel(x, y, RgbaColor.White); // white strip on the left; the top-left pixel is white
            }
        }

        // Default background (top-left = white) trims only the white strip.
        RasterImage byCorner = image.Trim();
        Assert.Equal((7, 10), (byCorner.Width, byCorner.Height));

        // An explicit blue background trims the blue on the right instead, leaving the white strip.
        RasterImage byBlue = image.Trim(backgroundColor: new RgbaColor(0, 0, 255));
        Assert.Equal((3, 10), (byBlue.Width, byBlue.Height));
        Assert.Equal(RgbaColor.White, byBlue.GetPixel(2, 5));
    }

    [Fact]
    public void Trim_Fuzz_Uses_Normalized_Euclidean_Distance()
    {
        // Background 200 gray (RGB), with a 205-gray noisy border ring and a black center pixel.
        RasterImage image = Solid(9, 9, PixelFormat.Rgb24, new RgbaColor(200, 200, 200));
        for (int i = 1; i < 8; i++)
        {
            image.SetPixel(i, 1, new RgbaColor(205, 205, 205));
            image.SetPixel(i, 7, new RgbaColor(205, 205, 205));
            image.SetPixel(1, i, new RgbaColor(205, 205, 205));
            image.SetPixel(7, i, new RgbaColor(205, 205, 205));
        }

        image.SetPixel(4, 4, RgbaColor.Black);

        // Exact: only the outermost ring goes. Distance of the noise = sqrt(3*25 / (3*255²)) = 5/255 ≈ 1.96 %.
        Assert.Equal(7, image.Trim().Width);
        Assert.Equal(7, image.Trim(1.9).Width);
        Assert.Equal(1, image.Trim(1.97).Width);
        Assert.Equal(1, image.Trim(50).Height);

        // 100 % matches everything: a uniform image, so a copy comes back.
        Assert.Equal(9, image.Trim(100).Width);
    }

    [Fact]
    public void Trim_Treats_All_Fully_Transparent_Rgba32_Pixels_As_Matching()
    {
        var image = new RasterImage(10, 8, PixelFormat.Rgba32);
        for (int y = 0; y < image.Height; y++)
        {
            for (int x = 0; x < image.Width; x++)
            {
                // Varying hidden RGB channels under alpha = 0 (common in exported PNGs).
                image.SetPixel(x, y, new RgbaColor((byte)((x * 29) % 256), (byte)((y * 41) % 256), (byte)(((x + y) * 17) % 256), 0));
            }
        }

        // Opaque 4x3 content at (3, 2)..(6, 4).
        for (int y = 2; y < 5; y++)
        {
            for (int x = 3; x < 7; x++)
            {
                image.SetPixel(x, y, new RgbaColor(100, 150, 200, 255));
            }
        }

        RasterImage trimmedDefault = image.Trim();
        Assert.Equal((4, 3), (trimmedDefault.Width, trimmedDefault.Height));
        Assert.Equal(new RgbaColor(100, 150, 200, 255), trimmedDefault.GetPixel(0, 0));

        RasterImage trimmedExplicit = image.Trim(0, RgbaColor.Transparent);
        RasterImageRotationTests.AssertSameImage(trimmedDefault, trimmedExplicit);

        // An opaque background must not match transparent border pixels.
        RasterImage trimmedOpaqueBg = image.Trim(0, RgbaColor.White);
        Assert.Equal((10, 8), (trimmedOpaqueBg.Width, trimmedOpaqueBg.Height));
    }

    [Fact]
    public void Trim_Fuzz_On_Rgba32_Includes_Alpha_And_Gray_Uses_Gray_Distance()
    {
        RasterImage rgba = Solid(5, 5, PixelFormat.Rgba32, new RgbaColor(10, 20, 30, 255));
        rgba.SetPixel(0, 2, new RgbaColor(10, 20, 30, 235)); // alpha differs by 20: distance sqrt(400 / (4*255²)) = 10/255
        rgba.SetPixel(2, 2, RgbaColor.White);
        Assert.Equal(3, rgba.Trim(3.9, new RgbaColor(10, 20, 30, 255)).Width); // columns 0 .. 2 remain
        Assert.Equal(1, rgba.Trim(4.0, new RgbaColor(10, 20, 30, 255)).Width);

        RasterImage gray = Solid(5, 5, PixelFormat.Gray8, new RgbaColor(100, 100, 100));
        gray.SetPixel(0, 0, new RgbaColor(110, 110, 110));
        gray.SetPixel(2, 2, RgbaColor.Black);
        // Background taken from (0, 0) = 110: the 100 border differs by 10/255 ≈ 3.92 %.
        Assert.Equal(5, gray.Trim(3.9).Width);
        Assert.Equal(1, gray.Trim(3.93).Width);
    }

    [Theory]
    [InlineData(-0.1)]
    [InlineData(100.1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Trim_Rejects_Invalid_Fuzz(double fuzz)
    {
        var image = new RasterImage(2, 2, PixelFormat.Gray8);
        Assert.Equal("fuzzPercent", Assert.Throws<ArgumentOutOfRangeException>(() => image.Trim(fuzz)).ParamName);
    }

    // ---------------------------------------------------------------- Density / resample / strip

    [Theory]
    [MemberData(nameof(Formats))]
    public void WithResolution_Changes_Only_The_Metadata(PixelFormat format)
    {
        RasterImage image = RasterImageRotationTests.CreateRandom(12, 7, format, seed: 11).WithIccProfile(Icc);

        RasterImage both = image.WithResolution(300, 150);
        Assert.Equal((300.0, 150.0), (both.DpiX, both.DpiY));
        Assert.Equal(image.ReadOnlyData.ToArray(), both.ReadOnlyData.ToArray());
        Assert.Equal(Icc, both.GetIccProfileBytes());
        Assert.Equal(72.0, image.DpiX);

        both.Data[0] ^= 0xFF;
        Assert.NotEqual(image.ReadOnlyData[0], both.ReadOnlyData[0]);

        RasterImage single = image.WithResolution(96);
        Assert.Equal((96.0, 96.0), (single.DpiX, single.DpiY));
        Assert.Equal(12 * 72.0 / 96, single.WidthPoints, 9);
    }

    [Fact]
    public void WithResolution_Rejects_Invalid_Dpi()
    {
        var image = new RasterImage(2, 2, PixelFormat.Gray8);
        foreach (double dpi in new[] { 0.0, -72.0, double.NaN, double.PositiveInfinity })
        {
            Assert.Equal("dpi", Assert.Throws<ArgumentOutOfRangeException>(() => image.WithResolution(dpi)).ParamName);
            Assert.Equal("dpiX", Assert.Throws<ArgumentOutOfRangeException>(() => image.WithResolution(dpi, 72)).ParamName);
            Assert.Equal("dpiY", Assert.Throws<ArgumentOutOfRangeException>(() => image.WithResolution(72, dpi)).ParamName);
            Assert.Equal("dpi", Assert.Throws<ArgumentOutOfRangeException>(() => image.Resample(dpi)).ParamName);
            Assert.Equal("dpiX", Assert.Throws<ArgumentOutOfRangeException>(() => image.Resample(dpi, 72)).ParamName);
            Assert.Equal("dpiY", Assert.Throws<ArgumentOutOfRangeException>(() => image.Resample(72, dpi)).ParamName);
        }
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Resample_Scales_Pixels_And_Keeps_The_Physical_Size(PixelFormat format)
    {
        RasterImage image = RasterImageRotationTests.CreateRandom(30, 20, format, seed: 12, dpiX: 300, dpiY: 300).WithIccProfile(Icc);

        RasterImage resampled = image.Resample(150);
        Assert.Equal((15, 10), (resampled.Width, resampled.Height));
        Assert.Equal((150.0, 150.0), (resampled.DpiX, resampled.DpiY));
        Assert.Equal(image.WidthPoints, resampled.WidthPoints, 9);
        Assert.Equal(image.HeightPoints, resampled.HeightPoints, 9);
        Assert.Equal(format, resampled.Format);
        Assert.Equal(Icc, resampled.GetIccProfileBytes());
        AssertMono1PaddingIsZero(resampled);

        RasterImage anisotropic = image.Resample(600, 100, ResizeFilter.Bilinear);
        Assert.Equal((60, 7), (anisotropic.Width, anisotropic.Height)); // 20 * 100/300 = 6.67 -> 7
        Assert.Equal((600.0, 100.0), (anisotropic.DpiX, anisotropic.DpiY));

        RasterImage tiny = image.Resample(0.001, ResizeFilter.Box);
        Assert.Equal((1, 1), (tiny.Width, tiny.Height));
    }

    [Fact]
    public void Resample_Rejects_Overflow_And_Undefined_Filters()
    {
        var image = new RasterImage(100, 100, PixelFormat.Gray8, 1e-300, 1e-300);

        Assert.Equal("dpiX", Assert.Throws<ArgumentOutOfRangeException>(() => image.Resample(1e300, 1)).ParamName);
        Assert.Equal("dpiY", Assert.Throws<ArgumentOutOfRangeException>(() => image.Resample(1e-300, 1e300)).ParamName);
        Assert.Equal("filter", Assert.Throws<ArgumentOutOfRangeException>(() => image.Resample(72, (ResizeFilter)7)).ParamName);
    }

    [Fact]
    public void Strip_Removes_The_Icc_Profile_And_Copies_The_Pixels()
    {
        RasterImage image = RasterImageRotationTests.CreateRandom(5, 5, PixelFormat.Rgb24, seed: 13, dpiX: 200, dpiY: 100).WithIccProfile(Icc);

        RasterImage stripped = image.Strip();

        Assert.False(stripped.HasIccProfile);
        Assert.True(image.HasIccProfile);
        RasterImageRotationTests.AssertSameImage(image, stripped);
        stripped.Data[0] ^= 0xFF;
        Assert.NotEqual(image.ReadOnlyData[0], stripped.ReadOnlyData[0]);
    }

    // ---------------------------------------------------------------- Dithering

    [Theory]
    [InlineData(PixelFormat.Gray8)]
    [InlineData(PixelFormat.Rgb24)]
    [InlineData(PixelFormat.Rgba32)]
    public void FloydSteinberg_Mid_Gray_Produces_Balanced_Black_And_White(PixelFormat format)
    {
        RasterImage gray = Solid(64, 64, format, new RgbaColor(128, 128, 128));

        RasterImage dithered = gray.ConvertTo(PixelFormat.Mono1, DitherMode.FloydSteinberg);

        Assert.Equal(PixelFormat.Mono1, dithered.Format);
        int white = CountWhite(dithered);
        Assert.InRange(white, (64 * 64 / 2) - 64, (64 * 64 / 2) + 64);

        // Without dithering the same image thresholds to solid white.
        Assert.Equal(64 * 64, CountWhite(gray.ConvertTo(PixelFormat.Mono1, DitherMode.None)));
        AssertMono1PaddingIsZero(dithered);
    }

    [Fact]
    public void FloydSteinberg_Preserves_Average_Brightness_And_Solid_Colors()
    {
        RasterImage quarter = Solid(61, 40, PixelFormat.Gray8, new RgbaColor(64, 64, 64));
        double fraction = CountWhite(quarter.ConvertTo(PixelFormat.Mono1, DitherMode.FloydSteinberg)) / (61.0 * 40);
        Assert.InRange(fraction, 0.22, 0.28);

        RasterImage black = Solid(13, 5, PixelFormat.Rgb24, RgbaColor.Black);
        RasterImage white = Solid(13, 5, PixelFormat.Rgb24, RgbaColor.White);
        Assert.Equal(0, CountWhite(black.ConvertTo(PixelFormat.Mono1, DitherMode.FloydSteinberg)));
        RasterImage whiteDithered = white.ConvertTo(PixelFormat.Mono1, DitherMode.FloydSteinberg);
        Assert.Equal(13 * 5, CountWhite(whiteDithered));
        AssertMono1PaddingIsZero(whiteDithered);
        Assert.Equal(white.ConvertTo(PixelFormat.Mono1).ReadOnlyData.ToArray(), whiteDithered.ReadOnlyData.ToArray());
    }

    [Fact]
    public void Dithered_ConvertTo_Matches_Plain_ConvertTo_When_Not_Dithering()
    {
        RasterImage image = RasterImageRotationTests.CreateRandom(17, 9, PixelFormat.Rgba32, seed: 14).WithIccProfile(Icc);

        foreach (PixelFormat target in Enum.GetValues<PixelFormat>())
        {
            RasterImageRotationTests.AssertSameImage(image.ConvertTo(target, 100), image.ConvertTo(target, DitherMode.None, 100));
            if (target != PixelFormat.Mono1)
            {
                RasterImageRotationTests.AssertSameImage(image.ConvertTo(target), image.ConvertTo(target, DitherMode.FloydSteinberg));
            }
        }

        RasterImage mono = RasterImageRotationTests.CreateRandom(17, 9, PixelFormat.Mono1, seed: 15);
        RasterImageRotationTests.AssertSameImage(mono, mono.ConvertTo(PixelFormat.Mono1, DitherMode.FloydSteinberg));
    }

    [Fact]
    public void Dithered_ConvertTo_Keeps_Gray_Icc_Profiles_Only()
    {
        RasterImage gray = Solid(4, 4, PixelFormat.Gray8, RgbaColor.White).WithIccProfile(Icc);
        RasterImage rgb = Solid(4, 4, PixelFormat.Rgb24, RgbaColor.White, dpiX: 200, dpiY: 100).WithIccProfile(Icc);

        Assert.Equal(Icc, gray.ConvertTo(PixelFormat.Mono1, DitherMode.FloydSteinberg).GetIccProfileBytes());
        RasterImage fromRgb = rgb.ConvertTo(PixelFormat.Mono1, DitherMode.FloydSteinberg);
        Assert.False(fromRgb.HasIccProfile);
        Assert.Equal((200.0, 100.0), (fromRgb.DpiX, fromRgb.DpiY));
    }

    [Fact]
    public void Dithered_ConvertTo_Rejects_Undefined_Enums()
    {
        var image = new RasterImage(2, 2, PixelFormat.Gray8);

        Assert.Equal("dither", Assert.Throws<ArgumentOutOfRangeException>(() => image.ConvertTo(PixelFormat.Mono1, (DitherMode)99)).ParamName);
        Assert.Equal("targetFormat", Assert.Throws<ArgumentOutOfRangeException>(
            () => image.ConvertTo((PixelFormat)99, DitherMode.FloydSteinberg)).ParamName);
    }

    // ---------------------------------------------------------------- Review regressions

    [Theory]
    [InlineData(ResizeFilter.Bicubic)]
    [InlineData(ResizeFilter.Lanczos3)]
    public void Rgba32_Alpha_Overshoot_Does_Not_Brighten_The_Color(ResizeFilter filter)
    {
        // Ringing pushes the resampled alpha past 255 next to the transparent edge; the color must not brighten.
        var foreground = new RgbaColor(100, 75, 50, 255);
        var source = new RasterImage(8, 1, PixelFormat.Rgba32);
        for (int x = 0; x < 8; x++)
        {
            source.SetPixel(x, 0, x < 3 ? RgbaColor.Transparent : foreground);
        }

        RasterImage resized = source.Resize(32, 1, filter);

        for (int x = 0; x < 32; x++)
        {
            RgbaColor pixel = resized.GetPixel(x, 0);
            Assert.True(pixel.R <= 100 && pixel.G <= 75 && pixel.B <= 50, $"{filter} at {x} brightened to {pixel}");
            if (pixel.A > 0)
            {
                Assert.Equal((100, 75, 50), (pixel.R, pixel.G, pixel.B));
            }
        }

        Assert.Equal(foreground, resized.GetPixel(31, 0));
    }

    [Fact]
    public void Opposite_Axis_Resize_Uses_A_Small_Working_Buffer()
    {
        // Horizontal-first would need a 20,000 x 200,000 ring; vertical-first needs one column.
        var source = new RasterImage(1, 20_000, PixelFormat.Gray8);
        long sum = 0;
        for (int y = 0; y < 20_000; y++)
        {
            source.Data[y] = (byte)(y % 251);
            sum += y % 251;
        }

        RasterImage resized = source.Resize(200_000, 1, ResizeFilter.Box);

        Assert.Equal((200_000, 1), (resized.Width, resized.Height));
        byte expected = (byte)(((2 * sum) + 20_000) / (2 * 20_000)); // the column mean, rounded half up
        Assert.All(resized.ReadOnlyData.ToArray(), b => Assert.Equal(expected, b));
    }

    [Theory]
    [MemberData(nameof(FormatsAndFilters))]
    public void Mixed_Axis_Resize_Matches_On_Both_Pass_Orders(PixelFormat format, ResizeFilter filter)
    {
        // A column stretched into a row: every destination pixel is the column resampled to one pixel.
        RasterImage column = RasterImageRotationTests.CreateRandom(1, 37, format, seed: 21);
        RasterImage single = column.Resize(1, 1, filter);
        RasterImage row = column.Resize(50, 1, filter);
        for (int x = 0; x < 50; x++)
        {
            Assert.Equal(single.GetPixel(0, 0), row.GetPixel(x, 0));
        }

        AssertMono1PaddingIsZero(row);
        if (filter == ResizeFilter.NearestNeighbor)
        {
            // Point sampling has no pass order, and its half-pixel ties are not symmetric under rotation.
            return;
        }

        // 12x60 -> 40x3 runs vertical first with more source columns than ring slots (exercising vertical ring slot
        // reuse); its 90-degree rotation (60x12 -> 3x40) runs horizontal first. Box sums are exact integers, so both
        // orders agree exactly; the other filters agree to within rounding.
        RasterImage source = RasterImageRotationTests.CreateRandom(12, 60, format, seed: 22);
        RasterImage direct = source.Resize(40, 3, filter);
        RasterImage viaRotation = source.Rotate(RotationAngle.Clockwise90).Resize(3, 40, filter).Rotate(RotationAngle.Clockwise270);
        AssertMono1PaddingIsZero(direct);
        int tolerance = filter == ResizeFilter.Box ? 0 : 1;
        for (int y = 0; y < 3; y++)
        {
            for (int x = 0; x < 40; x++)
            {
                RgbaColor a = direct.GetPixel(x, y);
                RgbaColor b = viaRotation.GetPixel(x, y);
                int diff = new[] { Math.Abs(a.R - b.R), Math.Abs(a.G - b.G), Math.Abs(a.B - b.B), Math.Abs(a.A - b.A) }.Max();
                Assert.True(diff <= tolerance, $"{format} {filter} at ({x},{y}): {a} vs {b}");
            }
        }
    }

    [Fact]
    public void Mono1_Stride_Does_Not_Overflow_And_Huge_Resizes_Fail_Fast()
    {
        Assert.Equal(268_435_456, PixelFormat.Mono1.CalculateStride(int.MaxValue));
        Assert.Equal(268_435_456, PixelFormat.Mono1.CalculateStride(int.MaxValue - 6));
        Assert.Equal(268_435_455, PixelFormat.Mono1.CalculateStride(int.MaxValue - 7)); // exactly 8 * 268,435,455
        Assert.Equal(1, PixelFormat.Mono1.CalculateStride(1));
        Assert.Equal(1, PixelFormat.Mono1.CalculateStride(8));
        Assert.Equal(2, PixelFormat.Mono1.CalculateStride(9));

        var mono = new RasterImage(1, 1, PixelFormat.Mono1);
        foreach (ResizeFilter filter in Enum.GetValues<ResizeFilter>())
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => mono.Resize(int.MaxValue, 1, filter));
            Assert.Throws<ArgumentOutOfRangeException>(() => mono.Resize(1, int.MaxValue, filter));
        }

        // Rejects oversized vertical kernel before allocating the horizontal kernel.
        var wideMono = new RasterImage(2_000_000, 2, PixelFormat.Mono1);
        Assert.Throws<ArgumentOutOfRangeException>(() => wideMono.Resize(1, (Array.MaxLength / 2) + 1, ResizeFilter.Lanczos3));
    }

    [Fact]
    public void Mono1_Bilinear_Resize_Is_Symmetric_At_The_Exact_Threshold()
    {
        var source = new RasterImage(22, 1, PixelFormat.Mono1);
        source.SetPixel(19, 0, RgbaColor.White);
        var mirrored = new RasterImage(22, 1, PixelFormat.Mono1);
        mirrored.SetPixel(2, 0, RgbaColor.White);

        RasterImage resized = source.Resize(510, 1, ResizeFilter.Bilinear);
        RasterImage mirroredResized = mirrored.Resize(510, 1, ResizeFilter.Bilinear);

        Assert.Equal(RgbaColor.White, resized.GetPixel(440, 0));
        Assert.Equal(RgbaColor.White, mirroredResized.GetPixel(509 - 440, 0));
    }

    [Fact]
    public void Box_Rounds_Exact_Half_Averages_Up()
    {
        var source = new RasterImage(6, 1, PixelFormat.Gray8);
        byte[] values = [224, 77, 234, 183, 180, 225];
        values.CopyTo(source.Data);

        RasterImage resized = source.Resize(5, 1, ResizeFilter.Box);

        Assert.Equal(200, resized.ReadOnlyData[0]); // (5 * 224 + 77) / 6 = 199.5
    }

    [Fact]
    public void Box_Does_Not_Drift_Over_Long_Rows()
    {
        var source = new RasterImage(2_000_000, 1, PixelFormat.Gray8);
        source.Data.Fill(128);

        Assert.Equal(128, source.Resize(1, 1, ResizeFilter.Box).ReadOnlyData[0]);
        Assert.Equal(128, source.Resize(3, 1, ResizeFilter.Box).ReadOnlyData[2]);
    }

    [Fact]
    public void ResizeToFit_And_Trim_Copies_Zero_Mono1_Padding_Without_Touching_The_Source()
    {
        byte[] buffer = [0xFF];
        var source = new RasterImage(5, 1, PixelFormat.Mono1, buffer);

        RasterImage fitted = source.ResizeToFit(10, 10);
        Assert.Equal([0xF8], fitted.ReadOnlyData.ToArray());

        RasterImage trimmed = source.Trim();
        Assert.Equal([0xF8], trimmed.ReadOnlyData.ToArray());

        Assert.Equal(0xFF, buffer[0]);
        Assert.Equal(0xFF, source.ReadOnlyData[0]);
    }

    [Fact]
    public void Resample_With_A_Literal_Zero_Binds_To_The_Two_Dpi_Overload()
    {
        var image = new RasterImage(10, 10, PixelFormat.Gray8);

        Assert.Equal("dpiY", Assert.Throws<ArgumentOutOfRangeException>(() => image.Resample(150, 0)).ParamName);

        RasterImage resampled = image.Resample(150, ResizeFilter.NearestNeighbor);
        Assert.Equal((150.0, 150.0), (resampled.DpiX, resampled.DpiY));
        Assert.Equal((21, 21), (resampled.Width, resampled.Height)); // 10 * 150/72 = 20.8 -> 21
    }

    [Fact]
    public void FloydSteinberg_Threshold_Endpoints()
    {
        RasterImage black = Solid(13, 5, PixelFormat.Gray8, RgbaColor.Black);
        RasterImage white = Solid(13, 5, PixelFormat.Gray8, RgbaColor.White);

        // Solid white stays exact for every threshold; solid black for every positive one.
        Assert.Equal(13 * 5, CountWhite(white.ConvertTo(PixelFormat.Mono1, DitherMode.FloydSteinberg, 0)));
        Assert.Equal(13 * 5, CountWhite(white.ConvertTo(PixelFormat.Mono1, DitherMode.FloydSteinberg, 255)));
        Assert.Equal(0, CountWhite(black.ConvertTo(PixelFormat.Mono1, DitherMode.FloydSteinberg, 1)));
        Assert.Equal(0, CountWhite(black.ConvertTo(PixelFormat.Mono1, DitherMode.FloydSteinberg, 255)));

        // At threshold 0 a black pixel that received no negative error (the top-left one) meets 0 >= 0 and turns white.
        RasterImage zero = black.ConvertTo(PixelFormat.Mono1, DitherMode.FloydSteinberg, 0);
        Assert.Equal(RgbaColor.White, zero.GetPixel(0, 0));
        AssertMono1PaddingIsZero(zero);
    }

    // ---------------------------------------------------------------- Chaining

    [Fact]
    public void Transforms_Chain()
    {
        RasterImage page = Solid(400, 300, PixelFormat.Rgb24, RgbaColor.White, dpiX: 300, dpiY: 300).WithIccProfile(Icc);
        for (int y = 100; y < 200; y++)
        {
            for (int x = 50; x < 250; x++)
            {
                page.SetPixel(x, y, new RgbaColor(90, 90, 90));
            }
        }

        RasterImage result = page
            .Trim()
            .ResizeToFit(100, 100)
            .Resample(150, ResizeFilter.Bicubic)
            .Strip()
            .ConvertTo(PixelFormat.Mono1, DitherMode.FloydSteinberg);

        Assert.Equal((50, 25), (result.Width, result.Height));
        Assert.Equal(150, result.DpiX);
        Assert.False(result.HasIccProfile);
        Assert.Equal(PixelFormat.Mono1, result.Format);
    }

    // ---------------------------------------------------------------- Helpers

    private static RasterImage Solid(int width, int height, PixelFormat format, RgbaColor color, double dpiX = 72, double dpiY = 72)
    {
        var image = new RasterImage(width, height, format, dpiX, dpiY);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                image.SetPixel(x, y, color);
            }
        }

        return image;
    }

    private static int CountWhite(RasterImage mono)
    {
        int count = 0;
        for (int y = 0; y < mono.Height; y++)
        {
            for (int x = 0; x < mono.Width; x++)
            {
                count += mono.GetPixel(x, y) == RgbaColor.White ? 1 : 0;
            }
        }

        return count;
    }

    private static void AssertMono1PaddingIsZero(RasterImage image)
    {
        if (image.Format != PixelFormat.Mono1)
        {
            return;
        }

        int padBits = (image.Stride * 8) - image.Width;
        if (padBits == 0)
        {
            return;
        }

        byte mask = (byte)((1 << padBits) - 1);
        for (int y = 0; y < image.Height; y++)
        {
            Assert.Equal(0, image.GetReadOnlyRowSpan(y)[^1] & mask);
        }
    }
}
