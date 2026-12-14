using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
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
