#pragma warning disable S6966 // these tests compare the synchronous methods with the asynchronous ones
using System.Buffers.Binary;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Imaging.Bmp;
using DocuNet.Imaging.Gif;
using DocuNet.Imaging.Jpeg;
using DocuNet.Imaging.Png;
using DocuNet.Imaging.Webp;
using Xunit;
using static DocuNet.Imaging.Tests.GifTestWriter;

namespace DocuNet.Imaging.Tests;

/// <summary>How often, how much and how far <c>Identify</c> reads the caller's stream when it has to get past a lot of data.</summary>
public sealed class IdentifyReadCountTests
{
    private const int SmallRead = 256;
    private const int LargeRead = 64 * 1024;

    /// <summary>Seekable or not, asynchronous or not.</summary>
    public static TheoryData<bool, bool> StreamKinds => new() { { true, false }, { true, true }, { false, false }, { false, true } };

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 777)]
    [InlineData(true, 777)]
    public async Task A_Seekable_Gif_Is_Walked_In_Large_Reads(bool asynchronous, int start)
    {
        byte[] gif = Gif(frames: 50, bytesPerFrame: 20_000);
        var input = new CountingStream([.. new byte[start], .. gif], seekable: true, asynchronous) { Position = start };

        DocumentInfo info = await IdentifyAsync(new GifCodec(), input, asynchronous);

        Assert.Equal((DocumentFormat.Gif, 50), (info.Format, info.PageCount));
        Assert.InRange(input.Reads, 1, (gif.Length / LargeRead) + 12); // it was one for every 256 bytes: about 3,900
        Assert.InRange(input.BytesRead, 1, gif.Length);
        Assert.InRange(input.LargestRequest, 1, LargeRead);
    }

    [Fact]
    public void Reading_A_Gif_Ahead_Is_Bounded_By_What_Was_Walked()
    {
        foreach (int size in new[] { 10, 300, 1000, 5000, 40_000, 300_000 })
        {
            byte[] gif = Gif(frames: 1, bytesPerFrame: size);
            var input = new CountingStream([.. gif, .. new byte[1_000_000]], seekable: true, asyncOnly: false);

            Assert.Equal(1, new GifCodec().Identify(input).PageCount);

            Assert.InRange(input.BytesRead, 1, gif.Length + Math.Clamp(gif.Length, SmallRead, LargeRead));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_Follows_An_Image_In_A_Forward_Only_Stream_Is_Not_Read_Ahead(bool asynchronous)
    {
        foreach ((IFormatCodec codec, byte[] image) in new (IFormatCodec, byte[])[]
        {
            (new GifCodec(), Gif(frames: 3, bytesPerFrame: 90_000)),
            (new WebpCodec(), Webp(300_001)),
        })
        {
            var input = new CountingStream([.. image, .. image], seekable: false, asynchronous);
            await IdentifyAsync(codec, input, asynchronous);
            Assert.InRange(input.BytesRead, image.Length, image.Length + SmallRead - 1);
        }
    }

    [Theory]
    [MemberData(nameof(StreamKinds))]
    public async Task An_Open_Connection_Is_Not_Waited_On_After_The_Image(bool seekable, bool asynchronous)
    {
        foreach ((IFormatCodec codec, byte[] image) in new (IFormatCodec, byte[])[]
        {
            (new GifCodec(), Gif(frames: 3, bytesPerFrame: 90_000)),
            (new WebpCodec(), Webp(300_001)),
        })
        {
            foreach (int chunk in new[] { 1, 1400, int.MaxValue })
            {
                // A read at the end of the data would wait for the sender, and so throws here.
                var input = new CountingStream(image, seekable, asynchronous) { MaxRead = chunk, FailAt = image.Length };
                Assert.True((await IdentifyAsync(codec, input, asynchronous)).PageCount > 0);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Image_Data_Of_A_Forward_Only_Webp_Is_Skipped_In_Large_Reads(bool asynchronous)
    {
        byte[] webp = Webp(3_000_000);
        var input = new CountingStream(webp, seekable: false, asynchronous);

        DocumentInfo info = await IdentifyAsync(new WebpCodec(), input, asynchronous);

        Assert.Equal((DocumentFormat.WebP, 20, 10), (info.Format, info.Width, info.Height));
        Assert.InRange(input.Reads, 1, (webp.Length / LargeRead) + 4);
        Assert.InRange(input.LargestRequest, 1, LargeRead);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Image_Data_Of_A_Seekable_Webp_Is_Not_Read(bool asynchronous)
    {
        var input = new CountingStream(Webp(3_000_000), seekable: true, asynchronous);
        await IdentifyAsync(new WebpCodec(), input, asynchronous);
        Assert.Equal((1, SmallRead), (input.Reads, input.BytesRead));
    }

    [Theory]
    [MemberData(nameof(StreamKinds))]
    public async Task A_Large_Jpeg_Segment_Is_Read_At_Once_But_Nothing_After_The_Headers(bool seekable, bool asynchronous)
    {
        // An APP1 segment has to be read whole, to see whether it is an EXIF one.
        byte[] jpeg = TestImages.Encode(new JpegCodec(), TestImages.Pattern(61, 43, Core.Imaging.PixelFormat.Rgb24));
        byte[] large = [0xFF, 0xD8, 0xFF, 0xE1, 0xEA, 0x62, .. new byte[60_000], .. jpeg[2..], .. new byte[500_000]];
        int headers = 60_004 + JpegTestWriter.Segments(jpeg).First(s => s.Marker == 0xC0).End;
        var input = new CountingStream(large, seekable, asynchronous);

        DocumentInfo info = await IdentifyAsync(new JpegCodec(), input, asynchronous);

        Assert.Equal((61, 43), (info.Width, info.Height));
        Assert.InRange(input.Reads, 1, 5);
        Assert.InRange(input.BytesRead, headers, headers + SmallRead);

        var plain = new CountingStream([.. jpeg, .. new byte[500_000]], seekable, asynchronous);
        await IdentifyAsync(new JpegCodec(), plain, asynchronous);
        Assert.InRange(plain.BytesRead, 1, 2 * SmallRead);
        Assert.Equal(SmallRead, plain.LargestRequest);
    }

    [Theory]
    [MemberData(nameof(StreamKinds))]
    public async Task Short_Reads_Failures_And_Early_Ends_Are_Handled_Everywhere(bool seekable, bool asynchronous)
    {
        foreach ((IFormatCodec codec, byte[] image) in new (IFormatCodec, byte[])[]
        {
            (new GifCodec(), Gif(frames: 4, bytesPerFrame: 1500)),
            (new WebpCodec(), Webp(6001)),
        })
        {
            DocumentInfo expected = codec.Identify(new MemoryStream(image));
            foreach (int chunk in new[] { 1, 7, 255, 257, 1400 })
            {
                Assert.Equal(expected, await IdentifyAsync(codec, new CountingStream(image, seekable, asynchronous) { MaxRead = chunk }, asynchronous));
            }

            for (int end = 0; end < image.Length - 1; end += 97)
            {
                await Assert.ThrowsAsync<ImageCodecException>(
                    () => IdentifyAsync(codec, new CountingStream(image[..end], seekable, asynchronous), asynchronous));
                if (codec is GifCodec || !seekable)
                {
                    await Assert.ThrowsAsync<IOException>(
                        () => IdentifyAsync(codec, new CountingStream(image, seekable, asynchronous) { FailAt = end }, asynchronous));
                }
            }
        }
    }

    [Fact]
    public void Data_After_The_Image_Does_Not_Count_Against_The_Input_Limit()
    {
        byte[] gif = Gif(frames: 3, bytesPerFrame: 90_000);
        byte[] data = [.. gif, .. new byte[500_000]];
        var within = new GifCodec(new ImageDecodeLimits { MaxInputBytes = gif.Length + SmallRead });
        var exceeded = new GifCodec(new ImageDecodeLimits { MaxInputBytes = gif.Length - 1 });

        // The second stream is seekable, but claims to be so short that only the bytes read can tell.
        foreach (Func<CountingStream> open in new Func<CountingStream>[]
        {
            () => new CountingStream(data, seekable: false, asyncOnly: false),
            () => new CountingStream(data, seekable: true, asyncOnly: false) { ClaimedLength = gif.Length },
        })
        {
            Assert.Equal(3, within.Identify(open()).PageCount);
            Assert.True(Assert.Throws<ImageCodecException>(() => exceeded.Identify(open())).IsLimitExceeded);
        }
    }

    [Fact]
    public void Endless_Sub_Blocks_Run_Into_The_Input_Limit()
    {
        byte[] gif = Gif(frames: 1, bytesPerFrame: 10);
        byte[] endless = [.. gif[..^1], 0x21, 0xFE, .. Enumerable.Repeat((byte)1, 400_000)];
        var codec = new GifCodec(new ImageDecodeLimits { MaxInputBytes = 100_000 });

        var forwardOnly = new CountingStream(endless, seekable: false, asyncOnly: false);
        Assert.True(Assert.Throws<ImageCodecException>(() => codec.Identify(forwardOnly)).IsLimitExceeded);
        Assert.Equal(100_001, forwardOnly.BytesRead);

        var seekable = new CountingStream(endless, seekable: true, asyncOnly: false);
        Assert.True(Assert.Throws<ImageCodecException>(() => codec.Identify(seekable)).IsLimitExceeded);
        Assert.Equal(0, seekable.BytesRead); // its length says enough

        var lying = new CountingStream(endless, seekable: true, asyncOnly: false) { ClaimedLength = 100_000 };
        Assert.Throws<ImageCodecException>(() => codec.Identify(lying));
        Assert.InRange(lying.BytesRead, 1, 100_001);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task No_Read_Of_A_Forward_Only_Stream_Asks_For_More_Than_The_Rest_Of_The_Input_Limit(bool asynchronous)
    {
        // Every one of these goes on with skipped or wanted bytes past all of the limits.
        byte[] jpeg = [0xFF, 0xD8, .. Enumerable.Repeat((byte[])[0xFF, 0xE1, 0xEA, 0x62, .. new byte[60_000]], 4).SelectMany(s => s)];
        byte[] gif = Gif(frames: 1, bytesPerFrame: 10);
        foreach ((Func<ImageDecodeLimits, IFormatCodec> create, byte[] image) in new (Func<ImageDecodeLimits, IFormatCodec>, byte[])[]
        {
            (limits => new GifCodec(limits), Gif(frames: 3, bytesPerFrame: 90_000)),
            (limits => new GifCodec(limits), [.. gif[..^1], 0x21, 0xFE, .. Enumerable.Repeat((byte)1, 200_000)]),
            (limits => new WebpCodec(limits), Webp(200_001)),
            (limits => new JpegCodec(limits), jpeg),
        })
        {
            foreach (int limit in new[] { 0, 1, 6, 7, 8, 255, 256, 257, 1000, 65_536, 70_000, 131_073 })
            {
                foreach (int chunk in new[] { 7, 255, 1400, int.MaxValue })
                {
                    // One byte past the limit is read to notice that the input exceeds it, however short the reads before were.
                    var input = new CountingStream(image, seekable: false, asynchronous) { MaxRead = chunk };
                    IFormatCodec codec = create(new ImageDecodeLimits { MaxInputBytes = limit });
                    ImageCodecException exception = await Assert.ThrowsAsync<ImageCodecException>(() => IdentifyAsync(codec, input, asynchronous));

                    string context = $"{codec.GetType().Name}, limit {limit}, chunk {chunk}: {exception.Message}";
                    Assert.True(exception.IsLimitExceeded, context);
                    Assert.True(input.FurthestRequest <= limit + 1, $"{context}; asked for bytes up to {input.FurthestRequest}");
                    Assert.True(input.BytesRead <= limit + 1, $"{context}; read {input.BytesRead}");
                }
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Valid_Image_At_Exact_Input_Limit_With_Trailing_Byte_Succeeds_After_Short_Reads(bool asynchronous)
    {
        byte[] webp = Webp(2048);
        byte[] data = [.. webp, 0xFF];
        var codec = new WebpCodec(new ImageDecodeLimits { MaxInputBytes = webp.Length });
        var input = new CountingStream(data, seekable: false, asyncOnly: asynchronous) { MaxRead = 1400 };

        var info = await IdentifyAsync(codec, input, asynchronous);
        Assert.Equal(1, info.PageCount);
        Assert.True(input.BytesRead <= webp.Length, $"read {input.BytesRead} bytes past limit {webp.Length}");
    }

    [Fact]
    public void Reading_Ahead_Changes_No_Result_On_Streams_That_State_A_Wrong_Length()
    {
        // Streams that return no more than a small read cannot be read ahead, so they show what the result has to be.
        byte[] gif = Gif(frames: 9, bytesPerFrame: 700);
        byte[] data = [.. gif, .. new byte[20_000]];
        var outcomes = new HashSet<string>();
        for (int claimed = 1; claimed < gif.Length + 600; claimed += 13)
        {
            foreach (int limit in new[] { gif.Length - 300, gif.Length - 1, gif.Length, gif.Length + 200, gif.Length + 5000 })
            {
                var codec = new GifCodec(new ImageDecodeLimits { MaxInputBytes = limit });
                string Outcome(int maxRead)
                {
                    try
                    {
                        return codec.Identify(new CountingStream(data, seekable: true, asyncOnly: false) { ClaimedLength = claimed, MaxRead = maxRead }).ToString();
                    }
                    catch (ImageCodecException ex)
                    {
                        return $"{ex.IsLimitExceeded} {ex.Message}";
                    }
                }

                string expected = Outcome(SmallRead);
                Assert.Equal(expected, Outcome(int.MaxValue));
                outcomes.Add(expected);
            }
        }

        Assert.True(outcomes.Count > 3); // successes, truncations and exceeded limits
    }

    [Fact]
    public async Task Cancellation_Stops_Skipping()
    {
        using var cancellation = new CancellationTokenSource();
        var input = new CountingStream(Webp(3_000_000), seekable: false, asyncOnly: true) { CancelAfter = 500_000, Cancellation = cancellation };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await new WebpCodec().IdentifyAsync(input, cancellation.Token));

        Assert.InRange(input.BytesRead, 500_000, 500_000 + LargeRead);
    }

    [Fact]
    public void Large_Buffers_Are_Pooled_And_Returned_Also_On_Failure()
    {
        byte[] gif = Gif(frames: 2, bytesPerFrame: 200_000);
        byte[] webp = Webp(400_000);
        (string Name, Action Identify)[] cases =
        [
            ("gif", () => new GifCodec().Identify(new CountingStream(gif, seekable: true, asyncOnly: false))),
            ("truncated gif", () => Assert.Throws<ImageCodecException>(() => new GifCodec().Identify(new CountingStream(gif[..^1000], seekable: true, asyncOnly: false)))),
            ("webp", () => new WebpCodec().Identify(new CountingStream(webp, seekable: false, asyncOnly: false))),
            ("failing webp", () => Assert.Throws<IOException>(() => new WebpCodec().Identify(new CountingStream(webp, seekable: false, asyncOnly: false) { FailAt = 300_000 }))),
        ];
        foreach ((string name, Action identify) in cases)
        {
            identify();
            long baseline = name.StartsWith("truncated", StringComparison.Ordinal) ? gif.Length : 0; // the copy the case itself makes
            long before = GC.GetAllocatedBytesForCurrentThread();
            identify();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before - baseline;
            Assert.True(allocated < LargeRead / 2, $"{name}: {allocated} bytes");
        }
    }

    [Fact]
    public void IdentifyAsync_Checks_Its_Arguments_When_Called()
    {
        IFormatCodec[] codecs = [new BmpCodec(), new GifCodec(), new JpegCodec(), new PngCodec(), new WebpCodec()];
        foreach (IFormatCodec codec in codecs)
        {
            using var input = new MemoryStream();
            Assert.Throws<ArgumentNullException>(() => { _ = codec.IdentifyAsync(null!); });
            Assert.Throws<OperationCanceledException>(() => { _ = codec.IdentifyAsync(input, new CancellationToken(canceled: true)); });
        }
    }

    private static Task<DocumentInfo> IdentifyAsync(IFormatCodec codec, CountingStream input, bool asynchronous) =>
        asynchronous ? codec.IdentifyAsync(input).AsTask() : Task.Run(() => codec.Identify(input));

    /// <summary>A GIF whose image data is garbage, which only decoding would notice.</summary>
    private static byte[] Gif(int frames, int bytesPerFrame)
    {
        byte[] garbage = SubBlocks([.. Enumerable.Repeat((byte)0xFF, bytesPerFrame)]);
        var writer = new GifTestWriter(100, 100, Palette4);
        for (int i = 0; i < frames; i++)
        {
            writer.Control(i, 1).ImageData(0, 0, 100, 100, garbage, i % 2 == 0 ? Palette4 : null);
        }

        return writer.ToArray();
    }

    /// <summary>A 20x10 lossless WebP with a bitstream of <paramref name="size"/> bytes, of which only the header is valid.</summary>
    private static byte[] Webp(int size)
    {
        byte[] webp = new byte[20 + size + (size & 1)];
        "RIFF"u8.CopyTo(webp);
        BinaryPrimitives.WriteInt32LittleEndian(webp.AsSpan(4), webp.Length - 8);
        "WEBPVP8L"u8.CopyTo(webp.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(webp.AsSpan(16), size);
        webp[20] = 0x2F;
        BinaryPrimitives.WriteInt32LittleEndian(webp.AsSpan(21), (20 - 1) | ((10 - 1) << 14));
        return webp;
    }

    /// <summary>A stream that counts its reads, and can return few bytes at a time, fail, cancel or state a wrong length.</summary>
    private sealed class CountingStream(byte[] data, bool seekable, bool asyncOnly) : Stream
    {
        private int _position;

        public int Reads { get; private set; }

        public int BytesRead { get; private set; }

        public int LargestRequest { get; private set; }

        /// <summary>Where the read that asked for the most would have ended, had it not been cut short.</summary>
        public long FurthestRequest { get; private set; }

        public int MaxRead { get; init; } = int.MaxValue;

        /// <summary>Reads that start here or later throw.</summary>
        public int FailAt { get; init; } = int.MaxValue;

        public int? ClaimedLength { get; init; }

        public int CancelAfter { get; init; } = int.MaxValue;

        public CancellationTokenSource? Cancellation { get; init; }

        public override bool CanRead => true;

        public override bool CanSeek => seekable;

        public override bool CanWrite => false;

        public override long Length => seekable ? ClaimedLength ?? data.Length : throw new NotSupportedException();

        public override long Position
        {
            get => seekable ? _position : throw new NotSupportedException();
            set => _position = seekable ? checked((int)value) : throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            asyncOnly ? throw new NotSupportedException("Synchronous reads are disallowed.") : Take(buffer.AsSpan(offset, count));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            return Take(buffer.Span);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void Flush()
        {
            // Nothing to flush.
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private int Take(Span<byte> buffer)
        {
            if (_position >= FailAt)
            {
                throw new IOException("The connection was lost.");
            }

            Reads++;
            LargestRequest = Math.Max(LargestRequest, buffer.Length);
            FurthestRequest = Math.Max(FurthestRequest, (long)_position + buffer.Length);
            int count = Math.Min(Math.Min(buffer.Length, MaxRead), Math.Max(Math.Min(data.Length, FailAt) - _position, 0));
            data.AsSpan(_position, count).CopyTo(buffer);
            _position += count;
            BytesRead += count;
            if (BytesRead >= CancelAfter)
            {
                Cancellation?.Cancel();
            }

            return count;
        }
    }
}
