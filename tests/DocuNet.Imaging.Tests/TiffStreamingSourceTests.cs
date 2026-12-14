using System.Runtime.CompilerServices;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Tiff;
using Xunit;
using static DocuNet.Imaging.Tests.TestImages;

namespace DocuNet.Imaging.Tests;

/// <summary>
/// The lazily decoded TIFF reader's byte source: spilling of non-seekable inputs, its read window, how many reads a
/// many-strip page costs, eager strip validation, and disposal.
/// </summary>
public sealed class TiffStreamingSourceTests
{
    private const ushort Short = 3;
    private const ushort Long = 4;
    private const int WindowSize = 64 * 1024;

    [Fact]
    public void Non_Seekable_Input_Decodes_With_An_Unbounded_Input_Limit()
    {
        // maxBytes - total + 1 used to overflow for long.MaxValue, asking the stream for 0 bytes (an "empty" input).
        byte[] pixels = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12];
        byte[] tiff = TiffTestWriter.Write(false, GrayPage(4, 3, pixels, 1));
        var codec = new TiffCodec(new ImageDecodeLimits { MaxInputBytes = long.MaxValue });

        using var input = new NonSeekableStream(tiff);
        using Document document = codec.Decode(input);
        Assert.Equal(pixels, Assert.Single(document.Pages).RenderToRaster().ReadOnlyData.ToArray());
    }

    [Fact]
    public void A_Window_Refill_That_Fails_Part_Way_Is_Not_Served_Afterwards()
    {
        // 256-byte rows, 160 rows (40 KiB) per strip: strip 0 is read through a fresh 64 KiB window, strip 1 runs past
        // its end and forces a refill, which fails after overwriting half of the window.
        const int width = 256, height = 512, rowsPerStrip = 160;
        byte[] pixels = new byte[width * height];
        new Random(7).NextBytes(pixels);
        TiffTestPage page = StripedGrayPage(width, height, rowsPerStrip, pixels);
        byte[] tiff = TiffTestWriter.Write(false, page);
        long strip1 = StripOffset(1, rowsPerStrip * width);

        using var input = new FaultyStream(tiff);
        using Document document = new TiffCodec().Decode(input);
        DocumentPage single = Assert.Single(document.Pages);

        input.FailAt = strip1;
        Assert.Throws<IOException>(() => single.RenderToRaster());
        Assert.True(input.Failed);

        // The retry must not reuse the half-overwritten window for strip 0.
        input.FailAt = -1;
        Assert.Equal(pixels, single.RenderToRaster().ReadOnlyData.ToArray());
    }

    [Theory]
    [InlineData(16, 20_000, 1)] // 20,000 tiny strips: the two strip tables are more than a window apart
    [InlineData(32 * 1024, 300, 1)] // 300 half-window strips: strip data and the tables compete for the window
    public void Many_Strip_Pages_Read_The_Strip_Tables_In_Batches(int width, int height, int rowsPerStrip)
    {
        byte[] pixels = new byte[width * height];
        new Random(11).NextBytes(pixels);
        byte[] tiff = TiffTestWriter.Write(false, StripedGrayPage(width, height, rowsPerStrip, pixels));
        int strips = (height + rowsPerStrip - 1) / rowsPerStrip;

        using var input = new CountingStream(tiff);
        using Document document = new TiffCodec().Decode(input);
        long decodeReads = input.Reads;
        Assert.Equal(pixels, Assert.Single(document.Pages).RenderToRaster().ReadOnlyData.ToArray());

        // Both phases walk both tables in batches of 1024 values (one read each); the strip data streams through the
        // window, so a window-sized refill covers several strips (or one large strip is read directly).
        long tableBatches = 2 * (((strips - 1) / 1024) + 1);
        long dataRefills = (tiff.Length / (WindowSize / 2)) + 1;
        long maxReads = (2 * tableBatches) + dataRefills + 32;
        Assert.True(input.Reads <= maxReads, $"{input.Reads} reads ({decodeReads} while decoding), expected at most {maxReads} for {strips} strips");
        Assert.True(input.Seeks <= maxReads, $"{input.Seeks} seeks, expected at most {maxReads}");
        Assert.True(
            input.BytesRead <= (2L * tiff.Length) + (4 * WindowSize),
            $"{input.BytesRead} bytes read for a {tiff.Length} byte file");
    }

    [Fact]
    public void A_Short_Uncompressed_Strip_Is_Rejected_By_Decode()
    {
        // 4x2 gray needs 8 bytes; only 5 are declared. Decode must fail before any page is handed out.
        byte[] tiff = TiffTestWriter.Write(false, GrayPage(4, 2, [1, 2, 3, 4, 5], 1));
        var ex = Assert.Throws<ImageCodecException>(() => Decode(new TiffCodec(), tiff));
        Assert.Contains("strip 0 is truncated", ex.Message);

        // The same through a non-seekable input.
        using var input = new NonSeekableStream(tiff);
        Assert.Contains("truncated", Assert.Throws<ImageCodecException>(() => new TiffCodec().Decode(input)).Message);
    }

    [Fact]
    public void A_PackBits_Strip_Slightly_Larger_Than_The_Pixel_Buffer_Limit_Decodes()
    {
        // 128x128 gray is exactly the 16 KiB pixel buffer limit; literal-only PackBits takes 129 bytes per row.
        const int size = 128;
        byte[] pixels = new byte[size * size];
        new Random(3).NextBytes(pixels);
        byte[] packed = PackBitsLiteral(pixels, size);
        var limits = new ImageDecodeLimits { MaxPixelBufferBytes = size * size };
        Assert.True(packed.Length > limits.MaxPixelBufferBytes);

        byte[] tiff = TiffTestWriter.Write(false, GrayPage(size, size, packed, 32773));
        using Document document = Decode(new TiffCodec(limits), tiff);
        Assert.Equal(pixels, Assert.Single(document.Pages).RenderToRaster().ReadOnlyData.ToArray());
    }

    [Fact]
    public void A_Compressed_Strip_Far_Over_The_Limit_Is_Rejected_By_Decode()
    {
        const int size = 128;
        var limits = new ImageDecodeLimits { MaxPixelBufferBytes = size * size };
        byte[] tiff = TiffTestWriter.Write(false, GrayPage(size, size, new byte[size * size * 3], 32773));

        var ex = Assert.Throws<ImageCodecException>(() => Decode(new TiffCodec(limits), tiff));
        Assert.True(ex.IsLimitExceeded);
        Assert.Contains("compressed strip", ex.Message);
    }

    [Trait("Category", "Timing")] // GC- or scheduling-sensitive; filter with --filter "Category!=Timing" on noisy machines
    [Fact]
    public async Task Concurrent_Dispose_Calls_All_Wait_For_The_Page_Being_Rendered()
    {
        byte[] pixels = new byte[64 * 64];
        new Random(5).NextBytes(pixels);
        byte[] tiff = TiffTestWriter.Write(false, GrayPage(64, 64, pixels, 1));

        using var input = new BlockingStream(tiff);
        // Decoded synchronously: Decode reads any seekable stream in place (DecodeAsync would copy this custom stream).
#pragma warning disable S6966 // deliberately synchronous, see above
        Document document = new TiffCodec().Decode(input);
#pragma warning restore S6966
        DocumentPage page = Assert.Single(document.Pages);

        input.Block = true;
        Task render = Task.Run(() => page.RenderToRaster());
        Assert.True(await Task.Run(() => input.Blocked.Wait(TimeSpan.FromSeconds(10))), "the render never reached the stream");

        // The first Dispose waits for the render (it holds the decoder's lock); a second, concurrent Dispose must not
        // return before the first has released the resource.
        Task first = Task.Run(document.Dispose);
        await Task.Delay(100);
        Task second = Task.Run(document.Dispose);
        Task timeout = Task.Delay(300);
        Assert.Same(timeout, await Task.WhenAny(second, timeout));
        Assert.False(first.IsCompleted);

        input.Release.Set();
        await Task.WhenAll(render, first, second).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Throws<ObjectDisposedException>(() => page.RenderToRaster());
    }

    [Trait("Category", "Timing")] // GC- or scheduling-sensitive; filter with --filter "Category!=Timing" on noisy machines
    [Fact]
    public void A_Disposed_Document_Does_Not_Retain_The_Callers_Stream()
    {
        (Document document, WeakReference stream) = DecodeWithUnreferencedStream();
        document.Dispose();

#pragma warning disable S1215 // the test is about reachability: it must force a collection
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
#pragma warning restore S1215

        Assert.False(stream.IsAlive, "the disposed document still references the caller's input stream");
        GC.KeepAlive(document);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (Document Document, WeakReference Stream) DecodeWithUnreferencedStream()
    {
        byte[] tiff = TiffTestWriter.Write(false, GrayPage(4, 1, [1, 2, 3, 4], 1));
        var input = new MemoryStream(tiff, writable: false);
#pragma warning disable S6966 // deliberately synchronous, see above
        Document document = new TiffCodec().Decode(input);
#pragma warning restore S6966
        return (document, new WeakReference(input));
    }

    private static TiffTestPage GrayPage(int width, int height, byte[] strip, ushort compression) =>
        new TiffTestPage { Strips = [strip] }
            .Field(256, Long, (uint)width)
            .Field(257, Long, (uint)height)
            .Field(258, Short, 8)
            .Field(259, Short, compression)
            .Field(262, Short, 1);

    private static TiffTestPage StripedGrayPage(int width, int height, int rowsPerStrip, byte[] pixels)
    {
        var strips = new List<byte[]>();
        for (int row = 0; row < height; row += rowsPerStrip)
        {
            int rows = Math.Min(rowsPerStrip, height - row);
            strips.Add(pixels.AsSpan(row * width, rows * width).ToArray());
        }

        return new TiffTestPage { Strips = strips }
            .Field(256, Long, (uint)width)
            .Field(257, Long, (uint)height)
            .Field(258, Short, 8)
            .Field(259, Short, 1)
            .Field(262, Short, 1)
            .Field(278, Long, (uint)rowsPerStrip);
    }

    /// <summary>
    /// The offset of strip <paramref name="index"/> of equal, even-sized strips: <see cref="TiffTestWriter"/> writes
    /// them back to back right after the 8-byte header.
    /// </summary>
    private static long StripOffset(int index, int stripBytes) => 8L + ((long)stripBytes * index);

    private static byte[] PackBitsLiteral(byte[] data, int rowBytes)
    {
        var output = new List<byte>();
        for (int row = 0; row < data.Length; row += rowBytes)
        {
            for (int i = row; i < row + rowBytes; i += 128)
            {
                int n = Math.Min(128, row + rowBytes - i);
                output.Add((byte)(n - 1));
                output.AddRange(data.AsSpan(i, n).ToArray());
            }
        }

        return [.. output];
    }

    /// <summary>A read-only, non-seekable view of a byte array.</summary>
    private sealed class NonSeekableStream(byte[] data) : Stream
    {
        private readonly MemoryStream _inner = new(data, writable: false);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A seekable read-only stream over a byte array; subclasses observe or disturb reads.</summary>
    private class ArrayStream(byte[] data) : Stream
    {
        protected byte[] Data { get; } = data;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => Data.Length;
        public override long Position { get; set; }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int n = (int)Math.Clamp(Data.Length - Position, 0, buffer.Length);
            Data.AsSpan((int)Position, n).CopyTo(buffer);
            Position += n;
            return n;
        }

        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => Position + offset,
            _ => Data.Length + offset,
        };

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Counts reads, bytes read and position changes.</summary>
    private sealed class CountingStream(byte[] data) : ArrayStream(data)
    {
        private long _position;

        public long Reads { get; private set; }
        public long BytesRead { get; private set; }
        public long Seeks { get; private set; }

        public override long Position
        {
            get => _position;
            set
            {
                if (value != _position)
                {
                    Seeks++;
                }

                _position = value;
            }
        }

        public override int Read(Span<byte> buffer)
        {
            Reads++;
            int n = (int)Math.Clamp(Data.Length - _position, 0, buffer.Length);
            Data.AsSpan((int)_position, n).CopyTo(buffer);
            _position += n;
            BytesRead += n;
            return n;
        }
    }

    /// <summary>When armed, a read starting at <see cref="FailAt"/> scribbles over half its buffer and throws.</summary>
    private sealed class FaultyStream(byte[] data) : ArrayStream(data)
    {
        public long FailAt { get; set; } = -1;
        public bool Failed { get; private set; }

        public override int Read(Span<byte> buffer)
        {
            if (FailAt >= 0 && Position == FailAt)
            {
                Failed = true;
                buffer[..(buffer.Length / 2)].Fill(0xEE);
                throw new IOException("simulated transient read failure");
            }

            return base.Read(buffer);
        }
    }

    /// <summary>
    /// When <see cref="Block"/> is set, the next <see cref="CanRead"/> check (made by a render while it holds the
    /// decoder's lock, before any read) signals <see cref="Blocked"/> and waits for <see cref="Release"/>.
    /// </summary>
    private sealed class BlockingStream(byte[] data) : ArrayStream(data)
    {
        public volatile bool Block;
        public ManualResetEventSlim Blocked { get; } = new();
        public ManualResetEventSlim Release { get; } = new();

        public override bool CanRead
        {
            get
            {
                if (Block)
                {
                    Block = false;
                    Blocked.Set();
                    Release.Wait(TimeSpan.FromSeconds(30));
                }

                return true;
            }
        }
    }
}
