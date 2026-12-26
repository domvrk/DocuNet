using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

public sealed class DocumentFlipAndOrientationTests
{
    [Theory]
    [InlineData(FlipMode.Horizontal)]
    [InlineData(FlipMode.Vertical)]
    public void Raster_Page_Flip_Flips_The_Image_And_Keeps_The_Size(FlipMode mode)
    {
        RasterImage image = RasterImageRotationTests.CreateRandom(30, 10, PixelFormat.Rgb24, seed: 1, dpiX: 144, dpiY: 72);
        var frame = new AnimationFrameMetadata { Delay = TimeSpan.FromMilliseconds(40) };
        DocumentPage page = DocumentPage.FromRaster(image, frame);

        DocumentPage flipped = page.Flip(mode);

        Assert.True(flipped.IsRaster);
        Assert.Equal((page.WidthPoints, page.HeightPoints), (flipped.WidthPoints, flipped.HeightPoints));
        Assert.Same(frame, flipped.FrameMetadata);
        RasterImageRotationTests.AssertSameImage(image.Flip(mode), flipped.RenderToRaster());
    }

    [Fact]
    public void Vector_Page_Flip_Stays_Lazy_And_Composes_With_Rotation()
    {
        int calls = 0;
        RasterImage source = RasterImageRotationTests.CreateRandom(20, 10, PixelFormat.Gray8, seed: 2);
        DocumentPage page = DocumentPage.FromVector(200, 100, _ =>
        {
            calls++;
            return source;
        });

        DocumentPage result = page.Rotate(RotationAngle.Clockwise90).Flip(FlipMode.Horizontal).Rotate(RotationAngle.Clockwise180);

        Assert.False(result.IsRaster);
        Assert.Equal(0, calls);
        Assert.Equal((100.0, 200.0), (result.WidthPoints, result.HeightPoints));
        RasterImage rendered = result.RenderToRaster(72);
        Assert.Equal(1, calls);
        RasterImage expected = source.Rotate(RotationAngle.Clockwise90).Flip(FlipMode.Horizontal).Rotate(RotationAngle.Clockwise180);
        RasterImageRotationTests.AssertSameImage(expected, rendered);
    }

    [Fact]
    public void Document_Flip_And_FlipPage_Keep_Source_Format_And_Animation()
    {
        RasterImage a = RasterImageRotationTests.CreateRandom(5, 3, PixelFormat.Mono1, seed: 3);
        RasterImage b = RasterImageRotationTests.CreateRandom(4, 6, PixelFormat.Rgba32, seed: 4);
        var animation = new AnimationMetadata { RepeatCount = 2 };
        using var document = new Document([DocumentPage.FromRaster(a), DocumentPage.FromRaster(b)], DocumentFormat.Gif, null, animation);

        using Document flipped = document.Flip(FlipMode.Vertical);
        using Document onePage = document.FlipPage(1, FlipMode.Horizontal);

        Assert.Equal(DocumentFormat.Gif, flipped.SourceFormat);
        Assert.Same(animation, flipped.Animation);
        RasterImageRotationTests.AssertSameImage(a.Flip(FlipMode.Vertical), flipped[0].RenderToRaster());
        RasterImageRotationTests.AssertSameImage(b.Flip(FlipMode.Vertical), flipped[1].RenderToRaster());
        Assert.Same(document[0], onePage[0]);
        RasterImageRotationTests.AssertSameImage(b.Flip(FlipMode.Horizontal), onePage[1].RenderToRaster());
        Assert.Throws<ArgumentOutOfRangeException>(() => document.FlipPage(2, FlipMode.Vertical));
        Assert.Throws<ArgumentOutOfRangeException>(() => document.Flip((FlipMode)(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => document[0].Flip((FlipMode)2));
    }

    [Theory]
    [InlineData(ExifOrientation.TopLeft)]
    [InlineData(ExifOrientation.BottomRight)]
    [InlineData(ExifOrientation.RightTop)]
    [InlineData(ExifOrientation.RightBottom)]
    public void Raster_Page_AutoOrient_Uses_The_Upright_Size(ExifOrientation orientation)
    {
        RasterImage image = RasterImageRotationTests.CreateRandom(30, 10, PixelFormat.Rgb24, seed: 5, dpiX: 144, dpiY: 72)
            .WithOrientation(orientation);
        DocumentPage page = DocumentPage.FromRaster(image);

        DocumentPage upright = page.AutoOrient();

        bool swap = orientation >= ExifOrientation.LeftTop;
        Assert.Equal(swap ? (10.0, 15.0) : (15.0, 10.0), (upright.WidthPoints, upright.HeightPoints));
        Assert.Equal(ExifOrientation.TopLeft, upright.Orientation);
        RasterImageRotationTests.AssertSameImage(image.AutoOrient(), upright.RenderToRaster());
    }

    [Fact]
    public void Lazy_Page_With_A_Known_Orientation_Swaps_The_Size_Without_Rendering()
    {
        int calls = 0;
        RasterImage source = RasterImageRotationTests.CreateRandom(20, 10, PixelFormat.Gray8, seed: 6).WithOrientation(ExifOrientation.LeftBottom);
        DocumentPage page = DocumentPage.FromOrientedVector(200, 100, (_, _) =>
        {
            calls++;
            return source;
        }, ExifOrientation.LeftBottom);
        Assert.Equal(ExifOrientation.LeftBottom, page.Orientation);

        DocumentPage upright = page.AutoOrient();

        Assert.False(upright.IsRaster);
        Assert.Equal(0, calls);
        Assert.Equal((100.0, 200.0), (upright.WidthPoints, upright.HeightPoints));
        Assert.Equal(ExifOrientation.TopLeft, upright.Orientation);
        RasterImage rendered = upright.RenderToRaster();
        Assert.Equal(1, calls);
        RasterImageRotationTests.AssertSameImage(source.AutoOrient(), rendered);
        Assert.Equal(ExifOrientation.TopLeft, rendered.Orientation);

        // Already upright: no extra work on rendering.
        DocumentPage again = upright.AutoOrient();
        Assert.Equal((100.0, 200.0), (again.WidthPoints, again.HeightPoints));
    }

    [Fact]
    public void Lazy_Page_Rotations_That_Cancel_Out_Still_Reset_The_Orientation()
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(20, 10, PixelFormat.Gray8, seed: 10).WithOrientation(ExifOrientation.RightTop);
        DocumentPage page = DocumentPage.FromOrientedVector(200, 100, (_, _) => source, ExifOrientation.RightTop);

        DocumentPage turned = page.Rotate(RotationAngle.Clockwise90).Rotate(RotationAngle.Clockwise270);
        RasterImage rendered = turned.RenderToRaster();
        DocumentPage upright = turned.AutoOrient();

        // As on a raster image, where both Rotate calls reset the orientation to 1.
        RasterImage expected = source.Rotate(RotationAngle.Clockwise90).Rotate(RotationAngle.Clockwise270);
        Assert.Equal(ExifOrientation.TopLeft, expected.Orientation);
        Assert.Equal(ExifOrientation.TopLeft, turned.Orientation);
        Assert.Equal(ExifOrientation.TopLeft, rendered.Orientation);
        RasterImageRotationTests.AssertSameImage(expected, rendered);
        Assert.Equal(ExifOrientation.RightTop, source.Orientation); // the rasterizer's image is not changed

        // AutoOrient trusts the known orientation (1): no transform and no size swap, consistent with the rendered image.
        Assert.Equal((200.0, 100.0), (upright.WidthPoints, upright.HeightPoints));
        RasterImage uprightImage = upright.RenderToRaster();
        RasterImageRotationTests.AssertSameImage(rendered.AutoOrient(), uprightImage);
        Assert.Equal((20, 10), (uprightImage.Width, uprightImage.Height));
        Assert.Equal(ExifOrientation.TopLeft, uprightImage.Orientation);

        // Rotate(None) changes nothing, as on a raster image.
        Assert.Equal(ExifOrientation.RightTop, page.Rotate(RotationAngle.None).RenderToRaster().Orientation);
    }

    [Fact]
    public void Lazy_Page_Without_A_Known_Orientation_Keeps_Its_Size_But_Renders_Upright()
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(20, 10, PixelFormat.Rgb24, seed: 7).WithOrientation(ExifOrientation.RightTop);
        DocumentPage page = DocumentPage.FromVector(200, 100, _ => source);

        DocumentPage upright = page.AutoOrient();

        Assert.Null(page.Orientation);
        Assert.Equal((200.0, 100.0), (upright.WidthPoints, upright.HeightPoints));
        RasterImage rendered = upright.RenderToRaster();
        Assert.Equal((10, 20), (rendered.Width, rendered.Height));
        Assert.Equal(ExifOrientation.TopLeft, rendered.Orientation);
    }

    [Fact]
    public void Lazy_Page_Known_To_Have_No_Orientation_Renders_Without_A_Copy()
    {
        // A TIFF page without an Orientation tag: AutoOrient must not copy the rendered pixels.
        RasterImage source = RasterImageRotationTests.CreateRandom(1500, 1000, PixelFormat.Rgb24, seed: 11);
        DocumentPage page = DocumentPage.FromOrientedVector(1500, 1000, (_, _) => source, orientation: null);

        DocumentPage upright = page.AutoOrient();
        upright.RenderToRaster(); // warm up
        long before = GC.GetAllocatedBytesForCurrentThread();
        RasterImage rendered = upright.RenderToRaster();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Same(source, rendered);
        Assert.InRange(allocated, 0, 32 * 1024); // no copy of the 4.5 MB of pixels
        Assert.Equal((1500.0, 1000.0), (upright.WidthPoints, upright.HeightPoints));
        Assert.Null(upright.Orientation);

        // Still none after a rotation or a flip, which do reorient the pixels once.
        DocumentPage turned = page.Rotate(RotationAngle.Clockwise90).Flip(FlipMode.Vertical);
        RasterImage turnedImage = turned.RenderToRaster();
        RasterImageRotationTests.AssertSameImage(turnedImage, turned.AutoOrient().RenderToRaster());
        Assert.Equal((1000.0, 1500.0), (turned.AutoOrient().WidthPoints, turned.AutoOrient().HeightPoints));

        // The frame metadata is kept.
        var frame = new AnimationFrameMetadata { Delay = TimeSpan.FromMilliseconds(30) };
        Assert.Same(frame, page.WithFrameMetadata(frame).AutoOrient().FrameMetadata);
    }

    [Fact]
    public void Lazy_Page_Of_Unknown_Orientation_Still_Auto_Orients_On_Rendering()
    {
        // A vector page whose rendered image turns out to carry an orientation (unknown up front) is still oriented,
        // and so is a transformed page, whose orientation the transform may have changed.
        RasterImage source = RasterImageRotationTests.CreateRandom(20, 10, PixelFormat.Rgb24, seed: 12);
        RasterImage oriented = source.WithOrientation(ExifOrientation.LeftTop);
        DocumentPage vector = DocumentPage.FromVector(200, 100, _ => oriented);
        DocumentPage transformed = DocumentPage.FromOrientedVector(200, 100, (_, _) => source, orientation: null)
            .Transform(image => image.WithOrientation(ExifOrientation.RightBottom));

        RasterImageRotationTests.AssertSameImage(oriented.AutoOrient(), vector.AutoOrient().RenderToRaster());
        Assert.Equal((10, 20), (transformed.AutoOrient().RenderToRaster().Width, transformed.AutoOrient().RenderToRaster().Height));
        RasterImageRotationTests.AssertSameImage(
            source.WithOrientation(ExifOrientation.RightBottom).AutoOrient(), transformed.AutoOrient().RenderToRaster());
    }

    [Fact]
    public void Document_AutoOrient_Orients_Every_Page()
    {
        RasterImage a = RasterImageRotationTests.CreateRandom(6, 3, PixelFormat.Rgb24, seed: 8).WithOrientation(ExifOrientation.RightTop);
        RasterImage b = RasterImageRotationTests.CreateRandom(6, 3, PixelFormat.Gray8, seed: 9);
        using var document = new Document([DocumentPage.FromRaster(a), DocumentPage.FromRaster(b)], DocumentFormat.Tiff);

        using Document upright = document.AutoOrient();

        Assert.Equal(DocumentFormat.Tiff, upright.SourceFormat);
        RasterImageRotationTests.AssertSameImage(a.AutoOrient(), upright[0].RenderToRaster());
        RasterImageRotationTests.AssertSameImage(b, upright[1].RenderToRaster());
        Assert.NotSame(b, upright[1].RenderToRaster());
    }

    [Fact]
    public void DocumentInfo_Carries_The_Orientation()
    {
        var info = new DocumentInfo(DocumentFormat.Jpeg, 10, 20, 72, 72, 1, PixelFormat.Rgb24) { Orientation = ExifOrientation.LeftTop };
        Assert.Equal(ExifOrientation.LeftTop, info.Orientation);
        Assert.Null(new DocumentInfo(DocumentFormat.Jpeg, 10, 20, 72, 72, 1, PixelFormat.Rgb24).Orientation);
        Assert.NotEqual(info, info with { Orientation = null });

        using Document document = Document.FromRaster(new RasterImage(4, 2, PixelFormat.Gray8).WithOrientation(ExifOrientation.BottomLeft));
        Assert.Equal(ExifOrientation.BottomLeft, DocumentInfo.FromDocument(document, DocumentFormat.Png).Orientation);
    }
}
