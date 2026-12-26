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
    public void Convert_Rejects_The_Same_Stream_As_Input_And_Output()
    {
        var registry = new CodecRegistry()
            .Register(new StubCodec(DocumentFormat.Png, ".png", "PNG!"u8.ToArray()))
            .Register(new StubCodec(DocumentFormat.Tiff, ".tif", "TIF!"u8.ToArray()));
        using var stream = new MemoryStream();
        stream.Write("PNG!"u8);
        stream.Position = 0;

        Assert.Throws<ArgumentException>(() => registry.Convert(stream, stream, DocumentFormat.Tiff));
        Assert.Equal(0, stream.Position); // rejected before anything was read
        Assert.Equal("PNG!", Encoding.ASCII.GetString(stream.ToArray())); // and before anything was written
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

    [Fact]
    public void Registering_A_Format_Again_Replaces_The_Codec_For_Decoding_And_Encoding()
    {
        var original = new StubCodec(DocumentFormat.Png, ".png", "PNG!"u8.ToArray(), encoded: "OLD!"u8.ToArray(), width: 2);
        var replacement = new StubCodec(DocumentFormat.Png, ".pngx", "PNG!"u8.ToArray(), encoded: "NEW!"u8.ToArray(), width: 5);
        var tiff = new StubCodec(DocumentFormat.Tiff, ".tif", "TIF!"u8.ToArray());
        var registry = new CodecRegistry().Register(original).Register(tiff).Register(replacement);

        // One codec per format, in the replaced codec's sniffing position.
        Assert.Equal([replacement, tiff], registry.Codecs);
        Assert.True(registry.TryGetCodec(DocumentFormat.Png, out IFormatCodec byFormat));
        Assert.Same(replacement, byFormat);

        // Decoding (by sniffing) and encoding both use the replacement.
        using (Document decoded = registry.Decode(new MemoryStream("PNG!data"u8.ToArray())))
        {
            Assert.Equal(5, decoded.Pages[0].RenderToRaster().Width);
        }

        using var output = new MemoryStream();
        registry.Encode(Document.FromRaster(new RasterImage(1, 1, PixelFormat.Rgb24)), DocumentFormat.Png, output);
        Assert.Equal("NEW!", Encoding.ASCII.GetString(output.ToArray()));

        // Extensions follow the replacement: the old codec's own extension is gone.
        Assert.True(registry.TryGetCodecByExtension(".pngx", out IFormatCodec byExtension));
        Assert.Same(replacement, byExtension);
        Assert.False(registry.TryGetCodecByExtension("image.png", out _));
        Assert.True(registry.TryGetCodecByExtension("scan.tif", out IFormatCodec tiffByExtension));
        Assert.Same(tiff, tiffByExtension);
    }

    [Fact]
    public void Replacing_A_Codec_Finds_Its_Slot_By_Reference_Not_By_The_Codecs_Own_Equality()
    {
        var tiff = new EqualToEverythingCodec(DocumentFormat.Tiff, ".tif");
        var png = new EqualToEverythingCodec(DocumentFormat.Png, ".png");
        var replacement = new EqualToEverythingCodec(DocumentFormat.Png, ".png");
        var registry = new CodecRegistry().Register(tiff).Register(png).Register(replacement);

        // Value equality would find the TIFF codec first and overwrite its slot instead.
        Assert.Equal(2, registry.Codecs.Count);
        Assert.Same(tiff, registry.Codecs[0]);
        Assert.Same(replacement, registry.Codecs[1]);
        Assert.True(registry.TryGetCodec(DocumentFormat.Tiff, out IFormatCodec tiffByFormat));
        Assert.Same(tiff, tiffByFormat);
        Assert.True(registry.TryGetCodecByExtension(".tif", out IFormatCodec tiffByExtension));
        Assert.Same(tiff, tiffByExtension);
    }

    [Fact]
    public void Replacing_A_Codec_Restores_A_Shared_Extension_To_Another_Codec_That_Claims_It()
    {
        var png = new EqualToEverythingCodec(DocumentFormat.Png, ".png", ".img");
        var tiff = new EqualToEverythingCodec(DocumentFormat.Tiff, ".tif", ".img");
        var registry = new CodecRegistry().Register(png).Register(tiff);

        Assert.True(registry.TryGetCodecByExtension(".img", out IFormatCodec owner));
        Assert.Same(tiff, owner); // the latest claimant wins

        var plainTiff = new EqualToEverythingCodec(DocumentFormat.Tiff, ".tif");
        registry.Register(plainTiff);
        Assert.True(registry.TryGetCodecByExtension("scan.img", out IFormatCodec fallback));
        Assert.Same(png, fallback);
        Assert.True(registry.TryGetCodecByExtension(".tif", out IFormatCodec tiffOwner));
        Assert.Same(plainTiff, tiffOwner);

        // A replacement that claims the extension again takes it back; one for the fallback owner keeps it.
        var claimingTiff = new EqualToEverythingCodec(DocumentFormat.Tiff, ".tif", ".img");
        registry.Register(claimingTiff);
        Assert.True(registry.TryGetCodecByExtension(".img", out IFormatCodec reclaimed));
        Assert.Same(claimingTiff, reclaimed);

        var plainPng = new EqualToEverythingCodec(DocumentFormat.Png, ".png");
        registry.Register(plainPng);
        Assert.True(registry.TryGetCodecByExtension(".img", out IFormatCodec stillTiff));
        Assert.Same(claimingTiff, stillTiff);

        registry.Register(new EqualToEverythingCodec(DocumentFormat.Tiff, ".tif"));
        Assert.False(registry.TryGetCodecByExtension(".img", out _));
    }

    /// <summary>A codec with (pathological) value equality: every instance equals every other.</summary>
#pragma warning disable S1206, CA1067 // Equality is deliberately broken to test reference-based lookups.
    private sealed class EqualToEverythingCodec(DocumentFormat format, params string[] extensions) : IFormatCodec
    {
        public DocumentFormat Format { get; } = format;
        public IReadOnlyList<string> FileExtensions { get; } = extensions;
        public bool CanEncode => false;

        public bool CanDecode(ReadOnlySpan<byte> header) => false;

        public Document Decode(Stream input, DecodeOptions? options = null) => throw new NotSupportedException();

        public void Encode(Document document, Stream output, EncodeOptions? options = null) => throw new NotSupportedException();

        public override bool Equals(object? obj) => obj is EqualToEverythingCodec;

        public override int GetHashCode() => 0;
    }
#pragma warning restore S1206, CA1067

    private sealed class StubCodec(DocumentFormat format, string extension, byte[] magic, byte[]? encoded = null, int width = 2) : IFormatCodec
    {
        public DocumentFormat Format { get; } = format;
        public IReadOnlyList<string> FileExtensions { get; } = [extension];
        public bool CanEncode => true;

        public bool CanDecode(ReadOnlySpan<byte> header) => header.StartsWith(magic);

        public Document Decode(Stream input, DecodeOptions? options = null)
        {
            var img = new RasterImage(width, 2, PixelFormat.Rgb24);
            return Document.FromRaster(img, Format);
        }

        public void Encode(Document document, Stream output, EncodeOptions? options = null)
        {
            output.Write(encoded ?? magic);
        }
    }
}
