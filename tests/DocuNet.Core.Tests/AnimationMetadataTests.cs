using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

#pragma warning disable S6966 // the tests deliberately run the synchronous and asynchronous APIs side by side

/// <summary><see cref="DocumentPage.FrameMetadata"/> and <see cref="Document.Animation"/>: validation and preservation.</summary>
public sealed class AnimationMetadataTests
{
    private static readonly AnimationFrameMetadata Frame = new()
    {
        Delay = TimeSpan.FromMilliseconds(120),
        DisposalMethod = FrameDisposalMethod.RestoreToPrevious,
    };

    private static readonly AnimationMetadata Animation = new() { RepeatCount = 4 };

    [Fact]
    public void Defaults()
    {
        Assert.Equal(TimeSpan.Zero, new AnimationFrameMetadata().Delay);
        Assert.Equal(FrameDisposalMethod.Unspecified, new AnimationFrameMetadata().DisposalMethod);
        Assert.Equal(0, new AnimationMetadata().RepeatCount);
        Assert.Equal([0, 1, 2, 3], Enum.GetValues<FrameDisposalMethod>().Select(m => (int)m));

        RasterImage image = Image();
        Assert.Null(DocumentPage.FromRaster(image).FrameMetadata);
        Assert.Null(DocumentPage.FromVector(10, 10, _ => image).FrameMetadata);
        Assert.Null(Document.FromRaster(image).Animation);
        Assert.Null(new Document([], DocumentFormat.Gif).Animation);
        Assert.Null(new Document([], DocumentFormat.Gif, backingResource: null).Animation);
    }

    [Fact]
    public void Invalid_Values_Are_Rejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new AnimationFrameMetadata { Delay = TimeSpan.FromTicks(-1) });
        Assert.Throws<ArgumentOutOfRangeException>(() => new AnimationFrameMetadata { DisposalMethod = (FrameDisposalMethod)4 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new AnimationFrameMetadata { DisposalMethod = (FrameDisposalMethod)(-1) });
        Assert.Throws<ArgumentOutOfRangeException>(() => new AnimationMetadata { RepeatCount = -1 });
        Assert.Throws<ArgumentOutOfRangeException>(() => Frame with { Delay = TimeSpan.MinValue });
        Assert.Throws<ArgumentNullException>(() => DocumentPage.FromRaster(null!, Frame));
    }

    [Fact]
    public void WithFrameMetadata_Shares_The_Page_Content()
    {
        RasterImage image = Image();
        DocumentPage raster = DocumentPage.FromRaster(image);
        Assert.Same(Frame, raster.WithFrameMetadata(Frame).FrameMetadata);
        Assert.Same(image, raster.WithFrameMetadata(Frame).RenderToRaster());
        Assert.Null(raster.FrameMetadata);
        Assert.Null(raster.WithFrameMetadata(Frame).WithFrameMetadata(null).FrameMetadata);

        int renders = 0;
        DocumentPage vector = DocumentPage.FromVector(30, 20, _ =>
        {
            renders++;
            return image;
        }).Rotate(RotationAngle.Clockwise90).WithFrameMetadata(Frame);
        Assert.Equal((0, false, 20.0, 30.0), (renders, vector.IsRaster, vector.WidthPoints, vector.HeightPoints));
        Assert.Equal((image.Height, image.Width), (vector.RenderToRaster().Width, vector.RenderToRaster().Height)); // still rotated
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Page_Rotate_And_Transform_Keep_The_Frame_Metadata(bool raster)
    {
        DocumentPage page = Page(raster);
        Assert.Same(Frame, page.Rotate(RotationAngle.None).FrameMetadata);
        Assert.Same(Frame, page.Rotate(RotationAngle.Clockwise90).FrameMetadata);
        Assert.Same(Frame, page.Transform(image => image.Resize(4, 4)).FrameMetadata);
        DocumentPage both = page.Transform(image => image.Crop(0, 0, 3, 2)).Rotate(RotationAngle.Clockwise270);
        Assert.Same(Frame, both.FrameMetadata);
        Assert.Equal(raster, both.IsRaster);
        Assert.Equal((2, 3), (both.RenderToRaster().Width, both.RenderToRaster().Height));
    }

    [Fact]
    public void Document_Rotate_And_Transform_Keep_The_Animation_And_Every_Frame()
    {
        using var document = new Document([Page(true), Page(false), DocumentPage.FromRaster(Image())], DocumentFormat.Gif, backingResource: null, Animation);

        Document[] derived =
        [
            document.Rotate(RotationAngle.Clockwise180),
            document.RotatePage(1, RotationAngle.Clockwise90),
            document.Transform(image => image.Resize(0.5)),
            document.TransformPage(0, image => image.Resize(0.5)),
            document.Rotate(RotationAngle.Clockwise90).Transform(image => image.Trim()),
        ];
        foreach (Document result in derived)
        {
            Assert.Same(Animation, result.Animation);
            Assert.Equal(DocumentFormat.Gif, result.SourceFormat);
            Assert.Equal([Frame, Frame, null], result.Pages.Select(p => p.FrameMetadata));
        }
    }

    [Fact]
    public async Task The_Registry_Passes_The_Metadata_On_To_The_Codec()
    {
        var codec = new RecordingCodec();
        CodecRegistry registry = new CodecRegistry().Register(codec);

        Assert.Equal(2, registry.EncodePages(codec.Decoded, DocumentFormat.Gif, _ => new MemoryStream()));
        Assert.Equal(2, await registry.EncodePagesAsync(codec.Decoded, DocumentFormat.Gif, _ => new MemoryStream()));
        registry.Rotate(new MemoryStream([1]), new MemoryStream(), RotationAngle.Clockwise90);
        registry.RotatePage(new MemoryStream([1]), new MemoryStream(), 1, RotationAngle.Clockwise90);

        Assert.Equal([1, 1, 1, 1, 2, 2], codec.Encoded.Select(d => d.PageCount));
        Assert.All(codec.Encoded, d => Assert.Same(Animation, d.Animation));
        Assert.All(codec.Encoded, d => Assert.All(d.Pages, p => Assert.Same(Frame, p.FrameMetadata)));
    }

    private static RasterImage Image() => RasterImageRotationTests.CreateRandom(8, 6, PixelFormat.Rgba32, seed: 3);

    private static DocumentPage Page(bool raster)
    {
        RasterImage image = Image();
        return raster
            ? DocumentPage.FromRaster(image, Frame)
            : DocumentPage.FromVector(image.WidthPoints, image.HeightPoints, _ => image).WithFrameMetadata(Frame);
    }

    /// <summary>Decodes any input to <see cref="Decoded"/> and records what it is asked to encode.</summary>
    private sealed class RecordingCodec : IFormatCodec
    {
        public Document Decoded { get; } = new([Page(true), Page(false)], DocumentFormat.Gif, backingResource: null, Animation);

        public List<Document> Encoded { get; } = [];

        public DocumentFormat Format => DocumentFormat.Gif;

        public IReadOnlyList<string> FileExtensions => [".gif"];

        public bool CanEncode => true;

        public bool CanDecode(ReadOnlySpan<byte> header) => true;

        public Document Decode(Stream input, DecodeOptions? options = null) => Decoded;

        public void Encode(Document document, Stream output, EncodeOptions? options = null) => Encoded.Add(document);
    }
}
