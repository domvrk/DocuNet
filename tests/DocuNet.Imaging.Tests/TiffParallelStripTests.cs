using System.Runtime.CompilerServices;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Tiff;
using Xunit;
using static DocuNet.Imaging.Tests.TestImages;

namespace DocuNet.Imaging.Tests;

/// <summary>Strips of large Deflate and LZW pages are compressed on several threads, which must not show in the file.</summary>
public sealed class TiffParallelStripTests
{
    private const ushort StripOffsetsTag = 273;
    private const ushort RowsPerStripTag = 278;
    private const ushort StripByteCountsTag = 279;

    public static TheoryData<TiffCompression, PixelFormat> CompressionsAndFormats
    {
        get
        {
            var data = new TheoryData<TiffCompression, PixelFormat>();
            foreach (TiffCompression compression in new[] { TiffCompression.Deflate, TiffCompression.Lzw, TiffCompression.PackBits, TiffCompression.None })
            {
                foreach (PixelFormat format in Enum.GetValues<PixelFormat>())
                {
                    data.Add(compression, format);
                }
            }

            return data;
        }
    }

    /// <summary>
    /// Every strip of a page is what the encoder writes for an image of only those rows, which is small enough to be
    /// compressed on one thread.
    /// </summary>
    [Theory]
    [MemberData(nameof(CompressionsAndFormats))]
    public void Each_Strip_Equals_That_Of_An_Image_Of_Its_Rows(TiffCompression compression, PixelFormat format)
    {
        int width = 1200 * 8 / format.GetBitsPerPixel(); // 1200 bytes, so 54 rows per strip
        const int RowsPerStrip = 54;
        foreach (int height in new[]
        {
            RowsPerStrip * (TiffEncoder.MinParallelStrips - 1),
            (RowsPerStrip * (TiffEncoder.MinParallelStrips - 1)) + 1,
            RowsPerStrip * TiffEncoder.MinParallelStrips,
            (RowsPerStrip * 13) + 17,
        })
        {
            RasterImage image = Pattern(width, height, format);
            byte[][] strips = Strips(Encode(new TiffCodec(compression: compression), image), RowsPerStrip);
            Assert.Equal((height + RowsPerStrip - 1) / RowsPerStrip, strips.Length);
            for (int s = 0; s < strips.Length; s++)
            {
                int rows = Math.Min(RowsPerStrip, height - (s * RowsPerStrip));
                var part = new RasterImage(width, rows, format);
                image.ReadOnlyData.Slice(s * RowsPerStrip * image.Stride, rows * image.Stride).CopyTo(part.Data);
                byte[] alone = Assert.Single(Strips(Encode(new TiffCodec(compression: compression), part), rows));
                Assert.Equal(alone, strips[s]);
            }
        }
    }

    [Theory]
    [InlineData(TiffCompression.Deflate)]
    [InlineData(TiffCompression.Lzw)]
    public void Rows_Longer_Than_A_Strip_Round_Trip(TiffCompression compression)
    {
        RasterImage image = Pattern(100_000, 11, PixelFormat.Rgb24); // one row per strip
        byte[] tiff = Encode(new TiffCodec(compression: compression), image);
        Assert.Equal(11, Strips(tiff, 1).Length);
        AssertSameImage(image, DecodeSingle(new TiffCodec(new ImageDecodeLimits { MaxWidth = 100_000 }), tiff));
    }

    [Theory]
    [InlineData(TiffCompression.Deflate)]
    [InlineData(TiffCompression.Lzw)]
    public async Task Files_Do_Not_Depend_On_The_Load_Or_On_How_They_Are_Written(TiffCompression compression)
    {
        var codec = new TiffCodec(compression: compression);
        var document = new Document(
        [
            DocumentPage.FromRaster(Pattern(500, 500, PixelFormat.Rgb24)),
            DocumentPage.FromRaster(Pattern(20, 20, PixelFormat.Gray8)),
            DocumentPage.FromRaster(Pattern(900, 800, PixelFormat.Gray8)),
        ]);
        byte[] expected = Encode(codec, document);
        byte[][] files = await Task.WhenAll(Enumerable.Range(0, 24).Select(i => i % 2 == 0
            ? Task.Run(() => Encode(codec, document))
            : Task.Run(async () =>
            {
                using var output = new MemoryStream();
                await codec.EncodeAsync(document, output);
                return output.ToArray();
            })));
        Assert.All(files, file => Assert.Equal(expected, file));
    }

    /// <summary>
    /// The LZW string tables are reused from strip to strip and from page to page, but never by two threads at once: strips
    /// of very different content, compressed at the same time, are what a fresh table gives for each of them.
    /// </summary>
    [Fact]
    public async Task Lzw_Strips_Of_Mixed_Content_Equal_Those_Of_A_Fresh_Table()
    {
        const int Width = 400; // 1200 bytes, so 54 rows per strip
        const int RowsPerStrip = 54;
        const int StripCount = 64;
        RasterImage image = MixedStrips(Width, RowsPerStrip, StripCount);
        byte[][] expected = [.. Enumerable.Range(0, StripCount).Select(s =>
        {
            byte[] strip = image.ReadOnlyData.Slice(s * RowsPerStrip * image.Stride, RowsPerStrip * image.Stride).ToArray();
            for (int i = strip.Length - 1; i >= 0; i--)
            {
                strip[i] -= i % image.Stride >= 3 ? strip[i - 3] : (byte)0; // the horizontal predictor
            }

            return TiffLzwEncoderTests.ReferenceEncode(strip);
        })];

        var codec = new TiffCodec(compression: TiffCompression.Lzw);
        for (int run = 0; run < 5; run++)
        {
            Assert.Equal(expected, Strips(Encode(codec, image), RowsPerStrip));
        }

        // Several pages with one encoder, and several encoders at once.
        var document = new Document([.. Enumerable.Range(0, 3).Select(_ => DocumentPage.FromRaster(image))]);
        byte[][] files = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => Encode(codec, document))));
        Assert.All(files, file => Assert.Equal(files[0], file));
        Document decoded = Decode(codec, files[0]);
        Assert.Equal(3, decoded.PageCount);
        Assert.All(decoded.Pages, page => AssertSameImage(image, page.RenderToRaster()));
    }

    /// <summary>Strips that are, in turn, flat, noise (high entropy), like a photo (smooth with a little noise) and a pattern.</summary>
    private static RasterImage MixedStrips(int width, int rowsPerStrip, int stripCount)
    {
        var image = new RasterImage(width, rowsPerStrip * stripCount, PixelFormat.Rgb24);
        var random = new Random(49);
        Span<byte> data = image.Data;
        for (int i = 0; i < data.Length; i++)
        {
            int y = i / image.Stride;
            int x = i % image.Stride / 3;
            int strip = y / rowsPerStrip;
            data[i] = (strip % 4) switch
            {
                0 => (byte)(strip * 3),
                1 => (byte)random.Next(256),
                2 => (byte)(128 + (90 * Math.Sin((x + strip) / 60.0) * Math.Cos(y / 45.0)) + random.Next(4)),
                _ => (byte)((x / 5 % 2) * 200),
            };
        }

        return image;
    }

    [Theory]
    [InlineData(TiffCompression.Deflate)]
    [InlineData(TiffCompression.Lzw)]
    public async Task Cancelling_Before_The_Strips_Are_Compressed_Writes_Nothing_Of_The_Page(TiffCompression compression)
    {
        using var cancellation = new CancellationTokenSource();
        var codec = new TiffCodec(compression: compression);
        RasterImage first = Pattern(500, 500, PixelFormat.Rgb24);
        using var onePage = new MemoryStream();
        TiffEncoder.EncodePagesAt(new Document([DocumentPage.FromRaster(first)]), onePage, 72, compression, 8);

        // The second page cancels when it is rendered, so that the encoder notices it while compressing.
        var document = new Document([DocumentPage.FromRaster(first), DocumentPage.FromVector(100, 100, _ =>
        {
            cancellation.Cancel();
            return Pattern(500, 500, PixelFormat.Rgb24);
        })]);
        using var output = new MemoryStream();
        OperationCanceledException thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await codec.EncodeAsync(document, output, null, cancellation.Token));
        Assert.Equal(cancellation.Token, thrown.CancellationToken);
        Assert.Equal(8 + onePage.Length, output.Length);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    [InlineData(90)]
    public async Task A_Failing_Output_Gets_The_Start_Of_The_File_And_Nothing_After_The_Failure(int percent)
    {
        var codec = new TiffCodec();
        var document = new Document([.. Enumerable.Range(0, 3).Select(_ => DocumentPage.FromRaster(Pattern(500, 500, PixelFormat.Rgb24)))]);
        byte[] whole = Encode(codec, document);
        int capacity = whole.Length * percent / 100;

        using var syncOutput = new FailingStream(capacity);
        Assert.Same(syncOutput.Failure, Assert.Throws<IOException>(() => codec.Encode(document, syncOutput)));
        using var asyncOutput = new FailingStream(capacity);
        Assert.Same(asyncOutput.Failure, await Assert.ThrowsAsync<IOException>(async () => await codec.EncodeAsync(document, asyncOutput)));
        foreach (FailingStream output in new[] { syncOutput, asyncOutput })
        {
            Assert.Equal(1, output.FailedWrites);
            byte[] written = output.ToArray();
            Assert.Equal(whole[..written.Length], written);
        }

        Assert.Equal(syncOutput.Length, asyncOutput.Length);
    }

    [Trait("Category", "Timing")] // GC-sensitive
    [Fact]
    public void Large_Page_Rasters_Are_Released_Before_The_Next_Page_Is_Rendered()
    {
        var rendered = new List<WeakReference<RasterImage>>();
        int alive = 0;
        DocumentPage[] pages = [.. Enumerable.Range(0, 4).Select(_ => DocumentPage.FromVector(100, 100, _ =>
        {
            ForceFullCollection();
            alive += rendered.Count(r => r.TryGetTarget(out RasterImage? _));
            RasterImage image = Pattern(500, 500, PixelFormat.Rgb24);
            rendered.Add(new WeakReference<RasterImage>(image));
            return image;
        }))];
        new TiffCodec().Encode(new Document(pages), Stream.Null);
        Assert.Equal(4, rendered.Count);
        Assert.Equal(0, alive);
    }

#pragma warning disable S1215 // The test checks that rasters become collectable, so it must force a collection.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ForceFullCollection()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }
#pragma warning restore S1215

    /// <summary>The strips of a one-page file, checking that they follow each other in order.</summary>
    private static byte[][] Strips(byte[] tiff, int expectedRowsPerStrip)
    {
        uint[] offsets = Longs(tiff, StripOffsetsTag);
        uint[] counts = Longs(tiff, StripByteCountsTag);
        Assert.Equal((uint)expectedRowsPerStrip, Assert.Single(Longs(tiff, RowsPerStripTag)));
        Assert.Equal(offsets.Length, counts.Length);
        for (int s = 1; s < offsets.Length; s++)
        {
            uint end = offsets[s - 1] + counts[s - 1];
            Assert.Equal(end + (end % 2), offsets[s]);
        }

        Assert.Equal((uint)tiff.Length, offsets[^1] + counts[^1]);
        return [.. offsets.Zip(counts, (offset, count) => tiff[(int)offset..(int)(offset + count)])];
    }

    [Theory]
    [InlineData(TiffCompression.Deflate)]
    [InlineData(TiffCompression.Lzw)]
    public void Worker_Limit_Accounts_For_ArrayPool_Power_Of_Two_Rounding(TiffCompression compression)
    {
        const int MiB = 1024 * 1024;
        // 5 MiB strips rent 8 MiB ArrayPool buffers, so at most 2 workers fit in the 16 MiB budget (not 3).
        Assert.Equal(2, TiffEncoder.MaxWorkers(compression, TiffEncoder.MinParallelStrips, 5 * MiB));
        Assert.Equal(4, TiffEncoder.MaxWorkers(compression, TiffEncoder.MinParallelStrips, 4 * MiB));
        Assert.Equal(1, TiffEncoder.MaxWorkers(compression, TiffEncoder.MinParallelStrips, 9 * MiB));
        Assert.Equal(1, TiffEncoder.MaxWorkers(compression, TiffEncoder.MinParallelStrips - 1, 64 * 1024));
        Assert.Equal(1, TiffEncoder.MaxWorkers(TiffCompression.PackBits, TiffEncoder.MinParallelStrips, 64 * 1024));
    }

    private static uint[] Longs(byte[] tiff, ushort wantedTag)
    {
        int ifd = BitConverter.ToInt32(tiff, 4);
        int entry = Enumerable.Range(0, BitConverter.ToUInt16(tiff, ifd)).Select(i => ifd + 2 + (i * 12)).Single(e => BitConverter.ToUInt16(tiff, e) == wantedTag);
        int count = BitConverter.ToInt32(tiff, entry + 4);
        int at = count == 1 ? entry + 8 : BitConverter.ToInt32(tiff, entry + 8);
        return [.. Enumerable.Range(0, count).Select(i => BitConverter.ToUInt32(tiff, at + (i * 4)))];
    }

    /// <summary>Accepts <paramref name="capacity"/> bytes, then fails every write.</summary>
    private sealed class FailingStream(int capacity) : MemoryStream
    {
        public IOException Failure { get; } = new("The connection was closed.");

        public int FailedWrites { get; private set; }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Check(buffer.Length);
            base.Write(buffer);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Check(buffer.Length);
            base.Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        private void Check(int length)
        {
            if (FailedWrites > 0 || Length + length > capacity)
            {
                FailedWrites++;
                throw Failure;
            }
        }
    }
}
