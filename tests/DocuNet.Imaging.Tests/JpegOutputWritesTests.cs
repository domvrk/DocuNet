using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Jpeg;
using Xunit;
using static DocuNet.Imaging.Tests.TestImages;

namespace DocuNet.Imaging.Tests;

/// <summary>How the JPEG encoder uses the caller's stream: few writes, no other calls, and nothing after a failure.</summary>
public sealed class JpegOutputWritesTests
{
    private const int Block = JpegEncoder.OutputBufferBytes;

    private static readonly EncodeOptions BestQuality = new() { Quality = 100 };

    /// <summary>A pattern that needs several blocks at quality 100.</summary>
    private static Document LargeDocument(PixelFormat format = PixelFormat.Rgb24) => Document.FromRaster(Pattern(500, 400, format));

    public static TheoryData<PixelFormat, JpegChromaSubsampling, bool, int> Modes()
    {
        var data = new TheoryData<PixelFormat, JpegChromaSubsampling, bool, int>();
        foreach (bool progressive in new[] { false, true })
        {
            foreach (int restartInterval in new[] { 0, 1, 7 })
            {
                data.Add(PixelFormat.Gray8, JpegChromaSubsampling.Yuv420, progressive, restartInterval);
                foreach (JpegChromaSubsampling subsampling in Enum.GetValues<JpegChromaSubsampling>())
                {
                    data.Add(PixelFormat.Rgb24, subsampling, progressive, restartInterval);
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void The_Output_Gets_Full_Blocks_And_A_Shorter_Last_One(PixelFormat format, JpegChromaSubsampling subsampling, bool progressive, int restartInterval)
    {
        var codec = new JpegCodec(encoderOptions: new JpegEncoderOptions
        {
            ChromaSubsampling = subsampling,
            Progressive = progressive,
            RestartInterval = restartInterval,
        });
        using Document document = LargeDocument(format);
        using var output = new RecordingStream();

        codec.Encode(document, output, BestQuality);

        byte[] file = output.ToArray();
        Assert.True(file.Length > 2 * Block, $"the test needs several blocks, got {file.Length} bytes");
        Assert.Equal((file.Length + Block - 1) / Block, output.WriteSizes.Count);
        Assert.All(output.WriteSizes.SkipLast(1), size => Assert.Equal(Block, size));
        Assert.InRange(output.WriteSizes[^1], 1, Block);
        Assert.Equal(0, output.Flushes);
        Assert.False(output.Disposed);

        // The asynchronous path encodes into memory, whose blocks are joined there: the same file.
        using var memory = new MemoryStream();
        codec.Encode(document, memory, BestQuality);
        Assert.Equal(memory.ToArray(), file);
        RasterImage decoded = DecodeSingle(codec, file); // strict: a lost or repeated byte is an error
        Assert.Equal((500, 400), (decoded.Width, decoded.Height));
    }

    [Fact]
    public void A_Small_File_Is_One_Write()
    {
        using Document document = Document.FromRaster(Pattern(16, 16, PixelFormat.Rgb24));
        using var output = new RecordingStream();

        new JpegCodec().Encode(document, output);

        Assert.Equal(output.ToArray().Length, Assert.Single(output.WriteSizes));
    }

    [Fact]
    public void Segments_Larger_Than_The_Room_Left_Are_Split_Between_Writes()
    {
        byte[] xmp = [.. Enumerable.Range(0, 65_000).Select(i => (byte)('a' + (i % 23)))];
        using Document document = Document.FromRaster(Pattern(64, 48, PixelFormat.Rgb24).WithXmpProfile(xmp));
        using var output = new RecordingStream();

        new JpegCodec().Encode(document, output, BestQuality);

        Assert.Equal(2, output.WriteSizes.Count);
        Assert.Equal(Block, output.WriteSizes[0]);
        Assert.Equal(xmp, DecodeSingle(new JpegCodec(), output.ToArray()).XmpProfile.ToArray());
    }

    [Fact]
    public void A_Stream_That_Holds_Data_Is_Written_From_Its_Position()
    {
        using Document document = LargeDocument();
        byte[] expected = Encode(new JpegCodec(), document, BestQuality);
        byte[] existing = new byte[expected.Length + 100];
        Array.Fill(existing, (byte)0xAB);
        using var output = new MemoryStream();
        output.Write(existing);
        output.Position = 17;

        new JpegCodec().Encode(document, output, BestQuality);

        Assert.Equal(17 + expected.Length, output.Position);
        Assert.Equal(existing.Length, output.Length);
        byte[] written = output.ToArray();
        Assert.Equal(expected, written[17..(17 + expected.Length)]);
        Assert.All(written[..17], b => Assert.Equal(0xAB, b));
        Assert.All(written[(17 + expected.Length)..], b => Assert.Equal(0xAB, b));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_Failing_Write_Reaches_The_Caller_And_Is_The_Last_Call(bool progressive)
    {
        var codec = new JpegCodec(encoderOptions: new JpegEncoderOptions { Progressive = progressive });
        using Document document = LargeDocument();
        byte[] expected = Encode(codec, document, BestQuality);
        int writes = (expected.Length + Block - 1) / Block;
        Assert.True(writes >= 3);

        for (int failing = 0; failing < writes; failing++) // the first, every middle and the last write
        {
            var failure = new IOException($"write {failing} failed");
            using var output = new RecordingStream { BeforeWrite = index => index == failing ? throw failure : index };

            Assert.Same(failure, Assert.Throws<IOException>(() => codec.Encode(document, output, BestQuality)));

            Assert.Equal(failing + 1, output.Calls);
            Assert.Equal(expected[..(failing * Block)], output.ToArray());
            Assert.Equal(0, output.Flushes);
            Assert.False(output.Disposed);

            // The pooled buffer went back once and in a usable state.
            Assert.Equal(expected, Encode(codec, document, BestQuality));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_Encoder_Failure_Between_Writes_Is_Not_Followed_By_A_Write(bool progressive)
    {
        using var cancellation = new CancellationTokenSource();
        using var output = new RecordingStream
        {
            BeforeWrite = index =>
            {
                cancellation.Cancel();
                return index;
            },
        };
        var options = new JpegEncoderOptions { Progressive = progressive };

        Assert.ThrowsAny<OperationCanceledException>(
            () => JpegEncoder.Encode(Pattern(500, 400, PixelFormat.Rgb24), output, 100, options, cancellation.Token));

        Assert.Equal(1, output.Calls); // what was gathered after it is dropped
    }

    [Fact]
    public void Concurrent_Encodes_Do_Not_Share_A_Buffer()
    {
        using Document document = LargeDocument();
        byte[] expected = Encode(new JpegCodec(), document, BestQuality);

        Parallel.For(0, 32, _ => Assert.Equal(expected, Encode(new JpegCodec(), document, BestQuality)));
    }

    [Fact]
    public void Encoding_A_Small_Image_Does_Not_Allocate_The_Output_Buffer_Each_Time()
    {
        RasterImage image = Pattern(16, 16, PixelFormat.Rgb24);
        long least = long.MaxValue;
        for (int i = 0; i < 10; i++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            JpegEncoder.Encode(image, Stream.Null, 90, JpegEncoderOptions.Default);
            least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        Assert.True(least < Block / 2, $"allocated {least} bytes");
    }

    [Fact]
    public async Task The_Asynchronous_Path_Makes_One_Asynchronous_Write_And_No_Synchronous_Call()
    {
        using Document document = LargeDocument();
        await using var output = new RecordingStream { AsyncOnly = true };

        await new JpegCodec().EncodeAsync(document, output, BestQuality);

        Assert.Equal(Encode(new JpegCodec(), document, BestQuality), output.ToArray());
        Assert.Single(output.WriteSizes);
        Assert.Equal(1, output.Flushes);
    }

    /// <summary>A write-only, forward-only stream that records every call and cannot report a position or length.</summary>
    private sealed class RecordingStream : Stream
    {
        private readonly MemoryStream _data = new();

        /// <summary>Called with the index of each write before its bytes are taken; may throw.</summary>
        public Func<int, int> BeforeWrite { get; init; } = index => index;

        public bool AsyncOnly { get; init; }

        /// <summary>The writes attempted, failed ones included.</summary>
        public int Calls { get; private set; }

        public List<int> WriteSizes { get; } = [];

        public int Flushes { get; private set; }

        public bool Disposed { get; private set; }

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public byte[] ToArray() => _data.ToArray();

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Assert.False(AsyncOnly, "synchronous write");
            Record(buffer);
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void WriteByte(byte value) => Write([value]);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Record(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
            Assert.False(AsyncOnly, "synchronous flush");
            Flushes++;
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            Flushes++;
            return Task.CompletedTask;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }

        private void Record(ReadOnlySpan<byte> data)
        {
            BeforeWrite(Calls++);
            _data.Write(data);
            WriteSizes.Add(data.Length);
        }
    }
}
