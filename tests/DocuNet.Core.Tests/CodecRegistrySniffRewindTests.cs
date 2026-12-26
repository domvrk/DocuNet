using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

/// <summary>
/// A sniff that fails or is cancelled part-way must leave a seekable input where the caller left it, so the caller can
/// retry (or read the stream some other way) without losing the bytes the sniff consumed.
/// </summary>
public sealed class CodecRegistrySniffRewindTests
{
    private static readonly byte[] Payload = [.. "junk-and-then-some-more-bytes-than-a-header"u8];

    [Fact]
    public void Sync_Decode_Restores_The_Position_When_Sniffing_Throws()
    {
        using var input = new FaultingSeekableStream(Payload, failAfterBytes: 3) { Position = 5 };

        Assert.Throws<IOException>(() => new CodecRegistry().Decode(input));

        Assert.Equal(5, input.Position);
        Assert.True(input.BytesServed > 0, "the sniff should have consumed bytes before failing");
    }

    [Fact]
    public async Task Async_Decode_Restores_The_Position_When_Sniffing_Faults()
    {
        await using var input = new FaultingSeekableStream(Payload, failAfterBytes: 3) { Position = 5 };

        await Assert.ThrowsAsync<IOException>(() => new CodecRegistry().DecodeAsync(input));

        Assert.Equal(5, input.Position);
        Assert.True(input.BytesServed > 0);
    }

    [Fact]
    public async Task Async_Decode_Restores_The_Position_When_Sniffing_Is_Cancelled()
    {
        using var cts = new CancellationTokenSource();
        await using var input = new FaultingSeekableStream(Payload, failAfterBytes: int.MaxValue, cancelAfterBytes: 3, cts) { Position = 5 };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new CodecRegistry().DecodeAsync(input, cancellationToken: cts.Token));

        Assert.Equal(5, input.Position);
        Assert.True(input.BytesServed > 0);
    }

    [Fact]
    public async Task Unrecognised_Seekable_Input_Is_Left_At_Its_Start()
    {
        using var input = new MemoryStream(Payload) { Position = 5 };

        Assert.Throws<NotSupportedException>(() => new CodecRegistry().Decode(input));
        Assert.Equal(5, input.Position);

        await Assert.ThrowsAsync<NotSupportedException>(() => new CodecRegistry().DecodeAsync(input));
        Assert.Equal(5, input.Position);
    }

    /// <summary>The synchronous counterpart of the replay and rewind tests in <see cref="CodecRegistryAsyncTests"/>.</summary>
    [Theory]
    [InlineData(5)] // shorter than, equal to and longer than the 16-byte and 1,024-byte sniff windows
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(1_024)]
    [InlineData(1_025)]
    [InlineData(5_000)]
    public void Sync_Decode_Gives_The_Codec_The_Whole_Input_After_Sniffing(int length)
    {
        byte[] payload = [.. "ECHO"u8, .. Enumerable.Range(0, length - 4).Select(i => (byte)(i * 7))];
        var codec = new EchoCodec();
        CodecRegistry registry = new CodecRegistry().Register(codec);

        using var nonSeekable = new NonSeekableStream(payload);
        registry.Decode(nonSeekable).Dispose();
        Assert.Equal(payload, codec.LastInput);

        using var offset = new MemoryStream([.. "junk"u8, .. payload]) { Position = 4 };
        registry.Decode(offset).Dispose();
        Assert.Equal(payload, codec.LastInput);
    }

    [Fact]
    public void Unrecognised_Non_Seekable_Input_Shorter_Than_A_Header_Is_Not_Supported() =>
        Assert.Throws<NotSupportedException>(() => new CodecRegistry().Register(new EchoCodec()).Decode(new NonSeekableStream([1, 2, 3])));

    private sealed class NonSeekableStream(byte[] data) : MemoryStream(data, writable: false)
    {
        public override bool CanSeek => false;
    }

    /// <summary>A codec that remembers the bytes it was given to decode.</summary>
    private sealed class EchoCodec : IFormatCodec
    {
        public byte[]? LastInput { get; private set; }

        public DocumentFormat Format => DocumentFormat.Png;

        public IReadOnlyList<string> FileExtensions { get; } = [".echo"];

        public bool CanEncode => false;

        public bool CanDecode(ReadOnlySpan<byte> header) => header.StartsWith("ECHO"u8);

        public Document Decode(Stream input, DecodeOptions? options = null)
        {
            using var copy = new MemoryStream();
            input.CopyTo(copy);
            LastInput = copy.ToArray();
            return Document.FromRaster(new RasterImage(1, 1, PixelFormat.Gray8), Format);
        }

        public void Encode(Document document, Stream output, EncodeOptions? options = null) => throw new NotSupportedException();
    }

    /// <summary>
    /// A seekable stream serving at most two bytes per read, that throws <see cref="IOException"/> once
    /// <c>failAfterBytes</c> have been served, or cancels <c>cancelSource</c> once <c>cancelAfterBytes</c> have.
    /// </summary>
    private sealed class FaultingSeekableStream(
        byte[] data, int failAfterBytes, int cancelAfterBytes = int.MaxValue, CancellationTokenSource? cancelSource = null)
        : MemoryStream(data, writable: false)
    {
        public int BytesServed { get; private set; }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (BytesServed >= failAfterBytes)
            {
                throw new IOException("simulated network failure");
            }

            // MemoryStream's span overload calls back into the overridden array overload in a derived class, so read
            // through the base array overload explicitly.
            byte[] chunk = new byte[Math.Min(buffer.Length, 2)];
            int read = base.Read(chunk, 0, chunk.Length);
            chunk.AsSpan(0, read).CopyTo(buffer);
            BytesServed += read;
            if (BytesServed >= cancelAfterBytes)
            {
                cancelSource?.Cancel();
            }

            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            return Read(buffer.Span);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }
}
