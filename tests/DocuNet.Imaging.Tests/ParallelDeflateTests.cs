using System.Buffers.Binary;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Internal;
using DocuNet.Imaging.Png;
using Xunit;
using static DocuNet.Imaging.Tests.TestImages;

namespace DocuNet.Imaging.Tests;

/// <summary>Large PNGs are filtered and compressed in blocks on several cores, into one ordinary zlib stream.</summary>
public sealed class ParallelDeflateTests
{
    private const int MiB = 1024 * 1024;

    private readonly PngCodec _codec = new() { PreserveHighBitDepth = true };

    /// <summary>A smooth picture with a little noise, like a photograph.</summary>
    private static RasterImage Photo(int width, int height, PixelFormat format)
    {
        var random = new Random(7);
        var image = new RasterImage(width, height, format, 300, 150);
        Span<byte> data = image.Data;
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)((i % image.Stride / 40) + (i / image.Stride / 9) + random.Next(6));
        }

        return image;
    }

    /// <summary>Rows of <paramref name="rowBytes"/> bytes that compress to about half.</summary>
    private static byte[] Rows(int rowBytes, int rowCount)
    {
        var random = new Random(5);
        byte[] rows = new byte[rowBytes * rowCount];
        for (int i = 0; i < rows.Length; i++)
        {
            rows[i] = (byte)random.Next(16);
        }

        return rows;
    }

    private static byte[]? TryCompress(byte[] rows, int rowBytes, int maxWorkers = 4) => ParallelDeflate.TryCompress(
        rowBytes,
        rows.Length / rowBytes,
        maxWorkers,
        0,
        () => 0,
        (startRow, endRow, _, result) => rows.AsSpan(startRow * rowBytes, (endRow - startRow) * rowBytes).CopyTo(result),
        CancellationToken.None);

    /// <summary>The type and the whole bytes of every chunk of a PNG.</summary>
    private static List<(string Type, byte[] Bytes)> Chunks(byte[] png)
    {
        var chunks = new List<(string, byte[])>();
        int position = 8;
        while (position < png.Length)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(position)) + 12;
            chunks.Add((System.Text.Encoding.ASCII.GetString(png, position + 4, 4), png[position..(position + length)]));
            position += length;
        }

        return chunks;
    }

    private static byte[] ImageData(byte[] png) =>
        [.. Chunks(png).Where(chunk => chunk.Type == "IDAT").SelectMany(chunk => chunk.Bytes[8..^4])];

    /// <summary>True if the image data of <paramref name="png"/> is what a single deflate stream gives, the form of small images.</summary>
    private static bool IsSingleStream(byte[] png)
    {
        byte[] data = ImageData(png);
        byte[] rows = ImageIO.TryInflateBounded(data, 64 * MiB)!; // rejects a wrong checksum and stray bytes
        Assert.NotNull(rows);
        return ImageIO.ZlibCompress(rows).AsSpan().SequenceEqual(data);
    }

    [Theory]
    [InlineData(1024, 1024)] // exactly two blocks
    [InlineData(1024, 1025)]
    [InlineData(3001, 900)]
    [InlineData(1, 2 * MiB)]
    [InlineData(700_000, 5)] // each row is wider than a block
    public void The_Result_Is_One_Zlib_Stream_Of_All_Rows(int rowBytes, int rowCount)
    {
        byte[] rows = Rows(rowBytes, rowCount);

        byte[] compressed = TryCompress(rows, rowBytes)!;

        byte[] single = ImageIO.ZlibCompress(rows);
        Assert.Equal(rows, ImageIO.TryInflateBounded(compressed, rows.Length)); // rejects a wrong checksum and stray bytes
        Assert.Equal(single[..2], compressed[..2]);
        Assert.InRange(compressed.Length, 1, single.Length * 1.01);
    }

    [Fact]
    public void The_Bytes_Do_Not_Depend_On_The_Number_Of_Workers()
    {
        byte[] rows = Rows(3001, 1500);
        byte[]? expected = TryCompress(rows, 3001, maxWorkers: 1);
        Assert.NotNull(expected);

        foreach (int workers in new[] { 0, 2, 3, 7, 64 })
        {
            Assert.Equal(expected, TryCompress(rows, 3001, workers));
        }
    }

    [Fact]
    public void Images_That_Gain_Nothing_Are_Not_Split()
    {
        Assert.NotNull(TryCompress(Rows(1024, 1024), 1024));
        Assert.Null(TryCompress(Rows(1024, 1023), 1024));
        Assert.Null(TryCompress(Rows(3 * MiB, 1), 3 * MiB));

        // A nearly blank image has larger blocks.
        Assert.NotNull(TryCompress(new byte[4 * MiB], 1024));
        Assert.Null(TryCompress(new byte[(4 * MiB) - 1024], 1024));
    }

    [Fact]
    public void A_Blank_Image_Grows_Little()
    {
        byte[] rows = new byte[36 * MiB];

        byte[] compressed = TryCompress(rows, 12 * 1024)!;

        Assert.InRange(compressed.Length, 1, ImageIO.ZlibCompress(rows).Length * 1.03);
    }

    [Theory]
    [InlineData(PixelFormat.Rgb24)]
    [InlineData(PixelFormat.Bgr24)]
    [InlineData(PixelFormat.Rgb48)]
    [InlineData(PixelFormat.Gray8)]
    [InlineData(PixelFormat.Gray16)]
    [InlineData(PixelFormat.GrayAlpha16)]
    [InlineData(PixelFormat.Rgba32)]
    [InlineData(PixelFormat.Bgra32)]
    [InlineData(PixelFormat.Rgba64)]
    [InlineData(PixelFormat.Mono1)]
    public void Large_Images_Of_Every_Format_Read_Back_Exactly(PixelFormat format)
    {
        RasterImage image = Photo(format == PixelFormat.Mono1 ? 9000 : 1100, 1300, format);

        byte[] png = Encode(_codec, image);

        RasterImage actual = DecodeSingle(_codec, png);
        Assert.False(IsSingleStream(png));
        Assert.Equal(image.ConvertTo(actual.Format).ReadOnlyData.ToArray(), actual.ReadOnlyData.ToArray());
    }

    [Theory]
    [InlineData(1, 1_200_000)]
    [InlineData(1_200_000, 1)]
    [InlineData(700_000, 4)]
    public void Very_Narrow_And_Very_Wide_Images_Read_Back_Exactly(int width, int height)
    {
        var codec = new PngCodec(new ImageDecodeLimits { MaxWidth = 2_000_000, MaxHeight = 2_000_000 });
        RasterImage image = Photo(width, height, PixelFormat.Gray8);

        byte[] png = Encode(codec, image);

        Assert.Equal(height == 1, IsSingleStream(png));
        Assert.Equal(image.ReadOnlyData.ToArray(), DecodeSingle(codec, png).ReadOnlyData.ToArray());
    }

    [Fact]
    public void Small_Images_Are_Written_As_One_Stream()
    {
        // 1023 pixels and the filter byte are 1 KiB, so 1024 rows fill two blocks.
        Assert.True(IsSingleStream(Encode(_codec, Photo(16, 16, PixelFormat.Rgba32))));
        Assert.True(IsSingleStream(Encode(_codec, Photo(1023, 1023, PixelFormat.Gray8))));
        Assert.False(IsSingleStream(Encode(_codec, Photo(1023, 1024, PixelFormat.Gray8))));
    }

    [Fact]
    public void Metadata_Chunks_Are_The_Same_As_In_A_Small_Image()
    {
        static RasterImage WithMetadata(RasterImage image) => image
            .WithIccProfile(IccTestProfiles.DisplayP3())
            .WithExifProfile(new ExifProfile().SetString(ExifTag.Artist, "Somebody"))
            .WithXmpProfile("<x:xmpmeta xmlns:x='adobe:ns:meta/'/>"u8);

        List<(string Type, byte[] Bytes)> small = Chunks(Encode(_codec, WithMetadata(Photo(20, 10, PixelFormat.Rgb24))));
        List<(string Type, byte[] Bytes)> large = Chunks(Encode(_codec, WithMetadata(Photo(1200, 1000, PixelFormat.Rgb24))));

        Assert.Equal(["IHDR", "iCCP", "eXIf", "iTXt", "pHYs", "IDAT", "IEND"], large.Select(chunk => chunk.Type).Distinct());
        Assert.True(large.Count(chunk => chunk.Type == "IDAT") > 1);
        Assert.Equal(
            small.Where(chunk => chunk.Type is not ("IHDR" or "IDAT")).Select(chunk => chunk.Bytes),
            large.Where(chunk => chunk.Type is not ("IHDR" or "IDAT")).Select(chunk => chunk.Bytes));
    }

    [Fact]
    public async Task Concurrent_And_Asynchronous_Callers_Get_The_Same_Bytes()
    {
        RasterImage image = Photo(1200, 900, PixelFormat.Rgb24);
        byte[] expected = Encode(_codec, image);

        byte[][] results = await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(async () =>
        {
            if (i % 2 == 0)
            {
                return Encode(_codec, image);
            }

            using var output = new MemoryStream();
            await _codec.EncodeAsync(Document.FromRaster(image), output);
            return output.ToArray();
        })));

        Assert.All(results, result => Assert.Equal(expected, result));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void Cancellation_Stops_The_Remaining_Blocks(int workers)
    {
        const int RowBytes = 1024;
        const int Blocks = 100;
        using var cancellation = new CancellationTokenSource();
        int read = 0;

        var exception = Assert.ThrowsAny<OperationCanceledException>(() => ParallelDeflate.TryCompress(
            RowBytes,
            Blocks * ParallelDeflate.BlockBytes / RowBytes,
            workers,
            0,
            () => 0,
            (startRow, endRow, _, result) =>
            {
                new Random(startRow).NextBytes(result);
                if (endRow - startRow > 1 && Interlocked.Increment(ref read) == 3) // a single row belongs to the blank image test
                {
                    cancellation.Cancel();
                }
            },
            cancellation.Token));

        Assert.Equal(cancellation.Token, exception.CancellationToken);
        Assert.InRange(read, 3, 3 + (2 * workers));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void No_Item_Starts_After_Cancellation_Even_If_The_Items_Ignore_It(int workers)
    {
        using var cancellation = new CancellationTokenSource();
        int startedLate = 0;

        var exception = Assert.ThrowsAny<OperationCanceledException>(() => ParallelDeflate.ForEach(
            10_000,
            workers,
            () => 0,
            (_, _) =>
            {
                if (cancellation.IsCancellationRequested)
                {
                    Interlocked.Increment(ref startedLate);
                }

                cancellation.Cancel();
            },
            cancellation.Token));

        Assert.Equal(cancellation.Token, exception.CancellationToken);
        Assert.InRange(startedLate, 0, workers - 1); // those already past the check when it was cancelled
    }

    [Theory]
    [InlineData("pHYs", PixelFormat.Rgb24)] // the last chunk before the rows are filtered and compressed
    [InlineData("pHYs", PixelFormat.Rgb48)]
    [InlineData("IDAT", PixelFormat.Rgb24)] // the first of several
    public void Cancelling_A_Png_Encode_Writes_No_Further_Chunk(string lastChunk, PixelFormat format)
    {
        RasterImage image = Photo(1200, 1000, format);
        Assert.True(Chunks(Encode(_codec, image)).Count(chunk => chunk.Type == "IDAT") > 1);
        using var cancellation = new CancellationTokenSource();
        using var output = new CancelAfterChunkStream(lastChunk, cancellation);

        var exception = Assert.ThrowsAny<OperationCanceledException>(() => PngEncoder.Encode(image, output, cancellation.Token));

        Assert.Equal(cancellation.Token, exception.CancellationToken);
        List<string> written = [.. Chunks(output.ToArray()).Select(chunk => chunk.Type)];
        Assert.Equal(lastChunk, written[^1]);
        Assert.Single(written, lastChunk);
    }

    [Theory]
    [InlineData(4000, 3000, 22)] // blocks of 131 rows and 5 candidate rows: 3000 / 136
    [InlineData(1024, 3072, 5)] // blocks of 512 rows: 3072 / 517
    [InlineData(1024, 1024, 1)] // two blocks fit into the image, but not with their candidate rows
    [InlineData(1024, 1034, 2)]
    [InlineData(300_000, 12, 2)] // blocks of one row
    [InlineData(300_000, 11, 1)]
    [InlineData(700_000, 4, 1)] // never less than the calling thread
    [InlineData(400_000_000, 20, 3)] // more than 2 GB
    public void The_Buffers_Of_All_Workers_Fit_Into_The_Size_Of_The_Image(int rowBytes, int rowCount, int expected)
    {
        long scratchBytes = 5L * rowBytes;

        int workers = ParallelDeflate.LimitWorkers(64, rowBytes, rowCount, ParallelDeflate.BlockBytes, scratchBytes);

        Assert.Equal(expected, workers);
        Assert.Equal(Math.Min(expected, 2), ParallelDeflate.LimitWorkers(2, rowBytes, rowCount, ParallelDeflate.BlockBytes, scratchBytes));
        Assert.Equal(1, ParallelDeflate.LimitWorkers(0, rowBytes, rowCount, ParallelDeflate.BlockBytes, scratchBytes));
    }

    [Theory]
    [InlineData(false, 7)] // 8 MiB, blocks of 512 KiB
    [InlineData(true, 3)] // blocks of 2 MiB
    public void Compression_Runs_On_No_More_Threads_Than_Their_Buffers_Allow(bool blank, int limit)
    {
        const int RowBytes = 1024;
        const int RowCount = 8 * MiB / RowBytes;
        byte[] rows = blank ? new byte[8 * MiB] : Rows(RowBytes, RowCount);
        int running = 0;
        int mostRunning = 0;
        object gate = new();

        // With scratch of 512 KiB per worker, 8 workers of a normal image and 3 of a blank one fit; one byte more makes it 7.
        Assert.NotNull(ParallelDeflate.TryCompress(
            RowBytes,
            RowCount,
            64,
            ParallelDeflate.BlockBytes + 1,
            () => 0,
            (startRow, endRow, _, result) =>
            {
                lock (gate)
                {
                    mostRunning = Math.Max(mostRunning, ++running);
                }

                Thread.SpinWait(200_000); // long enough for the readers to overlap
                rows.AsSpan(startRow * RowBytes, (endRow - startRow) * RowBytes).CopyTo(result);
                lock (gate)
                {
                    running--;
                }
            },
            CancellationToken.None));

        Assert.InRange(mostRunning, 1, limit);
    }

    [Fact]
    public void Nothing_Is_Written_After_The_Output_Failed()
    {
        RasterImage image = Photo(1200, 1000, PixelFormat.Rgb24);
        byte[] expected = Encode(_codec, image);
        using var output = new FailingStream(limit: expected.Length / 2);

        var exception = Assert.Throws<IOException>(() => _codec.Encode(Document.FromRaster(image), output));

        Assert.Same(output.Failure, exception);
        Assert.Equal(expected[..(int)output.Length], output.ToArray());
        Assert.Equal(0, output.WritesAfterFailure);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void The_Exception_Of_A_Block_Is_Not_Wrapped(int workers)
    {
        var expected = new InvalidDataException("block");

        var actual = Assert.Throws<InvalidDataException>(() => ParallelDeflate.ForEach(50, workers, () => 0, (_, _) => throw expected));

        Assert.Same(expected, actual);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public void Every_Block_Runs_Once_On_No_More_Than_The_Allowed_Threads(int workers)
    {
        int[] runs = new int[40];
        int running = 0;
        int mostRunning = 0;
        object gate = new();

        ParallelDeflate.ForEach(runs.Length, workers, () => new int[1], (i, scratch) =>
        {
            Assert.Equal(1, Interlocked.Increment(ref scratch[0])); // no other thread uses it
            lock (gate)
            {
                mostRunning = Math.Max(mostRunning, ++running);
            }

            Thread.SpinWait(20_000);
            lock (gate)
            {
                running--;
                runs[i]++;
            }

            Interlocked.Decrement(ref scratch[0]);
        });

        Assert.All(runs, count => Assert.Equal(1, count));
        Assert.InRange(mostRunning, 1, Math.Max(1, workers));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    [InlineData(0, 1)]
    [InlineData(5000, 70_000)]
    [InlineData(65_521, 65_521)]
    [InlineData(300_000, 3)]
    public void Checksums_Combine_To_That_Of_The_Joined_Data(int firstLength, int secondLength)
    {
        byte[] data = new byte[firstLength + secondLength];
        new Random(3).NextBytes(data);
        foreach (byte[] bytes in new[] { data, Enumerable.Repeat((byte)255, data.Length).ToArray() })
        {
            uint first = ImageIO.Adler32(bytes.AsSpan(0, firstLength));
            uint second = ImageIO.Adler32(bytes.AsSpan(firstLength));

            Assert.Equal(ImageIO.Adler32(bytes), ParallelDeflate.CombineAdler32(first, second, secondLength));
        }
    }

    /// <summary>Cancels once the first chunk of type <paramref name="type"/> is complete.</summary>
    private sealed class CancelAfterChunkStream(string type, CancellationTokenSource cancellation) : MemoryStream
    {
        private int _writesLeft = -1;

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            base.Write(buffer.ToArray(), 0, buffer.Length);
            if (_writesLeft < 0 && buffer.SequenceEqual(System.Text.Encoding.ASCII.GetBytes(type)))
            {
                _writesLeft = 2; // the data and the CRC
            }
            else if (_writesLeft > 0 && --_writesLeft == 0)
            {
                cancellation.Cancel();
            }
        }
    }

    /// <summary>Accepts <paramref name="limit"/> bytes, then fails the write that would exceed them.</summary>
    private sealed class FailingStream(long limit) : MemoryStream
    {
        public IOException Failure { get; } = new("disk full");

        public int WritesAfterFailure { get; private set; }

        private bool HasFailed { get; set; }

        public override void Write(ReadOnlySpan<byte> buffer) => Write(buffer.ToArray(), 0, buffer.Length);

        public override void Write(byte[] buffer, int offset, int count)
        {
            WritesAfterFailure += HasFailed ? 1 : 0;
            if (Length + count > limit)
            {
                HasFailed = true;
                throw Failure;
            }

            base.Write(buffer, offset, count);
        }
    }
}
