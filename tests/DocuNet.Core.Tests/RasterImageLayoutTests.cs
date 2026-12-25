using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

public sealed class RasterImageLayoutTests
{
    private static readonly byte[] Icc = [9, 8, 7];
    private static readonly byte[] Xmp = "<x:xmpmeta xmlns:x='adobe:ns:meta/'/>"u8.ToArray();

    public static TheoryData<PixelFormat> Formats => new() { PixelFormat.Rgba32, PixelFormat.Rgb24, PixelFormat.Gray8, PixelFormat.Mono1 };

    public static TheoryData<PixelFormat, ResizeMode> FormatsAndModes
    {
        get
        {
            var data = new TheoryData<PixelFormat, ResizeMode>();
            foreach (PixelFormat format in Enum.GetValues<PixelFormat>())
            {
                foreach (ResizeMode mode in Enum.GetValues<ResizeMode>())
                {
                    data.Add(format, mode);
                }
            }

            return data;
        }
    }

    public static TheoryData<PixelFormat, AnchorPosition> FormatsAndAnchors
    {
        get
        {
            var data = new TheoryData<PixelFormat, AnchorPosition>();
            foreach (PixelFormat format in Enum.GetValues<PixelFormat>())
            {
                foreach (AnchorPosition anchor in Enum.GetValues<AnchorPosition>())
                {
                    data.Add(format, anchor);
                }
            }

            return data;
        }
    }

    // ---------------------------------------------------------------- Resize(ResizeOptions): sizes

    [Theory]
    [MemberData(nameof(FormatsAndModes))]
    public void Resize_Options_Produce_The_Documented_Size_And_Keep_Metadata(PixelFormat format, ResizeMode mode)
    {
        RasterImage source = Tagged(RasterImageRotationTests.CreateRandom(40, 20, format, seed: 1, dpiX: 150, dpiY: 300));

        (int Width, int Height) expectedUp = mode switch
        {
            ResizeMode.Stretch => (30, 30),
            ResizeMode.Max => (30, 15),
            ResizeMode.Min => (60, 30),
            _ => (30, 30),
        };
        (int Width, int Height) expectedNoUp = mode switch
        {
            ResizeMode.Stretch => (30, 30),
            ResizeMode.Max => (30, 15),
            ResizeMode.Min => (40, 20), // covering 30x30 would need 60x30: not allowed, so unchanged
            ResizeMode.Crop => (30, 20), // unscaled, cropped to the part of the box it covers
            _ => (30, 30),
        };

        foreach ((bool upscale, (int w, int h)) in new[] { (true, expectedUp), (false, expectedNoUp) })
        {
            RasterImage resized = source.Resize(new ResizeOptions { Width = 30, Height = 30, Mode = mode, AllowUpscale = upscale });

            Assert.Equal((w, h), (resized.Width, resized.Height));
            Assert.Equal(format, resized.Format);
            Assert.Equal(150, resized.DpiX);
            Assert.Equal(300, resized.DpiY);
            Assert.Equal(Icc, resized.GetIccProfileBytes());
            Assert.Equal(Xmp, resized.GetXmpProfileBytes());
            Assert.Equal(ExifOrientation.RightTop, resized.Orientation);
            AssertMono1PaddingIsZero(resized);
        }
    }

    [Theory]
    [MemberData(nameof(FormatsAndModes))]
    public void Resize_Options_Of_A_Small_Image_Respect_AllowUpscale(PixelFormat format, ResizeMode mode)
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(10, 5, format, seed: 2);

        RasterImage up = source.Resize(new ResizeOptions { Width = 30, Height = 30, Mode = mode });
        RasterImage noUp = source.Resize(new ResizeOptions { Width = 30, Height = 30, Mode = mode, AllowUpscale = false });

        (int, int) expectedUp = mode switch
        {
            ResizeMode.Max => (30, 15),
            ResizeMode.Min => (60, 30),
            _ => (30, 30),
        };
        (int, int) expectedNoUp = mode switch
        {
            ResizeMode.Stretch or ResizeMode.Pad or ResizeMode.BoxPad => (30, 30),
            _ => (10, 5),
        };

        Assert.Equal(expectedUp, (up.Width, up.Height));
        Assert.Equal(expectedNoUp, (noUp.Width, noUp.Height));

        if (mode is ResizeMode.Max or ResizeMode.Min or ResizeMode.Crop)
        {
            // Not enlarged: an exact copy.
            RasterImageRotationTests.AssertSameImage(source, noUp);
            Assert.NotSame(source, noUp);
        }

        if (mode is ResizeMode.Pad or ResizeMode.BoxPad)
        {
            // Not enlarged, padded around the original pixels (centered: offset (10, 12)).
            RasterImageRotationTests.AssertSameImage(source, noUp.Crop(10, 12, 10, 5));
        }
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Resize_Options_Derive_A_Zero_Side_From_The_Aspect_Ratio(PixelFormat format)
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(40, 20, format, seed: 3);

        foreach (ResizeMode mode in new[] { ResizeMode.Stretch, ResizeMode.Max, ResizeMode.Min })
        {
            RasterImage byHeight = source.Resize(new ResizeOptions { Height = 10, Mode = mode });
            RasterImage byWidth = source.Resize(new ResizeOptions { Width = 7, Mode = mode });

            Assert.Equal((20, 10), (byHeight.Width, byHeight.Height));
            Assert.Equal((7, 4), (byWidth.Width, byWidth.Height)); // 20 * 7 / 40 = 3.5, rounded away from zero
        }
    }

    [Fact]
    public void Resize_Options_Default_To_Max_Lanczos3_Centered_With_Upscaling()
    {
        var options = new ResizeOptions { Width = 10, Height = 10 };

        Assert.Equal(ResizeMode.Max, options.Mode);
        Assert.Equal(ResizeFilter.Lanczos3, options.Filter);
        Assert.Equal(AnchorPosition.Center, options.Anchor);
        Assert.Null(options.PadColor);
        Assert.True(options.AllowUpscale);

        RasterImage source = RasterImageRotationTests.CreateRandom(20, 10, PixelFormat.Rgb24, seed: 4);
        RasterImageRotationTests.AssertSameImage(source.Resize(10, 5, ResizeFilter.Lanczos3), source.Resize(options));
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Resize_Stretch_Matches_Resize_With_The_Same_Filter(PixelFormat format)
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(17, 11, format, seed: 5);

        RasterImage stretched = source.Resize(new ResizeOptions { Width = 9, Height = 23, Mode = ResizeMode.Stretch, Filter = ResizeFilter.Bicubic });

        RasterImageRotationTests.AssertSameImage(source.Resize(9, 23, ResizeFilter.Bicubic), stretched);
    }

    // ---------------------------------------------------------------- Resize(ResizeOptions): anchors

    [Theory]
    [MemberData(nameof(FormatsAndAnchors))]
    public void Resize_Crop_Keeps_The_Anchored_Window(PixelFormat format, AnchorPosition anchor)
    {
        // 40x20 covers 20x20 at scale 1 (no resampling), so the result is an exact crop of the anchored window.
        RasterImage source = RasterImageRotationTests.CreateRandom(40, 20, format, seed: 6);

        RasterImage cropped = source.Resize(new ResizeOptions { Width = 20, Height = 20, Mode = ResizeMode.Crop, Anchor = anchor });

        int x = HorizontalFraction(anchor) * 20 / 2; // 0, 10 or 20
        RasterImageRotationTests.AssertSameImage(source.Crop(x, 0, 20, 20), cropped);
        AssertMono1PaddingIsZero(cropped);
    }

    [Theory]
    [MemberData(nameof(FormatsAndAnchors))]
    public void Resize_Crop_Scales_Then_Crops_Vertically_At_The_Anchor(PixelFormat format, AnchorPosition anchor)
    {
        // 20x60 covering 10x10 scales by 1/2 to 10x30, then crops 10 rows at the anchor (0, 10 or 20).
        RasterImage source = RasterImageRotationTests.CreateRandom(20, 60, format, seed: 7);
        var options = new ResizeOptions { Width = 10, Height = 10, Mode = ResizeMode.Crop, Anchor = anchor, Filter = ResizeFilter.Box };

        RasterImage cropped = source.Resize(options);

        int y = VerticalFraction(anchor) * 20 / 2;
        RasterImageRotationTests.AssertSameImage(source.Resize(10, 30, ResizeFilter.Box).Crop(0, y, 10, 10), cropped);
    }

    [Theory]
    [MemberData(nameof(FormatsAndAnchors))]
    public void Resize_Pad_Letterboxes_At_The_Anchor(PixelFormat format, AnchorPosition anchor)
    {
        // 20x10 fits 20x20 at scale 1, so the image is copied exactly and padded with 10 rows.
        RasterImage source = RasterImageRotationTests.CreateRandom(20, 10, format, seed: 8);
        RgbaColor padColor = format == PixelFormat.Mono1 ? RgbaColor.Black : new RgbaColor(10, 200, 30, 255);

        RasterImage padded = source.Resize(new ResizeOptions { Width = 20, Height = 20, Mode = ResizeMode.Pad, Anchor = anchor, PadColor = padColor });

        int y = VerticalFraction(anchor) * 10 / 2;
        Assert.Equal((20, 20), (padded.Width, padded.Height));
        RasterImageRotationTests.AssertSameImage(source, padded.Crop(0, y, 20, 10));
        AssertBackgroundOutside(padded, 0, y, 20, 10, Converted(padColor, format));
        AssertMono1PaddingIsZero(padded);
    }

    [Theory]
    [MemberData(nameof(FormatsAndAnchors))]
    public void Resize_BoxPad_Crops_Larger_Axes_And_Pads_Smaller_Ones_Without_Scaling(PixelFormat format, AnchorPosition anchor)
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(30, 10, format, seed: 9);

        RasterImage placed = source.Resize(new ResizeOptions { Width = 20, Height = 20, Mode = ResizeMode.BoxPad, Anchor = anchor });

        int srcX = HorizontalFraction(anchor) * 10 / 2; // the 10 extra columns are cropped at the anchor
        int dstY = VerticalFraction(anchor) * 10 / 2; // the 10 missing rows are padded at the anchor
        Assert.Equal((20, 20), (placed.Width, placed.Height));
        RasterImageRotationTests.AssertSameImage(source.Crop(srcX, 0, 20, 10), placed.Crop(0, dstY, 20, 10));
        AssertRegionColor(placed, 0, dstY == 0 ? 10 : 0, 20, dstY == 5 ? 5 : 10, Converted(DefaultBackground(format), format));
        AssertMono1PaddingIsZero(placed);
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Resize_Pad_Defaults_To_Transparent_For_Rgba32_And_White_Otherwise(PixelFormat format)
    {
        RasterImage source = Solid(4, 2, format, RgbaColor.Black);

        RasterImage padded = source.Resize(new ResizeOptions { Width = 8, Height = 8, Mode = ResizeMode.Pad, AllowUpscale = false });

        RgbaColor expected = format == PixelFormat.Rgba32 ? RgbaColor.Transparent : RgbaColor.White;
        Assert.Equal(expected, padded.GetPixel(0, 0));
        Assert.Equal(expected, padded.GetPixel(7, 7));
        Assert.Equal(RgbaColor.Black, padded.GetPixel(3, 4));
    }

    [Fact]
    public void Resize_Options_Validate_Their_Arguments()
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(8, 8, PixelFormat.Gray8, seed: 10);

        Assert.Throws<ArgumentNullException>(() => source.Resize((ResizeOptions)null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ResizeOptions { Width = -1, Height = 5 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new ResizeOptions { Width = 5, Height = -1 });
        Assert.Throws<ArgumentOutOfRangeException>(() => source.Resize(new ResizeOptions()));
        foreach (ResizeMode mode in new[] { ResizeMode.Crop, ResizeMode.Pad, ResizeMode.BoxPad })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => source.Resize(new ResizeOptions { Width = 5, Mode = mode }));
            Assert.Throws<ArgumentOutOfRangeException>(() => source.Resize(new ResizeOptions { Height = 5, Mode = mode }));
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => source.Resize(new ResizeOptions { Width = 5, Height = 5, Mode = (ResizeMode)99 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.Resize(new ResizeOptions { Width = 5, Height = 5, Filter = (ResizeFilter)99 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.Resize(new ResizeOptions { Width = 5, Height = 5, Anchor = (AnchorPosition)99 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.Resize(new ResizeOptions { Width = int.MaxValue, Height = int.MaxValue, Mode = ResizeMode.Pad }));
    }

    [Fact]
    public void ResizeOptions_Is_A_Value_Record()
    {
        var a = new ResizeOptions { Width = 3, Height = 4, Mode = ResizeMode.Crop };
        ResizeOptions b = a with { };

        Assert.Equal(a, b);
        Assert.NotEqual(a, a with { Anchor = AnchorPosition.TopLeft });
    }

    // ---------------------------------------------------------------- Pad / PadBorders

    [Theory]
    [MemberData(nameof(FormatsAndAnchors))]
    public void Pad_Places_The_Image_At_The_Anchor(PixelFormat format, AnchorPosition anchor)
    {
        // Width 13 padded to 29 puts Mono1 content at bit offsets 0, 8 or 16; height 7 to 12 at rows 0, 2 or 5.
        RasterImage source = Tagged(RasterImageRotationTests.CreateRandom(13, 7, format, seed: 11, dpiX: 200, dpiY: 100));
        RgbaColor background = new(250, 10, 20, 128);

        RasterImage padded = source.Pad(29, 12, anchor, background);

        int x = HorizontalFraction(anchor) * 16 / 2;
        int y = VerticalFraction(anchor) * 5 / 2;
        Assert.Equal((29, 12), (padded.Width, padded.Height));
        RasterImageRotationTests.AssertSameImage(source, padded.Crop(x, y, 13, 7));
        AssertBackgroundOutside(padded, x, y, 13, 7, Converted(background, format));
        AssertKeepsMetadata(source, padded);
        AssertMono1PaddingIsZero(padded);
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void PadBorders_Adds_Each_Border_At_Arbitrary_Offsets(PixelFormat format)
    {
        foreach ((int left, int top, int right, int bottom) in new[] { (3, 2, 5, 1), (0, 0, 0, 0), (7, 0, 1, 9), (1, 1, 1, 1), (8, 3, 0, 0) })
        {
            RasterImage source = Tagged(RasterImageRotationTests.CreateRandom(11, 6, format, seed: left + (top * 10)));

            RasterImage padded = source.PadBorders(left, top, right, bottom, RgbaColor.Black);

            Assert.Equal((11 + left + right, 6 + top + bottom), (padded.Width, padded.Height));
            Assert.NotSame(source, padded);
            RasterImageRotationTests.AssertSameImage(source, padded.Crop(left, top, 11, 6));
            AssertBackgroundOutside(padded, left, top, 11, 6, RgbaColor.Black);
            AssertKeepsMetadata(source, padded);
            AssertMono1PaddingIsZero(padded);
        }
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void PadBorders_Uniform_Uses_The_Default_Background(PixelFormat format)
    {
        RasterImage source = Solid(5, 3, format, RgbaColor.Black);

        RasterImage padded = source.PadBorders(4);

        Assert.Equal((13, 11), (padded.Width, padded.Height));
        AssertBackgroundOutside(padded, 4, 4, 5, 3, DefaultBackground(format));
        AssertRegionColor(padded, 4, 4, 5, 3, RgbaColor.Black);
        AssertMono1PaddingIsZero(padded);
    }

    [Fact]
    public void Mono1_Padding_Bits_Stay_Zero_And_Dirty_Source_Padding_Is_Not_Copied()
    {
        var source = new RasterImage(5, 2, PixelFormat.Mono1);
        source.Data.Fill(0xFF); // white pixels and (ill-formed) set padding bits

        RasterImage padded = source.PadBorders(1, 0, 4, 0, RgbaColor.Black);

        Assert.Equal(10, padded.Width);
        Assert.Equal(0x7C, padded.GetReadOnlyRowSpan(0)[0]); // black, 5 white source bits, black (the dirty source padding is not copied)
        Assert.Equal(0x00, padded.GetReadOnlyRowSpan(0)[1]); // 2 black bits, 6 zero padding bits
        AssertMono1PaddingIsZero(padded);

        RasterImage whitePadded = source.PadBorders(0, 0, 6, 0);
        Assert.Equal(11, whitePadded.Width);
        Assert.Equal(0xFF, whitePadded.GetReadOnlyRowSpan(0)[0]);
        Assert.Equal(0xE0, whitePadded.GetReadOnlyRowSpan(0)[1]); // 3 white pixels, then 5 zero padding bits
        AssertMono1PaddingIsZero(whitePadded);
    }

    [Fact]
    public void Pad_And_PadBorders_Validate_Their_Arguments()
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(10, 8, PixelFormat.Rgb24, seed: 12);

        Assert.Throws<ArgumentOutOfRangeException>(() => source.Pad(9, 8));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.Pad(10, 7));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.Pad(12, 12, (AnchorPosition)42));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.Pad(int.MaxValue, int.MaxValue));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.PadBorders(-1, 0, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.PadBorders(0, -1, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.PadBorders(0, 0, -1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.PadBorders(0, 0, 0, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.PadBorders(-3));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.PadBorders(int.MaxValue, 0, int.MaxValue, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.PadBorders(0, int.MaxValue, 0, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.PadBorders(100_000, 100_000, 100_000, 100_000));

        RasterImage same = source.Pad(10, 8);
        RasterImageRotationTests.AssertSameImage(source, same);
        Assert.NotSame(source, same);
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>0 for a left (or top) anchor, 1 for centered, 2 for right (or bottom); multiply by slack / 2.</summary>
    private static int HorizontalFraction(AnchorPosition anchor) => anchor switch
    {
        AnchorPosition.Left or AnchorPosition.TopLeft or AnchorPosition.BottomLeft => 0,
        AnchorPosition.Right or AnchorPosition.TopRight or AnchorPosition.BottomRight => 2,
        _ => 1,
    };

    private static int VerticalFraction(AnchorPosition anchor) => anchor switch
    {
        AnchorPosition.Top or AnchorPosition.TopLeft or AnchorPosition.TopRight => 0,
        AnchorPosition.Bottom or AnchorPosition.BottomLeft or AnchorPosition.BottomRight => 2,
        _ => 1,
    };

    private static RasterImage Tagged(RasterImage image) =>
        image.WithIccProfile(Icc).WithXmpProfile(Xmp).WithOrientation(ExifOrientation.RightTop);

    private static void AssertKeepsMetadata(RasterImage source, RasterImage result)
    {
        Assert.Equal(source.DpiX, result.DpiX);
        Assert.Equal(source.DpiY, result.DpiY);
        Assert.Equal(source.GetIccProfileBytes(), result.GetIccProfileBytes());
        Assert.Equal(source.GetExifProfileBytes(), result.GetExifProfileBytes());
        Assert.Equal(source.GetXmpProfileBytes(), result.GetXmpProfileBytes());
    }

    // ---------------------------------------------------------------- Regressions

    [Theory]
    [InlineData(ResizeMode.Stretch)]
    [InlineData(ResizeMode.Max)]
    [InlineData(ResizeMode.Min)]
    public void Resize_Derives_An_Exact_Halfway_Side_Away_From_Zero(ResizeMode mode)
    {
        // 45 · 7 / 10 = 31.5 exactly, but 45 · (7.0 / 10) is 31.499999999999996 in floating point.
        RasterImage image = Solid(10, 45, PixelFormat.Gray8, RgbaColor.Black);

        RasterImage resized = image.Resize(new ResizeOptions { Width = 7, Mode = mode });

        Assert.Equal((7, 32), (resized.Width, resized.Height));
    }

    [Fact]
    public void Resize_Fit_And_Cover_Round_Exact_Halves_Away_From_Zero()
    {
        RasterImage image = Solid(10, 45, PixelFormat.Gray8, RgbaColor.Black);

        RasterImage fitted = image.Resize(new ResizeOptions { Width = 7, Height = 1000, Mode = ResizeMode.Max });
        RasterImage covering = image.Resize(new ResizeOptions { Width = 7, Height = 1, Mode = ResizeMode.Min });

        Assert.Equal((7, 32), (fitted.Width, fitted.Height));
        Assert.Equal((7, 32), (covering.Width, covering.Height));
    }

    [Fact]
    public void Resize_Without_Upscaling_Caps_Before_Computing_A_Huge_Scaled_Side()
    {
        RasterImage image = Solid(1, 2, PixelFormat.Rgba32, RgbaColor.Black);

        foreach (ResizeMode mode in new[] { ResizeMode.Max, ResizeMode.Min })
        {
            RasterImage byWidth = image.Resize(new ResizeOptions { Width = int.MaxValue, Mode = mode, AllowUpscale = false });
            RasterImage byHeight = image.Resize(new ResizeOptions { Height = int.MaxValue, Mode = mode, AllowUpscale = false });
            Assert.Equal((1, 2), (byWidth.Width, byWidth.Height));
            Assert.Equal((1, 2), (byHeight.Width, byHeight.Height));
        }

        RasterImage min = image.Resize(new ResizeOptions { Width = int.MaxValue, Height = 1, Mode = ResizeMode.Min, AllowUpscale = false });
        RasterImage max = image.Resize(new ResizeOptions { Width = int.MaxValue, Height = 1, Mode = ResizeMode.Max, AllowUpscale = false });
        RasterImage crop = image.Resize(new ResizeOptions { Width = int.MaxValue, Height = 1, Mode = ResizeMode.Crop, AllowUpscale = false });
        Assert.Equal((1, 2), (min.Width, min.Height));
        Assert.Equal((1, 1), (max.Width, max.Height));
        Assert.Equal((1, 1), (crop.Width, crop.Height));

        // With upscaling allowed the same request is genuinely too large.
        Assert.Throws<ArgumentOutOfRangeException>(() => image.Resize(new ResizeOptions { Width = int.MaxValue, Mode = ResizeMode.Max }));
        Assert.Throws<ArgumentOutOfRangeException>(() => image.Resize(new ResizeOptions { Width = int.MaxValue, Height = 1, Mode = ResizeMode.Crop }));
    }

    [Fact]
    public void Resize_Crop_Of_An_Extreme_Aspect_Image_Resamples_Only_The_Kept_Window()
    {
        // Covering 256 x 256 scales 1 x 10,000 to 256 x 2,560,000 (2.6 GB as RGBA); only 256 x 256 may be materialized.
        var image = new RasterImage(1, 10_000, PixelFormat.Rgba32);
        for (int y = 0; y < image.Height; y++)
        {
            image.SetPixel(0, y, new RgbaColor((byte)y, (byte)(y >> 8), 200, 255));
        }

        foreach (ResizeFilter filter in Enum.GetValues<ResizeFilter>())
        {
            RasterImage cropped = image.Resize(new ResizeOptions { Width = 256, Height = 256, Mode = ResizeMode.Crop, Filter = filter });

            Assert.Equal((256, 256), (cropped.Width, cropped.Height));
            Assert.Equal(255, cropped.GetPixel(100, 100).A);
        }
    }

    [Theory]
    [MemberData(nameof(FormatsAndAnchors))]
    public void Resize_Crop_Window_Matches_Resizing_Fully_Then_Cropping(PixelFormat format, AnchorPosition anchor)
    {
        RasterImage image = RasterImageRotationTests.CreateRandom(7, 50, format, seed: 31);

        foreach (ResizeFilter filter in Enum.GetValues<ResizeFilter>())
        {
            // Covering 20 x 20 scales 7 x 50 to 20 x 143; the anchored 20 x 20 window is kept.
            RasterImage cropped = image.Resize(new ResizeOptions { Width = 20, Height = 20, Mode = ResizeMode.Crop, Filter = filter, Anchor = anchor });
            RasterImage expected = image.Resize(20, 143, filter).Crop(anchor.OffsetX(0), anchor.OffsetY(123), 20, 20);

            RasterImageRotationTests.AssertSameImage(expected, cropped);
            AssertMono1PaddingIsZero(cropped);

            // And the other axis: 50 x 7 to 143 x 20.
            RasterImage wide = RasterImageRotationTests.CreateRandom(50, 7, format, seed: 32);
            RasterImage wideCropped = wide.Resize(new ResizeOptions { Width = 20, Height = 20, Mode = ResizeMode.Crop, Filter = filter, Anchor = anchor });
            RasterImageRotationTests.AssertSameImage(wide.Resize(143, 20, filter).Crop(anchor.OffsetX(123), anchor.OffsetY(0), 20, 20), wideCropped);
        }
    }

    [Fact]
    public void Resize_Pad_Rejects_An_Oversized_Canvas()
    {
        RasterImage image = Solid(1, 2, PixelFormat.Rgba32, RgbaColor.Black);

        Assert.Throws<ArgumentOutOfRangeException>(() => image.Resize(new ResizeOptions { Width = 1_000_000_000, Height = 1_000, Mode = ResizeMode.Pad }));
    }

    internal static RgbaColor DefaultBackground(PixelFormat format) => format.HasAlpha() ? RgbaColor.Transparent : RgbaColor.White;

    /// <summary>The color <paramref name="color"/> reads back as after <see cref="RasterImage.SetPixel"/> in <paramref name="format"/>.</summary>
    internal static RgbaColor Converted(RgbaColor color, PixelFormat format)
    {
        var probe = new RasterImage(1, 1, format);
        probe.SetPixel(0, 0, color);
        return probe.GetPixel(0, 0);
    }

    internal static RasterImage Solid(int width, int height, PixelFormat format, RgbaColor color)
    {
        var image = new RasterImage(width, height, format);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                image.SetPixel(x, y, color);
            }
        }

        return image;
    }

    private static void AssertRegionColor(RasterImage image, int x0, int y0, int width, int height, RgbaColor expected)
    {
        for (int y = y0; y < y0 + height; y++)
        {
            for (int x = x0; x < x0 + width; x++)
            {
                Assert.Equal(expected, image.GetPixel(x, y));
            }
        }
    }

    private static void AssertBackgroundOutside(RasterImage image, int x0, int y0, int width, int height, RgbaColor expected)
    {
        for (int y = 0; y < image.Height; y++)
        {
            for (int x = 0; x < image.Width; x++)
            {
                bool inside = x >= x0 && x < x0 + width && y >= y0 && y < y0 + height;
                if (!inside)
                {
                    Assert.Equal(expected, image.GetPixel(x, y));
                }
            }
        }
    }

    [Fact]
    public void Resize_Crop_Window_Uses_The_Full_Resize_Pass_Order()
    {
        // Covering 3 x 3 scales 3 x 2 to 5 x 3, keeping columns 1..3; the window alone would favor the other pass
        // order, whose different summation order rounded one pixel to 87 instead of 86.
        var image = new RasterImage(3, 2, PixelFormat.Gray8, [32, 135, 196, 51, 173, 119]);

        RasterImage cropped = image.Resize(new ResizeOptions { Width = 3, Height = 3, Mode = ResizeMode.Crop, Filter = ResizeFilter.Bilinear });

        RasterImageRotationTests.AssertSameImage(image.Resize(5, 3, ResizeFilter.Bilinear).Crop(1, 0, 3, 3), cropped);
    }

    [Fact]
    public void Resize_Crop_Window_Decodes_Only_The_Source_Lines_It_Reads()
    {
        // Covering 2 x 2 scales 1 x 1,000,000 to 2 x 2,000,000; the centered window reads a handful of source rows,
        // so the working memory must not grow with the 1,000,000-row source (8 MB as a column of doubles).
        var image = new RasterImage(1, 1_000_000, PixelFormat.Mono1);
        var options = new ResizeOptions { Width = 2, Height = 2, Mode = ResizeMode.Crop, Filter = ResizeFilter.Bilinear };
        image.Resize(options); // warm up

        long allocated = long.MaxValue;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            RasterImage cropped = image.Resize(options);
            allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - before);
            Assert.Equal((2, 2), (cropped.Width, cropped.Height));
        }

        Assert.True(allocated < 1_000_000, $"Allocated {allocated} bytes.");
    }

    internal static void AssertMono1PaddingIsZero(RasterImage image)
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
