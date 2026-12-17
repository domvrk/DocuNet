using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using Xunit;

#pragma warning disable S6966 // the tests deliberately run the synchronous and asynchronous APIs side by side

namespace DocuNet.Core.Tests;

/// <summary>
/// <see cref="DocumentInfo"/>, the default <see cref="IFormatCodec.Identify"/> implementations that keep codecs written
/// before the method existed working, and <see cref="CodecRegistry.Identify"/>'s stream handling.
/// </summary>
public sealed class CodecRegistryIdentifyTests
{
    private static readonly byte[] Payload = [.. "STUB and more bytes than the sixteen byte sniff"u8];

    [Fact]
    public void Info_Derives_The_Size_In_Points()
    {
        var info = new DocumentInfo(DocumentFormat.Png, 600, 300, 300, 150, 1, PixelFormat.Gray8);

        Assert.Equal((DocumentFormat.Png, 600, 300, 300.0, 150.0), (info.Format, info.Width, info.Height, info.DpiX, info.DpiY));
        Assert.Equal((144.0, 144.0, 1), (info.WidthPoints, info.HeightPoints, info.PageCount));
        Assert.Equal(PixelFormat.Gray8, info.PixelFormat);
        Assert.Equal(info, new DocumentInfo(DocumentFormat.Png, 600, 300, 300, 150, 1, PixelFormat.Gray8));
    }

    [Fact]
    public void Vector_Info_Reports_Pixels_At_72_Dpi()
    {
        DocumentInfo info = DocumentInfo.FromVector(DocumentFormat.Pdf, 595.276, 0.2, 4);

        Assert.Equal((595, 1, 72.0, 72.0), (info.Width, info.Height, info.DpiX, info.DpiY));
        Assert.Equal((595.276, 0.2, 4), (info.WidthPoints, info.HeightPoints, info.PageCount));
        Assert.Null(info.PixelFormat);
    }

    [Fact]
    public void Info_Rejects_Impossible_Values()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new DocumentInfo(DocumentFormat.Png, 0, 1, 72, 72, 1, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DocumentInfo(DocumentFormat.Png, 1, -1, 72, 72, 1, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DocumentInfo(DocumentFormat.Png, 1, 1, double.NaN, 72, 1, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DocumentInfo(DocumentFormat.Png, 1, 1, 72, 0, 1, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DocumentInfo(DocumentFormat.Png, 1, 1, 72, 72, 0, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => DocumentInfo.FromVector(DocumentFormat.Pdf, double.PositiveInfinity, 1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => DocumentInfo.FromVector(DocumentFormat.Pdf, 1, 1, 0));
    }

    [Fact]
    public async Task Default_Implementation_Describes_And_Disposes_The_Decoded_Document()
    {
        var resource = new DisposeCounter();
        IFormatCodec codec = new StubCodec(() => new Document(
            [
                DocumentPage.FromRaster(new RasterImage(20, 10, PixelFormat.Mono1, 200, 100)),
                DocumentPage.FromRaster(new RasterImage(5, 5, PixelFormat.Rgb24)),
            ],
            DocumentFormat.Tiff,
            resource));
        var expected = new DocumentInfo(DocumentFormat.Tiff, 20, 10, 200, 100, 2, PixelFormat.Mono1);

        Assert.Equal(expected, codec.Identify(new MemoryStream(Payload)));
        Assert.Equal(1, resource.Disposals);
        Assert.Equal(expected, await codec.IdentifyAsync(new MemoryStream(Payload)));
        Assert.Equal(2, resource.Disposals);
    }

    [Fact]
    public async Task Default_Implementation_Describes_Vector_Pages_Without_Rendering_Them()
    {
        IFormatCodec codec = new StubCodec(() => new Document(
            [DocumentPage.FromVector(100.4, 50, _ => throw new InvalidOperationException("rendered"))]));
        DocumentInfo expected = DocumentInfo.FromVector(DocumentFormat.Tiff, 100.4, 50, 1);

        Assert.Equal(expected, codec.Identify(new MemoryStream(Payload)));
        Assert.Equal(expected, await codec.IdentifyAsync(new MemoryStream(Payload)));
    }

    [Fact]
    public async Task Default_Implementation_Rejects_A_Document_Without_Pages()
    {
        IFormatCodec codec = new StubCodec(() => new Document([]));

        Assert.Throws<InvalidOperationException>(() => codec.Identify(new MemoryStream(Payload)));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await codec.IdentifyAsync(new MemoryStream(Payload)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Registry_Passes_The_Whole_Input_To_The_Sniffed_Codec(bool seekable)
    {
        var codec = new StubCodec(OnePage);
        CodecRegistry registry = new CodecRegistry().Register(codec);

        DocumentInfo info = registry.Identify(new OneWayStream(Payload, seekable));
        Assert.Equal(Payload, codec.Received);
        Assert.Equal((3, 2), (info.Width, info.Height));

        codec.Received = null;
        Assert.Equal(info, await registry.IdentifyAsync(new OneWayStream(Payload, seekable)));
        Assert.Equal(Payload, codec.Received);
    }

    [Fact]
    public async Task Registry_Restores_The_Position_Of_A_Seekable_Input()
    {
        byte[] data = [1, 2, 3, .. Payload];
        using var input = new MemoryStream(data) { Position = 3 };
        CodecRegistry registry = new CodecRegistry().Register(new StubCodec(OnePage));

        registry.Identify(input);
        Assert.Equal(3, input.Position);
        await registry.IdentifyAsync(input);
        Assert.Equal(3, input.Position);

        // Also when the codec fails after reading the input.
        CodecRegistry failing = new CodecRegistry().Register(new StubCodec(() => throw new InvalidDataException()));
        Assert.Throws<InvalidDataException>(() => failing.Identify(input));
        Assert.Equal(3, input.Position);
        await Assert.ThrowsAsync<InvalidDataException>(() => failing.IdentifyAsync(input));
        Assert.Equal(3, input.Position);
    }

    [Fact]
    public async Task Registry_Rejects_Unknown_Null_And_Cancelled_Inputs()
    {
        CodecRegistry registry = new CodecRegistry().Register(new StubCodec(OnePage));
        using var unknown = new MemoryStream([9, 9, 9, 9]) { Position = 1 };

        Assert.Throws<NotSupportedException>(() => registry.Identify(unknown));
        Assert.Equal(1, unknown.Position);
        await Assert.ThrowsAsync<NotSupportedException>(() => registry.IdentifyAsync(unknown));
        Assert.Equal(1, unknown.Position);
        Assert.Throws<NotSupportedException>(() => registry.Identify(new MemoryStream()));

        Assert.Throws<ArgumentNullException>(() => registry.Identify(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => registry.IdentifyAsync(null!));

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => registry.IdentifyAsync(new MemoryStream(Payload), cancelled.Token));
    }

    [Fact]
    public async Task Registry_Does_Not_Wait_For_More_Than_The_Leading_Signature()
    {
        // The stream delivers 24 bytes, of which the codec needs 20, and fails the test if it is asked for more.
        CodecRegistry registry = new CodecRegistry().Register(new HeaderOnlyCodec("HEAD", headerLength: 20));
        byte[] available = [.. "HEAD"u8, .. new byte[20]];

        Assert.Equal((7, 5), Size(registry.Identify(new LiveStream(available))));
        Assert.Equal((7, 5), Size(await registry.IdentifyAsync(new LiveStream(available))));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(700)]
    public async Task Registry_Reads_On_When_No_Leading_Signature_Matches(int offset)
    {
        CodecRegistry registry = new CodecRegistry()
            .Register(new StubCodec(OnePage))
            .Register(new HeaderOnlyCodec("HEAD", headerLength: offset + 20, anywhere: true));
        byte[] data = [.. new byte[offset], .. "HEAD"u8, .. new byte[2000]];

        foreach (bool seekable in new[] { true, false })
        {
            Assert.Equal((7, 5), Size(registry.Identify(new OneWayStream(data, seekable))));
            Assert.Equal((7, 5), Size(await registry.IdentifyAsync(new OneWayStream(data, seekable))));
        }
    }

    private static (int Width, int Height) Size(DocumentInfo info) => (info.Width, info.Height);

    private static Document OnePage() => Document.FromRaster(new RasterImage(3, 2, PixelFormat.Rgb24), DocumentFormat.Tiff);

    /// <summary>A codec that implements only the members without a default, like one written before Identify existed.</summary>
    private sealed class StubCodec(Func<Document> decode) : IFormatCodec
    {
        public byte[]? Received { get; set; }

        public DocumentFormat Format => DocumentFormat.Tiff;

        public IReadOnlyList<string> FileExtensions => [".stub"];

        public bool CanEncode => false;

        public bool CanDecode(ReadOnlySpan<byte> header) => header.StartsWith("STUB"u8);

        public Document Decode(Stream input, DecodeOptions? options = null)
        {
            using var copy = new MemoryStream();
            input.CopyTo(copy);
            Received = copy.ToArray();
            return decode();
        }

        public void Encode(Document document, Stream output, EncodeOptions? options = null) => throw new NotSupportedException();
    }

    /// <summary>A codec whose Identify reads exactly its header, checking that it starts where the input did.</summary>
    private sealed class HeaderOnlyCodec(string signature, int headerLength, bool anywhere = false) : IFormatCodec
    {
        public DocumentFormat Format => DocumentFormat.Bmp;

        public IReadOnlyList<string> FileExtensions => [".head"];

        public bool CanEncode => false;

        public bool CanDecode(ReadOnlySpan<byte> header)
        {
            int index = header.IndexOf(System.Text.Encoding.ASCII.GetBytes(signature));
            return anywhere ? index >= 0 : index == 0;
        }

        public DocumentInfo Identify(Stream input)
        {
            byte[] header = new byte[headerLength];
            input.ReadExactly(header);
            return Describe(header);
        }

        public async ValueTask<DocumentInfo> IdentifyAsync(Stream input, CancellationToken cancellationToken = default)
        {
            byte[] header = new byte[headerLength];
            await input.ReadExactlyAsync(header, cancellationToken);
            return Describe(header);
        }

        public Document Decode(Stream input, DecodeOptions? options = null) => throw new NotSupportedException();

        public void Encode(Document document, Stream output, EncodeOptions? options = null) => throw new NotSupportedException();

        private DocumentInfo Describe(byte[] header)
        {
            Assert.True(CanDecode(header));
            return new DocumentInfo(DocumentFormat.Bmp, 7, 5, 72, 72, 1, null);
        }
    }

    /// <summary>A forward-only stream whose sender pauses after <paramref name="available"/>: reading on would block.</summary>
    private sealed class LiveStream(byte[] available) : MemoryStream(available, writable: false)
    {
        public override bool CanSeek => false;

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = base.Read(buffer, offset, count);
            return read > 0 ? read : throw new InvalidOperationException("The read would block.");
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => new(Read(buffer.Span));
    }

    private sealed class DisposeCounter : IDisposable
    {
        public int Disposals { get; private set; }

        public void Dispose() => Disposals++;
    }

    private sealed class OneWayStream(byte[] data, bool seekable) : MemoryStream(data, writable: false)
    {
        public override bool CanSeek => seekable;

        public override long Position
        {
            get => seekable ? base.Position : throw new NotSupportedException();
            set => base.Position = seekable ? value : throw new NotSupportedException();
        }
    }
}
