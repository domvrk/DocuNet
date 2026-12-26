using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

public sealed class DocumentRotationTests
{
    [Theory]
    [InlineData(RotationAngle.None)]
    [InlineData(RotationAngle.Clockwise90)]
    [InlineData(RotationAngle.Clockwise180)]
    [InlineData(RotationAngle.Clockwise270)]
    public void Raster_Page_Rotation_Rotates_The_Image_And_Swaps_The_Size(RotationAngle angle)
    {
        RasterImage image = RasterImageRotationTests.CreateRandom(30, 10, PixelFormat.Rgb24, seed: 1, dpiX: 144, dpiY: 72);
        DocumentPage page = DocumentPage.FromRaster(image);

        DocumentPage rotated = page.Rotate(angle);

        Assert.True(rotated.IsRaster);
        Assert.NotSame(page, rotated);
        bool swap = angle is RotationAngle.Clockwise90 or RotationAngle.Clockwise270;
        Assert.Equal(swap ? page.HeightPoints : page.WidthPoints, rotated.WidthPoints, 9);
        Assert.Equal(swap ? page.WidthPoints : page.HeightPoints, rotated.HeightPoints, 9);
        Assert.Equal(15.0, page.WidthPoints, 9);
        Assert.Equal(10.0, page.HeightPoints, 9);

        RasterImage rendered = rotated.RenderToRaster();
        Assert.NotSame(image, rendered);
        RasterImageRotationTests.AssertSameImage(image.Rotate(angle), rendered);
    }

    [Fact]
    public void Vector_Page_Rotation_Stays_Lazy_And_Rotates_The_Rendered_Image()
    {
        int calls = 0;
        double? lastDpi = null;
        RasterImage source = RasterImageRotationTests.CreateRandom(20, 10, PixelFormat.Gray8, seed: 2);
        DocumentPage page = DocumentPage.FromVector(200, 100, dpi =>
        {
            calls++;
            lastDpi = dpi;
            return source;
        });

        DocumentPage rotated = page.Rotate(RotationAngle.Clockwise90);

        Assert.False(rotated.IsRaster);
        Assert.Equal(0, calls);
        Assert.Equal(100, rotated.WidthPoints);
        Assert.Equal(200, rotated.HeightPoints);
        Assert.Equal(200, page.WidthPoints);
        Assert.Equal(100, page.HeightPoints);

        RasterImage rendered = rotated.RenderToRaster(36);
        Assert.Equal(1, calls);
        Assert.Equal(36, lastDpi);
        RasterImageRotationTests.AssertSameImage(source.Rotate(RotationAngle.Clockwise90), rendered);

        // The original page is unaffected.
        Assert.Same(source, page.RenderToRaster(36));
    }

    [Fact]
    public void Vector_Page_Rotations_Compose_Into_A_Single_Rotation()
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(9, 5, PixelFormat.Mono1, seed: 3);
        DocumentPage page = DocumentPage.FromVector(90, 50, _ => source);

        DocumentPage half = page.Rotate(RotationAngle.Clockwise90).Rotate(RotationAngle.Clockwise90);
        Assert.Equal(90, half.WidthPoints);
        Assert.Equal(50, half.HeightPoints);
        RasterImageRotationTests.AssertSameImage(source.Rotate(RotationAngle.Clockwise180), half.RenderToRaster());

        // 90° + 270° cancel out: the rasterizer's own image comes back, with no rotation performed at all.
        DocumentPage identity = page.Rotate(RotationAngle.Clockwise90).Rotate(RotationAngle.Clockwise270);
        Assert.False(identity.IsRaster);
        Assert.Equal(90, identity.WidthPoints);
        Assert.Equal(50, identity.HeightPoints);
        Assert.Same(source, identity.RenderToRaster());

        DocumentPage full = page.Rotate(RotationAngle.Clockwise180).Rotate(RotationAngle.Clockwise90)
            .Rotate(RotationAngle.Clockwise90);
        Assert.Same(source, full.RenderToRaster());

        DocumentPage threeQuarters = page.Rotate(RotationAngle.Clockwise90).Rotate(RotationAngle.Clockwise180);
        Assert.Equal(50, threeQuarters.WidthPoints);
        Assert.Equal(90, threeQuarters.HeightPoints);
        RasterImageRotationTests.AssertSameImage(source.Rotate(RotationAngle.Clockwise270), threeQuarters.RenderToRaster());

        // Rotating by None keeps the page lazy and renders the rasterizer's image unchanged.
        Assert.Same(source, page.Rotate(RotationAngle.None).RenderToRaster());
    }

    [Theory]
    [InlineData(-90)]
    [InlineData(45)]
    [InlineData(360)]
    public void Page_Rotation_Rejects_Undefined_Angles(int degrees)
    {
        DocumentPage raster = DocumentPage.FromRaster(new RasterImage(1, 1, PixelFormat.Gray8));
        DocumentPage vector = DocumentPage.FromVector(10, 10, _ => throw new InvalidOperationException("Must not render."));

        Assert.Throws<ArgumentOutOfRangeException>(() => raster.Rotate((RotationAngle)degrees));
        Assert.Throws<ArgumentOutOfRangeException>(() => vector.Rotate((RotationAngle)degrees));
    }

    [Fact]
    public void Document_Rotate_Rotates_Every_Page_And_Keeps_The_Source_Format()
    {
        RasterImage first = RasterImageRotationTests.CreateRandom(4, 2, PixelFormat.Rgba32, seed: 4);
        RasterImage vectorImage = RasterImageRotationTests.CreateRandom(6, 3, PixelFormat.Gray8, seed: 5);
        int vectorCalls = 0;
        using var document = new Document(
            [
                DocumentPage.FromRaster(first),
                DocumentPage.FromVector(60, 30, _ =>
                {
                    vectorCalls++;
                    return vectorImage;
                }),
            ],
            DocumentFormat.Tiff);

        using Document rotated = document.Rotate(RotationAngle.Clockwise270);

        Assert.NotSame(document, rotated);
        Assert.Equal(DocumentFormat.Tiff, rotated.SourceFormat);
        Assert.Equal(2, rotated.PageCount);
        Assert.True(rotated[0].IsRaster);
        Assert.False(rotated[1].IsRaster);
        Assert.Equal(0, vectorCalls);
        Assert.Equal(30, rotated[1].WidthPoints);
        Assert.Equal(60, rotated[1].HeightPoints);
        RasterImageRotationTests.AssertSameImage(first.Rotate(RotationAngle.Clockwise270), rotated[0].RenderToRaster());
        RasterImageRotationTests.AssertSameImage(vectorImage.Rotate(RotationAngle.Clockwise270), rotated[1].RenderToRaster());

        // The source document is unchanged.
        Assert.Same(first, document[0].RenderToRaster());
        Assert.Equal(60, document[1].WidthPoints);
    }

    [Fact]
    public void Document_RotatePage_Rotates_Only_That_Page()
    {
        var pages = new DocumentPage[]
        {
            DocumentPage.FromRaster(RasterImageRotationTests.CreateRandom(4, 2, PixelFormat.Gray8, seed: 6)),
            DocumentPage.FromRaster(RasterImageRotationTests.CreateRandom(5, 3, PixelFormat.Mono1, seed: 7)),
            DocumentPage.FromVector(80, 40, _ => new RasterImage(8, 4, PixelFormat.Rgb24)),
        };
        using var document = new Document(pages, DocumentFormat.Pdf);

        using Document rotated = document.RotatePage(1, RotationAngle.Clockwise90);

        Assert.Equal(DocumentFormat.Pdf, rotated.SourceFormat);
        Assert.Equal(3, rotated.PageCount);
        Assert.Same(pages[0], rotated[0]);
        Assert.Same(pages[2], rotated[2]);
        Assert.NotSame(pages[1], rotated[1]);
        RasterImageRotationTests.AssertSameImage(
            pages[1].RenderToRaster().Rotate(RotationAngle.Clockwise90), rotated[1].RenderToRaster());
        Assert.Same(pages[1], document[1]);

        using Document lastRotated = document.RotatePage(2, RotationAngle.Clockwise90);
        Assert.Equal(40, lastRotated[2].WidthPoints);
        Assert.Equal(80, lastRotated[2].HeightPoints);
        Assert.Equal(8, lastRotated[2].RenderToRaster().Height);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(2)]
    [InlineData(int.MaxValue)]
    public void Document_RotatePage_Rejects_Out_Of_Range_Page_Indices(int pageIndex)
    {
        using var document = new Document(
            [DocumentPage.FromRaster(new RasterImage(1, 1, PixelFormat.Gray8)), DocumentPage.FromRaster(new RasterImage(1, 1, PixelFormat.Gray8))]);

        var exception = Assert.Throws<ArgumentOutOfRangeException>(() => document.RotatePage(pageIndex, RotationAngle.Clockwise90));
        Assert.Equal("pageIndex", exception.ParamName);
    }

    [Theory]
    [InlineData(-90)]
    [InlineData(45)]
    [InlineData(360)]
    public void Document_Rotation_Rejects_Undefined_Angles(int degrees)
    {
        using var document = new Document([DocumentPage.FromRaster(new RasterImage(1, 1, PixelFormat.Gray8))]);

        Assert.Equal("angle", Assert.Throws<ArgumentOutOfRangeException>(() => document.Rotate((RotationAngle)degrees)).ParamName);
        Assert.Equal("angle", Assert.Throws<ArgumentOutOfRangeException>(() => document.RotatePage(0, (RotationAngle)degrees)).ParamName);
    }

    [Fact]
    public void Rotated_Documents_Do_Not_Own_The_Source_Backing_Resource()
    {
        var resource = new TrackingResource();
        RasterImage image = RasterImageRotationTests.CreateRandom(4, 2, PixelFormat.Gray8, seed: 8);
        DocumentPage lazy = DocumentPage.FromVector(4, 2, _ =>
        {
            ObjectDisposedException.ThrowIf(resource.Disposed, resource);
            return image;
        });
        var document = new Document([lazy, lazy], DocumentFormat.Pdf, resource);

        Document rotated = document.Rotate(RotationAngle.Clockwise90);
        Document singleRotated = document.RotatePage(0, RotationAngle.Clockwise180);

        // Disposing the rotated documents leaves the source's resource alone, so lazy pages still render.
        rotated.Dispose();
        singleRotated.Dispose();
        Assert.Equal(0, resource.DisposeCount);
        RasterImageRotationTests.AssertSameImage(image.Rotate(RotationAngle.Clockwise90), rotated[0].RenderToRaster());
        RasterImageRotationTests.AssertSameImage(image.Rotate(RotationAngle.Clockwise180), singleRotated[0].RenderToRaster());

        // Disposing the source releases it exactly once; the rotated document's lazy pages then fail as documented.
        document.Dispose();
        Assert.Equal(1, resource.DisposeCount);
        Assert.Throws<ObjectDisposedException>(() => rotated[1].RenderToRaster());
    }

    internal sealed class TrackingResource : IDisposable
    {
        public int DisposeCount { get; private set; }

        public bool Disposed => DisposeCount > 0;

        public void Dispose() => DisposeCount++;
    }
}
