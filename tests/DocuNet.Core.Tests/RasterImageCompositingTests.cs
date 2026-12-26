using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

public sealed class RasterImageCompositingTests
{
    public static TheoryData<BlendMode> BlendModes => new(Enum.GetValues<BlendMode>());

    public static TheoryData<AlphaCompositionMode> AlphaModes => new(Enum.GetValues<AlphaCompositionMode>());

    public static TheoryData<AnchorPosition> Anchors => new(Enum.GetValues<AnchorPosition>());

    public static TheoryData<PixelFormat, PixelFormat> FormatPairs
    {
        get
        {
            var data = new TheoryData<PixelFormat, PixelFormat>();
            foreach (PixelFormat target in Enum.GetValues<PixelFormat>())
            {
                foreach (PixelFormat overlay in Enum.GetValues<PixelFormat>())
                {
                    data.Add(target, overlay);
                }
            }

            return data;
        }
    }

    /// <summary>Backdrop / source pairs covering dark, light, mid and both alpha extremes.</summary>
    private static readonly (RgbaColor Backdrop, RgbaColor Source)[] Pairs =
    [
        (new RgbaColor(200, 100, 30, 255), new RgbaColor(40, 180, 250, 255)),
        (new RgbaColor(10, 128, 250, 255), new RgbaColor(240, 64, 128, 255)),
        (new RgbaColor(0, 255, 60, 255), new RgbaColor(255, 0, 127, 255)),
        (new RgbaColor(90, 160, 220, 200), new RgbaColor(220, 30, 100, 120)),
        (new RgbaColor(90, 160, 220, 60), new RgbaColor(20, 230, 140, 255)),
        (new RgbaColor(255, 255, 255, 255), new RgbaColor(128, 128, 128, 77)),
        (new RgbaColor(0, 0, 0, 0), new RgbaColor(100, 150, 200, 180)),
        (new RgbaColor(64, 32, 16, 128), new RgbaColor(0, 0, 0, 0)),
    ];

    // ---------------------------------------------------------------- W3C math

    [Theory]
    [MemberData(nameof(BlendModes))]
    public void Every_Blend_Mode_Matches_The_W3C_Formula_With_SrcOver(BlendMode mode)
    {
        foreach ((RgbaColor backdrop, RgbaColor source) in Pairs)
        {
            RgbaColor actual = CompositeOne(backdrop, source, mode, AlphaCompositionMode.SrcOver);
            AssertColorNear(Reference(backdrop, source, 1, mode, AlphaCompositionMode.SrcOver), actual, $"{mode} {backdrop} {source}");
        }
    }

    [Theory]
    [MemberData(nameof(AlphaModes))]
    public void Every_Porter_Duff_Operator_Matches_Its_Fractions(AlphaCompositionMode mode)
    {
        foreach ((RgbaColor backdrop, RgbaColor source) in Pairs)
        {
            RgbaColor actual = CompositeOne(backdrop, source, BlendMode.Normal, mode);
            AssertColorNear(Reference(backdrop, source, 1, BlendMode.Normal, mode), actual, $"{mode} {backdrop} {source}");
        }
    }

    [Fact]
    public void Every_Blend_Mode_Combines_With_Every_Operator_And_Opacity()
    {
        foreach (BlendMode blend in Enum.GetValues<BlendMode>())
        {
            foreach (AlphaCompositionMode alpha in Enum.GetValues<AlphaCompositionMode>())
            {
                foreach ((RgbaColor backdrop, RgbaColor source) in Pairs)
                {
                    RgbaColor actual = CompositeOne(backdrop, source, blend, alpha, opacity: 0.7);
                    AssertColorNear(Reference(backdrop, source, 0.7, blend, alpha), actual, $"{blend}/{alpha} {backdrop} {source}");
                }
            }
        }
    }

    [Theory]
    [InlineData(BlendMode.Normal, 40, 180, 250)]
    [InlineData(BlendMode.Multiply, 31, 71, 29)] // 200·40/255, 100·180/255, 30·250/255
    [InlineData(BlendMode.Screen, 209, 209, 251)]
    [InlineData(BlendMode.Darken, 40, 100, 30)]
    [InlineData(BlendMode.Lighten, 200, 180, 250)]
    [InlineData(BlendMode.Difference, 160, 80, 220)]
    [InlineData(BlendMode.Add, 240, 255, 255)]
    [InlineData(BlendMode.Subtract, 160, 0, 0)]
    public void Opaque_Blend_Results_Match_Hand_Computed_Values(BlendMode mode, byte r, byte g, byte b)
    {
        RgbaColor actual = CompositeOne(new RgbaColor(200, 100, 30), new RgbaColor(40, 180, 250), mode, AlphaCompositionMode.SrcOver);
        Assert.Equal(new RgbaColor(r, g, b), actual);
    }

    [Fact]
    public void Non_Linear_Blend_Results_Match_Hand_Computed_Values()
    {
        // Backdrop (200, 100, 30), source (40, 180, 250), both opaque; channels / 255.
        var backdrop = new RgbaColor(200, 100, 30);

        // ColorDodge = min(1, Cb / (1 − Cs)): R .7843 / .8431 = .9302 → 237.2; G 1.333 → 1; B 6 → 1.
        Assert.Equal(new RgbaColor(237, 255, 255), CompositeOne(backdrop, new RgbaColor(40, 180, 250), BlendMode.ColorDodge, AlphaCompositionMode.SrcOver));

        // ColorBurn = 1 − min(1, (1 − Cb) / Cs) with Cs.B = 251: R .2157 / .1569 > 1 → 0; G 1 − .6078 / .7059 = .1389 → 35.4,
        // B 1 − (225 / 255) / (251 / 255) = 26 / 251 → 26.4.
        Assert.Equal(new RgbaColor(0, 35, 26), CompositeOne(backdrop, new RgbaColor(40, 180, 251), BlendMode.ColorBurn, AlphaCompositionMode.SrcOver));

        // SoftLight, all three branches in one pixel:
        // R (Cs ≤ .5): Cb − (1 − 2Cs) · Cb · (1 − Cb) = .7843 − .6863 · .7843 · .2157 = .6682 → 170.4,
        // G (Cs > .5, Cb > .25): Cb + (2Cs − 1)(√Cb − Cb) = .3922 + .4118 · (.6262 − .3922) = .4885 → 124.6,
        // B (Cs > .5, Cb ≤ .25): D = ((16Cb − 12)Cb + 4)Cb = .3410; .1176 + .9608 · (.3410 − .1176) = .3222 → 82.2.
        Assert.Equal(new RgbaColor(170, 125, 82), CompositeOne(backdrop, new RgbaColor(40, 180, 250), BlendMode.SoftLight, AlphaCompositionMode.SrcOver));
    }

    [Fact]
    public void Blends_With_Non_Default_Operators_Match_Hand_Computed_Values()
    {
        // αb = 128 / 255 = .50196, αs = 153 / 255 = .6; Cs' = (1 − αb) · Cs + αb · B(Cb, Cs).
        var backdrop = new RgbaColor(200, 100, 30, 128);
        var source = new RgbaColor(40, 180, 250, 153);

        // Multiply + SrcAtop: Fa = αb, Fb = 1 − αs; αo = αb. R: Cs' = .498 · .1569 + .502 · .1230 = .1399, then
        // (.6 · .502 · .1399 + .502 · .4 · .7843) / .502 = .3977 → 101.4.
        Assert.Equal(new RgbaColor(101, 115, 96, 128), CompositeOne(backdrop, source, BlendMode.Multiply, AlphaCompositionMode.SrcAtop));

        // Multiply + SrcIn: Fa = αb, Fb = 0; αo = .6 · .502 = .3012 → 76.8; the color is Cs' alone (R .1399 → 35.7).
        Assert.Equal(new RgbaColor(36, 125, 139, 77), CompositeOne(backdrop, source, BlendMode.Multiply, AlphaCompositionMode.SrcIn));

        // Screen + DestOver: Fa = 1 − αb, Fb = 1; αo = .6 · .498 + .502 = .8008 → 204.2.
        // R: Cs' = .498 · .1569 + .502 · .8183 = .4888; (.6 · .498 · .4888 + .502 · .7843) / .8008 = .6741 → 171.9.
        Assert.Equal(new RgbaColor(172, 135, 112, 204), CompositeOne(backdrop, source, BlendMode.Screen, AlphaCompositionMode.DestOver));

        // Difference + Xor with αb = 200 / 255, αs = 100 / 255: αo = αs(1 − αb) + αb(1 − αs) = .5613 → 143.1.
        Assert.Equal(
            new RgbaColor(190, 100, 60, 143),
            CompositeOne(new RgbaColor(200, 100, 30, 200), new RgbaColor(40, 180, 250, 100), BlendMode.Difference, AlphaCompositionMode.Xor));
    }

    [Fact]
    public void Dest_Keeps_Hidden_Color_In_Transparent_Pixels_While_SrcOver_Clears_It_Under_The_Overlay()
    {
        RasterImage baseImage = new(3, 2, PixelFormat.Rgba32);
        for (int y = 0; y < 2; y++)
        {
            Span<byte> row = baseImage.GetRowSpan(y);
            for (int x = 0; x < 3; x++)
            {
                row[(x * 4) + 0] = 10;
                row[(x * 4) + 1] = 20;
                row[(x * 4) + 2] = 30; // alpha stays 0: a "hidden" color
            }
        }

        byte[] before = baseImage.ReadOnlyData.ToArray();
        RasterImage overlay = new(1, 2, PixelFormat.Rgba32); // fully transparent

        Assert.Equal(before, baseImage.DrawImage(overlay, 1, 0, alphaMode: AlphaCompositionMode.Dest).ReadOnlyData.ToArray());
        Assert.Equal(before, baseImage.DrawImage(RasterImageLayoutTests.Solid(3, 2, PixelFormat.Rgba32, RgbaColor.White), alphaMode: AlphaCompositionMode.Dest).ReadOnlyData.ToArray());
        Assert.Equal(before, baseImage.Draw(c => c.DrawImage(overlay, 1, 0, alphaMode: AlphaCompositionMode.Dest)).ReadOnlyData.ToArray());

        RasterImage over = baseImage.DrawImage(overlay, 1, 0);
        for (int y = 0; y < 2; y++)
        {
            ReadOnlySpan<byte> row = over.GetReadOnlyRowSpan(y);
            Assert.Equal(new byte[] { 10, 20, 30, 0 }, row[..4].ToArray());   // outside the overlay: untouched
            Assert.Equal(new byte[] { 0, 0, 0, 0 }, row[4..8].ToArray());     // under it: transparent black
            Assert.Equal(new byte[] { 10, 20, 30, 0 }, row[8..12].ToArray());
        }
    }

    [Fact]
    public void Blending_Onto_A_Transparent_Backdrop_Is_Normal()
    {
        // Cs' = (1 − αb)·Cs + αb·B = Cs when αb = 0.
        var source = new RgbaColor(12, 200, 99, 255);
        foreach (BlendMode mode in Enum.GetValues<BlendMode>())
        {
            Assert.Equal(source, CompositeOne(RgbaColor.Transparent, source, mode, AlphaCompositionMode.SrcOver));
        }
    }

    [Fact]
    public void Opacity_Zero_Leaves_The_Image_Unchanged_And_One_Is_Full_Strength()
    {
        RasterImage baseImage = RasterImageLayoutTests.Solid(4, 3, PixelFormat.Rgba32, new RgbaColor(10, 20, 30, 200));
        RasterImage overlay = RasterImageLayoutTests.Solid(4, 3, PixelFormat.Rgba32, new RgbaColor(250, 0, 0, 255));
        Assert.Equal(baseImage.ReadOnlyData.ToArray(), baseImage.DrawImage(overlay, opacity: 0).ReadOnlyData.ToArray());
        Assert.Equal(overlay.ReadOnlyData.ToArray(), baseImage.DrawImage(overlay, opacity: 1).ReadOnlyData.ToArray());

        RgbaColor half = baseImage.DrawImage(overlay, opacity: 0.5).GetPixel(1, 1);
        AssertColorNear(Reference(new RgbaColor(10, 20, 30, 200), new RgbaColor(250, 0, 0, 255), 0.5, BlendMode.Normal, AlphaCompositionMode.SrcOver), half, "half");
    }

    // ---------------------------------------------------------------- Transparent black and opaque formats

    [Fact]
    public void Rgba32_Results_With_Zero_Alpha_Are_Transparent_Black()
    {
        RasterImage baseImage = RasterImageLayoutTests.Solid(3, 3, PixelFormat.Rgba32, new RgbaColor(200, 100, 50, 255));
        RasterImage overlay = RasterImageLayoutTests.Solid(3, 3, PixelFormat.Rgba32, new RgbaColor(1, 2, 3, 255));
        foreach (AlphaCompositionMode mode in new[] { AlphaCompositionMode.Clear, AlphaCompositionMode.DestOut, AlphaCompositionMode.Xor, AlphaCompositionMode.SrcOut })
        {
            RasterImage result = baseImage.DrawImage(overlay, alphaMode: mode);
            Assert.All(result.ReadOnlyData.ToArray(), b => Assert.Equal(0, b));
        }

        // A translucent overlay drawn with Src at opacity ~0 rounds to alpha 0: stored as (0, 0, 0, 0).
        RasterImage faint = baseImage.DrawImage(RasterImageLayoutTests.Solid(3, 3, PixelFormat.Rgba32, new RgbaColor(90, 90, 90, 1)), opacity: 0.2, alphaMode: AlphaCompositionMode.Src);
        Assert.All(faint.ReadOnlyData.ToArray(), b => Assert.Equal(0, b));
    }

    [Theory]
    [InlineData(PixelFormat.Rgb24)]
    [InlineData(PixelFormat.Gray8)]
    [InlineData(PixelFormat.Mono1)]
    public void Opaque_Formats_Flatten_Non_Opaque_Results_Onto_White(PixelFormat format)
    {
        RasterImage baseImage = RasterImageLayoutTests.Solid(9, 2, format, RgbaColor.Black);
        RasterImage overlay = RasterImageLayoutTests.Solid(9, 2, PixelFormat.Rgba32, new RgbaColor(0, 0, 0, 255));

        RasterImage cleared = baseImage.DrawImage(overlay, alphaMode: AlphaCompositionMode.Clear);
        Assert.All(FilterTestSupport.Pixels(cleared), p => Assert.Equal(RgbaColor.White, p));
        RasterImageLayoutTests.AssertMono1PaddingIsZero(cleared);

        // Src with a 40 % black source: 0.4·0 + 0.6·white.
        RasterImage src = baseImage.DrawImage(RasterImageLayoutTests.Solid(9, 2, PixelFormat.Rgba32, new RgbaColor(0, 0, 0, 102)), alphaMode: AlphaCompositionMode.Src);
        byte expected = format == PixelFormat.Mono1 ? (byte)255 : (byte)153;
        Assert.All(FilterTestSupport.Pixels(src), p => Assert.Equal(new RgbaColor(expected, expected, expected), p));
    }

    [Fact]
    public void Gray8_Results_Are_Reduced_With_BT601_Weights()
    {
        RasterImage gray = RasterImageLayoutTests.Solid(2, 2, PixelFormat.Gray8, new RgbaColor(255, 255, 255));
        RasterImage result = gray.DrawImage(RasterImageLayoutTests.Solid(2, 2, PixelFormat.Rgb24, new RgbaColor(255, 0, 0)), blendMode: BlendMode.Multiply);
        Assert.Equal(new RgbaColor(255, 0, 0).ToGray8(), result.GetPixel(0, 0).R);
    }

    // ---------------------------------------------------------------- Placement & clipping

    [Theory]
    [InlineData(-2, -1)]
    [InlineData(5, 3)]
    [InlineData(-3, 4)]
    [InlineData(6, -2)]
    [InlineData(0, 0)]
    public void Placement_Is_Clipped_To_The_Canvas(int x, int y)
    {
        RasterImage baseImage = RasterImageLayoutTests.Solid(8, 6, PixelFormat.Rgba32, RgbaColor.White);
        RasterImage overlay = RasterImageLayoutTests.Solid(4, 3, PixelFormat.Rgba32, new RgbaColor(255, 0, 0));
        RasterImage result = baseImage.DrawImage(overlay, x, y);

        for (int py = 0; py < 6; py++)
        {
            for (int px = 0; px < 8; px++)
            {
                bool inside = px >= x && px < x + 4 && py >= y && py < y + 3;
                Assert.Equal(inside ? new RgbaColor(255, 0, 0) : RgbaColor.White, result.GetPixel(px, py));
            }
        }
    }

    [Theory]
    [InlineData(100, 0)]
    [InlineData(0, 100)]
    [InlineData(-4, 0)]
    [InlineData(0, -3)]
    [InlineData(int.MinValue, int.MinValue)]
    [InlineData(int.MaxValue, int.MaxValue)]
    public void Disjoint_Placement_Returns_An_Unchanged_Copy(int x, int y)
    {
        RasterImage baseImage = RasterImageLayoutTests.Solid(8, 6, PixelFormat.Rgb24, new RgbaColor(1, 2, 3));
        RasterImage result = baseImage.DrawImage(RasterImageLayoutTests.Solid(4, 3, PixelFormat.Rgb24, RgbaColor.Black), x, y, alphaMode: AlphaCompositionMode.Clear);
        Assert.NotSame(baseImage, result);
        Assert.Equal(baseImage.ReadOnlyData.ToArray(), result.ReadOnlyData.ToArray());
    }

    [Fact]
    public void Clearing_Operators_Are_Bounded_To_The_Overlay_Rectangle()
    {
        RasterImage baseImage = RasterImageLayoutTests.Solid(6, 6, PixelFormat.Rgba32, new RgbaColor(9, 9, 9, 255));
        RasterImage overlay = RasterImageLayoutTests.Solid(2, 2, PixelFormat.Rgba32, RgbaColor.Transparent);
        foreach (AlphaCompositionMode mode in new[] { AlphaCompositionMode.Src, AlphaCompositionMode.SrcIn, AlphaCompositionMode.DestIn, AlphaCompositionMode.DestAtop, AlphaCompositionMode.Clear, AlphaCompositionMode.SrcOut })
        {
            RasterImage result = baseImage.DrawImage(overlay, 2, 2, alphaMode: mode);
            for (int y = 0; y < 6; y++)
            {
                for (int x = 0; x < 6; x++)
                {
                    bool inside = x is 2 or 3 && y is 2 or 3;
                    Assert.Equal(inside ? RgbaColor.Transparent : new RgbaColor(9, 9, 9, 255), result.GetPixel(x, y));
                }
            }
        }
    }

    [Fact]
    public void Overlay_Larger_Than_The_Canvas_Is_Cropped()
    {
        RasterImage baseImage = RasterImageLayoutTests.Solid(3, 2, PixelFormat.Rgba32, RgbaColor.White);
        RasterImage overlay = Gradient(10, 8, PixelFormat.Rgba32);
        RasterImage result = baseImage.DrawImage(overlay, -4, -5, alphaMode: AlphaCompositionMode.Src);
        for (int y = 0; y < 2; y++)
        {
            for (int x = 0; x < 3; x++)
            {
                Assert.Equal(overlay.GetPixel(x + 4, y + 5), result.GetPixel(x, y));
            }
        }
    }

    [Theory]
    [MemberData(nameof(Anchors))]
    public void Anchor_Placement_Matches_Pad_Offsets(AnchorPosition anchor)
    {
        RasterImage baseImage = RasterImageLayoutTests.Solid(7, 6, PixelFormat.Rgba32, RgbaColor.White);
        RasterImage overlay = RasterImageLayoutTests.Solid(2, 3, PixelFormat.Rgba32, new RgbaColor(0, 0, 255));
        (int ex, int ey) = anchor switch
        {
            AnchorPosition.TopLeft => (0, 0),
            AnchorPosition.Top => (2, 0),
            AnchorPosition.TopRight => (5, 0),
            AnchorPosition.Left => (0, 1),
            AnchorPosition.Center => (2, 1),
            AnchorPosition.Right => (5, 1),
            AnchorPosition.BottomLeft => (0, 3),
            AnchorPosition.Bottom => (2, 3),
            _ => (5, 3),
        };

        RasterImage result = baseImage.DrawImage(overlay, anchor);
        Assert.Equal(baseImage.DrawImage(overlay, ex, ey).ReadOnlyData.ToArray(), result.ReadOnlyData.ToArray());

        // The same image as padding the overlay to the canvas size at that anchor.
        RasterImage padded = overlay.Pad(7, 6, anchor, RgbaColor.White);
        Assert.Equal(padded.ReadOnlyData.ToArray(), result.ReadOnlyData.ToArray());
    }

    [Fact]
    public void Anchoring_A_Larger_Overlay_Crops_Its_Centered_Window()
    {
        RasterImage baseImage = RasterImageLayoutTests.Solid(3, 3, PixelFormat.Rgba32, RgbaColor.White);
        RasterImage overlay = Gradient(8, 6, PixelFormat.Rgba32);
        RasterImage result = baseImage.DrawImage(overlay, AnchorPosition.Center, alphaMode: AlphaCompositionMode.Src);
        // overflow 5 and 3: windows start at 2 and 1, as Resize crops.
        Assert.Equal(overlay.Crop(2, 1, 3, 3).ReadOnlyData.ToArray(), result.ReadOnlyData.ToArray());
    }

    [Fact]
    public void Bottom_Right_Watermark_With_Opacity()
    {
        RasterImage photo = RasterImageLayoutTests.Solid(20, 10, PixelFormat.Rgb24, new RgbaColor(0, 0, 201));
        RasterImage stamp = RasterImageLayoutTests.Solid(5, 4, PixelFormat.Rgba32, new RgbaColor(255, 255, 255, 255));
        RasterImage result = photo.DrawImage(stamp, AnchorPosition.BottomRight, opacity: 0.5);
        Assert.Equal(new RgbaColor(128, 128, 228), result.GetPixel(19, 9));
        Assert.Equal(new RgbaColor(128, 128, 228), result.GetPixel(15, 6));
        Assert.Equal(new RgbaColor(0, 0, 201), result.GetPixel(14, 9));
        Assert.Equal(new RgbaColor(0, 0, 201), result.GetPixel(19, 5));
    }

    // ---------------------------------------------------------------- Formats

    [Theory]
    [MemberData(nameof(FormatPairs))]
    public void Every_Format_Pair_Composites_An_Opaque_Overlay(PixelFormat target, PixelFormat overlayFormat)
    {
        RasterImage baseImage = RasterImageLayoutTests.Solid(11, 3, target, RgbaColor.White);
        RasterImage overlay = RasterImageLayoutTests.Solid(4, 2, overlayFormat, RgbaColor.Black);
        RasterImage result = baseImage.DrawImage(overlay, 8, 1);

        Assert.Equal(target, result.Format);
        for (int y = 0; y < 3; y++)
        {
            for (int x = 0; x < 11; x++)
            {
                bool inside = x >= 8 && y >= 1;
                Assert.Equal(inside ? RgbaColor.Black : RgbaColor.White, result.GetPixel(x, y));
            }
        }

        RasterImageLayoutTests.AssertMono1PaddingIsZero(result);
    }

    [Fact]
    public void Mono1_Thresholds_The_Composited_Gray_And_Keeps_Padding_Zero()
    {
        RasterImage mono = RasterImageLayoutTests.Solid(13, 2, PixelFormat.Mono1, RgbaColor.Black);
        for (int y = 0; y < 2; y++)
        {
            mono.GetRowSpan(y)[^1] |= 0b0000_0111; // dirty padding is cleared by the copy
        }

        RasterImage light = mono.DrawImage(RasterImageLayoutTests.Solid(13, 2, PixelFormat.Gray8, RgbaColor.White), opacity: 0.6);
        RasterImage dark = mono.DrawImage(RasterImageLayoutTests.Solid(13, 2, PixelFormat.Gray8, RgbaColor.White), opacity: 0.4);
        Assert.All(FilterTestSupport.Pixels(light), p => Assert.Equal(RgbaColor.White, p));
        Assert.All(FilterTestSupport.Pixels(dark), p => Assert.Equal(RgbaColor.Black, p));
        RasterImageLayoutTests.AssertMono1PaddingIsZero(light);
        RasterImageLayoutTests.AssertMono1PaddingIsZero(dark);
    }

    [Fact]
    public void Keeps_Metadata_And_Does_Not_Modify_The_Inputs()
    {
        RasterImage baseImage = FilterTestSupport.Tagged(Gradient(6, 5, PixelFormat.Rgba32));
        RasterImage overlay = FilterTestSupport.Tagged(RasterImageLayoutTests.Solid(3, 3, PixelFormat.Rgb24, new RgbaColor(9, 8, 7)));
        byte[] before = baseImage.ReadOnlyData.ToArray();
        byte[] overlayBefore = overlay.ReadOnlyData.ToArray();

        RasterImage result = baseImage.DrawImage(overlay, 1, 1, 0.8, BlendMode.Screen, AlphaCompositionMode.SrcAtop);
        FilterTestSupport.AssertKeepsMetadata(baseImage, result);
        Assert.Equal(before, baseImage.ReadOnlyData.ToArray());
        Assert.Equal(overlayBefore, overlay.ReadOnlyData.ToArray());

        RasterImage anchored = baseImage.DrawImage(overlay, AnchorPosition.BottomRight);
        FilterTestSupport.AssertKeepsMetadata(baseImage, anchored);
    }

    [Fact]
    public void An_Image_Can_Be_Drawn_Onto_Itself()
    {
        RasterImage image = Gradient(5, 4, PixelFormat.Rgba32);
        RasterImage separate = Gradient(5, 4, PixelFormat.Rgba32);
        RasterImage expected = image.DrawImage(separate, 1, 0, blendMode: BlendMode.Difference);
        RasterImage result = image.DrawImage(image, 1, 0, blendMode: BlendMode.Difference);
        RasterImageRotationTests.AssertSameImage(expected, result);
        Assert.Equal(image.GetPixel(0, 0), result.GetPixel(0, 0));
        Assert.NotEqual(image.GetPixel(1, 0), result.GetPixel(1, 0));
    }

    // ---------------------------------------------------------------- Validation

    [Fact]
    public void Validates_Arguments()
    {
        RasterImage image = RasterImageLayoutTests.Solid(2, 2, PixelFormat.Rgba32, RgbaColor.White);
        Assert.Throws<ArgumentNullException>(() => image.DrawImage(null!));
        Assert.Throws<ArgumentNullException>(() => image.DrawImage(null!, AnchorPosition.Center));
        foreach (double opacity in new[] { -0.01, 1.01, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            Assert.Throws<ArgumentOutOfRangeException>("opacity", () => image.DrawImage(image, opacity: opacity));
            Assert.Throws<ArgumentOutOfRangeException>("opacity", () => image.DrawImage(image, AnchorPosition.Top, opacity));
        }

        Assert.Throws<ArgumentOutOfRangeException>("blendMode", () => image.DrawImage(image, blendMode: (BlendMode)99));
        Assert.Throws<ArgumentOutOfRangeException>("alphaMode", () => image.DrawImage(image, alphaMode: (AlphaCompositionMode)(-1)));
        Assert.Throws<ArgumentOutOfRangeException>("anchor", () => image.DrawImage(image, (AnchorPosition)42));
    }

    // ---------------------------------------------------------------- Helpers

    private static RgbaColor CompositeOne(RgbaColor backdrop, RgbaColor source, BlendMode blend, AlphaCompositionMode alpha, double opacity = 1) =>
        RasterImageLayoutTests.Solid(1, 1, PixelFormat.Rgba32, backdrop)
            .DrawImage(RasterImageLayoutTests.Solid(1, 1, PixelFormat.Rgba32, source), opacity: opacity, blendMode: blend, alphaMode: alpha)
            .GetPixel(0, 0);

    /// <summary>An independent implementation of the W3C Compositing and Blending Level 1 formulas.</summary>
    private static RgbaColor Reference(RgbaColor backdrop, RgbaColor source, double opacity, BlendMode blend, AlphaCompositionMode mode)
    {
        double ab = backdrop.A / 255.0;
        double asrc = source.A / 255.0 * opacity;
        (double fa, double fb) = mode switch
        {
            AlphaCompositionMode.SrcOver => (1.0, 1 - asrc),
            AlphaCompositionMode.Src => (1.0, 0.0),
            AlphaCompositionMode.SrcAtop => (ab, 1 - asrc),
            AlphaCompositionMode.SrcIn => (ab, 0.0),
            AlphaCompositionMode.SrcOut => (1 - ab, 0.0),
            AlphaCompositionMode.Dest => (0.0, 1.0),
            AlphaCompositionMode.DestOver => (1 - ab, 1.0),
            AlphaCompositionMode.DestAtop => (1 - ab, asrc),
            AlphaCompositionMode.DestIn => (0.0, asrc),
            AlphaCompositionMode.DestOut => (0.0, 1 - asrc),
            AlphaCompositionMode.Clear => (0.0, 0.0),
            _ => (1 - ab, 1 - asrc),
        };

        double ao = (asrc * fa) + (ab * fb);
        byte alpha = ToByte(ao);
        if (alpha == 0)
        {
            return RgbaColor.Transparent;
        }

        double Channel(byte b, byte s)
        {
            double cb = b / 255.0, cs = s / 255.0;
            double mixed = ((1 - ab) * cs) + (ab * BlendFunction(blend, cb, cs));
            return ((asrc * fa * mixed) + (ab * fb * cb)) / ao;
        }

        return new RgbaColor(
            ToByte(Channel(backdrop.R, source.R)),
            ToByte(Channel(backdrop.G, source.G)),
            ToByte(Channel(backdrop.B, source.B)),
            alpha);
    }

    private static double BlendFunction(BlendMode mode, double cb, double cs)
    {
        static double Multiply(double b, double s) => b * s;
        static double Screen(double b, double s) => b + s - (b * s);
        static double HardLight(double b, double s) => s <= 0.5 ? Multiply(b, 2 * s) : Screen(b, (2 * s) - 1);

        return mode switch
        {
            BlendMode.Normal => cs,
            BlendMode.Multiply => Multiply(cb, cs),
            BlendMode.Screen => Screen(cb, cs),
            BlendMode.Overlay => HardLight(cs, cb),
            BlendMode.Darken => Math.Min(cb, cs),
            BlendMode.Lighten => Math.Max(cb, cs),
            BlendMode.ColorDodge => ColorDodge(cb, cs),
            BlendMode.ColorBurn => ColorBurn(cb, cs),
            BlendMode.HardLight => HardLight(cb, cs),
            BlendMode.SoftLight => SoftLight(cb, cs),
            BlendMode.Difference => Math.Abs(cb - cs),
            BlendMode.Exclusion => cb + cs - (2 * cb * cs),
            BlendMode.Add => Math.Min(1, cb + cs),
            _ => Math.Max(0, cb - cs),
        };
    }

    private static double ColorDodge(double cb, double cs)
    {
        if (cb <= 0)
        {
            return 0;
        }

        return cs >= 1 ? 1 : Math.Min(1, cb / (1 - cs));
    }

    private static double ColorBurn(double cb, double cs)
    {
        if (cb >= 1)
        {
            return 1;
        }

        return cs <= 0 ? 0 : 1 - Math.Min(1, (1 - cb) / cs);
    }

    private static double SoftLight(double cb, double cs)
    {
        if (cs <= 0.5)
        {
            return cb - ((1 - (2 * cs)) * cb * (1 - cb));
        }

        double d = cb <= 0.25 ? ((((16 * cb) - 12) * cb) + 4) * cb : Math.Sqrt(cb);
        return cb + (((2 * cs) - 1) * (d - cb));
    }

    private static byte ToByte(double value) => (byte)Math.Round(Math.Clamp(value, 0, 1) * 255, MidpointRounding.AwayFromZero);

    private static void AssertColorNear(RgbaColor expected, RgbaColor actual, string context)
    {
        int difference = Math.Max(Math.Max(Math.Abs(expected.R - actual.R), Math.Abs(expected.G - actual.G)), Math.Max(Math.Abs(expected.B - actual.B), Math.Abs(expected.A - actual.A)));
        Assert.True(difference <= 1, $"{context}: expected {expected}, got {actual}.");
    }

    internal static RasterImage Gradient(int width, int height, PixelFormat format)
    {
        var image = new RasterImage(width, height, format);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                image.SetPixel(x, y, new RgbaColor((byte)(x * 23), (byte)(y * 37), (byte)((x + y) * 11), (byte)(128 + (x * 13 % 128))));
            }
        }

        return image;
    }
}
