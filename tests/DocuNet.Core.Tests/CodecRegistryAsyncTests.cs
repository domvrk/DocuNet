using System.Text;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

public sealed class CodecRegistryAsyncTests
{
    [Fact]
    public async Task Default_Interface_Methods_Fall_Back_To_The_Sync_Codec()
    {
        // A codec written before the async API existed: it implements only Decode and Encode.
        IFormatCodec codec = new SyncOnlyCodec();
        using var input = new MemoryStream("SYNC"u8.ToArray());
        using Document document = await codec.DecodeAsync(input);
        Assert.Equal(DocumentFormat.Png, document.SourceFormat);

        using var output = new MemoryStream();
        await codec.EncodeAsync(document, output);
        Assert.Equal("SYNC", Encoding.ASCII.GetString(output.ToArray()));

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
#pragma warning disable S5034 // false positive: each call returns a new ValueTask, consumed once by AsTask
        Task<Document> cancelledDecode = codec.DecodeAsync(input, cancellationToken: cts.Token).AsTask();
        Task cancelledEncode = codec.EncodeAsync(document, output, cancellationToken: cts.Token).AsTask();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledDecode);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledEncode);

        // Exceptions surface through the returned task, not synchronously.
        Task<Document> failing = codec.DecodeAsync(null!).AsTask();
#pragma warning restore S5034
        await Assert.ThrowsAsync<ArgumentNullException>(() => failing);
    }

    [Fact]
    public async Task Registry_Falls_Back_To_Sync_Codecs_When_They_Have_No_Async_Overrides()
    {
        var registry = new CodecRegistry().Register(new SyncOnlyCodec());
        using var input = new MemoryStream("SYNC-data"u8.ToArray());
        using var output = new MemoryStream();

        await registry.ConvertAsync(input, output, DocumentFormat.Png);

        Assert.Equal("SYNC", Encoding.ASCII.GetString(output.ToArray()));
    }

    [Fact]
    public async Task Non_Seekable_Input_Replays_The_Sniffed_Header_With_Async_Reads_Only()
    {
        byte[] payload = [.. "ASYN"u8, .. Enumerable.Range(0, 50_000).Select(i => (byte)(i * 7))];
        var codec = new AsyncEchoCodec();
        var registry = new CodecRegistry().Register(new SyncOnlyCodec()).Register(codec);

        await using var input = new AsyncOnlyReadStream(payload);
        using Document document = await registry.DecodeAsync(input);

        Assert.Equal(DocumentFormat.Tiff, document.SourceFormat);
        Assert.Equal(payload, codec.LastInput);
    }

    [Fact]
    public async Task Seekable_Input_Is_Rewound_After_Async_Sniffing()
    {
        byte[] payload = [.. "xxASYN-rest"u8];
        var codec = new AsyncEchoCodec();
        var registry = new CodecRegistry().Register(codec);
        using var input = new MemoryStream(payload) { Position = 2 };

        using Document document = await registry.DecodeAsync(input);

        Assert.Equal(payload[2..], codec.LastInput);
    }

    [Fact]
    public async Task Async_Methods_Validate_Arguments_And_Formats()
    {
        var registry = new CodecRegistry().Register(new SyncOnlyCodec());
        using var stream = new MemoryStream("SYNC"u8.ToArray());
        using Document document = Document.FromRaster(new RasterImage(1, 1, PixelFormat.Gray8));

        await Assert.ThrowsAsync<ArgumentException>(() => registry.ConvertAsync(stream, stream, DocumentFormat.Png));
        Assert.Equal(0, stream.Position); // rejected before anything was read
        await Assert.ThrowsAsync<ArgumentNullException>(() => registry.ConvertAsync(null!, stream, DocumentFormat.Png));
        await Assert.ThrowsAsync<ArgumentNullException>(() => registry.ConvertAsync(stream, null!, DocumentFormat.Png));
        await Assert.ThrowsAsync<ArgumentNullException>(() => registry.DecodeAsync(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => registry.EncodeAsync(null!, DocumentFormat.Png, stream));
        await Assert.ThrowsAsync<NotSupportedException>(() => registry.EncodeAsync(document, DocumentFormat.Pdf, stream));
        await Assert.ThrowsAsync<NotSupportedException>(() => registry.DecodeAsync(new MemoryStream("????"u8.ToArray())));
    }

    /// <summary>A codec with only the original synchronous members.</summary>
    private sealed class SyncOnlyCodec : IFormatCodec
    {
        public DocumentFormat Format => DocumentFormat.Png;

        public IReadOnlyList<string> FileExtensions { get; } = [".sync"];

        public bool CanEncode => true;

        public bool CanDecode(ReadOnlySpan<byte> header) => header.StartsWith("SYNC"u8);

        public Document Decode(Stream input, DecodeOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(input);
            return Document.FromRaster(new RasterImage(2, 2, PixelFormat.Rgb24), Format);
        }

        public void Encode(Document document, Stream output, EncodeOptions? options = null) => output.Write("SYNC"u8);
    }

    /// <summary>A codec whose DecodeAsync reads its whole input asynchronously and remembers it.</summary>
    private sealed class AsyncEchoCodec : IFormatCodec
    {
        public byte[]? LastInput { get; private set; }

        public DocumentFormat Format => DocumentFormat.Tiff;

        public IReadOnlyList<string> FileExtensions { get; } = [".asyn"];

        public bool CanEncode => false;

        public bool CanDecode(ReadOnlySpan<byte> header) => header.StartsWith("ASYN"u8);

        public Document Decode(Stream input, DecodeOptions? options = null) => throw new InvalidOperationException("sync decode called");

        public void Encode(Document document, Stream output, EncodeOptions? options = null) => throw new NotSupportedException();

        public async ValueTask<Document> DecodeAsync(Stream input, DecodeOptions? options = null, CancellationToken cancellationToken = default)
        {
            using var copy = new MemoryStream();
            byte[] chunk = new byte[1000];
            int read;
            while ((read = await input.ReadAsync(chunk, cancellationToken)) > 0)
            {
                await copy.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
            }

            LastInput = copy.ToArray();
            return Document.FromRaster(new RasterImage(1, 1, PixelFormat.Gray8), Format);
        }
    }

    /// <summary>A non-seekable input whose synchronous reads throw (like a body with <c>AllowSynchronousIO = false</c>).</summary>
    private sealed class AsyncOnlyReadStream(byte[] data) : Stream
    {
        private readonly MemoryStream _inner = new(data, writable: false);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("sync read");

        public override int Read(Span<byte> buffer) => throw new NotSupportedException("sync read");

        public override IAsyncResult BeginRead(byte[] buffer, int offset, int count, AsyncCallback? callback, object? state) =>
            throw new NotSupportedException("sync read");

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            return _inner.Read(buffer.Span[..Math.Min(buffer.Length, 3)]); // tiny chunks: exercises partial header reads
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
            // Read-only.
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
