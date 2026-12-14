using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Imaging.Png;
using DocuNet.Imaging.Tiff;
using DocuNet.Pdf.Parsing;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// Low-memory PDF reading: <see cref="PdfCodec.Decode"/> and <see cref="PdfDocument.OpenStreaming"/> read a seekable
/// input in place and spill a large non-seekable input to a temporary file, parse objects through small windows, and
/// do not cache large streams, so PDF → TIFF/PNG conversions run with memory bounded by the page being rendered.
/// </summary>
public sealed class StreamingPdfSourceTests
{
    /// <summary>Three 1000 × 800 RGB noise pages: about 7 MB of incompressible image data, over the 4 MiB threshold.</summary>
    private const int NoiseWidth = 1000;
    private const int NoiseHeight = 800;

    private static readonly Lazy<(byte[] Pdf, RasterImage[] Pages)> LargeImagePdf = new(() => BuildImagePdf(3, NoiseWidth, NoiseHeight));

    public static TheoryData<string, int> CorpusFilesAndWindows()
    {
        var data = new TheoryData<string, int>();
        foreach (string directory in new[] { "pdfs", "pdfs-corrupt" })
        {
            foreach (string file in Directory.GetFiles(FindTestData(directory), "*.pdf").Order(StringComparer.Ordinal))
            {
                foreach (int window in new[] { 1, 7, 64, 1000 })
                {
                    data.Add(Path.Combine(directory, Path.GetFileName(file)), window);
                }
            }
        }

        return data;
    }

    // ---------------------------------------------------------------- equivalence with in-memory parsing

    /// <summary>
    /// Every fixture (valid and damaged, strict and lenient) opens and renders identically from memory and from a
    /// stream read through tiny parse windows, which forces the grow-and-retry path on every object.
    /// </summary>
    [Theory]
    [MemberData(nameof(CorpusFilesAndWindows))]
    public void Stream_Backed_Parsing_Matches_In_Memory_Parsing(string relativePath, int initialWindow)
    {
        string[] parts = relativePath.Split(Path.DirectorySeparatorChar);
        byte[] pdf = File.ReadAllBytes(Path.Combine(FindTestData(parts[0]), parts[1]));

        foreach (PdfOpenOptions options in new[] { PdfOpenOptions.Strict, PdfOpenOptions.LenientMode })
        {
            string inMemory = Describe(() => PdfDocument.Open(pdf, options), window: 0);
            string streamed = Describe(() => PdfDocument.OpenStreaming(new MemoryStream(pdf, writable: false), options), initialWindow);
            Assert.Equal(inMemory, streamed);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(300)]
    public void Generated_Documents_Parse_Identically_Through_Small_Windows(int initialWindow)
    {
        byte[] pdf = new PdfDocumentBuilder()
            .AddImagePage(Pattern(64, 48, PixelFormat.Rgb24))
            .AddTextPage("Hello, streaming world")
            .AddImagePage(Pattern(33, 21, PixelFormat.Gray8))
            .ToArray();

        string inMemory = Describe(() => PdfDocument.Open(pdf), window: 0);
        string streamed = Describe(() => PdfDocument.OpenStreaming(new MemoryStream(pdf, writable: false)), initialWindow);
        Assert.Equal(inMemory, streamed);
        Assert.Contains("pages=3", streamed);
    }

    [Fact]
    public void Seekable_Input_Is_Read_From_Its_Current_Position()
    {
        RasterImage page = Pattern(40, 30, PixelFormat.Rgb24);
        byte[] pdf = new PdfDocumentBuilder().AddImagePage(page).ToArray();
        using var input = new MemoryStream();
        input.Write("not part of the PDF"u8);
        long start = input.Position;
        input.Write(pdf);
        input.Position = start;

        using Document document = new PdfCodec().Decode(input);
        AssertPixelsEqual(page, Assert.Single(document.Pages).RenderToRaster());
    }

    // ---------------------------------------------------------------- lifetime

    [Fact]
    public void Large_Non_Seekable_Input_Spills_To_A_Temp_File_Deleted_On_Document_Dispose()
    {
        (byte[] pdf, RasterImage[] pages) = LargeImagePdf.Value;
        Assert.True(pdf.Length > PdfStreamBackend.SpillThresholdBytes, $"the test PDF ({pdf.Length} bytes) must exceed the spill threshold");

        Document document;
        using (var input = new ForwardOnlyStream(new MemoryStream(pdf, writable: false), readable: true))
        {
            document = new PdfCodec().Decode(input);
        }

        string spill;
        try
        {
            PdfStreamBackend backend = BackingPdf(document).Backend!;
            Assert.True(backend.IsFileBacked);
            spill = backend.TempFilePath!;
            Assert.True(File.Exists(spill));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(spill));
            }

            // The input stream is gone; pages are read back from the spilled copy.
            for (int i = 0; i < pages.Length; i++)
            {
                AssertPixelsEqual(pages[i], document.Pages[i].RenderToRaster());
            }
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
    public void Small_Non_Seekable_Input_Stays_In_Memory_And_Is_Released_On_Dispose()
    {
        RasterImage page = Pattern(20, 10, PixelFormat.Rgb24);
        byte[] pdf = new PdfDocumentBuilder().AddImagePage(page).ToArray();

        Document document = new PdfCodec().Decode(new ForwardOnlyStream(new MemoryStream(pdf, writable: false), readable: true));
        PdfStreamBackend backend = BackingPdf(document).Backend!;
        Assert.False(backend.IsFileBacked);
        Assert.True(backend.OwnsStream);
        AssertPixelsEqual(page, document.Pages[0].RenderToRaster());

        document.Dispose();
        Assert.True(backend.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => document.Pages[0].RenderToRaster());
    }

    [Fact]
    public void Rendering_After_Document_Dispose_Throws_Even_When_Objects_Are_Cached()
    {
        RasterImage page = Pattern(20, 10, PixelFormat.Rgb24);
        byte[] pdf = new PdfDocumentBuilder().AddImagePage(page).ToArray();
        using var input = new MemoryStream(pdf, writable: false);

        Document document = new PdfCodec().Decode(input);
        AssertPixelsEqual(page, document.Pages[0].RenderToRaster()); // caches the page's objects
        document.Dispose();

        Assert.Throws<ObjectDisposedException>(() => document.Pages[0].RenderToRaster());
        Assert.True(input.CanRead, "the caller's seekable stream is not closed by the document");
    }

    [Fact]
    public void Rendering_After_The_Caller_Closes_A_Seekable_Input_Throws()
    {
        RasterImage page = Pattern(20, 10, PixelFormat.Rgb24);
        byte[] pdf = new PdfDocumentBuilder().AddImagePage(page).AddImagePage(page).ToArray();
        var input = new MemoryStream(pdf, writable: false);

        using Document document = new PdfCodec().Decode(input);
        AssertPixelsEqual(page, document.Pages[0].RenderToRaster());
        input.Dispose();

        Assert.Throws<ObjectDisposedException>(() => document.Pages[0].RenderToRaster());
        Assert.Throws<ObjectDisposedException>(() => document.Pages[1].RenderToRaster());
    }

    [Fact]
    public void Disposing_A_Stream_Backed_PdfDocument_Is_Idempotent_And_In_Memory_Documents_Are_Unaffected()
    {
        byte[] pdf = new PdfDocumentBuilder().AddImagePage(Pattern(8, 8, PixelFormat.Gray8)).ToArray();

        PdfDocument streamed = PdfDocument.OpenStreaming(new MemoryStream(pdf, writable: false));
        Assert.True(streamed.IsStreamBacked);
        streamed.Dispose();
        streamed.Dispose();
        Assert.Throws<ObjectDisposedException>(() => streamed.GetObject(1));

        PdfDocument inMemory = PdfDocument.Open(pdf);
        Assert.False(inMemory.IsStreamBacked);
        inMemory.Dispose();
        Assert.Equal(1, inMemory.PageCount);
        Assert.NotNull(inMemory.Pages[0].Render(36));
    }

    [Fact]
    public void OpenStreaming_Enforces_MaxInputBytes()
    {
        byte[] pdf = new PdfDocumentBuilder().AddImagePage(Pattern(8, 8, PixelFormat.Gray8)).ToArray();

        Assert.Throws<ImageCodecException>(() => PdfDocument.OpenStreaming(new MemoryStream(pdf), maxInputBytes: pdf.Length - 1));
        Assert.Throws<ImageCodecException>(() => PdfDocument.OpenStreaming(
            new ForwardOnlyStream(new MemoryStream(pdf), readable: true), maxInputBytes: pdf.Length - 1));
        using PdfDocument exact = PdfDocument.OpenStreaming(new ForwardOnlyStream(new MemoryStream(pdf), readable: true), maxInputBytes: pdf.Length);
        Assert.Equal(1, exact.PageCount);
    }

    // ---------------------------------------------------------------- bounded memory

    [Fact]
    public void Large_Image_Streams_Are_Not_Retained_In_The_Object_Cache_Across_Pages()
    {
        (byte[] pdf, RasterImage[] pages) = LargeImagePdf.Value;

        using (PdfDocument streamed = PdfDocument.OpenStreaming(new MemoryStream(pdf, writable: false)))
        {
            for (int i = 0; i < pages.Length; i++)
            {
                AssertPixelsEqual(pages[i], streamed.Pages[i].Render(new PdfRenderOptions { Dpi = 72 }));
                Assert.False(
                    streamed.CachesStreamLargerThan(PdfDocument.MaxCachedStreamBytes),
                    $"a large stream is cached after rendering page {i}");
            }

            Assert.True(streamed.CachedObjectCount > 0, "small objects (pages, content streams) are still cached");
        }

        // Documents opened from memory keep caching everything (their streams are slices of the caller's array).
        PdfDocument inMemory = PdfDocument.Open(pdf);
        _ = inMemory.Pages[0].Render(new PdfRenderOptions { Dpi = 72 });
        Assert.True(inMemory.CachesStreamLargerThan(PdfDocument.MaxCachedStreamBytes));
    }

    [Fact]
    public void Decoded_Documents_Do_Not_Accumulate_Page_Images()
    {
        (byte[] pdf, RasterImage[] pages) = LargeImagePdf.Value;
        using var input = new MemoryStream(pdf, writable: false);
        using Document document = new PdfCodec().Decode(input);
        PdfDocument backing = BackingPdf(document);

        for (int i = 0; i < pages.Length; i++)
        {
            AssertPixelsEqual(pages[i], document.Pages[i].RenderToRaster());
        }

        Assert.False(backing.CachesStreamLargerThan(PdfDocument.MaxCachedStreamBytes));
    }

    // ---------------------------------------------------------------- end-to-end conversions

    [Fact]
    public void Large_Non_Seekable_Pdf_Converts_To_Tiff_On_A_Non_Seekable_Output()
    {
        (byte[] pdf, RasterImage[] pages) = LargeImagePdf.Value;

        using var tiff = new MemoryStream();
        using (var input = new ForwardOnlyStream(new MemoryStream(pdf, writable: false), readable: true))
        using (var output = new ForwardOnlyStream(tiff, readable: false))
        {
            Registry().Convert(input, output, DocumentFormat.Tiff);
        }

        using Document decoded = new TiffCodec().Decode(new MemoryStream(tiff.ToArray(), writable: false));
        Assert.Equal(pages.Length, decoded.PageCount);
        for (int i = 0; i < pages.Length; i++)
        {
            AssertPixelsEqual(pages[i], decoded.Pages[i].RenderToRaster());
        }
    }

    [Fact]
    public void Large_Non_Seekable_Pdf_Converts_To_One_Png_Per_Page()
    {
        (byte[] pdf, RasterImage[] pages) = LargeImagePdf.Value;
        var png = new PngCodec();

        using var input = new ForwardOnlyStream(new MemoryStream(pdf, writable: false), readable: true);
        using Document document = new PdfCodec().Decode(input);
        Assert.Equal(pages.Length, document.PageCount);
        for (int i = 0; i < document.PageCount; i++)
        {
            using var pageOutput = new MemoryStream();
            using (var output = new ForwardOnlyStream(pageOutput, readable: false))
            {
                png.Encode(new Document([document.Pages[i]]), output);
            }

            using Document decoded = png.Decode(new MemoryStream(pageOutput.ToArray(), writable: false));
            AssertPixelsEqual(pages[i], Assert.Single(decoded.Pages).RenderToRaster());
        }
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>
    /// A summary of everything observable about a document: version, trailer keys, page count and, per page, a hash
    /// of the rendered pixels and the number of warnings (or the exception type).
    /// </summary>
    private static string Describe(Func<PdfDocument> open, int window)
    {
        PdfByteSource.TestInitialWindowOverride = window;
        try
        {
            PdfDocument document;
            try
            {
                document = open();
            }
            catch (Exception ex) when (ex is not ObjectDisposedException)
            {
                return "open failed: " + ex.GetType().Name;
            }

            using (document)
            {
                var text = new StringBuilder();
                text.Append($"version={document.Version} header={document.HeaderVersion} trailer={string.Join(",", document.Trailer.Keys.Order(StringComparer.Ordinal))}");
                IReadOnlyList<PdfPage> pages;
                try
                {
                    pages = document.Pages;
                }
                catch (Exception ex) when (ex is not ObjectDisposedException)
                {
                    return text + " pages failed: " + ex.GetType().Name;
                }

                text.Append($" pages={pages.Count}");
                foreach (PdfPage page in pages)
                {
                    try
                    {
                        PdfRenderResult result = page.RenderWithDiagnostics(new PdfRenderOptions { Dpi = 36 });
                        text.Append($" [{result.Image.Width}x{result.Image.Height} {System.Convert.ToHexString(SHA256.HashData(result.Image.ReadOnlyData))[..16]} w{result.Warnings.Count}]");
                    }
                    catch (Exception ex) when (ex is not ObjectDisposedException)
                    {
                        text.Append($" [{ex.GetType().Name}]");
                    }
                }

                return text.ToString();
            }
        }
        finally
        {
            PdfByteSource.TestInitialWindowOverride = 0;
        }
    }

    private static (byte[] Pdf, RasterImage[] Pages) BuildImagePdf(int count, int width, int height)
    {
        var builder = new PdfDocumentBuilder();
        var pages = new RasterImage[count];
        for (int i = 0; i < count; i++)
        {
            pages[i] = Noise(width, height, seed: 100 + i);
            builder.AddImagePage(pages[i]);
        }

        return (builder.ToArray(), pages);
    }

    private static RasterImage Noise(int width, int height, int seed)
    {
        var image = new RasterImage(width, height, PixelFormat.Rgb24, 72, 72);
        var random = new Random(seed);
        for (int y = 0; y < height; y++)
        {
            random.NextBytes(image.GetRowSpan(y));
        }

        return image;
    }

    /// <summary>The <see cref="PdfDocument"/> a decoded <see cref="Document"/> owns as its backing resource.</summary>
    private static PdfDocument BackingPdf(Document document) =>
        (PdfDocument)typeof(Document).GetField("_backingResource", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(document)!;

    private static string FindTestData(string name)
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "test-data", name);
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new DirectoryNotFoundException($"Could not locate test-data/{name} above {AppContext.BaseDirectory}");
    }
}
