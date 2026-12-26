#pragma warning disable S6966 // these tests compare the synchronous methods with the asynchronous ones
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Gif;
using Xunit;
using static DocuNet.Imaging.Tests.GifTestWriter;

namespace DocuNet.Imaging.Tests;

/// <summary>
/// <c>Identify</c>/<c>IdentifyAsync</c> of GIF files: counting frames without decoding them. (<see cref="IdentifyTests"/>
/// covers what GIF has in common with the other formats.)
/// </summary>
public sealed class GifIdentifyTests
{
    private static readonly GifCodec Codec = new();

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Counts_Frames_Without_Decompressing_Them(bool seekable, bool asynchronous)
    {
        // The "compressed" data is garbage, and the pixels would exceed the buffer limits by far.
        byte[] garbage = SubBlocks([.. Enumerable.Repeat((byte)0xFF, 5000)]);
        GifTestWriter writer = new GifTestWriter(60_000, 50_000, Palette4).Loop(3);
        for (int i = 0; i < 25; i++)
        {
            writer.Control(i, i % 4).ImageData(i, i, 59_000, 49_000, garbage, i % 2 == 0 ? Palette4 : null);
        }

        byte[] gif = writer.ToArray();
        Assert.True(Assert.Throws<ImageCodecException>(() => TestImages.Decode(Codec, gif)).IsLimitExceeded);
        var input = new TrackingStream(gif, seekable, asynchronous);

        DocumentInfo info = asynchronous ? await Codec.IdentifyAsync(input) : Codec.Identify(input);

        Assert.Equal(new DocumentInfo(DocumentFormat.Gif, 60_000, 50_000, 72, 72, 25, PixelFormat.Rgba32), info);
        Assert.Equal(asynchronous, input.SyncReads == 0);
    }

    [Fact]
    public void Allocates_No_Pixel_Buffers()
    {
        byte[] gif = new GifTestWriter(8000, 8000, Palette4).Fill(0, 0, 1, 1, 1).Fill(0, 0, 1, 1, 1).ToArray(); // 256 MB of canvas
        Codec.Identify(new MemoryStream(gif));
        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(2, Codec.Identify(new MemoryStream(gif)).PageCount);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 100_000);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancellation_Stops_The_Walk(bool seekable)
    {
        // Every frame has the same image data, so it is compressed only once.
        byte[] frame = GifTestWriter.SubBlocks(GifTestWriter.Lzw([.. Enumerable.Repeat((byte)1, 100 * 100)], minCodeSize: 2));
        GifTestWriter writer = new(100, 100, Palette4);
        for (int i = 0; i < 2000; i++)
        {
            writer.ImageData(0, 0, 100, 100, frame);
        }

        byte[] gif = writer.ToArray();
        using var cancellation = new CancellationTokenSource();
        var input = new TrackingStream(gif, seekable, asyncOnly: true) { CancelAfter = 10_000, Cancellation = cancellation };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await Codec.IdentifyAsync(input, cancellation.Token));

        // Nothing is read once the token is cancelled. A seekable input is read ahead, by no more than was walked before.
        Assert.Equal(0, input.ReadsAfterCancellation);
        Assert.InRange(input.BytesRead, 10_000, seekable ? 20_000 : 10_256);
        Assert.True(gif.Length > 50_000);
    }

    [Fact]
    public async Task Limits_Are_Enforced_While_Walking()
    {
        byte[] gif = new GifTestWriter(20, 10, Palette4).Fill(0, 0, 1, 1, 1).Fill(0, 0, 1, 1, 1).Fill(0, 0, 1, 1, 1).ToArray();
        foreach (ImageDecodeLimits limits in new ImageDecodeLimits[]
        {
            new() { MaxWidth = 19 }, new() { MaxHeight = 9 }, new() { MaxPages = 2 }, new() { MaxInputBytes = gif.Length - 2 },
        })
        {
            var codec = new GifCodec(limits);
            foreach (bool seekable in new[] { true, false })
            {
                Assert.True(Assert.Throws<ImageCodecException>(() => codec.Identify(new TrackingStream(gif, seekable, asyncOnly: false))).IsLimitExceeded, $"{limits}");
                Assert.True((await Assert.ThrowsAsync<ImageCodecException>(
                    async () => await codec.IdentifyAsync(new TrackingStream(gif, seekable, asyncOnly: true)))).IsLimitExceeded);
            }
        }

        // The pixel budgets do not matter, as nothing is decoded.
        var tiny = new GifCodec(new ImageDecodeLimits { MaxPages = 3, MaxPixelBufferBytes = 1, MaxTotalPixelBytes = 1 });
        Assert.Equal(3, tiny.Identify(new MemoryStream(gif)).PageCount);
    }

    [Fact]
    public async Task The_Registry_Identifies_And_Rewinds()
    {
        CodecRegistry registry = new CodecRegistry().RegisterDefaultImageCodecs();
        byte[] gif = new GifTestWriter(3, 2, Palette4).Fill(0, 0, 3, 2, 1).Fill(0, 0, 3, 2, 2).ToArray();
        using var input = new MemoryStream([9, 9, .. gif]) { Position = 2 };

        DocumentInfo info = registry.Identify(input);

        Assert.Equal((DocumentFormat.Gif, 3, 2, 2, 2L), (info.Format, info.Width, info.Height, info.PageCount, input.Position));
        Assert.Equal(info, await registry.IdentifyAsync(input));
        Assert.Equal(info, await registry.IdentifyAsync(new TrackingStream(gif, seekable: false, asyncOnly: true)));
        Assert.Equal(2, registry.Decode(input).PageCount);
    }

    /// <summary>A stream that counts reads, optionally refuses synchronous ones, and can cancel a token part-way.</summary>
    private sealed class TrackingStream(byte[] data, bool seekable, bool asyncOnly) : MemoryStream(data, writable: false)
    {
        public long BytesRead { get; private set; }

        public int SyncReads { get; private set; }

        public int ReadsAfterCancellation { get; private set; }

        public long CancelAfter { get; init; } = long.MaxValue;

        public CancellationTokenSource? Cancellation { get; init; }

        public override bool CanSeek => seekable;

        public override long Length => seekable ? base.Length : throw new NotSupportedException();

        public override long Position
        {
            get => seekable ? base.Position : throw new NotSupportedException();
            set => base.Position = seekable ? value : throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            SyncReads++;
            return asyncOnly ? throw new NotSupportedException("Synchronous reads are disallowed.") : Take(buffer, offset, count);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            ReadsAfterCancellation += cancellationToken.IsCancellationRequested ? 1 : 0;
            cancellationToken.ThrowIfCancellationRequested();
            byte[] chunk = new byte[buffer.Length];
            int read = Take(chunk, 0, chunk.Length);
            chunk.AsMemory(0, read).CopyTo(buffer);
            return read;
        }

        private int Take(byte[] buffer, int offset, int count)
        {
            int read = base.Read(buffer, offset, count);
            BytesRead += read;
            if (BytesRead >= CancelAfter)
            {
                Cancellation?.Cancel();
            }

            return read;
        }
    }
}
