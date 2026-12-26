using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Bmp;
using DocuNet.Imaging.Ccitt;
using DocuNet.Imaging.Internal;
using DocuNet.Imaging.Jpeg;
using DocuNet.Imaging.Png;
using DocuNet.Imaging.Tiff;
using Xunit;
using static DocuNet.Imaging.Tests.TestImages;

namespace DocuNet.Imaging.Tests;

/// <summary>Cancelling a token stops the CPU work of the PNG, JPEG, BMP and TIFF codecs, not only their I/O.</summary>
public sealed class CodecCancellationTests
{
    private static readonly CancellationToken Cancelled = new(canceled: true);

    public static TheoryData<string> Codecs =>
    [
        "png", "jpeg", "jpeg-progressive", "bmp",
        .. Enum.GetValues<TiffCompression>().Select(c => $"tiff-{c}"),
    ];

    private static IFormatCodec Codec(string name) => name switch
    {
        "png" => new PngCodec(),
        "jpeg" => new JpegCodec(),
        "jpeg-progressive" => new JpegCodec(encoderOptions: new JpegEncoderOptions { Progressive = true }),
        "bmp" => new BmpCodec(),
        _ => new TiffCodec(compression: Enum.Parse<TiffCompression>(name["tiff-".Length..])),
    };

    [Theory]
    [MemberData(nameof(Codecs))]
    public async Task Encoding_Stops_When_Cancelled_After_The_Page_Was_Rendered(string name)
    {
        using var cancellation = new CancellationTokenSource();
        using var document = new Document([DocumentPage.FromVector(64, 48, _ =>
        {
            cancellation.Cancel(); // from here on only CPU work is left
            return Pattern(64, 48, PixelFormat.Rgb24);
        })]);
        using var output = new MemoryStream();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await Codec(name).EncodeAsync(document, output, null, cancellation.Token));
    }

    [Theory]
    [InlineData("png")]
    [InlineData("jpeg")]
    [InlineData("jpeg-progressive")]
    [InlineData("bmp")]
    public async Task Decoding_Stops_When_Cancelled_After_The_Input_Was_Read(string name)
    {
        byte[] file = Encode(Codec(name), Pattern(64, 48, PixelFormat.Rgb24));
        using var cancellation = new CancellationTokenSource();
        using var input = new CancelAtEndStream(file, cancellation);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await Codec(name).DecodeAsync(input, null, cancellation.Token));
        Assert.True(cancellation.IsCancellationRequested);
    }

    [Theory]
    [MemberData(nameof(Codecs))]
    public void Decoders_Check_The_Token_In_Their_Loops(string name)
    {
        byte[] file = Encode(Codec(name), Pattern(200, 200, PixelFormat.Rgb24)); // several TIFF strips
        switch (name)
        {
            case "png":
                Assert.ThrowsAny<OperationCanceledException>(
                    () => PngDecoder.Decode(file, ImageDecodeLimits.Default, preserveHighBitDepth: false, Cancelled));
                break;
            case "bmp":
                Assert.ThrowsAny<OperationCanceledException>(() => BmpDecoder.Decode(file, ImageDecodeLimits.Default, Cancelled));
                break;
            case "jpeg" or "jpeg-progressive":
                Assert.ThrowsAny<OperationCanceledException>(() => JpegDecoder.Decode(file, ImageDecodeLimits.Default, Cancelled));
                break;
            default:
                // A TIFF page is decoded when rendered, reading its strips from the stream: cancel during the first read. (The
                // file is larger than what Decode has read already.)
                using (var cancellation = new CancellationTokenSource())
                {
                    using var input = new CancelOnReadStream(Encode(Codec(name), Noise(1000, 1000)), cancellation);
                    using Document document = new TiffCodec().Decode(input);
                    input.Armed = true;
                    Assert.ThrowsAny<OperationCanceledException>(() => document.Pages[0].RenderToRaster(72, cancellation.Token));
                    Assert.True(cancellation.IsCancellationRequested);
                }

                break;
        }
    }

    [Fact]
    public void An_Uncompressed_Strip_Read_While_Cancelled_Is_Not_Returned()
    {
        // One strip whose samples are read straight into the pixel buffer: nothing loops over it afterwards.
        byte[] file = Encode(new TiffCodec(compression: TiffCompression.None), Pattern(256, 256, PixelFormat.Gray8));
        using var cancellation = new CancellationTokenSource();
        using var input = new CancelOnReadStream(file, cancellation);
        using Document document = new TiffCodec().Decode(input);
        input.Armed = true;

        Assert.ThrowsAny<OperationCanceledException>(() => document.Pages[0].RenderToRaster(72, cancellation.Token));
        Assert.True(cancellation.IsCancellationRequested);
    }

    [Theory]
    [InlineData(PixelFormat.Rgb24)]
    [InlineData(PixelFormat.Rgba32)]
    [InlineData(PixelFormat.GrayAlpha16)]
    [InlineData(PixelFormat.Rgba64)]
    public void Ccitt_Preprocessing_Checks_The_Token(PixelFormat format)
    {
        RasterImage image = Pattern(16, 16, format);
        Assert.ThrowsAny<OperationCanceledException>(() => CcittCoding.ToBilevel(image, Cancelled));
        Assert.Equal(PixelFormat.Mono1, CcittCoding.ToBilevel(image).Format);
    }

    [Fact]
    public void Row_And_Strip_Coders_Check_The_Token()
    {
        byte[] row = new byte[32];
        byte[] target = new byte[32];
        Assert.ThrowsAny<OperationCanceledException>(() => ImageIO.ZlibCompress(row, Cancelled));
        Assert.ThrowsAny<OperationCanceledException>(() => TiffPackBits.Decode([0, 1], target, 32, Cancelled));
        Assert.ThrowsAny<OperationCanceledException>(() => TiffLzw.Decode(LzwEncode(row), target, new TiffLzw.Scratch(), Cancelled));
        Assert.ThrowsAny<OperationCanceledException>(() => CcittGroup3.EncodeRows(row, 64, 4, null, Cancelled));
        Assert.ThrowsAny<OperationCanceledException>(() => CcittGroup4.EncodeRows(row, 64, 4, null, Cancelled));
        Assert.ThrowsAny<OperationCanceledException>(() => CcittGroup3.DecodeRows(CcittGroup3.Encode(row, 64, 4), target, 64, 4, null, null, Cancelled));
        Assert.ThrowsAny<OperationCanceledException>(() => CcittGroup4.DecodeRows(CcittGroup4.Encode(row, 64, 4), target, 64, 4, null, null, Cancelled));
    }

    private static RasterImage Noise(int width, int height)
    {
        var image = new RasterImage(width, height, PixelFormat.Rgb24);
        new Random(1).NextBytes(image.Data);
        return image;
    }

    /// <summary>Cancels when the reader is told that there is no more input.</summary>
    private sealed class CancelAtEndStream(byte[] data, CancellationTokenSource cancellation) : MemoryStream(data, writable: false)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = await base.ReadAsync(buffer, CancellationToken.None);
            if (read == 0)
            {
                await cancellation.CancelAsync();
            }

            return read;
        }
    }

    /// <summary>Once armed, cancels at the first read.</summary>
    private sealed class CancelOnReadStream(byte[] data, CancellationTokenSource cancellation) : MemoryStream(data, writable: false)
    {
        public bool Armed { get; set; }

        public override int Read(Span<byte> buffer)
        {
            CancelIfArmed();
            return base.Read(buffer);
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            CancelIfArmed();
            return base.Read(buffer, offset, count);
        }

        private void CancelIfArmed()
        {
            if (Armed)
            {
                cancellation.Cancel();
            }
        }
    }
}
