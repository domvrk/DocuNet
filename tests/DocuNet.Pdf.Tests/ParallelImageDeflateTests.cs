using System.IO.Compression;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Internal;
using DocuNet.Pdf.Writing;
using Xunit;

namespace DocuNet.Pdf.Tests;

/// <summary>Large images are compressed in chunks on several cores, into one ordinary zlib stream.</summary>
public sealed class ParallelImageDeflateTests
{
    /// <summary>A smooth picture with a little noise, like a photograph; the alpha channel of a format is included.</summary>
    private static RasterImage Photo(int width, int height, PixelFormat format)
    {
        var random = new Random(7);
        var image = new RasterImage(width, height, format);
        Span<byte> data = image.Data;
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)((i % image.Stride / 40) + (i / image.Stride / 9) + random.Next(6));
        }

        return image;
    }

    private static byte[] Compress(RasterImage image, bool predictUp = true, CompressionLevel level = CompressionLevel.Optimal, int workers = 4)
    {
        Assert.True(ParallelImageDeflate.TryCompress(image, predictUp, level, workers, out byte[] compressed));
        return compressed;
    }

    private static bool IsChunked(RasterImage image, bool predictUp = true, CompressionLevel level = CompressionLevel.Optimal) =>
        ParallelImageDeflate.TryCompress(image, predictUp, level, maxWorkers: 4, out _);

    /// <summary>The bytes that are compressed: with <paramref name="predictUp"/>, rows as differences after a filter byte.</summary>
    private static byte[] StoredRows(RasterImage image, bool predictUp)
    {
        ReadOnlySpan<byte> pixels = image.ReadOnlyData;
        if (!predictUp)
        {
            return pixels.ToArray();
        }

        int stride = image.Stride;
        byte[] rows = new byte[(stride + 1) * image.Height];
        for (int y = 0; y < image.Height; y++)
        {
            rows[y * (stride + 1)] = 2;
            for (int x = 0; x < stride; x++)
            {
                int above = y == 0 ? 0 : pixels[((y - 1) * stride) + x];
                rows[(y * (stride + 1)) + 1 + x] = (byte)(pixels[(y * stride) + x] - above);
            }
        }

        return rows;
    }

    private static byte[] SingleStream(byte[] data, CompressionLevel level = CompressionLevel.Optimal)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, level, leaveOpen: true))
        {
            zlib.Write(data);
        }

        return output.ToArray();
    }

    /// <summary>Inflates with .NET's reader, which checks the checksum, and checks that the stream ends at its last byte.</summary>
    private static byte[] Inflate(byte[] compressed)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(new MemoryStream(compressed), CompressionMode.Decompress))
        {
            zlib.CopyTo(output);
        }

        byte[] data = output.ToArray();
        Assert.Equal(data, ImageIO.TryInflateBounded(compressed, data.Length)); // rejects stray bytes and a wrong checksum
        return data;
    }

    [Theory]
    [InlineData(1200, 1000, PixelFormat.Rgb24)]
    [InlineData(1500, 1400, PixelFormat.Gray8)]
    [InlineData(5003, 3000, PixelFormat.Mono1)]
    [InlineData(400_000, 5, PixelFormat.Rgb24)] // each row is wider than a chunk
    [InlineData(1, 700_000, PixelFormat.Gray8)]
    public void The_Result_Is_One_Zlib_Stream_Of_All_Rows(int width, int height, PixelFormat format)
    {
        RasterImage image = Photo(width, height, format);

        Assert.Equal(StoredRows(image, predictUp: true), Inflate(Compress(image)));
    }

    [Theory]
    [InlineData(CompressionLevel.Optimal, true)]
    [InlineData(CompressionLevel.Optimal, false)]
    [InlineData(CompressionLevel.Fastest, true)]
    [InlineData(CompressionLevel.Fastest, false)]
    [InlineData(CompressionLevel.SmallestSize, true)]
    [InlineData(CompressionLevel.SmallestSize, false)]
    public void Every_Level_Has_The_Usual_Header_And_Nearly_The_Usual_Size(CompressionLevel level, bool predictUp)
    {
        RasterImage image = Photo(1200, 1000, PixelFormat.Rgb24);
        byte[] rows = StoredRows(image, predictUp);

        byte[] compressed = Compress(image, predictUp, level);

        byte[] single = SingleStream(rows, level);
        Assert.Equal(rows, Inflate(compressed));
        Assert.Equal(single[..2], compressed[..2]);
        Assert.InRange(compressed.Length, 1, single.Length * 1.01);
    }

    [Fact]
    public void The_Bytes_Do_Not_Depend_On_The_Number_Of_Workers()
    {
        RasterImage image = Photo(1300, 1100, PixelFormat.Rgb24);
        byte[] expected = Compress(image, workers: 1);

        foreach (int workers in new[] { 2, 3, 7, 64 })
        {
            Assert.Equal(expected, Compress(image, workers: workers));
        }
    }

    [Fact]
    public async Task Concurrent_Callers_Get_The_Same_Bytes()
    {
        RasterImage image = Photo(1200, 900, PixelFormat.Rgb24);
        byte[] expected = Compress(image);

        byte[][] results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => Compress(image))));

        Assert.All(results, result => Assert.Equal(expected, result));
    }

    [Fact]
    public void Images_That_Gain_Nothing_Go_Through_A_Single_Stream()
    {
        // 1023 pixels and the filter byte are 1 KiB, so 1024 rows fill two chunks.
        Assert.True(IsChunked(Photo(1023, 1024, PixelFormat.Gray8)));
        Assert.False(IsChunked(Photo(1023, 1023, PixelFormat.Gray8)));
        Assert.True(IsChunked(Photo(1024, 2048, PixelFormat.Gray8), predictUp: false));
        Assert.False(IsChunked(Photo(1024, 2047, PixelFormat.Gray8), predictUp: false));
        Assert.False(IsChunked(Photo(2_000_000, 1, PixelFormat.Gray8)));
        Assert.False(IsChunked(Photo(1200, 1000, PixelFormat.Rgb24), level: CompressionLevel.NoCompression));

        var blank = new RasterImage(2480, 3508, PixelFormat.Rgb24);
        blank.Data.Fill(255);
        Assert.False(IsChunked(blank));
        Assert.False(IsChunked(blank, predictUp: false));
    }

    [Theory]
    [InlineData(300, 200, false, CompressionLevel.Optimal)] // small
    [InlineData(1600, 1200, true, CompressionLevel.Optimal)] // blank
    [InlineData(1200, 1000, false, CompressionLevel.NoCompression)]
    public void Single_Stream_Images_Are_Written_As_Before(int width, int height, bool blank, CompressionLevel level)
    {
        RasterImage image = blank ? new RasterImage(width, height, PixelFormat.Rgb24) : Photo(width, height, PixelFormat.Rgb24);
        foreach (bool predictUp in new[] { true, false })
        {
            var options = new PdfImageEncodingOptions { FlateLevel = level, UsePngPredictor = predictUp };

            byte[] data = PdfDocumentBuilder.EncodeImage(image, options).Data;

            byte[] rows = StoredRows(image, predictUp);
            Assert.Equal(rows, Inflate(data));
            if (level != CompressionLevel.NoCompression)
            {
                Assert.Equal(SingleStream(rows, level), data); // stored blocks depend on how the data is split into writes
            }
        }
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

        PdfDocument document = PdfDocument.Open(new PdfDocumentBuilder().AddImagePage(image).ToArray(), PdfOpenOptions.Strict);

        RasterImage actual = document.Pages[0].ExtractImages()[0];
        Assert.Equal(image.ConvertTo(actual.Format).ReadOnlyData.ToArray(), actual.ReadOnlyData.ToArray());

        PdfDocumentBuilder.ImageEntry entry = PdfDocumentBuilder.EncodeImage(image, options: null);
        Assert.NotEqual(SingleStream(Inflate(entry.Data)), entry.Data);
        if (entry.SoftMask is { } mask)
        {
            Assert.NotEqual(SingleStream(Inflate(mask.Data)), mask.Data);
        }
    }

    [Fact]
    public async Task Asynchronous_Output_Has_The_Same_Bytes()
    {
        var pages = Enumerable.Range(0, 3).Select(i => DocumentPage.FromRaster(Photo(1100 + i, 1000, PixelFormat.Rgb24))).ToList();
        using var expected = new MemoryStream();
        new PdfDocumentBuilder().StreamImagePages(expected, pages, 150, options: null);
        AsyncOnlyStream output = AsyncOnlyStream.ForWriting();

        await new PdfDocumentBuilder().StreamImagePagesAsync(output, pages, 150, options: null, CancellationToken.None);

        Assert.Equal(expected.ToArray(), output.ToArray());
    }

    [Fact]
    public async Task Cancellation_Stops_Before_The_Next_Page()
    {
        using var cancel = new CancellationTokenSource();
        var pages = Enumerable.Range(0, 3).Select(i => DocumentPage.FromRaster(Photo(1100 + i, 1000, PixelFormat.Rgb24))).ToList();
        using var onePage = new MemoryStream();
        new PdfDocumentBuilder().StreamImagePages(onePage, pages[..1], 150, options: null);
        AsyncOnlyStream output = AsyncOnlyStream.ForWriting(cancel, cancelAfterBytes: 1000);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new PdfDocumentBuilder().StreamImagePagesAsync(output, pages, 150, options: null, cancel.Token));

        Assert.InRange(output.Transferred, 1000, onePage.Length);
    }

    [Fact]
    public void An_Invalid_Level_Is_Reported_As_For_Small_Images()
    {
        var options = new PdfImageEncodingOptions { FlateLevel = (CompressionLevel)99 };
        Exception small = Assert.ThrowsAny<ArgumentException>(() => PdfDocumentBuilder.EncodeImage(Photo(10, 10, PixelFormat.Rgb24), options));

        Exception large = Assert.ThrowsAny<ArgumentException>(() => PdfDocumentBuilder.EncodeImage(Photo(1200, 1000, PixelFormat.Rgb24), options));

        Assert.Equal(small.GetType(), large.GetType());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void The_Exception_Of_A_Chunk_Is_Not_Wrapped(int workers)
    {
        var expected = new InvalidDataException("chunk");

        var actual = Assert.Throws<InvalidDataException>(() => ParallelImageDeflate.ForEach(50, workers, () => 0, (_, _) => throw expected));

        Assert.Same(expected, actual);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public void Every_Chunk_Runs_Once_On_No_More_Than_The_Allowed_Threads(int workers)
    {
        int[] runs = new int[40];
        int running = 0;
        int mostRunning = 0;
        object gate = new();

        ParallelImageDeflate.ForEach(runs.Length, workers, () => new int[1], (i, scratch) =>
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

            Assert.Equal(ImageIO.Adler32(bytes), ParallelImageDeflate.CombineAdler32(first, second, secondLength));
        }
    }
}
