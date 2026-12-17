using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Imaging.Png;
using DocuNet.Imaging.Tiff;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// End-to-end low-memory streaming: TIFF pages decoded lazily from seekable or non-seekable inputs (spilling large
/// non-seekable inputs to a temporary file) and written page by page to forward-only PDF and PNG outputs.
/// </summary>
public sealed class StreamingTiffConversionTests
{
    /// <summary>Just over the 4 MiB in-memory threshold for non-seekable inputs, as an uncompressed RGB TIFF.</summary>
    private const int LargeWidth = 1400;
    private const int LargeHeight = 1100;

    [Fact]
    public void Tiff_Converts_To_Pdf_On_A_Non_Seekable_Output_Through_The_Registry()
    {
        RasterImage[] pages = ThreePages();
        byte[] tiff = Encode(new TiffCodec(), new Document(pages.Select(DocumentPage.FromRaster)));

        using var pdf = new MemoryStream();
        using (var input = new MemoryStream(tiff, writable: false))
        using (var output = new ForwardOnlyStream(pdf, readable: false))
        {
            Registry().Convert(input, output, DocumentFormat.Pdf);
        }

        // Streaming output is byte-identical to the buffered builder.
        var builder = new PdfDocumentBuilder();
        foreach (RasterImage page in pages)
        {
            builder.AddImagePage(page);
        }

        Assert.Equal(builder.ToArray(), pdf.ToArray());

        using Document decoded = Decode(new PdfCodec(), pdf.ToArray());
        Assert.Equal(pages.Length, decoded.PageCount);
        for (int i = 0; i < pages.Length; i++)
        {
            AssertPixelsEqual(pages[i], decoded.Pages[i].RenderToRaster());
        }
    }

    [Fact]
    public void Pdf_Encode_Of_Lazy_Tiff_Pages_Matches_Buffered_Builder_Output()
    {
        RasterImage[] pages = ThreePages();
        byte[] tiff = Encode(new TiffCodec(compression: TiffCompression.Lzw), new Document(pages.Select(DocumentPage.FromRaster)));
        var codec = new PdfCodec(imageOptions: new PdfImageEncodingOptions { Compression = PdfImageCompression.Jpeg });

        using Document document = Decode(new TiffCodec(), tiff);
        byte[] streamed = Encode(codec, document, new EncodeOptions { Quality = 80 });

        var builder = new PdfDocumentBuilder();
        foreach (DocumentPage page in document.Pages)
        {
            builder.AddImagePage(page.RenderToRaster(), new PdfImageEncodingOptions { Compression = PdfImageCompression.Jpeg, JpegQuality = 80 });
        }

        Assert.Equal(builder.ToArray(), streamed);
    }

    [Fact]
    public void Large_Non_Seekable_Input_Spills_To_A_Temp_File_Deleted_On_Dispose()
    {
        RasterImage page = Noise(LargeWidth, LargeHeight, seed: 1);
        byte[] tiff = Encode(new TiffCodec(compression: TiffCompression.None), Document.FromRaster(page));
        Assert.True(tiff.Length > TiffByteSourceThreshold, $"the test TIFF ({tiff.Length} bytes) must exceed the spill threshold");

        using var spills = new SpillRecorder();
        Document document;
        using (var input = new ForwardOnlyStream(new MemoryStream(tiff, writable: false), readable: true))
        {
            document = new TiffCodec().Decode(input);
        }

        string spill;
        try
        {
            spill = Assert.Single(spills.Paths);
            Assert.True(File.Exists(spill));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(spill));
            }

            // The input stream is gone; pages are read back from the spilled copy.
            AssertPixelsEqual(page, Assert.Single(document.Pages).RenderToRaster());
        }
        finally
        {
            document.Dispose();
        }

        Assert.False(File.Exists(spill), "the temporary spill file must be deleted when the document is disposed");
        Assert.Throws<ObjectDisposedException>(() => document.Pages[0].RenderToRaster());
        document.Dispose(); // idempotent
    }

    [Fact]
    public void Large_Non_Seekable_Input_Converts_Through_The_Registry_And_Cleans_Up()
    {
        RasterImage page = Noise(LargeWidth, LargeHeight, seed: 2);
        byte[] tiff = Encode(new TiffCodec(compression: TiffCompression.None), Document.FromRaster(page));

        using var spills = new SpillRecorder();
        using var pdf = new MemoryStream();
        using (var input = new ForwardOnlyStream(new MemoryStream(tiff, writable: false), readable: true))
        using (var output = new ForwardOnlyStream(pdf, readable: false))
        {
            Registry().Convert(input, output, DocumentFormat.Pdf);
        }

        // Convert disposes the intermediate document, so its spill file is already gone.
        Assert.False(File.Exists(Assert.Single(spills.Paths)));
        using Document decoded = Decode(new PdfCodec(), pdf.ToArray());
        AssertPixelsEqual(page, Assert.Single(decoded.Pages).RenderToRaster());
    }

    [Fact]
    public void Small_Non_Seekable_Input_Stays_In_Memory()
    {
        RasterImage[] pages = ThreePages();
        byte[] tiff = Encode(new TiffCodec(), new Document(pages.Select(DocumentPage.FromRaster)));

        using var spills = new SpillRecorder();
        using var input = new ForwardOnlyStream(new MemoryStream(tiff, writable: false), readable: true);
        using Document document = new TiffCodec().Decode(input);
        Assert.Empty(spills.Paths);
        for (int i = 0; i < pages.Length; i++)
        {
            AssertPixelsEqual(pages[i], document.Pages[i].RenderToRaster());
        }
    }

    [Fact]
    public void Non_Seekable_Input_Over_The_Input_Limit_Is_Rejected_While_Spilling()
    {
        RasterImage page = Noise(LargeWidth, LargeHeight, seed: 3);
        byte[] tiff = Encode(new TiffCodec(compression: TiffCompression.None), Document.FromRaster(page));
        var codec = new TiffCodec(new ImageDecodeLimits { MaxInputBytes = tiff.Length - 1 });

        using var spills = new SpillRecorder();
        using var input = new ForwardOnlyStream(new MemoryStream(tiff, writable: false), readable: true);
        var ex = Assert.Throws<ImageCodecException>(() => codec.Decode(input));
        Assert.True(ex.IsLimitExceeded);
        Assert.False(File.Exists(Assert.Single(spills.Paths))); // the partial spill file was released

        using var seekable = new MemoryStream(tiff, writable: false);
        Assert.True(Assert.Throws<ImageCodecException>(() => codec.Decode(seekable)).IsLimitExceeded);
    }

    [Fact]
    public void Multi_Page_Tiff_Converts_To_One_Png_Per_Page_On_Non_Seekable_Outputs()
    {
        RasterImage[] pages = ThreePages();
        byte[] tiff = Encode(new TiffCodec(compression: TiffCompression.PackBits), new Document(pages.Select(DocumentPage.FromRaster)));
        var png = new PngCodec();

        using var input = new MemoryStream(tiff, writable: false);
        using Document document = Registry().Decode(input);
        var outputs = new List<byte[]>();
        foreach (DocumentPage page in document.Pages)
        {
            using var buffer = new MemoryStream();
            using (var output = new ForwardOnlyStream(buffer, readable: false))
            {
                png.Encode(Document.FromRaster(page.RenderToRaster()), output);
            }

            outputs.Add(buffer.ToArray());
        }

        Assert.Equal(pages.Length, outputs.Count);
        for (int i = 0; i < pages.Length; i++)
        {
            using Document decoded = Decode(png, outputs[i]);
            AssertPixelsEqual(pages[i], Assert.Single(decoded.Pages).RenderToRaster());
        }
    }

    [Fact]
    public void Rendering_A_Lazy_Tiff_Page_After_Dispose_Throws()
    {
        byte[] tiff = Encode(new TiffCodec(), new Document(ThreePages().Select(DocumentPage.FromRaster)));
        using var input = new MemoryStream(tiff, writable: false);
        Document document = new TiffCodec().Decode(input);
        DocumentPage first = document.Pages[0];
        Assert.False(first.IsRaster); // decoded on demand
        first.RenderToRaster();

        document.Dispose();
        Assert.Throws<ObjectDisposedException>(() => first.RenderToRaster());
        Assert.Throws<ObjectDisposedException>(() => document.Pages[2].RenderToRaster());

        // The caller's seekable stream is not owned by the document and stays open.
        Assert.True(input.CanRead);
    }

    [Fact]
    public void Rendering_After_The_Caller_Closes_A_Seekable_Input_Throws()
    {
        byte[] tiff = Encode(new TiffCodec(), new Document(ThreePages().Select(DocumentPage.FromRaster)));
        var input = new MemoryStream(tiff, writable: false);
        using Document document = new TiffCodec().Decode(input);
        input.Dispose();

        // Even though the small file's directory is cached, every render fails consistently.
        Assert.Throws<ObjectDisposedException>(() => document.Pages[0].RenderToRaster());
    }

    [Fact]
    public void Seekable_Input_Starting_At_A_Non_Zero_Offset_Is_Read_In_Place()
    {
        RasterImage[] pages = ThreePages();
        byte[] tiff = Encode(new TiffCodec(compression: TiffCompression.Deflate), new Document(pages.Select(DocumentPage.FromRaster)));
        byte[] prefix = [.. "leading container bytes"u8];
        byte[] combined = [.. prefix, .. tiff, .. "trailing"u8];

        // Directly through the codec, and through the registry (which sniffs and rewinds to the start position).
        foreach (bool viaRegistry in new[] { false, true })
        {
            using var input = new MemoryStream(combined, writable: false) { Position = prefix.Length };
            using Document document = viaRegistry ? Registry().Decode(input) : new TiffCodec().Decode(input);
            Assert.Equal(DocumentFormat.Tiff, document.SourceFormat);
            Assert.Equal(pages.Length, document.PageCount);

            // Render out of order: reads are positioned relative to where the TIFF started.
            foreach (int i in new[] { 2, 0, 1 })
            {
                AssertPixelsEqual(pages[i], document.Pages[i].RenderToRaster());
                Assert.Equal(pages[i].WidthPoints, document.Pages[i].WidthPoints, 6);
                Assert.Equal(pages[i].HeightPoints, document.Pages[i].HeightPoints, 6);
            }
        }
    }

    [Fact]
    public void Seekable_File_Input_Converts_To_Pdf_With_Concurrent_Page_Rendering()
    {
        RasterImage[] pages = [.. Enumerable.Range(0, 8).Select(i => Noise(97 + i, 61 + (i * 3), seed: 10 + i))];
        string path = Path.Combine(Path.GetTempPath(), "docunet-streaming-test-" + Path.GetRandomFileName() + ".tif");
        try
        {
            File.WriteAllBytes(path, Encode(new TiffCodec(compression: TiffCompression.Lzw), new Document(pages.Select(DocumentPage.FromRaster))));

            using FileStream input = File.OpenRead(path);
            using Document document = new TiffCodec().Decode(input);
            var rendered = new RasterImage[pages.Length];
            Parallel.For(0, pages.Length * 4, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
                rendered[i % pages.Length] = document.Pages[i % pages.Length].RenderToRaster());

            for (int i = 0; i < pages.Length; i++)
            {
                AssertPixelsEqual(pages[i], rendered[i]);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Trait("Category", "Timing")] // GC- or scheduling-sensitive; filter with --filter "Category!=Timing" on noisy machines
    [Fact]
    public void Pdf_Encode_Drops_Each_Page_Raster_Before_Rendering_The_Next()
    {
        // Each page checks, while it is being rendered, that the previous page's raster is already unreachable.
        const int pageCount = 3;
        var previous = new WeakReference?[pageCount];
        var stillAlive = new List<int>();
        var pages = new List<DocumentPage>();
        for (int i = 0; i < pageCount; i++)
        {
            int index = i;
            pages.Add(DocumentPage.FromVector(72, 72, _ =>
            {
                if (index > 0)
                {
#pragma warning disable S1215 // the test is about reachability: it must force a collection
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
#pragma warning restore S1215
                    if (previous[index - 1]!.IsAlive)
                    {
                        stillAlive.Add(index - 1);
                    }
                }

                RasterImage image = Pattern(64, 64, PixelFormat.Rgb24);
                previous[index] = new WeakReference(image);
                return image;
            }));
        }

        using var document = new Document(pages, DocumentFormat.Tiff);
        using var pdf = new MemoryStream();
        new PdfCodec().Encode(document, pdf, new EncodeOptions { RenderDpi = 72 });

        Assert.Empty(stillAlive);
        using Document decoded = Decode(new PdfCodec(), pdf.ToArray());
        Assert.Equal(pageCount, decoded.PageCount);
    }

    [Fact]
    public void Convert_Rejects_Same_Input_And_Output_Stream()
    {
        byte[] tiff = Encode(new TiffCodec(), Document.FromRaster(Pattern(16, 16, PixelFormat.Rgb24)));
        using var stream = new MemoryStream();
        stream.Write(tiff);
        stream.Position = 0;

        CodecRegistry registry = Registry();
        Assert.Throws<ArgumentException>(() => registry.Convert(stream, stream, DocumentFormat.Pdf));
    }

    [Fact]
    public void PackBits_One_Pixel_Wide_Strip_At_Pixel_Buffer_Limit_Decodes()
    {
        // A 1 x 5000 Gray8 image has 5,000 decoded bytes but 10,000 PackBits bytes (2 bytes per 1-byte row).
        var image = new RasterImage(1, 5_000, PixelFormat.Gray8, 72, 72);
        for (int i = 0; i < image.Data.Length; i++)
        {
            image.Data[i] = (byte)(i & 0xFF);
        }

        byte[] tiff = Encode(new TiffCodec(compression: TiffCompression.PackBits), Document.FromRaster(image));
        var limits = new ImageDecodeLimits { MaxPixelBufferBytes = 5_000 };
        using var input = new MemoryStream(tiff, writable: false);
        using Document decoded = new TiffCodec(limits).Decode(input);

        AssertPixelsEqual(image, Assert.Single(decoded.Pages).RenderToRaster());
    }

    private static int TiffByteSourceThreshold => 4 * 1024 * 1024;

    private static RasterImage[] ThreePages() =>
    [
        Pattern(31, 17, PixelFormat.Rgb24, 300, 300),
        Pattern(12, 40, PixelFormat.Gray8, 200, 100),
        Pattern(45, 9, PixelFormat.Mono1, 72, 72),
    ];

    private static RasterImage Noise(int width, int height, int seed)
    {
        var image = new RasterImage(width, height, PixelFormat.Rgb24, 150, 150);
        new Random(seed).NextBytes(image.Data);
        return image;
    }

    /// <summary>
    /// Records the TIFF spill files created by the current test only. Listing the shared temp directory instead would
    /// also see the files of other tests and test processes.
    /// </summary>
    private sealed class SpillRecorder : IDisposable
    {
        public SpillRecorder() => TiffByteSource.TestTempFileCreated.Value = Paths.Add;

        public List<string> Paths { get; } = [];

        public void Dispose() => TiffByteSource.TestTempFileCreated.Value = null;
    }
}
