using DocuNet.Imaging.Internal;
using DocuNet.Imaging.Tiff;
using Xunit;

namespace DocuNet.Imaging.Tests;

/// <summary>
/// <see cref="ImageDecodeLimits.MaxInputBytes"/> at its edges (negative, zero, exactly the input size, one byte short and
/// <see cref="long.MaxValue"/>) for the buffered readers and the TIFF byte source, synchronous and asynchronous, with
/// seekable and non-seekable inputs.
/// </summary>
public sealed class InputLimitTests
{
    private static readonly byte[] Data = [.. Enumerable.Range(0, 100_000).Select(i => (byte)(i * 31))];

    [Fact]
    public void Negative_Limit_Is_Rejected_Up_Front()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ImageDecodeLimits { MaxInputBytes = -1 });
        Assert.Throws<ArgumentOutOfRangeException>(() => ImageDecodeLimits.Default with { MaxInputBytes = long.MinValue });
    }

    public static TheoryData<bool, bool> Modes => new()
    {
        { false, false },
        { false, true },
        { true, false },
        { true, true },
    };

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Zero_Limit_Accepts_Only_Empty_Inputs(bool seekable, bool asynchronous)
    {
        var limits = new ImageDecodeLimits { MaxInputBytes = 0 };

        Assert.Empty(await ReadAll([], limits, seekable, asynchronous));
        using (TiffByteSource empty = await OpenTiff([], limits, seekable, asynchronous))
        {
            Assert.Equal(0, empty.Length);
        }

        AssertLimitExceeded(await Assert.ThrowsAsync<ImageCodecException>(() => ReadAll([1], limits, seekable, asynchronous)));
        AssertLimitExceeded(await Assert.ThrowsAsync<ImageCodecException>(async () => (await OpenTiff([1], limits, seekable, asynchronous)).Dispose()));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Input_Exactly_At_The_Limit_Is_Accepted_And_One_Byte_Over_Is_Rejected(bool seekable, bool asynchronous)
    {
        var exact = new ImageDecodeLimits { MaxInputBytes = Data.Length };
        Assert.Equal(Data, await ReadAll(Data, exact, seekable, asynchronous));
        using (TiffByteSource source = await OpenTiff(Data, exact, seekable, asynchronous))
        {
            Assert.Equal(Data.Length, source.Length);
            byte[] tail = new byte[10];
            source.Read(Data.Length - tail.Length, tail);
            Assert.Equal(Data[^10..], tail);
        }

        var tooSmall = new ImageDecodeLimits { MaxInputBytes = Data.Length - 1 };
        AssertLimitExceeded(await Assert.ThrowsAsync<ImageCodecException>(() => ReadAll(Data, tooSmall, seekable, asynchronous)));
        AssertLimitExceeded(await Assert.ThrowsAsync<ImageCodecException>(async () => (await OpenTiff(Data, tooSmall, seekable, asynchronous)).Dispose()));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Long_MaxValue_Limit_Does_Not_Overflow(bool seekable, bool asynchronous)
    {
        var unlimited = new ImageDecodeLimits { MaxInputBytes = long.MaxValue };

        Assert.Equal(Data, await ReadAll(Data, unlimited, seekable, asynchronous));
        using TiffByteSource source = await OpenTiff(Data, unlimited, seekable, asynchronous);
        Assert.Equal(Data.Length, source.Length);
    }

    [Fact]
    public void Buffered_Input_Budget_Is_Capped_At_Array_MaxLength()
    {
        Assert.Equal(Array.MaxLength, ImageIO.BufferedInputBudget(new ImageDecodeLimits { MaxInputBytes = long.MaxValue }));
        Assert.Equal(0, ImageIO.BufferedInputBudget(new ImageDecodeLimits { MaxInputBytes = 0 }));
        Assert.Equal(1234, ImageIO.BufferedInputBudget(new ImageDecodeLimits { MaxInputBytes = 1234 }));
    }

    [Fact]
    public async Task Buffered_Read_Of_A_Seekable_Input_Longer_Than_Array_MaxLength_Is_Rejected_Without_Reading()
    {
        var unlimited = new ImageDecodeLimits { MaxInputBytes = long.MaxValue };
        using var huge = new HugeSeekableStream(Array.MaxLength + 1L);

        AssertLimitExceeded(Assert.Throws<ImageCodecException>(() => ImageIO.ReadAll(huge, unlimited, "TEST")));
        AssertLimitExceeded(await Assert.ThrowsAsync<ImageCodecException>(() => ImageIO.ReadAllAsync(huge, unlimited, "TEST", default).AsTask()));
        Assert.Equal(0, huge.Reads);
    }

    private static void AssertLimitExceeded(ImageCodecException exception) =>
        Assert.True(exception.IsLimitExceeded, exception.Message);

    private static Stream Input(byte[] data, bool seekable) =>
        seekable ? new MemoryStream(data, writable: false) : new NonSeekableStream(data);

    private static async Task<byte[]> ReadAll(byte[] data, ImageDecodeLimits limits, bool seekable, bool asynchronous)
    {
        using Stream input = Input(data, seekable);
        return asynchronous
            ? await ImageIO.ReadAllAsync(input, limits, "TEST", CancellationToken.None)
            : ImageIO.ReadAll(input, limits, "TEST");
    }

    /// <summary>Opens a TIFF byte source; a non-seekable input is copied, so the source outlives the stream.</summary>
    private static async Task<TiffByteSource> OpenTiff(byte[] data, ImageDecodeLimits limits, bool seekable, bool asynchronous)
    {
        // A seekable MemoryStream is read in place, so it must stay open: it holds no unmanaged resources.
        Stream input = Input(data, seekable);
        return asynchronous
            ? await TiffByteSource.OpenAsync(input, limits, CancellationToken.None)
            : TiffByteSource.Open(input, limits);
    }

    /// <summary>A non-seekable stream serving odd-sized chunks, with synchronous and asynchronous reads.</summary>
    private sealed class NonSeekableStream(byte[] data) : Stream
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

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, Math.Min(count, 7001));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(_inner.Read(buffer.Span[..Math.Min(buffer.Length, 7001)]));

        public override void Flush()
        {
            // Read-only.
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A seekable stream that reports <paramref name="length"/> bytes and counts reads (serving zeros).</summary>
    private sealed class HugeSeekableStream(long length) : Stream
    {
        public int Reads { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => false;

        public override long Length => length;

        public override long Position { get; set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Reads++;
            int read = (int)Math.Min(count, Length - Position);
            Array.Clear(buffer, offset, read);
            Position += read;
            return read;
        }

        public override void Flush()
        {
            // Read-only.
        }

        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => Position + offset,
            _ => Length + offset,
        };

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
