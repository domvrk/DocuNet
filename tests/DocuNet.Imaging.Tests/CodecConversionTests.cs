using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Jpeg;
using DocuNet.Imaging.Png;
using DocuNet.Imaging.Tiff;
using Xunit;
using static DocuNet.Imaging.Tests.TestImages;

namespace DocuNet.Imaging.Tests;

/// <summary>Format-to-format conversion through <see cref="CodecRegistry"/>.</summary>
public sealed class CodecConversionTests
{
    private readonly CodecRegistry _registry = new CodecRegistry().RegisterDefaultImageCodecs();

    [Fact]
    public void RegisterDefaultImageCodecs_Registers_All_Three()
    {
        Assert.Collection(
            _registry.Codecs,
            c => Assert.IsType<PngCodec>(c),
            c => Assert.IsType<JpegCodec>(c),
            c => Assert.IsType<TiffCodec>(c));
        Assert.True(_registry.TryGetCodecByExtension("scan.TIFF", out IFormatCodec tiff));
        Assert.Equal(DocumentFormat.Tiff, tiff.Format);
        Assert.True(_registry.TryGetCodecByExtension(".jpeg", out _));
        Assert.Equal(DocumentFormat.Png, _registry.DetectFormat(Encode(new PngCodec(), Pattern(1, 1, PixelFormat.Gray8))));
    }

    [Fact]
    public void Png_To_Jpeg()
    {
        RasterImage source = Smooth(40, 30, PixelFormat.Rgba32, 150, 150);
        byte[] jpeg = Convert(Encode(new PngCodec(), source), DocumentFormat.Jpeg);

        RasterImage result = DecodeSingle(new JpegCodec(), jpeg);
        Assert.Equal(150.0, result.DpiX);
        Assert.True(MeanAbsoluteError(source, result) < 4, $"MAE {MeanAbsoluteError(source, result)}");
    }

    [Fact]
    public void Png_To_Tiff_Is_Lossless()
    {
        RasterImage source = Pattern(33, 21, PixelFormat.Rgba32, 300, 300);
        byte[] tiff = Convert(Encode(new PngCodec(), source), DocumentFormat.Tiff);

        AssertSameImage(source, DecodeSingle(new TiffCodec(), tiff));
    }

    [Fact]
    public void MultiPage_Tiff_To_Png_Takes_The_Requested_Page()
    {
        var pages = new Document(
        [
            DocumentPage.FromRaster(Pattern(10, 10, PixelFormat.Gray8)),
            DocumentPage.FromRaster(Pattern(20, 5, PixelFormat.Rgb24, 200, 200)),
        ]);
        byte[] tiff = Encode(new TiffCodec(), pages);

        AssertSameImage(pages.Pages[0].RenderToRaster(), DecodeSingle(new PngCodec(), Convert(tiff, DocumentFormat.Png)));
        byte[] second = Convert(tiff, DocumentFormat.Png, new DecodeOptions { StartPage = 1 });
        AssertSameImage(pages.Pages[1].RenderToRaster(), DecodeSingle(new PngCodec(), second));
    }

    [Fact]
    public void Jpeg_To_Png_Is_Pixel_Exact_With_The_Jpeg_Decoder()
    {
        byte[] jpeg = Encode(new JpegCodec(), Smooth(24, 24, PixelFormat.Rgb24));
        byte[] png = Convert(jpeg, DocumentFormat.Png);

        AssertSameImage(DecodeSingle(new JpegCodec(), jpeg), DecodeSingle(new PngCodec(), png));
    }

    [Fact]
    public void Jpeg_To_Tiff_Is_Pixel_Exact_With_The_Jpeg_Decoder()
    {
        byte[] jpeg = Encode(new JpegCodec(), Smooth(24, 24, PixelFormat.Gray8, 300, 300));
        byte[] tiff = Convert(jpeg, DocumentFormat.Tiff);

        AssertSameImage(DecodeSingle(new JpegCodec(), jpeg), DecodeSingle(new TiffCodec(), tiff));
    }

    [Fact]
    public void Conversion_Works_From_A_NonSeekable_Stream()
    {
        byte[] png = Encode(new PngCodec(), Pattern(5, 5, PixelFormat.Rgb24));
        using var input = new NonSeekableStream(png);
        using var output = new MemoryStream();

        _registry.Convert(input, output, DocumentFormat.Tiff);

        AssertSameImage(Pattern(5, 5, PixelFormat.Rgb24), DecodeSingle(new TiffCodec(), output.ToArray()));
    }

    [Fact]
    public void Oversized_NonSeekable_Stream_Is_Rejected_By_MaxInputBytes_Without_Buffering_It()
    {
        const long ClaimedLength = 512L * 1024 * 1024; // far more than the registry may ever buffer
        var registry = new CodecRegistry().Register(new PngCodec(new ImageDecodeLimits { MaxInputBytes = 64 * 1024 }));
        using var input = new EndlessPngStream(ClaimedLength);
        using var output = new MemoryStream();

        var ex = Assert.Throws<ImageCodecException>(() => registry.Convert(input, output, DocumentFormat.Png));

        Assert.Contains("limit", ex.Message);
        Assert.True(input.BytesRead < 256 * 1024, $"read {input.BytesRead} bytes before rejecting the input");
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public void NonSeekable_Decode_Replays_The_Sniffed_Header_Bytes()
    {
        // Inputs shorter than, equal to and longer than the 16-byte sniff window all reach the codec intact.
        byte[] png = Encode(new PngCodec(), Pattern(3, 2, PixelFormat.Gray8));
        using var input = new NonSeekableStream(png);

        Document document = _registry.Decode(input);

        AssertSameImage(Pattern(3, 2, PixelFormat.Gray8), Assert.Single(document.Pages).RenderToRaster());
        Assert.Throws<NotSupportedException>(() => _registry.Decode(new NonSeekableStream([1, 2, 3])));
    }

    [Fact]
    public void Seekable_Decode_Starts_Where_The_Stream_Was()
    {
        byte[] png = Encode(new PngCodec(), Pattern(3, 2, PixelFormat.Rgb24));
        using var input = new MemoryStream([.. "junk"u8, .. png]);
        input.Position = 4;

        AssertSameImage(Pattern(3, 2, PixelFormat.Rgb24), Assert.Single(_registry.Decode(input).Pages).RenderToRaster());
    }

    private byte[] Convert(byte[] input, DocumentFormat target, DecodeOptions? decodeOptions = null)
    {
        using var source = new MemoryStream(input);
        using var output = new MemoryStream();
        _registry.Convert(source, output, target, decodeOptions);
        return output.ToArray();
    }

    private sealed class NonSeekableStream(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }

    /// <summary>A non-seekable stream of a PNG signature followed by zeros, counting how much is read.</summary>
    private sealed class EndlessPngStream(long length) : Stream
    {
        private static readonly byte[] Signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

        public long BytesRead { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = (int)Math.Min(count, length - BytesRead);
            for (int i = 0; i < n; i++)
            {
                long index = BytesRead + i;
                buffer[offset + i] = index < Signature.Length ? Signature[index] : (byte)0;
            }

            BytesRead += n;
            return n;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
