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
    public void A_Block_Whose_Read_Fails_Part_Way_Is_Not_Served_Afterwards()
    {
        // 256-byte rows, 160 rows (40 KiB) per strip: strip 0 lies in the first 64 KiB block, strip 1 runs past its end
        // and needs another one, whose read fails after overwriting half of the buffer.
        const int width = 256, height = 1024, rowsPerStrip = 160;
        byte[] pixels = new byte[width * height];
        new Random(7).NextBytes(pixels);
        TiffTestPage page = StripedGrayPage(width, height, rowsPerStrip, pixels);
        byte[] tiff = TiffTestWriter.Write(false, page);
        long strip1 = StripOffset(1, rowsPerStrip * width);

        using var input = new FaultyStream(tiff);
        using Document document = new TiffCodec().Decode(input);
        DocumentPage single = Assert.Single(document.Pages);

        input.FailAt = strip1 + (30 * 1024);
        Assert.Throws<IOException>(() => single.RenderToRaster());
        Assert.True(input.Failed);

        // The retry must not be given the half-overwritten bytes.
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
    public void Decoding_And_Rendering_Many_Small_Pages_Reads_The_File_Once()
    {
        // 200 pages of 40 strips: the tables of each page, its directory and its strips are each asked for in turn.
        const int width = 50, height = 40;
        byte[] pixels = new byte[width * height];
        new Random(13).NextBytes(pixels);
        byte[] tiff = TiffTestWriter.Write(false, [.. Enumerable.Range(0, 200).Select(_ => StripedGrayPage(width, height, 1, pixels))]);

        using var input = new CountingStream(tiff);
        using Document document = new TiffCodec().Decode(input);
        Assert.Equal(200, document.Pages.Count);
        Assert.All(document.Pages, page => Assert.Equal(pixels, page.RenderToRaster().ReadOnlyData.ToArray()));

        Assert.True(input.Reads <= 2 * ((tiff.Length / WindowSize) + 1), $"{input.Reads} reads for {tiff.Length} bytes");
        Assert.True(input.BytesRead <= tiff.Length, $"{input.BytesRead} bytes read of {tiff.Length}");
    }

    [Fact]
    public void Threads_That_Share_A_Document_Get_The_Same_Pixels()
    {
        const int width = 300, height = 200;
        byte[] pixels = new byte[width * height];
        new Random(17).NextBytes(pixels);
        byte[] tiff = TiffTestWriter.Write(false, [.. Enumerable.Range(0, 100).Select(_ => StripedGrayPage(width, height, 7, pixels))]);

        using var input = new MemoryStream(tiff, writable: false);
        using Document document = new TiffCodec().Decode(input);
        Parallel.For(0, 400, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
            Assert.Equal(pixels, document.Pages[i % 100].RenderToRaster().ReadOnlyData.ToArray()));
    }

    [Fact]
    public void A_Stream_That_Ends_Early_Is_Reported_With_The_Position_Up_To_Which_It_Was_Needed()
    {
        const int width = 1000, height = 600;
        byte[] pixels = new byte[width * height];
        new Random(19).NextBytes(pixels);
        byte[] tiff = TiffTestWriter.Write(false, StripedGrayPage(width, height, 10, pixels));

        using var input = new ShrinkingStream(tiff);
        using Document document = new TiffCodec().Decode(input);
        DocumentPage page = Assert.Single(document.Pages);
        input.EndsAt = 130_000;

        // Strip 6 looked ahead to 125,544, which is enough for the strips up to 11. Strip 12 looks ahead from its start.
        var error = Assert.Throws<ImageCodecException>(() => page.RenderToRaster());
        Assert.Equal($"TIFF: the input ended before offset {StripOffset(12, 10 * width) + WindowSize}", error.Message);
        Assert.IsType<EndOfStreamException>(error.InnerException);

        input.EndsAt = tiff.Length;
        Assert.Equal(pixels, page.RenderToRaster().ReadOnlyData.ToArray());
    }

    [Fact]
    public void A_Strip_Table_Up_To_Which_The_Stream_Can_Be_Read_Is_Enough()
    {
        // One strip per row: the offsets of the 2,000 strips come first, then their byte counts, then the directory.
        const int width = 100, height = 2000;
        byte[] pixels = new byte[width * height];
        new Random(23).NextBytes(pixels);
        byte[] tiff = TiffTestWriter.Write(false, StripedGrayPage(width, height, 1, pixels));
        long tables = 8 + pixels.Length;

        using var source = TiffByteSource.Open(new ShrinkingStream(tiff) { EndsAt = tables + 4096 }, ImageDecodeLimits.Default);
        byte[] table = new byte[4096];
        source.ReadTable(tables, table);
        Assert.Equal(tiff.AsSpan((int)tables, 4096).ToArray(), table);
        Assert.Contains($"before offset {tables + 8192}", Assert.Throws<ImageCodecException>(() => source.ReadTable(tables + 4096, table)).Message);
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
        Document document = new TiffCodec().Decode(input);
        return (document, new WeakReference(input));
    }

    private static TiffTestPage GrayPage(int width, int height, byte[] strip, ushort compression) =>
        TiffTestWriter.GrayPage(width, height, strip, compression);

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

    private static byte[] PackBitsLiteral(byte[] data, int rowBytes) =>
        TiffTestWriter.PackBitsLiteral(data, rowBytes);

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

    /// <summary>Ends at <see cref="EndsAt"/>, which can be before its length.</summary>
    private sealed class ShrinkingStream(byte[] data) : ArrayStream(data)
    {
        public long EndsAt { get; set; } = data.Length;

        public override int Read(Span<byte> buffer) => base.Read(buffer[..(int)Math.Clamp(EndsAt - Position, 0, buffer.Length)]);
    }

    /// <summary>When armed, a read that takes in <see cref="FailAt"/> scribbles over half its buffer and throws.</summary>
    private sealed class FaultyStream(byte[] data) : ArrayStream(data)
    {
        public long FailAt { get; set; } = -1;
        public bool Failed { get; private set; }

        public override int Read(Span<byte> buffer)
        {
            if (FailAt >= Position && FailAt < Position + buffer.Length)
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
