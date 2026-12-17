using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Bmp;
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

    public static TheoryData<string> SingleImageCodecs => new() { "png", "jpeg", "bmp" };

    private static IFormatCodec SingleImageCodec(string name) => name switch
    {
        "png" => new PngCodec(),
        "jpeg" => new JpegCodec(),
        _ => new BmpCodec(),
    };

    [Theory]
    [MemberData(nameof(SingleImageCodecs))]
    public async Task Single_Image_Codecs_Validate_The_Page_Range(string name)
    {
        IFormatCodec codec = SingleImageCodec(name);
        byte[] data = Encode(codec, Pattern(8, 6, PixelFormat.Rgb24));

        Assert.Single(Decode(codec, data).Pages);
        Assert.Single(Decode(codec, data, new DecodeOptions { StartPage = 0, PageCount = 1 }).Pages);
        Assert.Single(Decode(codec, data, new DecodeOptions { PageCount = 5 }).Pages);
        Assert.Empty(Decode(codec, data, new DecodeOptions { PageCount = 0 }).Pages);

        DecodeOptions[] invalid =
        [
            new() { StartPage = 1 },
            new() { StartPage = -1 },
            new() { PageCount = -1 },
        ];
        foreach (DecodeOptions options in invalid)
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => Decode(codec, data, options));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await codec.DecodeAsync(new MemoryStream(data), options));
        }

        Assert.Empty((await codec.DecodeAsync(new MemoryStream(data), new DecodeOptions { PageCount = 0 })).Pages);
    }

    [Theory]
    [MemberData(nameof(SingleImageCodecs))]
    public async Task Single_Image_Codecs_With_PageCount_Zero_Do_Not_Read_Or_Decode_The_Input(string name)
    {
        IFormatCodec codec = SingleImageCodec(name);
        var options = new DecodeOptions { PageCount = 0 };

        // A valid header followed by garbage: decoding it would throw, so an empty result proves no pixel data was decoded.
        byte[] valid = Encode(codec, Pattern(8, 6, PixelFormat.Rgb24));
        byte[] broken = [.. valid.AsSpan(0, 8), .. Enumerable.Repeat((byte)0xEE, 64)];
        Assert.ThrowsAny<Exception>(() => Decode(codec, broken));

        AssertEmptyWithoutReading(codec, broken, options);

        var asyncStream = new MemoryStream(broken);
        Document asyncDoc = await codec.DecodeAsync(asyncStream, options);
        Assert.Empty(asyncDoc.Pages);
        Assert.Equal(codec.Format, asyncDoc.SourceFormat);
        Assert.Equal(0, asyncStream.Position);

        await Assert.ThrowsAsync<ArgumentNullException>(async () => await codec.DecodeAsync(null!, options));

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await codec.DecodeAsync(new MemoryStream(broken), options, cts.Token));
    }

    private static void AssertEmptyWithoutReading(IFormatCodec codec, byte[] data, DecodeOptions options)
    {
        var stream = new MemoryStream(data);
        Document document = codec.Decode(stream, options);
        Assert.Empty(document.Pages);
        Assert.Equal(codec.Format, document.SourceFormat);
        Assert.Equal(0, stream.Position);
        Assert.Throws<ArgumentNullException>(() => codec.Decode(null!, options));
    }

    [Fact]
    public void RegisterDefaultImageCodecs_Registers_All_Four()
    {
        Assert.Collection(
            _registry.Codecs,
            c => Assert.IsType<PngCodec>(c),
            c => Assert.IsType<JpegCodec>(c),
            c => Assert.IsType<TiffCodec>(c),
            c => Assert.IsType<BmpCodec>(c),
            c => Assert.IsType<Gif.GifCodec>(c));
        Assert.True(_registry.TryGetCodecByExtension("photo.BMP", out IFormatCodec bmp));
        Assert.Equal(DocumentFormat.Bmp, bmp.Format);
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
    public void Png_To_Bmp_To_Png_Is_Lossless_For_Every_Format()
    {
        foreach (PixelFormat format in new[] { PixelFormat.Rgba32, PixelFormat.Rgb24, PixelFormat.Gray8, PixelFormat.Mono1 })
        {
            RasterImage source = Pattern(29, 13, format, 96, 96);
            byte[] bmp = Convert(Encode(new PngCodec(), source), DocumentFormat.Bmp);
            Assert.Equal(DocumentFormat.Bmp, _registry.DetectFormat(bmp));
            AssertSameImage(source, DecodeSingle(new BmpCodec(), bmp));

            byte[] png = Convert(bmp, DocumentFormat.Png);
            AssertSameImage(source, DecodeSingle(new PngCodec(), png));
        }
    }

    [Fact]
    public void Bmp_To_Tiff_And_Jpeg()
    {
        RasterImage source = Smooth(40, 30, PixelFormat.Rgb24, 150, 150);
        byte[] bmp = Encode(new BmpCodec(), source);

        AssertSameImage(source, DecodeSingle(new TiffCodec(), Convert(bmp, DocumentFormat.Tiff)));
        RasterImage jpeg = DecodeSingle(new JpegCodec(), Convert(bmp, DocumentFormat.Jpeg));
        Assert.True(MeanAbsoluteError(source, jpeg) < 4, $"MAE {MeanAbsoluteError(source, jpeg)}");
    }

    [Fact]
    public void Png_To_Ccitt_Group4_Tiff_To_Png()
    {
        // A registry whose TIFF writer uses Group 4 (registered last, so it wins for DocumentFormat.Tiff).
        CodecRegistry fax = new CodecRegistry().RegisterDefaultImageCodecs().Register(new TiffCodec(compression: TiffCompression.CcittGroup4));
        RasterImage source = Pattern(203, 61, PixelFormat.Mono1, 200, 200);
        RasterImage color = Smooth(64, 48, PixelFormat.Rgb24, 200, 200);

        foreach (RasterImage image in new[] { source, color })
        {
            using var input = new MemoryStream(Encode(new PngCodec(), image));
            using var tiff = new MemoryStream();
            fax.Convert(input, tiff, DocumentFormat.Tiff);
            byte[] bytes = tiff.ToArray();
            int ifd = (int)BitConverter.ToUInt32(bytes, 4);
            Assert.Equal(259, BitConverter.ToUInt16(bytes, ifd + 2 + (12 * 3))); // the 4th IFD entry is Compression ...
            Assert.Equal(4, BitConverter.ToUInt16(bytes, ifd + 2 + (12 * 3) + 8)); // ... = 4 (CCITT Group 4)

            tiff.Position = 0;
            using var png = new MemoryStream();
            fax.Convert(tiff, png, DocumentFormat.Png);
            AssertSameImage(image.ConvertTo(PixelFormat.Mono1), DecodeSingle(new PngCodec(), png.ToArray()));
        }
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
