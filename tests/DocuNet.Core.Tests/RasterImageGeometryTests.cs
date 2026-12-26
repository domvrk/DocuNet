using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

public sealed class RasterImageGeometryTests
{
    private static readonly byte[] Icc = [4, 5, 6];
    private static readonly byte[] XmpWithOrientation = "<x:xmpmeta><rdf:Description tiff:Orientation=\"6\" tiff:Make=\"Docu\"/></x:xmpmeta>"u8.ToArray();
    private static readonly byte[] XmpWithoutOrientation = "<x:xmpmeta><rdf:Description tiff:Make=\"Docu\"/></x:xmpmeta>"u8.ToArray();

    private static readonly ResizeFilter[] WarpFilters = [ResizeFilter.NearestNeighbor, ResizeFilter.Bilinear, ResizeFilter.Bicubic, ResizeFilter.Lanczos3];

    public static TheoryData<PixelFormat> Formats => new() { PixelFormat.Rgba32, PixelFormat.Rgb24, PixelFormat.Gray8, PixelFormat.Mono1 };

    public static TheoryData<PixelFormat, ResizeFilter> FormatsAndWarpFilters
    {
        get
        {
            var data = new TheoryData<PixelFormat, ResizeFilter>();
            foreach (PixelFormat format in Enum.GetValues<PixelFormat>())
            {
                foreach (ResizeFilter filter in WarpFilters)
                {
                    data.Add(format, filter);
                }
            }

            return data;
        }
    }

    public static TheoryData<PixelFormat, double> FormatsAndQuarterTurns
    {
        get
        {
            var data = new TheoryData<PixelFormat, double>();
            foreach (PixelFormat format in Enum.GetValues<PixelFormat>())
            {
                foreach (double degrees in new[] { 0.0, 90.0, 180.0, 270.0, -90.0, -180.0, 360.0, 450.0, -630.0 })
                {
                    data.Add(format, degrees);
                }
            }

            return data;
        }
    }

    // ---------------------------------------------------------------- Rotate(double): exact quarter turns

    [Theory]
    [MemberData(nameof(FormatsAndQuarterTurns))]
    public void Rotate_By_A_Multiple_Of_90_Degrees_Is_The_Lossless_Rotation(PixelFormat format, double degrees)
    {
        RasterImage source = Tagged(RasterImageRotationTests.CreateRandom(13, 7, format, seed: 1, dpiX: 100, dpiY: 200));
        int normalized = (int)(((degrees % 360) + 360) % 360);

        RasterImage expected = source.Rotate((RotationAngle)normalized);
        foreach (ResizeFilter filter in WarpFilters)
        {
            RasterImage rotated = source.Rotate(degrees, filter);

            RasterImageRotationTests.AssertSameImage(expected, rotated);
            Assert.Equal(expected.GetExifProfileBytes(), rotated.GetExifProfileBytes());
            Assert.Equal(expected.GetXmpProfileBytes(), rotated.GetXmpProfileBytes());
            Assert.Equal(Icc, rotated.GetIccProfileBytes());
        }
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Rotate_Quarter_Turn_Without_Expanding_Keeps_The_Size(PixelFormat format)
    {
        RasterImage square = RasterImageRotationTests.CreateRandom(9, 9, format, seed: 2);
        RasterImageRotationTests.AssertSameImage(square.Rotate(RotationAngle.Clockwise90), square.Rotate(90.0, expandCanvas: false));
        RasterImageRotationTests.AssertSameImage(square.Rotate(RotationAngle.Clockwise180), square.Rotate(180.0, expandCanvas: false));

        RasterImage wide = Tagged(RasterImageRotationTests.CreateRandom(20, 10, format, seed: 3));
        RasterImage rotated = wide.Rotate(90.0, ResizeFilter.NearestNeighbor, expandCanvas: false);

        Assert.Equal((20, 10), (rotated.Width, rotated.Height));
        Assert.Equal(ExifOrientation.TopLeft, rotated.Orientation);
        RasterImageLayoutTests.AssertMono1PaddingIsZero(rotated);

        // The 10x10 middle of the source turns into the middle of the result: source (x, y) lands at (14 - y, x - 5).
        for (int y = 0; y < 10; y++)
        {
            for (int x = 5; x < 15; x++)
            {
                Assert.Equal(wide.GetPixel(x, y), rotated.GetPixel(14 - y, x - 5));
            }
        }

        // Rotating 20x10 inside a 20x10 frame uncovers 5 columns on each side.
        RgbaColor background = RasterImageLayoutTests.DefaultBackground(format);
        Assert.Equal(background, rotated.GetPixel(0, 5));
        Assert.Equal(background, rotated.GetPixel(19, 5));
    }

    // ---------------------------------------------------------------- Rotate(double): arbitrary angles

    [Theory]
    [InlineData(100, 50, 15.0, 110, 75)]
    [InlineData(100, 50, -15.0, 110, 75)]
    [InlineData(100, 100, 45.0, 142, 142)]
    [InlineData(64, 48, -30.0, 80, 74)]
    [InlineData(1, 1, 45.0, 2, 2)]
    [InlineData(30, 10, 89.5, 11, 31)]
    public void Rotate_Expands_To_The_Tight_Bounding_Box(int width, int height, double degrees, int expectedWidth, int expectedHeight)
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(width, height, PixelFormat.Gray8, seed: 4);

        RasterImage expanded = source.Rotate(degrees);
        RasterImage kept = source.Rotate(degrees, expandCanvas: false);

        Assert.Equal((expectedWidth, expectedHeight), (expanded.Width, expanded.Height));
        Assert.Equal((width, height), (kept.Width, kept.Height));
    }

    [Theory]
    [MemberData(nameof(FormatsAndWarpFilters))]
    public void Rotate_Keeps_Format_Resolution_And_Profiles_And_Normalizes_Orientation(PixelFormat format, ResizeFilter filter)
    {
        RasterImage source = Tagged(RasterImageRotationTests.CreateRandom(21, 13, format, seed: 5, dpiX: 150, dpiY: 300));

        RasterImage rotated = source.Rotate(33.0, filter);

        Assert.Equal(format, rotated.Format);
        Assert.Equal(150, rotated.DpiX);
        Assert.Equal(300, rotated.DpiY);
        Assert.Equal(Icc, rotated.GetIccProfileBytes());
        Assert.Equal(ExifOrientation.TopLeft, rotated.Orientation);
        Assert.Equal(XmpWithoutOrientation, rotated.GetXmpProfileBytes());
        Assert.Equal(ExifOrientation.RightTop, source.Orientation); // the source is unchanged
        Assert.Equal(format.CalculateBufferSize(rotated.Width, rotated.Height), rotated.ReadOnlyData.Length);
        RasterImageLayoutTests.AssertMono1PaddingIsZero(rotated);
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Rotate_Of_A_Solid_Image_Keeps_The_Interior_And_Fills_The_Corners(PixelFormat format)
    {
        RasterImage source = RasterImageLayoutTests.Solid(40, 30, format, RgbaColor.Black);

        foreach (double degrees in new[] { 15.0, 45.0, -30.0 })
        {
            RasterImage rotated = source.Rotate(degrees);

            Assert.Equal(RgbaColor.Black, rotated.GetPixel(rotated.Width / 2, rotated.Height / 2));
            Assert.Equal(RasterImageLayoutTests.DefaultBackground(format), rotated.GetPixel(0, 0));
            Assert.Equal(RasterImageLayoutTests.DefaultBackground(format), rotated.GetPixel(rotated.Width - 1, rotated.Height - 1));

            RasterImage custom = source.Rotate(degrees, ResizeFilter.Bilinear, new RgbaColor(255, 255, 255, 255));
            Assert.Equal(RasterImageLayoutTests.Converted(RgbaColor.White, format), custom.GetPixel(0, 0));
        }
    }

    [Fact]
    public void Rotate_Moves_Content_Clockwise_About_The_Center()
    {
        var source = new RasterImage(64, 48, PixelFormat.Gray8);
        for (int y = 9; y <= 11; y++)
        {
            for (int x = 29; x <= 31; x++)
            {
                source.Data[(y * 64) + x] = 255;
            }
        }

        foreach (double degrees in new[] { 37.0, -20.0, 123.0 })
        {
            RasterImage rotated = source.Rotate(degrees, ResizeFilter.Bilinear, RgbaColor.Black);

            AffineTransform forward = AffineTransform.CreateTranslation(-32, -24)
                .Then(AffineTransform.CreateRotation(degrees))
                .Then(AffineTransform.CreateTranslation(rotated.Width / 2.0, rotated.Height / 2.0));
            (double ex, double ey) = forward.TransformPoint(30.5, 10.5);
            (double cx, double cy) = Centroid(rotated);

            Assert.InRange(cx, ex - 0.25, ex + 0.25);
            Assert.InRange(cy, ey - 0.25, ey + 0.25);
        }

        // Clockwise: a point to the right of the center moves down.
        var dot = new RasterImage(41, 41, PixelFormat.Gray8);
        dot.Data[(20 * 41) + 35] = 255;
        (double dx, double dy) = Centroid(dot.Rotate(30.0, ResizeFilter.Bilinear, RgbaColor.Black, expandCanvas: false));
        Assert.InRange(dx, 20.5 + (15 * Math.Cos(Math.PI / 6)) - 0.25, 20.5 + (15 * Math.Cos(Math.PI / 6)) + 0.25);
        Assert.InRange(dy, 20.5 + (15 * Math.Sin(Math.PI / 6)) - 0.25, 20.5 + (15 * Math.Sin(Math.PI / 6)) + 0.25);
    }

    [Fact]
    public void Rotate_And_Back_Recovers_A_Smooth_Image()
    {
        RasterImage source = Smooth(60, 60);

        RasterImage roundTrip = source.Rotate(15.0, expandCanvas: false).Rotate(-15.0, expandCanvas: false);

        for (int y = 15; y < 45; y++)
        {
            for (int x = 15; x < 45; x++)
            {
                Assert.InRange(roundTrip.GetPixel(x, y).R - source.GetPixel(x, y).R, -3, 3);
            }
        }
    }

    [Fact]
    public void Rotate_Filters_Rgba32_In_Premultiplied_Alpha()
    {
        RasterImage source = RasterImageLayoutTests.Solid(20, 20, PixelFormat.Rgba32, new RgbaColor(255, 0, 0, 255));

        foreach (ResizeFilter filter in new[] { ResizeFilter.Bilinear, ResizeFilter.Bicubic, ResizeFilter.Lanczos3 })
        {
            RasterImage rotated = source.Rotate(30.0, filter);
            int partial = 0;
            for (int y = 0; y < rotated.Height; y++)
            {
                for (int x = 0; x < rotated.Width; x++)
                {
                    RgbaColor pixel = rotated.GetPixel(x, y);
                    if (pixel.A == 0)
                    {
                        Assert.Equal(RgbaColor.Transparent, pixel);
                        continue;
                    }

                    // The transparent background must not darken the anti-aliased edge.
                    Assert.Equal((255, 0, 0), (pixel.R, pixel.G, pixel.B));
                    partial += pixel.A < 255 ? 1 : 0;
                }
            }

            Assert.True(partial > 20, $"{filter}: only {partial} partially transparent edge pixels");
        }
    }

    [Fact]
    public void Rotate_Mono1_Thresholds_And_Keeps_Padding_Zero()
    {
        RasterImage source = RasterImageLayoutTests.Solid(37, 23, PixelFormat.Mono1, RgbaColor.Black);

        RasterImage rotated = source.Rotate(21.0);

        Assert.Equal(PixelFormat.Mono1, rotated.Format);
        Assert.Equal(RgbaColor.Black, rotated.GetPixel(rotated.Width / 2, rotated.Height / 2));
        Assert.Equal(RgbaColor.White, rotated.GetPixel(0, 0));
        RasterImageLayoutTests.AssertMono1PaddingIsZero(rotated);

        // The black area keeps (about) its size.
        int black = 0;
        for (int y = 0; y < rotated.Height; y++)
        {
            for (int x = 0; x < rotated.Width; x++)
            {
                black += rotated.GetPixel(x, y) == RgbaColor.Black ? 1 : 0;
            }
        }

        Assert.InRange(black, (37 * 23) - 60, (37 * 23) + 60);
    }

    [Fact]
    public void Rotate_Validates_Its_Arguments()
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(5, 5, PixelFormat.Rgb24, seed: 6);

        Assert.Throws<ArgumentOutOfRangeException>(() => source.Rotate(double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.Rotate(double.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.Rotate(10.0, ResizeFilter.Box));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.Rotate(90.0, ResizeFilter.Box));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.Rotate(10.0, (ResizeFilter)77));
    }

    // ---------------------------------------------------------------- Skew

    [Theory]
    [MemberData(nameof(FormatsAndWarpFilters))]
    public void Skew_By_Zero_Is_An_Exact_Copy(PixelFormat format, ResizeFilter filter)
    {
        RasterImage source = Tagged(RasterImageRotationTests.CreateRandom(14, 9, format, seed: 7));
        if (format == PixelFormat.Rgba32)
        {
            MakeOpaque(source);
        }

        RasterImage skewed = source.Skew(0, 0, filter);

        RasterImageRotationTests.AssertSameImage(source, skewed);
        Assert.Equal(source.GetExifProfileBytes(), skewed.GetExifProfileBytes()); // Skew keeps the orientation
        Assert.Equal(source.GetXmpProfileBytes(), skewed.GetXmpProfileBytes());
    }

    [Theory]
    [InlineData(100, 50, 20.0, 0.0, 119, 50)]
    [InlineData(100, 50, -20.0, 0.0, 119, 50)]
    [InlineData(40, 30, 0.0, -10.0, 40, 38)]
    [InlineData(40, 30, 10.0, 10.0, 46, 38)]
    public void Skew_Expands_To_The_Bounding_Box(int width, int height, double degreesX, double degreesY, int expectedWidth, int expectedHeight)
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(width, height, PixelFormat.Rgb24, seed: 8);

        RasterImage skewed = source.Skew(degreesX, degreesY);

        Assert.Equal((expectedWidth, expectedHeight), (skewed.Width, skewed.Height));
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Skew_Leans_Vertical_Lines(PixelFormat format)
    {
        RasterImage source = RasterImageLayoutTests.Solid(40, 40, format, RgbaColor.White);
        for (int y = 0; y < 40; y++)
        {
            source.SetPixel(10, y, RgbaColor.Black);
        }

        RasterImage skewed = source.Skew(30, 0, ResizeFilter.NearestNeighbor);

        double top = DarkColumn(skewed, 0);
        double bottom = DarkColumn(skewed, skewed.Height - 1);
        Assert.InRange(bottom - top, (39 * Math.Tan(Math.PI / 6)) - 1.5, (39 * Math.Tan(Math.PI / 6)) + 1.5);
        RasterImageLayoutTests.AssertMono1PaddingIsZero(skewed);
    }

    [Fact]
    public void Skew_Validates_Its_Arguments()
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(5, 5, PixelFormat.Gray8, seed: 9);

        Assert.Throws<ArgumentOutOfRangeException>(() => source.Skew(90, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.Skew(0, -90));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.Skew(double.NaN, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.Skew(0, double.NegativeInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.Skew(10, 0, ResizeFilter.Box));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.Skew(89.9999999, 0)); // far too wide for one buffer
        Assert.Throws<ArgumentException>(() => source.Skew(45, 45)); // tan·tan = 1 collapses the plane
    }

    // ---------------------------------------------------------------- AffineTransform

    [Fact]
    public void AffineTransform_Factories_Map_Points_As_Documented()
    {
        Assert.Equal((3.0, 4.0), AffineTransform.Identity.TransformPoint(3, 4));
        Assert.Equal((5.0, 1.0), AffineTransform.CreateTranslation(2, -3).TransformPoint(3, 4));
        Assert.Equal((6.0, 2.0), AffineTransform.CreateScale(2, 0.5).TransformPoint(3, 4));
        Assert.Equal((9.0, 12.0), AffineTransform.CreateScale(3).TransformPoint(3, 4));

        // Clockwise in y-down coordinates: right turns into down.
        Assert.Equal((0.0, 1.0), AffineTransform.CreateRotation(90).TransformPoint(1, 0));
        Assert.Equal((-1.0, 0.0), AffineTransform.CreateRotation(90).TransformPoint(0, 1));
        Assert.Equal((-1.0, 0.0), AffineTransform.CreateRotation(-180).TransformPoint(1, 0));
        (double rx, double ry) = AffineTransform.CreateRotation(30, 10, 20).TransformPoint(10, 20);
        Assert.Equal(10, rx, 12);
        Assert.Equal(20, ry, 12);
        (double qx, double qy) = AffineTransform.CreateRotation(90, 10, 20).TransformPoint(15, 20);
        Assert.Equal((10.0, 25.0), (qx, qy));

        (double sx1, double sy1) = AffineTransform.CreateSkew(45, 0).TransformPoint(0, 1);
        Assert.Equal(1.0, sx1, 12);
        Assert.Equal(1.0, sy1, 12);
        (double sx2, double sy2) = AffineTransform.CreateSkew(0, 45).TransformPoint(1, 0);
        Assert.Equal(1.0, sx2, 12);
        Assert.Equal(1.0, sy2, 12);

        // Then applies left to right.
        Assert.Equal((2.0, 4.0), AffineTransform.CreateTranslation(1, 2).Then(AffineTransform.CreateScale(2)).TransformPoint(0, 0));
        Assert.Equal((1.0, 2.0), AffineTransform.CreateScale(2).Then(AffineTransform.CreateTranslation(1, 2)).TransformPoint(0, 0));
        Assert.Equal(default, default(AffineTransform).TransformPoint(5, 5));
    }

    [Fact]
    public void AffineTransform_TryInvert_Round_Trips_And_Rejects_Singular_Matrices()
    {
        AffineTransform transform = AffineTransform.CreateRotation(17, 3, 4)
            .Then(AffineTransform.CreateSkew(12, -5))
            .Then(AffineTransform.CreateScale(1.5, 0.75))
            .Then(AffineTransform.CreateTranslation(-7, 9));

        Assert.True(transform.TryInvert(out AffineTransform inverse));
        AffineTransform identity = transform.Then(inverse);
        Assert.Equal(1, identity.M11, 12);
        Assert.Equal(0, identity.M12, 12);
        Assert.Equal(0, identity.M21, 12);
        Assert.Equal(1, identity.M22, 12);
        Assert.Equal(0, identity.Tx, 12);
        Assert.Equal(0, identity.Ty, 12);

        Assert.False(AffineTransform.CreateScale(0, 1).TryInvert(out AffineTransform none));
        Assert.Equal(AffineTransform.Identity, none);
        Assert.False(new AffineTransform(1, 2, 2, 4, 0, 0).TryInvert(out _));
        Assert.False(default(AffineTransform).TryInvert(out _));
        Assert.False(new AffineTransform(double.NaN, 0, 0, 1, 0, 0).TryInvert(out _));
        Assert.False(AffineTransform.CreateTranslation(double.PositiveInfinity, 0).TryInvert(out _));
        Assert.True(AffineTransform.CreateScale(1e-6).TryInvert(out AffineTransform big));
        Assert.Equal(1e6, big.M11, 3);
    }

    [Theory]
    [MemberData(nameof(FormatsAndWarpFilters))]
    public void Transform_By_The_Identity_Is_An_Exact_Copy(PixelFormat format, ResizeFilter filter)
    {
        RasterImage source = Tagged(RasterImageRotationTests.CreateRandom(15, 8, format, seed: 10, dpiX: 96, dpiY: 120));
        if (format == PixelFormat.Rgba32)
        {
            MakeOpaque(source);
        }

        RasterImage affine = source.Transform(AffineTransform.Identity, 15, 8, filter);
        RasterImage projective = source.Transform(ProjectiveTransform.Identity, 15, 8, filter);

        RasterImageRotationTests.AssertSameImage(source, affine);
        RasterImageRotationTests.AssertSameImage(source, projective);
        Assert.Equal(source.GetExifProfileBytes(), affine.GetExifProfileBytes());
        Assert.Equal(Icc, projective.GetIccProfileBytes());
    }

    [Theory]
    [MemberData(nameof(FormatsAndWarpFilters))]
    public void Transform_By_A_Whole_Pixel_Translation_Shifts_Exactly(PixelFormat format, ResizeFilter filter)
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(12, 9, format, seed: 11);
        if (format == PixelFormat.Rgba32)
        {
            MakeOpaque(source);
        }

        RgbaColor background = RasterImageLayoutTests.Converted(new RgbaColor(0, 0, 0, 255), format);
        RasterImage shifted = source.Transform(AffineTransform.CreateTranslation(5, 3), 20, 15, filter, RgbaColor.Black);

        RasterImageRotationTests.AssertSameImage(source, shifted.Crop(5, 3, 12, 9));
        for (int y = 0; y < 15; y++)
        {
            for (int x = 0; x < 20; x++)
            {
                if (x < 5 || x >= 17 || y < 3 || y >= 12)
                {
                    Assert.Equal(background, shifted.GetPixel(x, y));
                }
            }
        }

        RasterImageLayoutTests.AssertMono1PaddingIsZero(shifted);
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Transform_Nearest_Neighbor_Upscale_Matches_Resize(PixelFormat format)
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(7, 5, format, seed: 12);

        RasterImage scaled = source.Transform(AffineTransform.CreateScale(3, 2), 21, 10, ResizeFilter.NearestNeighbor);

        RasterImageRotationTests.AssertSameImage(source.Resize(21, 10, ResizeFilter.NearestNeighbor), scaled);
    }

    [Theory]
    [InlineData(ResizeFilter.Bilinear)]
    [InlineData(ResizeFilter.Bicubic)]
    [InlineData(ResizeFilter.Lanczos3)]
    public void Transform_Anti_Aliases_When_Shrinking(ResizeFilter filter)
    {
        var checkerboard = new RasterImage(64, 64, PixelFormat.Gray8);
        for (int y = 0; y < 64; y++)
        {
            for (int x = 0; x < 64; x++)
            {
                checkerboard.Data[(y * 64) + x] = (byte)(((x + y) & 1) == 0 ? 255 : 0);
            }
        }

        RasterImage small = checkerboard.Transform(AffineTransform.CreateScale(0.25), 16, 16, filter);

        for (int y = 2; y < 14; y++)
        {
            for (int x = 2; x < 14; x++)
            {
                Assert.InRange(small.GetPixel(x, y).R, 105, 150);
            }
        }
    }

    [Fact]
    public void Transform_Validates_Its_Arguments()
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(5, 5, PixelFormat.Rgb24, seed: 13);

        Assert.Throws<ArgumentException>(() => source.Transform(AffineTransform.CreateScale(0), 5, 5));
        Assert.Throws<ArgumentException>(() => source.Transform(new AffineTransform(double.NaN, 0, 0, 1, 0, 0), 5, 5));
        Assert.Throws<ArgumentException>(() => source.Transform(default(ProjectiveTransform), 5, 5));
        Assert.Throws<ArgumentException>(() => source.Transform(new ProjectiveTransform(1, 0, 0, 0, 1, 0, 0, 0, double.NaN), 5, 5));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.Transform(AffineTransform.Identity, 0, 5));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.Transform(AffineTransform.Identity, 5, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.Transform(ProjectiveTransform.Identity, 5, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.Transform(AffineTransform.Identity, 5, 5, ResizeFilter.Box));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.Transform(ProjectiveTransform.Identity, 5, 5, (ResizeFilter)50));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.Transform(AffineTransform.Identity, int.MaxValue, int.MaxValue));
    }

    // ---------------------------------------------------------------- ProjectiveTransform

    [Fact]
    public void ProjectiveTransform_FromAffine_Matches_The_Affine_Mapping()
    {
        AffineTransform affine = AffineTransform.CreateRotation(25, 4, 7).Then(AffineTransform.CreateScale(1.2, 0.8)).Then(AffineTransform.CreateTranslation(3, -2));
        ProjectiveTransform projective = ProjectiveTransform.FromAffine(affine);

        foreach ((double x, double y) in new[] { (0.0, 0.0), (10.0, -3.0), (-7.5, 22.25) })
        {
            (double ax, double ay) = affine.TransformPoint(x, y);
            (double px, double py) = projective.TransformPoint(x, y);
            Assert.Equal(ax, px, 12);
            Assert.Equal(ay, py, 12);
        }

        Assert.True(projective.TryInvert(out ProjectiveTransform inverse));
        Assert.True(affine.TryInvert(out AffineTransform affineInverse));
        (double ix, double iy) = inverse.TransformPoint(5, 6);
        (double jx, double jy) = affineInverse.TransformPoint(5, 6);
        Assert.Equal(jx, ix, 10);
        Assert.Equal(jy, iy, 10);
        Assert.Equal(ProjectiveTransform.Identity, ProjectiveTransform.FromAffine(AffineTransform.Identity));
    }

    [Fact]
    public void ProjectiveTransform_FromQuad_Maps_Each_Corner_Exactly()
    {
        (double X, double Y)[] src = [(30, 20), (200, 40), (190, 170), (20, 150)];
        (double X, double Y)[] dst = [(0, 0), (160, 0), (160, 120), (0, 120)];

        ProjectiveTransform homography = ProjectiveTransform.FromQuad(src[0], src[1], src[2], src[3], dst[0], dst[1], dst[2], dst[3]);

        Assert.Equal(1.0, homography.M33);
        for (int i = 0; i < 4; i++)
        {
            (double x, double y) = homography.TransformPoint(src[i].X, src[i].Y);
            Assert.Equal(dst[i].X, x, 8);
            Assert.Equal(dst[i].Y, y, 8);
        }

        // Straight lines stay straight: the midpoint of an edge maps onto the image of that edge.
        (double mx, double my) = homography.TransformPoint((30 + 200) / 2.0, (20 + 40) / 2.0);
        Assert.Equal(0, my, 8);
        Assert.InRange(mx, 0, 160);

        Assert.True(homography.TryInvert(out ProjectiveTransform inverse));
        for (int i = 0; i < 4; i++)
        {
            (double x, double y) = inverse.TransformPoint(dst[i].X, dst[i].Y);
            Assert.Equal(src[i].X, x, 7);
            Assert.Equal(src[i].Y, y, 7);
        }

        ProjectiveTransform roundTrip = homography.Then(inverse);
        (double rx, double ry) = roundTrip.TransformPoint(77, 55);
        Assert.Equal(77, rx, 8);
        Assert.Equal(55, ry, 8);
    }

    [Fact]
    public void ProjectiveTransform_FromQuad_Of_An_Affine_Quad_Is_Affine()
    {
        AffineTransform affine = AffineTransform.CreateRotation(10).Then(AffineTransform.CreateTranslation(5, 5));
        (double X, double Y)[] src = [(0, 0), (100, 0), (100, 50), (0, 50)];
        (double X, double Y)[] dst = src.Select(p => affine.TransformPoint(p.X, p.Y)).ToArray();

        ProjectiveTransform homography = ProjectiveTransform.FromQuad(src[0], src[1], src[2], src[3], dst[0], dst[1], dst[2], dst[3]);

        Assert.Equal(0, homography.M13, 12);
        Assert.Equal(0, homography.M23, 12);
        Assert.Equal(affine.M11, homography.M11, 10);
        Assert.Equal(affine.Ty, homography.M32, 8);
    }

    [Fact]
    public void ProjectiveTransform_FromQuad_Rejects_Degenerate_Quads()
    {
        (double, double) a = (0, 0);
        (double, double) b = (10, 0);
        (double, double) c = (10, 10);
        (double, double) d = (0, 10);

        Assert.Throws<ArgumentException>(() => ProjectiveTransform.FromQuad(a, b, (20, 0), d, a, b, c, d)); // three collinear corners
        Assert.Throws<ArgumentException>(() => ProjectiveTransform.FromQuad(a, b, c, d, a, a, a, a)); // coincident corners
        Assert.Throws<ArgumentException>(() => ProjectiveTransform.FromQuad(a, b, c, (double.NaN, 1), a, b, c, d));
        Assert.Throws<ArgumentException>(() => ProjectiveTransform.FromQuad(a, b, c, d, a, b, c, (1, double.PositiveInfinity)));
        Assert.False(default(ProjectiveTransform).TryInvert(out ProjectiveTransform none));
        Assert.Equal(ProjectiveTransform.Identity, none);
    }

    [Fact]
    public void ProjectiveTransform_FromQuad_Rectifies_A_Tilted_Page()
    {
        RasterImage page = Smooth(160, 120);
        (double X, double Y)[] rect = [(0, 0), (160, 0), (160, 120), (0, 120)];
        (double X, double Y)[] quad = [(30, 20), (205, 38), (190, 172), (18, 150)];

        // Photograph the page in perspective, then rectify the photo back onto the page rectangle.
        ProjectiveTransform toPhoto = ProjectiveTransform.FromQuad(rect[0], rect[1], rect[2], rect[3], quad[0], quad[1], quad[2], quad[3]);
        RasterImage photo = page.Transform(toPhoto, 230, 190, ResizeFilter.Lanczos3, RgbaColor.Black);
        ProjectiveTransform toPage = ProjectiveTransform.FromQuad(quad[0], quad[1], quad[2], quad[3], rect[0], rect[1], rect[2], rect[3]);
        RasterImage rectified = photo.Transform(toPage, 160, 120, ResizeFilter.Lanczos3);

        Assert.Equal((160, 120), (rectified.Width, rectified.Height));
        Assert.Equal(RgbaColor.Black, photo.GetPixel(2, 2)); // outside the photographed quad
        double totalError = 0;
        int count = 0;
        for (int y = 3; y < 117; y++)
        {
            for (int x = 3; x < 157; x++)
            {
                int error = Math.Abs(rectified.GetPixel(x, y).R - page.GetPixel(x, y).R);
                Assert.InRange(error, 0, 12);
                totalError += error;
                count++;
            }
        }

        Assert.True(totalError / count < 2.0, $"mean error {totalError / count}");

        // The sign of a homography does not matter.
        ProjectiveTransform negated = new(
            -toPage.M11, -toPage.M12, -toPage.M13, -toPage.M21, -toPage.M22, -toPage.M23, -toPage.M31, -toPage.M32, -toPage.M33);
        RasterImageRotationTests.AssertSameImage(rectified, photo.Transform(negated, 160, 120, ResizeFilter.Lanczos3));
    }

    [Fact]
    public void Transform_Leaves_Points_Behind_The_Horizon_As_Background()
    {
        RasterImage source = RasterImageLayoutTests.Solid(10, 10, PixelFormat.Gray8, RgbaColor.Black);

        // W = 1 - x / 20 for output x: zero at x = 20 and negative beyond, where the inverse has no valid preimage.
        var perspective = new ProjectiveTransform(1, 0, 0.05, 0, 1, 0, 0, 0, 1);
        RasterImage result = source.Transform(perspective, 60, 10, ResizeFilter.Bilinear);

        for (int x = 25; x < 60; x++)
        {
            Assert.Equal(RgbaColor.White, result.GetPixel(x, 5));
        }

        Assert.Equal(RgbaColor.Black, result.GetPixel(2, 2));
    }

    // ---------------------------------------------------------------- DetectSkewAngle / Deskew

    [Theory]
    [InlineData(-7.0)]
    [InlineData(4.5)]
    [InlineData(2.0)]
    [InlineData(-0.8)]
    [InlineData(12.0)]
    public void DetectSkewAngle_Measures_A_Rotated_Text_Page(double skew)
    {
        RasterImage skewed = TextPage(600, 800).Rotate(skew, ResizeFilter.Bilinear);

        double detected = skewed.DetectSkewAngle();

        Assert.InRange(detected, -skew - 0.5, -skew + 0.5);
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void DetectSkewAngle_And_Deskew_Work_In_Every_Format(PixelFormat format)
    {
        RasterImage skewed = TextPage(500, 650).ConvertTo(format).Rotate(-5.5);

        Assert.InRange(skewed.DetectSkewAngle(), 5.0, 6.0);

        RasterImage straight = skewed.Deskew();
        Assert.Equal(format, straight.Format);
        Assert.True(straight.Width > skewed.Width && straight.Height > skewed.Height);
        Assert.InRange(straight.DetectSkewAngle(), -0.5, 0.5);
        RasterImageLayoutTests.AssertMono1PaddingIsZero(straight);
    }

    [Fact]
    public void DetectSkewAngle_Handles_Large_Pages_And_Light_Text_On_Dark()
    {
        RasterImage page = TextPage(1400, 1900);
        Assert.InRange(page.Rotate(3.0, ResizeFilter.Bilinear).DetectSkewAngle(), -3.5, -2.5);

        RasterImage inverted = page.ConvertTo(PixelFormat.Gray8);
        for (int i = 0; i < inverted.Data.Length; i++)
        {
            inverted.Data[i] = (byte)(255 - inverted.Data[i]);
        }

        Assert.InRange(inverted.Rotate(-4.0, ResizeFilter.Bilinear, RgbaColor.Black).DetectSkewAngle(), 3.5, 4.5);
    }

    [Fact]
    public void DetectSkewAngle_Of_A_Straight_Blank_Or_Flat_Page_Is_Zero()
    {
        Assert.InRange(TextPage(600, 800).DetectSkewAngle(), -0.1, 0.1);
        Assert.Equal(0.0, RasterImageLayoutTests.Solid(300, 200, PixelFormat.Rgb24, RgbaColor.White).DetectSkewAngle());
        Assert.Equal(0.0, new RasterImage(50, 50, PixelFormat.Rgba32).DetectSkewAngle());

        var faint = new RasterImage(200, 200, PixelFormat.Gray8);
        new Random(3).NextBytes(faint.Data);
        for (int i = 0; i < faint.Data.Length; i++)
        {
            faint.Data[i] = (byte)(200 + (faint.Data[i] % 10));
        }

        Assert.Equal(0.0, faint.DetectSkewAngle());
    }

    [Fact]
    public void Deskew_Straightens_A_Page_And_Normalizes_Orientation()
    {
        RasterImage skewed = Tagged(TextPage(600, 800).Rotate(6.0, ResizeFilter.Bilinear));

        RasterImage straight = skewed.Deskew();

        Assert.InRange(straight.DetectSkewAngle(), -0.4, 0.4);
        Assert.Equal(ExifOrientation.TopLeft, straight.Orientation);
        Assert.Equal(Icc, straight.GetIccProfileBytes());
        Assert.Equal(RgbaColor.White, straight.GetPixel(0, 0));
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Deskew_Below_The_Threshold_Returns_A_Copy(PixelFormat format)
    {
        RasterImage page = Tagged(TextPage(400, 500).ConvertTo(format));

        RasterImage straight = page.Deskew();
        RasterImage nearlyStraight = page.Rotate(0.4, ResizeFilter.Bilinear).Deskew(minAngleThreshold: 1.0);

        RasterImageRotationTests.AssertSameImage(page, straight);
        Assert.NotSame(page, straight);
        Assert.Equal(page.GetExifProfileBytes(), straight.GetExifProfileBytes());
        Assert.Equal(page.GetXmpProfileBytes(), straight.GetXmpProfileBytes());
        Assert.Equal(page.Rotate(0.4, ResizeFilter.Bilinear).Width, nearlyStraight.Width);
        RasterImageLayoutTests.AssertMono1PaddingIsZero(straight);
    }

    [Fact]
    public void DetectSkewAngle_And_Deskew_Validate_Their_Arguments()
    {
        RasterImage page = RasterImageRotationTests.CreateRandom(20, 20, PixelFormat.Gray8, seed: 14);

        Assert.Throws<ArgumentOutOfRangeException>(() => page.DetectSkewAngle(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => page.DetectSkewAngle(-5));
        Assert.Throws<ArgumentOutOfRangeException>(() => page.DetectSkewAngle(45.5));
        Assert.Throws<ArgumentOutOfRangeException>(() => page.DetectSkewAngle(double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => page.Deskew(maxAngleDegrees: 50));
        Assert.Throws<ArgumentOutOfRangeException>(() => page.Deskew(minAngleThreshold: -0.1));
        Assert.Throws<ArgumentOutOfRangeException>(() => page.Deskew(minAngleThreshold: double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => page.Deskew(filter: ResizeFilter.Box));
        _ = page.DetectSkewAngle(45);
    }

    // ---------------------------------------------------------------- EntropyCrop

    [Fact]
    public void EntropyCrop_Removes_A_Noisy_Low_Contrast_Border()
    {
        var image = new RasterImage(200, 150, PixelFormat.Gray8);
        var random = new Random(5);
        for (int i = 0; i < image.Data.Length; i++)
        {
            image.Data[i] = (byte)random.Next(200, 216);
        }

        FillRect(image, 50, 40, 80, 60, 0);
        FillRect(image, 60, 50, 60, 40, 255);

        RasterImage cropped = image.EntropyCrop();

        // The Sobel response extends one pixel outside the content on each side.
        RasterImageRotationTests.AssertSameImage(image.Crop(49, 39, 82, 62), cropped);

        RasterImage everything = image.EntropyCrop(0.0);
        Assert.True(everything.Width > 190 && everything.Height > 140, $"{everything.Width}x{everything.Height}");
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void EntropyCrop_Finds_High_Contrast_Content_In_Every_Format(PixelFormat format)
    {
        RgbaColor background = format == PixelFormat.Rgba32 ? RgbaColor.Transparent : RgbaColor.White;
        RasterImage image = Tagged(RasterImageLayoutTests.Solid(30, 20, format, background));
        for (int y = 5; y < 11; y++)
        {
            for (int x = 7; x < 17; x++)
            {
                image.SetPixel(x, y, RgbaColor.Black);
            }
        }

        RasterImage cropped = image.EntropyCrop();

        RasterImageRotationTests.AssertSameImage(image.Crop(6, 4, 12, 8), cropped);
        Assert.Equal(image.GetExifProfileBytes(), cropped.GetExifProfileBytes());
        Assert.Equal(Icc, cropped.GetIccProfileBytes());
        RasterImageLayoutTests.AssertMono1PaddingIsZero(cropped);
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void EntropyCrop_Of_A_Uniform_Image_Returns_A_Copy(PixelFormat format)
    {
        RasterImage image = RasterImageLayoutTests.Solid(13, 5, format, new RgbaColor(90, 90, 90, 200));

        foreach (double threshold in new[] { 0.0, 0.5, 1.0 })
        {
            RasterImage cropped = image.EntropyCrop(threshold);

            RasterImageRotationTests.AssertSameImage(image, cropped);
            Assert.NotSame(image, cropped);
            RasterImageLayoutTests.AssertMono1PaddingIsZero(cropped);
        }
    }

    [Fact]
    public void EntropyCrop_Threshold_One_Keeps_The_Strongest_Edges()
    {
        var image = new RasterImage(60, 40, PixelFormat.Gray8);
        image.Data.Fill(255);
        FillRect(image, 5, 5, 6, 6, 160); // a soft mark
        FillRect(image, 30, 20, 10, 8, 0); // a strong mark

        RasterImage strong = image.EntropyCrop(1.0);
        RasterImage both = image.EntropyCrop(0.2);

        Assert.True(strong.Width <= 12 && strong.Height <= 10, $"{strong.Width}x{strong.Height}");
        RasterImageRotationTests.AssertSameImage(image.Crop(4, 4, 37, 25), both);
    }

    [Fact]
    public void EntropyCrop_Validates_The_Threshold()
    {
        RasterImage image = RasterImageRotationTests.CreateRandom(5, 5, PixelFormat.Gray8, seed: 15);

        Assert.Throws<ArgumentOutOfRangeException>(() => image.EntropyCrop(-0.01));
        Assert.Throws<ArgumentOutOfRangeException>(() => image.EntropyCrop(1.01));
        Assert.Throws<ArgumentOutOfRangeException>(() => image.EntropyCrop(double.NaN));
    }

    // ---------------------------------------------------------------- Regressions: projective branch, FromQuad, inversion

    [Fact]
    public void Transform_Rectifies_An_Off_Center_Quad_Whose_Source_Center_Is_Beyond_The_Horizon()
    {
        // The source center (20, 30) has W = -0.5 under this homography, but the quad being rectified is in front.
        RasterImage source = RasterImageLayoutTests.Solid(40, 60, PixelFormat.Gray8, RgbaColor.Black);
        ProjectiveTransform homography = ProjectiveTransform.FromQuad((0, 0), (40, 0), (30, 10), (10, 10), (0, 0), (20, 0), (20, 10), (0, 10));
        Assert.True((20 * homography.M13) + (30 * homography.M23) + homography.M33 < 0);

        RasterImage nearest = source.Transform(homography, 20, 10, ResizeFilter.NearestNeighbor);
        Assert.All(nearest.ReadOnlyData.ToArray(), value => Assert.Equal(0, value));

        RasterImage bilinear = source.Transform(homography, 20, 10, ResizeFilter.Bilinear);
        for (int y = 2; y < 10; y++)
        {
            for (int x = 0; x < 20; x++)
            {
                Assert.Equal(RgbaColor.Black, bilinear.GetPixel(x, y));
            }
        }
    }

    [Fact]
    public void ProjectiveTransform_FromQuad_Handles_A_Homography_With_M33_Zero()
    {
        // The trapezoid's sides meet at (20, 0) and its horizon is y = 0, through the origin, so M33 is 0.
        (double X, double Y)[] src = [(10, 10), (30, 10), (40, 20), (0, 20)];
        (double X, double Y)[] dst = [(0, 0), (20, 0), (20, 10), (0, 10)];

        ProjectiveTransform homography = ProjectiveTransform.FromQuad(src[0], src[1], src[2], src[3], dst[0], dst[1], dst[2], dst[3]);

        double largest = new[] { homography.M11, homography.M12, homography.M13, homography.M21, homography.M22, homography.M23, homography.M31, homography.M32, homography.M33 }.Max(Math.Abs);
        Assert.Equal(1.0, largest, 12);
        Assert.InRange(Math.Abs(homography.M33), 0, 1e-12);
        for (int i = 0; i < 4; i++)
        {
            (double x, double y) = homography.TransformPoint(src[i].X, src[i].Y);
            Assert.Equal(dst[i].X, x, 8);
            Assert.Equal(dst[i].Y, y, 8);
        }

        RasterImage page = RasterImageLayoutTests.Solid(50, 30, PixelFormat.Gray8, RgbaColor.Black);
        RasterImage rectified = page.Transform(homography, 20, 10, ResizeFilter.NearestNeighbor);
        Assert.All(rectified.ReadOnlyData.ToArray(), value => Assert.Equal(0, value));
    }

    public static TheoryData<string> HorizonCases => new() { "source-center", "output-center", "general" };

    [Theory]
    [MemberData(nameof(HorizonCases))]
    public void Transform_Gives_Identical_Results_For_A_Homography_And_Its_Multiples(string kind)
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(40, 60, PixelFormat.Rgba32, seed: 21);
        ProjectiveTransform homography;
        switch (kind)
        {
            case "source-center":
                // W = 1 - 0.05·x vanishes at the source center x = 20.
                homography = new ProjectiveTransform(1, 0, -0.05, 0, 1, 0, 0, 0, 1);
                break;
            case "output-center":
                // The inverse's W = 1 - 0.05·x vanishes at the output center x = 20.
                Assert.True(new ProjectiveTransform(1, 0, -0.05, 0, 1, 0, 0, 0, 1).TryInvert(out homography));
                break;
            default:
                homography = ProjectiveTransform.FromQuad((3, 4), (37, 1), (33, 55), (6, 50), (0, 0), (40, 0), (40, 60), (0, 60));
                break;
        }

        ProjectiveTransform negated = new(
            -homography.M11, -homography.M12, -homography.M13, -homography.M21, -homography.M22, -homography.M23, -homography.M31, -homography.M32, -homography.M33);
        foreach (ResizeFilter filter in WarpFilters)
        {
            RasterImage expected = source.Transform(homography, 40, 60, filter);
            RasterImageRotationTests.AssertSameImage(expected, source.Transform(negated, 40, 60, filter));
        }
    }

    [Theory]
    [InlineData(1e120)]
    [InlineData(1e-120)]
    public void ProjectiveTransform_TryInvert_Handles_Extreme_Uniform_Scales(double scale)
    {
        var homography = new ProjectiveTransform(2 * scale, 0.5 * scale, 0.001 * scale, 0.25 * scale, 3 * scale, 0.002 * scale, 4 * scale, 5 * scale, scale);

        Assert.True(homography.TryInvert(out ProjectiveTransform inverse));
        (double x, double y) = homography.TransformPoint(7, 9);
        (double bx, double by) = inverse.TransformPoint(x, y);
        Assert.Equal(7, bx, 9);
        Assert.Equal(9, by, 9);

        // The true inverse (not just a multiple): M⁻¹ · M = I.
        ProjectiveTransform product = homography.Then(inverse);
        Assert.Equal(1, product.M11, 9);
        Assert.Equal(1, product.M22, 9);
        Assert.Equal(1, product.M33, 9);
        Assert.Equal(0, product.M12, 9);
        Assert.Equal(0, product.M31, 9);
    }

    [Theory]
    [InlineData(1e200)]
    [InlineData(1e-200)]
    public void AffineTransform_TryInvert_Handles_Extreme_Uniform_Scales(double scale)
    {
        AffineTransform transform = AffineTransform.CreateRotation(30).Then(AffineTransform.CreateScale(scale)).Then(AffineTransform.CreateTranslation(3 * scale, -2 * scale));

        Assert.True(transform.TryInvert(out AffineTransform inverse));
        (double x, double y) = transform.TransformPoint(5, -4);
        (double bx, double by) = inverse.TransformPoint(x, y);
        Assert.Equal(5, bx, 9);
        Assert.Equal(-4, by, 9);
        Assert.False(AffineTransform.CreateScale(scale, 0).TryInvert(out _));
    }

    // ---------------------------------------------------------------- Regressions: identity fast path

    [Fact]
    public void Identity_Transforms_Return_An_Exact_Copy_Including_Transparent_Color_Bytes()
    {
        RasterImage source = Tagged(RasterImageRotationTests.CreateRandom(9, 7, PixelFormat.Rgba32, seed: 22));
        for (int i = 3; i < source.Data.Length; i += 12)
        {
            source.Data[i] = 0; // fully transparent, with arbitrary color bytes that resampling would clear
        }

        foreach (ResizeFilter filter in WarpFilters)
        {
            RasterImage[] results =
            [
                source.Transform(AffineTransform.Identity, 9, 7, filter),
                source.Transform(ProjectiveTransform.Identity, 9, 7, filter),
                source.Transform(new ProjectiveTransform(-2.5, 0, 0, 0, -2.5, 0, 0, 0, -2.5), 9, 7, filter),
                source.Skew(0, 0, filter),
                source.Skew(-0.0, 0.0, filter),
            ];

            foreach (RasterImage result in results)
            {
                RasterImageRotationTests.AssertSameImage(source, result);
                Assert.NotSame(source, result);
                Assert.Equal(source.GetXmpProfileBytes(), result.GetXmpProfileBytes());
                Assert.Equal(source.GetExifProfileBytes(), result.GetExifProfileBytes());
            }
        }

        // A different output size still resamples.
        Assert.Equal(10, source.Transform(AffineTransform.Identity, 10, 7).Width);
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Identity_Transform_Copies_Mono1_With_Zero_Padding(PixelFormat format)
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(13, 5, format, seed: 23);

        RasterImage copy = source.Transform(ProjectiveTransform.Identity, 13, 5);

        RasterImageLayoutTests.AssertMono1PaddingIsZero(copy);
        Assert.Equal(source.Width, copy.Width);
        for (int y = 0; y < 5; y++)
        {
            for (int x = 0; x < 13; x++)
            {
                Assert.Equal(source.GetPixel(x, y), copy.GetPixel(x, y));
            }
        }
    }

    [Theory]
    [InlineData(0.0, 15.0)]
    [InlineData(3.3, 15.0)]
    [InlineData(-7.45, 15.0)]
    [InlineData(-20.0, 15.0)]
    [InlineData(2.0, 0.7)]
    [InlineData(-38.0, 30.006)]
    [InlineData(12.0, 45.0)]
    public void DetectSkewAngle_Is_Identical_For_Any_Worker_Count(double skew, double maxAngleDegrees)
    {
        RasterImage page = TextPage(500, 650).Rotate(skew, ResizeFilter.Bilinear);

        double sequential = page.DetectSkewAngleCore(maxAngleDegrees, workers: 1);

        foreach (int workers in new[] { 2, 3, 8, 1000 })
        {
            Assert.Equal(sequential, page.DetectSkewAngleCore(maxAngleDegrees, workers));
        }

        Assert.Equal(sequential, page.DetectSkewAngle(maxAngleDegrees));
    }

    [Theory]
    [InlineData(100, 100, 0.0)] // One row at 0° and at its neighbors: the unrotated image wins.
    [InlineData(100, 104, -13.0)] // One row over a range of angles: the earliest candidate wins.
    [InlineData(20, 180, 0.0)] // Never one row within ±15°: every candidate ties, so the unrotated image wins.
    public void DetectSkewAngle_Breaks_Ties_Like_A_Sequential_Search(int firstY, int secondY, double expected)
    {
        // Two ink pixels: the score of every angle is 2 or 4, so nearly all candidates tie. The expected angles were
        // recorded from the original one-angle-at-a-time search.
        var image = new RasterImage(200, 200, PixelFormat.Gray8);
        image.Data.Fill(255);
        image.GetRowSpan(firstY)[90] = 0;
        image.GetRowSpan(secondY)[110] = 0;

        Assert.Equal(expected, image.DetectSkewAngleCore(15.0, workers: 1));
        for (int run = 0; run < 20; run++)
        {
            Assert.Equal(expected, image.DetectSkewAngleCore(15.0, workers: 8));
        }
    }

    // ---------------------------------------------------------------- Regressions: edge cases

    [Fact]
    public void DetectSkewAngle_Never_Exceeds_The_Largest_Angle_After_Rounding()
    {
        // Content skewed beyond the search range pushes the best angle to the boundary, which rounds outward.
        RasterImage page = TextPage(500, 650).Rotate(-38.0, ResizeFilter.Bilinear);

        double detected = page.DetectSkewAngle(30.006);

        Assert.InRange(detected, -30.006, 30.006);
        Assert.InRange(page.DetectSkewAngle(0.004), -0.004, 0.004);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 50)]
    [InlineData(50, 1)]
    [InlineData(2, 2)]
    public void Tiny_And_One_Dimensional_Images_Are_Handled(int width, int height)
    {
        var image = new RasterImage(width, height, PixelFormat.Gray8);
        for (int i = 0; i < image.Data.Length; i++)
        {
            image.Data[i] = (byte)(i % 2 == 0 ? 0 : 255);
        }

        Assert.InRange(image.DetectSkewAngle(), -15, 15);
        Assert.True(image.Deskew().Width >= width);

        RasterImage rotated = image.Rotate(33.0);
        Assert.True(rotated.Width >= 1 && rotated.Height >= 1);
        RasterImage kept = image.Rotate(33.0, expandCanvas: false);
        Assert.Equal((width, height), (kept.Width, kept.Height));
        RasterImage skewed = image.Skew(10, -10, ResizeFilter.Bilinear);
        Assert.True(skewed.Width >= width && skewed.Height >= height, $"{skewed.Width}x{skewed.Height}");

        foreach (double threshold in new[] { 0.0, 1.0 })
        {
            RasterImage cropped = image.EntropyCrop(threshold);
            Assert.InRange(cropped.Width, 1, width);
            Assert.InRange(cropped.Height, 1, height);
        }
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(1.0)]
    public void EntropyCrop_Of_A_1x1_Or_2x2_Checker_Keeps_Everything(double threshold)
    {
        RasterImage single = RasterImageRotationTests.CreateRandom(1, 1, PixelFormat.Gray8, seed: 24);
        RasterImageRotationTests.AssertSameImage(single, single.EntropyCrop(threshold));

        var checker = new RasterImage(2, 2, PixelFormat.Gray8);
        checker.Data[1] = 255;
        checker.Data[2] = 255;

        // Every pixel of the checker has the same gradient magnitude, so nothing is trimmed.
        RasterImageRotationTests.AssertSameImage(checker, checker.EntropyCrop(threshold));
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Rotate_Handles_Negative_Zero_Huge_Angles_And_Unexpanded_270(PixelFormat format)
    {
        RasterImage source = Tagged(RasterImageRotationTests.CreateRandom(20, 10, format, seed: 25));

        RasterImage negativeZero = source.Rotate(-0.0);
        RasterImageRotationTests.AssertSameImage(source.Rotate(RotationAngle.None), negativeZero);
        Assert.Equal(source.GetXmpProfileBytes(), negativeZero.GetXmpProfileBytes());

        foreach (double huge in new[] { 1e300, -1e300, double.MaxValue, double.MinValue })
        {
            RasterImage rotated = source.Rotate(huge, ResizeFilter.Bilinear);
            Assert.True(rotated.Width >= 1 && rotated.Height >= 1);
            RasterImageLayoutTests.AssertMono1PaddingIsZero(rotated);
        }

        RasterImage turned = source.Rotate(270.0, ResizeFilter.NearestNeighbor, expandCanvas: false);
        Assert.Equal((20, 10), (turned.Width, turned.Height));
        Assert.Equal(XmpWithoutOrientation, turned.GetXmpProfileBytes());
        Assert.Equal(ExifOrientation.TopLeft, turned.Orientation);
        RasterImageRotationTests.AssertSameImage(turned, source.Rotate(-90.0, ResizeFilter.NearestNeighbor, expandCanvas: false));
        RasterImageLayoutTests.AssertMono1PaddingIsZero(turned);
    }

    [Fact]
    public void Deskew_Removes_The_Xmp_Orientation_When_It_Rotates()
    {
        RasterImage skewed = Tagged(TextPage(600, 800).Rotate(5.0, ResizeFilter.Bilinear));

        RasterImage straight = skewed.Deskew();

        Assert.NotEqual(skewed.Width, straight.Width);
        Assert.Equal(XmpWithoutOrientation, straight.GetXmpProfileBytes());
        Assert.Equal(ExifOrientation.TopLeft, straight.Orientation);
    }

    [Theory]
    [InlineData(double.Epsilon)]
    [InlineData(1e-12)]
    [InlineData(0.004)]
    public void DetectSkewAngle_Of_A_Tiny_Range_Returns_Zero_Immediately(double maxAngleDegrees)
    {
        var image = new RasterImage(2, 2, PixelFormat.Gray8, [0, 0, 255, 255]);

        Assert.Equal(0.0, image.DetectSkewAngle(maxAngleDegrees));
        RasterImageRotationTests.AssertSameImage(image, image.Deskew(maxAngleDegrees, 0.0));
    }

    [Fact]
    public void ProjectiveTransform_TryInvert_Rejects_A_Matrix_With_Proportional_Rows()
    {
        // Row 3 is 3 × row 2: the determinant is exactly 0, though normalizing by 33 leaves rounding noise in it.
        Assert.False(new ProjectiveTransform(1, 0, 0, 0, 1, 11, 0, 3, 33).TryInvert(out _));
        Assert.Throws<ArgumentException>(() => new RasterImage(4, 4, PixelFormat.Gray8).Transform(new ProjectiveTransform(1, 0, 0, 0, 1, 11, 0, 3, 33), 4, 4));
    }

    [Fact]
    public void Transform_Shows_A_Source_That_The_Output_Grid_Samples_Miss()
    {
        // W = 1 + x/8 > 0 over the whole source, which maps into the first few columns: a wide canvas whose sampling
        // grid never lands there must still show it, exactly as a narrow canvas does.
        var source = new RasterImage(10, 10, PixelFormat.Gray8);
        var homography = new ProjectiveTransform(1, 0, 0.125, 0, 1, 0, 0, 0, 1);

        RasterImage narrow = source.Transform(homography, 10, 10, ResizeFilter.NearestNeighbor, RgbaColor.White);
        RasterImage wide = source.Transform(homography, 512, 10, ResizeFilter.NearestNeighbor, RgbaColor.White);

        Assert.Equal(30, CountBlack(narrow));
        Assert.Equal(30, CountBlack(wide));
        for (int y = 0; y < 10; y++)
        {
            for (int x = 0; x < 10; x++)
            {
                Assert.Equal(narrow.GetPixel(x, y), wide.GetPixel(x, y));
            }
        }

        static int CountBlack(RasterImage image)
        {
            int count = 0;
            for (int y = 0; y < image.Height; y++)
            {
                foreach (byte value in image.GetReadOnlyRowSpan(y))
                {
                    count += value == 0 ? 1 : 0;
                }
            }

            return count;
        }
    }

    [Fact]
    public void Transform_By_A_Positive_Multiple_Of_A_Homography_Is_Byte_Identical()
    {
        var ramp = new RasterImage(20, 1, PixelFormat.Gray8);
        for (int x = 0; x < 20; x++)
        {
            ramp.GetRowSpan(0)[x] = (byte)(x * 13);
        }

        var homography = new ProjectiveTransform(0.5, 0, 0, 0, 1, 0, 0, 0, 1);
        var tripled = new ProjectiveTransform(1.5, 0, 0, 0, 3, 0, 0, 0, 3);
        foreach (ResizeFilter filter in WarpFilters)
        {
            RasterImageRotationTests.AssertSameImage(ramp.Transform(homography, 20, 1, filter), ramp.Transform(tripled, 20, 1, filter));
        }
    }

    [Theory]
    [InlineData(PixelFormat.Rgba32)]
    [InlineData(PixelFormat.Mono1)]
    public void Transform_By_A_Subnormal_Multiple_Of_The_Identity_Is_An_Exact_Copy(PixelFormat format)
    {
        RasterImage source = Tagged(RasterImageRotationTests.CreateRandom(9, 7, format, seed: 23));
        var tiny = new ProjectiveTransform(double.Epsilon, 0, 0, 0, double.Epsilon, 0, 0, 0, double.Epsilon);

        RasterImage copy = source.Transform(tiny, 9, 7);

        RasterImageRotationTests.AssertSameImage(source, copy);
        RasterImageLayoutTests.AssertMono1PaddingIsZero(copy);
    }

    // ---------------------------------------------------------------- helpers

    private static RasterImage Tagged(RasterImage image) =>
        image.WithIccProfile(Icc).WithXmpProfile(XmpWithOrientation).WithOrientation(ExifOrientation.RightTop);

    private static void MakeOpaque(RasterImage image)
    {
        for (int i = 3; i < image.Data.Length; i += 4)
        {
            image.Data[i] = 255;
        }
    }

    /// <summary>A smooth Gray8 pattern (low-frequency waves), which interpolation reproduces closely.</summary>
    private static RasterImage Smooth(int width, int height)
    {
        var image = new RasterImage(width, height, PixelFormat.Gray8);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                image.Data[(y * width) + x] = (byte)Math.Round(128 + (70 * Math.Sin(x / 9.0)) + (40 * Math.Cos(y / 7.0)));
            }
        }

        return image;
    }

    /// <summary>A white Gray8 page with lines of black "words" (blocks 9 pixels tall, one line every 26 pixels).</summary>
    internal static RasterImage TextPage(int width, int height)
    {
        var page = new RasterImage(width, height, PixelFormat.Gray8);
        page.Data.Fill(255);
        var random = new Random(42);
        for (int lineY = 60; lineY + 9 < height - 60; lineY += 26)
        {
            int x = 50 + random.Next(0, 30);
            int lineEnd = width - 50 - random.Next(0, width / 4);
            while (x < lineEnd)
            {
                int end = Math.Min(lineEnd, x + random.Next(12, 60));
                FillRect(page, x, lineY, end - x, 9, 0);
                x = end + random.Next(7, 15);
            }
        }

        return page;
    }

    private static void FillRect(RasterImage image, int x0, int y0, int width, int height, byte value)
    {
        for (int y = y0; y < y0 + height; y++)
        {
            image.GetRowSpan(y).Slice(x0, width).Fill(value);
        }
    }

    /// <summary>The brightness-weighted centroid of a Gray8 image in continuous coordinates.</summary>
    private static (double X, double Y) Centroid(RasterImage image)
    {
        double sum = 0;
        double sx = 0;
        double sy = 0;
        for (int y = 0; y < image.Height; y++)
        {
            for (int x = 0; x < image.Width; x++)
            {
                double v = image.GetPixel(x, y).R;
                sum += v;
                sx += v * (x + 0.5);
                sy += v * (y + 0.5);
            }
        }

        return (sx / sum, sy / sum);
    }

    /// <summary>The mean x of the dark pixels of row <paramref name="y"/>.</summary>
    private static double DarkColumn(RasterImage image, int y)
    {
        double sum = 0;
        int count = 0;
        for (int x = 0; x < image.Width; x++)
        {
            RgbaColor pixel = image.GetPixel(x, y);
            if (pixel.A >= 128 && pixel.ToGray8() < 128)
            {
                sum += x;
                count++;
            }
        }

        Assert.True(count > 0, $"no dark pixel in row {y}");
        return sum / count;
    }
}
