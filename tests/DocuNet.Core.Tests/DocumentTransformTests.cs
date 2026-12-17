using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

public sealed class DocumentTransformTests
{
    [Fact]
    public void Raster_Page_Transform_Runs_Now_And_Takes_The_New_Size()
    {
        RasterImage image = RasterImageRotationTests.CreateRandom(40, 20, PixelFormat.Rgb24, seed: 1, dpiX: 144, dpiY: 144);
        DocumentPage page = DocumentPage.FromRaster(image);
        int calls = 0;

        DocumentPage transformed = page.Transform(img =>
        {
            calls++;
            return img.Crop(10, 5, 20, 10);
        });

        Assert.Equal(1, calls);
        Assert.True(transformed.IsRaster);
        Assert.Equal(10.0, transformed.WidthPoints, 9);
        Assert.Equal(5.0, transformed.HeightPoints, 9);
        RasterImageRotationTests.AssertSameImage(image.Crop(10, 5, 20, 10), transformed.RenderToRaster());
        Assert.Equal(1, calls);

        // The source page is unchanged.
        Assert.Same(image, page.RenderToRaster());
    }

    [Fact]
    public void Vector_Page_Transform_Stays_Lazy_And_Runs_Per_Render()
    {
        int renders = 0;
        int transforms = 0;
        double? lastDpi = null;
        RasterImage source = RasterImageRotationTests.CreateRandom(30, 10, PixelFormat.Gray8, seed: 2);
        DocumentPage page = DocumentPage.FromVector(300, 100, dpi =>
        {
            renders++;
            lastDpi = dpi;
            return source;
        });

        DocumentPage transformed = page.Transform(img =>
        {
            transforms++;
            return img.Resize(15, 5, ResizeFilter.Box);
        });

        Assert.False(transformed.IsRaster);
        Assert.Equal(0, renders);
        Assert.Equal(0, transforms);
        Assert.Equal(300, transformed.WidthPoints);
        Assert.Equal(100, transformed.HeightPoints);

        RasterImage rendered = transformed.RenderToRaster(48);
        Assert.Equal((1, 1, 48.0), (renders, transforms, lastDpi));
        RasterImageRotationTests.AssertSameImage(source.Resize(15, 5, ResizeFilter.Box), rendered);

        transformed.RenderToRaster(24);
        Assert.Equal((2, 2, 24.0), (renders, transforms, lastDpi));

        Assert.Same(source, page.RenderToRaster());
    }

    [Fact]
    public void Vector_Page_Transform_Applies_Pending_Rotation_First_And_Later_Rotations_After()
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(9, 5, PixelFormat.Mono1, seed: 3);
        DocumentPage page = DocumentPage.FromVector(90, 50, _ => source);
        static RasterImage Crop(RasterImage image) => image.Crop(1, 0, image.Width - 1, image.Height);

        // Rotate, then crop: the crop sees the rotated image.
        DocumentPage rotatedThenCropped = page.Rotate(RotationAngle.Clockwise90).Transform(Crop);
        Assert.Equal(50, rotatedThenCropped.WidthPoints);
        Assert.Equal(90, rotatedThenCropped.HeightPoints);
        RasterImageRotationTests.AssertSameImage(Crop(source.Rotate(RotationAngle.Clockwise90)), rotatedThenCropped.RenderToRaster());

        // Crop, then rotate: the rotation applies to the cropped image.
        DocumentPage croppedThenRotated = page.Transform(Crop).Rotate(RotationAngle.Clockwise90);
        Assert.Equal(50, croppedThenRotated.WidthPoints);
        Assert.Equal(90, croppedThenRotated.HeightPoints);
        RasterImageRotationTests.AssertSameImage(Crop(source).Rotate(RotationAngle.Clockwise90), croppedThenRotated.RenderToRaster());

        // Chained transforms run in call order.
        DocumentPage chained = page.Transform(img => img.Resize(18, 10, ResizeFilter.NearestNeighbor)).Transform(Crop);
        RasterImageRotationTests.AssertSameImage(Crop(source.Resize(18, 10, ResizeFilter.NearestNeighbor)), chained.RenderToRaster());

        // Raster pages compose the same way.
        DocumentPage raster = DocumentPage.FromRaster(source).Rotate(RotationAngle.Clockwise180).Transform(Crop);
        RasterImageRotationTests.AssertSameImage(Crop(source.Rotate(RotationAngle.Clockwise180)), raster.RenderToRaster());
    }

    [Fact]
    public void Page_Transform_Validates_The_Delegate_And_Its_Result()
    {
        DocumentPage raster = DocumentPage.FromRaster(new RasterImage(2, 2, PixelFormat.Gray8));
        DocumentPage vector = DocumentPage.FromVector(10, 10, _ => new RasterImage(2, 2, PixelFormat.Gray8));

        Assert.Equal("transform", Assert.Throws<ArgumentNullException>(() => raster.Transform(null!)).ParamName);
        Assert.Equal("transform", Assert.Throws<ArgumentNullException>(() => vector.Transform(null!)).ParamName);

        Assert.Throws<InvalidOperationException>(() => raster.Transform(_ => null!));

        // A vector page only finds out when rendered.
        DocumentPage lazyNull = vector.Transform(_ => null!);
        Assert.Throws<InvalidOperationException>(() => lazyNull.RenderToRaster());

        // The rendering DPI is still validated before anything runs.
        Assert.Throws<ArgumentOutOfRangeException>(() => vector.Transform(img => img).RenderToRaster(0));
    }

    [Fact]
    public void Document_Transform_Transforms_Every_Page_And_Keeps_The_Source_Format()
    {
        RasterImage first = RasterImageRotationTests.CreateRandom(8, 6, PixelFormat.Rgba32, seed: 4);
        RasterImage vectorImage = RasterImageRotationTests.CreateRandom(12, 4, PixelFormat.Gray8, seed: 5);
        int vectorCalls = 0;
        using var document = new Document(
            [
                DocumentPage.FromRaster(first),
                DocumentPage.FromVector(120, 40, _ =>
                {
                    vectorCalls++;
                    return vectorImage;
                }),
            ],
            DocumentFormat.Tiff);

        using Document transformed = document.Transform(img => img.Resize(0.5, ResizeFilter.Bilinear));

        Assert.NotSame(document, transformed);
        Assert.Equal(DocumentFormat.Tiff, transformed.SourceFormat);
        Assert.Equal(2, transformed.PageCount);
        Assert.True(transformed[0].IsRaster);
        Assert.False(transformed[1].IsRaster);
        Assert.Equal(0, vectorCalls);
        RasterImageRotationTests.AssertSameImage(first.Resize(0.5, ResizeFilter.Bilinear), transformed[0].RenderToRaster());
        RasterImageRotationTests.AssertSameImage(vectorImage.Resize(0.5, ResizeFilter.Bilinear), transformed[1].RenderToRaster());
        Assert.Equal(1, vectorCalls);

        // The source document is unchanged.
        Assert.Same(first, document[0].RenderToRaster());
        Assert.Equal("transform", Assert.Throws<ArgumentNullException>(() => document.Transform(null!)).ParamName);
    }

    [Fact]
    public void Document_TransformPage_Transforms_Only_That_Page()
    {
        var pages = new[]
        {
            DocumentPage.FromRaster(RasterImageRotationTests.CreateRandom(4, 2, PixelFormat.Gray8, seed: 6)),
            DocumentPage.FromRaster(RasterImageRotationTests.CreateRandom(5, 3, PixelFormat.Mono1, seed: 7)),
            DocumentPage.FromVector(80, 40, _ => new RasterImage(8, 4, PixelFormat.Rgb24)),
        };
        using var document = new Document(pages, DocumentFormat.Pdf);

        using Document transformed = document.TransformPage(1, img => img.Crop(1, 1, 3, 2));

        Assert.Equal(DocumentFormat.Pdf, transformed.SourceFormat);
        Assert.Equal(3, transformed.PageCount);
        Assert.Same(pages[0], transformed[0]);
        Assert.Same(pages[2], transformed[2]);
        Assert.NotSame(pages[1], transformed[1]);
        RasterImageRotationTests.AssertSameImage(pages[1].RenderToRaster().Crop(1, 1, 3, 2), transformed[1].RenderToRaster());
        Assert.Same(pages[1], document[1]);

        using Document lastTransformed = document.TransformPage(2, img => img.Resize(2, 1));
        Assert.False(lastTransformed[2].IsRaster);
        Assert.Equal((2, 1), (lastTransformed[2].RenderToRaster().Width, lastTransformed[2].RenderToRaster().Height));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(2)]
    [InlineData(int.MaxValue)]
    public void Document_TransformPage_Rejects_Out_Of_Range_Indices_And_Null(int pageIndex)
    {
        using var document = new Document(
            [DocumentPage.FromRaster(new RasterImage(1, 1, PixelFormat.Gray8)), DocumentPage.FromRaster(new RasterImage(1, 1, PixelFormat.Gray8))]);

        var exception = Assert.Throws<ArgumentOutOfRangeException>(() => document.TransformPage(pageIndex, img => img));
        Assert.Equal("pageIndex", exception.ParamName);
        Assert.Equal("transform", Assert.Throws<ArgumentNullException>(() => document.TransformPage(0, null!)).ParamName);
        Assert.Throws<InvalidOperationException>(() => document.TransformPage(1, _ => null!));
    }

    [Fact]
    public void Transformed_Documents_Do_Not_Own_The_Source_Backing_Resource()
    {
        var resource = new TrackingResource();
        RasterImage image = RasterImageRotationTests.CreateRandom(6, 4, PixelFormat.Gray8, seed: 8);
        DocumentPage lazy = DocumentPage.FromVector(6, 4, _ =>
        {
            ObjectDisposedException.ThrowIf(resource.Disposed, resource);
            return image;
        });
        var document = new Document([lazy, lazy], DocumentFormat.Pdf, resource);

        Document transformed = document.Transform(img => img.Crop(0, 0, 3, 2));
        Document single = document.TransformPage(1, img => img.Rotate(RotationAngle.Clockwise90));

        // Disposing the transformed documents leaves the source's resource alone, so lazy pages still render.
        transformed.Dispose();
        single.Dispose();
        Assert.Equal(0, resource.DisposeCount);
        RasterImageRotationTests.AssertSameImage(image.Crop(0, 0, 3, 2), transformed[0].RenderToRaster());
        RasterImageRotationTests.AssertSameImage(image.Rotate(RotationAngle.Clockwise90), single[1].RenderToRaster());

        // Disposing the source releases it exactly once; the transformed lazy pages then fail as documented.
        document.Dispose();
        Assert.Equal(1, resource.DisposeCount);
        Assert.Throws<ObjectDisposedException>(() => transformed[1].RenderToRaster());
        Assert.Throws<ObjectDisposedException>(() => single[1].RenderToRaster());
    }

    private sealed class TrackingResource : IDisposable
    {
        public int DisposeCount { get; private set; }

        public bool Disposed => DisposeCount > 0;

        public void Dispose() => DisposeCount++;
    }
}
