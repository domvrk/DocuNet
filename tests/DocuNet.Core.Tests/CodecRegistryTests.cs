using System.Text;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

public sealed class CodecRegistryTests
{
    [Fact]
    public void DetectFormat_AndConvert_WorksWithRegisteredCodecs()
    {
        var registry = new CodecRegistry()
            .Register(new StubCodec(DocumentFormat.Png, ".png", "PNG!"u8.ToArray()))
            .Register(new StubCodec(DocumentFormat.Tiff, ".tif", "TIF!"u8.ToArray()));

        Assert.Equal(DocumentFormat.Png, registry.DetectFormat("PNG!data"u8));
        Assert.Equal(DocumentFormat.Tiff, registry.DetectFormat("TIF!data"u8));
        Assert.Equal(DocumentFormat.Unknown, registry.DetectFormat("????"u8));

        Assert.True(registry.TryGetCodecByExtension("scan.tif", out IFormatCodec tiffCodec));
        Assert.Equal(DocumentFormat.Tiff, tiffCodec.Format);

        using var input = new MemoryStream("PNG!"u8.ToArray());
        using var output = new MemoryStream();

        registry.Convert(input, output, DocumentFormat.Tiff);

        Assert.Equal("TIF!", Encoding.ASCII.GetString(output.ToArray()));
    }

    [Fact]
    public void DocumentPage_FromVector_RendersLazilyAtRequestedDpi()
    {
        double? capturedDpi = null;
        var page = DocumentPage.FromVector(72.0, 144.0, dpi =>
        {
            capturedDpi = dpi;
            int w = (int)Math.Round(72.0 * dpi / 72.0);
            int h = (int)Math.Round(144.0 * dpi / 72.0);
            return new RasterImage(w, h, PixelFormat.Rgba32, dpi, dpi);
        });

        Assert.False(page.IsRaster);
        Assert.Null(capturedDpi);

        RasterImage rendered = page.RenderToRaster(dpi: 150.0);
        Assert.Equal(150.0, capturedDpi);
        Assert.Equal(150, rendered.Width);
        Assert.Equal(300, rendered.Height);
    }

    private sealed class StubCodec(DocumentFormat format, string extension, byte[] magic) : IFormatCodec
    {
        public DocumentFormat Format { get; } = format;
        public IReadOnlyList<string> FileExtensions { get; } = [extension];
        public bool CanEncode => true;

        public bool CanDecode(ReadOnlySpan<byte> header) => header.StartsWith(magic);

        public Document Decode(Stream input, DecodeOptions? options = null)
        {
            var img = new RasterImage(2, 2, PixelFormat.Rgb24);
            return Document.FromRaster(img, Format);
        }

        public void Encode(Document document, Stream output, EncodeOptions? options = null)
        {
            output.Write(magic);
        }
    }
}
