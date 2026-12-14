using System.Diagnostics;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Imaging.Tiff;
using Xunit;
using Xunit.Abstractions;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// Heavy, large-file benchmark: converts a generated ~100 MB TIFF into a PDF and measures the conversion time.
/// </summary>
/// <remarks>
/// <para>
/// Run only this test with <c>dotnet test tests/DocuNet.Pdf.Tests -c Release --filter "Category=Performance"</c>
/// (add <c>--logger "console;verbosity=detailed"</c> to see the timings); exclude it from quick runs with
/// <c>--filter "Category!=Performance"</c>.
/// </para>
/// <para>
/// The input is four slightly-larger-than-Letter pages at 300 DPI (2600 x 3400), uncompressed RGB24: 4 x 26,520,000
/// pixel bytes, about 106 MB (101.2 MiB) on disk. That fits <see cref="ImageDecodeLimits.Default"/> out of the box:
/// 25.3 MiB per page is under <see cref="ImageDecodeLimits.MaxPixelBufferBytes"/> (128 MiB), 101 MiB in all is under
/// <see cref="ImageDecodeLimits.MaxTotalPixelBytes"/> (512 MiB), and the file is under
/// <see cref="ImageDecodeLimits.MaxInputBytes"/> (256 MiB). A single-page 100 MB image would also fit (one 5800 x 5800
/// RGB24 page is 96 MiB), but anything over 128 MiB per page or 256 MiB per file needs custom limits.
/// </para>
/// </remarks>
public sealed class LargeTiffToPdfConversionTests(ITestOutputHelper output) : IDisposable
{
    private const int PageCount = 4;
    private const int Width = 2600;   // ~8.67 in at 300 DPI
    private const int Height = 3400;  // ~11.33 in at 300 DPI
    private const double Dpi = 300;
    private const long MinimumTiffBytes = 100L * 1024 * 1024; // at least 100 MiB on disk

    private readonly string _directory = Directory.CreateTempSubdirectory("docunet-large-tiff-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: a leftover temp directory must not fail the test run.
        }
    }

    [Fact]
    [Trait("Category", "Performance")]
    public void Hundred_Megabyte_Tiff_Converts_To_Pdf_With_Default_Limits()
    {
        string tiffPath = Path.Combine(_directory, "large-input.tif");
        string pdfPath = Path.Combine(_directory, "large-output.pdf");

        // 1. Generate the TIFF (timed separately). Pages are produced lazily, so only one is in memory at a time.
        var generation = Stopwatch.StartNew();
        var pages = Enumerable.Range(0, PageCount)
            .Select(i => DocumentPage.FromVector(Width * 72 / Dpi, Height * 72 / Dpi, _ => ScanLikePage(i)))
            .ToList();
        using (FileStream tiffStream = File.Create(tiffPath))
        {
            new TiffCodec(compression: TiffCompression.None).Encode(new Document(pages), tiffStream);
        }

        generation.Stop();
        long tiffBytes = new FileInfo(tiffPath).Length;
        Assert.True(tiffBytes >= MinimumTiffBytes, $"The generated TIFF is only {tiffBytes} bytes.");

        // 2. Convert TIFF -> PDF through the default registry (default ImageDecodeLimits, lossless Flate images).
        CodecRegistry registry = Registry();
        Process process = Process.GetCurrentProcess();
        process.Refresh();
        long peakBeforeConversion = process.PeakWorkingSet64;
        long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        // Equivalent to registry.Convert(input, output, DocumentFormat.Pdf), split to time decode and encode apart.
        var conversion = Stopwatch.StartNew();
        TimeSpan decodeTime;
        using (FileStream input = File.OpenRead(tiffPath))
        using (FileStream pdfStream = File.Create(pdfPath))
        {
            // Pages are decoded lazily from the file stream; disposing the document releases the decoder.
            using Document tiff = registry.Decode(input);
            decodeTime = conversion.Elapsed;
            Assert.Equal(DocumentFormat.Tiff, tiff.SourceFormat);
            Assert.Equal(PageCount, tiff.PageCount);
            registry.Encode(tiff, DocumentFormat.Pdf, pdfStream);
        }

        conversion.Stop();
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
        process.Refresh();
        long peakAfterConversion = process.PeakWorkingSet64;
        long pdfBytes = new FileInfo(pdfPath).Length;

        // 3. Verify the PDF: non-empty, %PDF- header, re-opens with the expected pages and page sizes.
        Assert.True(pdfBytes > 0);
        byte[] header = new byte[5];
        using (FileStream check = File.OpenRead(pdfPath))
        {
            check.ReadExactly(header);
        }

        Assert.Equal("%PDF-"u8.ToArray(), header);

        var verification = Stopwatch.StartNew();
        using FileStream reopened = File.OpenRead(pdfPath);
        using Document pdf = new PdfCodec().Decode(reopened);

        Assert.Equal(PageCount, pdf.PageCount);
        foreach (DocumentPage page in pdf.Pages)
        {
            Assert.Equal(Width * 72 / Dpi, page.WidthPoints, 3);
            Assert.Equal(Height * 72 / Dpi, page.HeightPoints, 3);
        }

        // Spot-check one page losslessly round-trips at its native resolution.
        RasterImage lastPage = pdf.Pages[PageCount - 1].RenderToRaster();
        AssertPixelsEqual(ScanLikePage(PageCount - 1), lastPage);
        verification.Stop();

        // 4. Convert the PDF back: to a multi-page TIFF on a forward-only output, and to one PNG per page. The PDF is
        //    read in place from the file stream (large image streams are not cached between pages), and the TIFF is
        //    written page by page, so memory stays bounded by one page.
        string backPath = Path.Combine(_directory, "round-trip.tif");
        process.Refresh();
        long peakBeforeBack = process.PeakWorkingSet64;
        long allocatedBeforeBack = GC.GetTotalAllocatedBytes(precise: true);
        var pdfToTiff = Stopwatch.StartNew();
        using (FileStream pdfInput = File.OpenRead(pdfPath))
        using (FileStream tiffFile = File.Create(backPath))
        using (var forwardOnly = new ForwardOnlyStream(tiffFile, readable: false))
        {
            registry.Convert(pdfInput, forwardOnly, DocumentFormat.Tiff);
        }

        pdfToTiff.Stop();
        long allocatedPdfToTiff = GC.GetTotalAllocatedBytes(precise: true) - allocatedBeforeBack;
        long backBytes = new FileInfo(backPath).Length;

        var pdfToPng = Stopwatch.StartNew();
        long pngBytes = 0;
        using (FileStream pdfInput = File.OpenRead(pdfPath))
        using (Document pdfPages = registry.Decode(pdfInput))
        {
            for (int i = 0; i < pdfPages.PageCount; i++)
            {
                string pngPath = Path.Combine(_directory, $"page-{i + 1}.png");
                using (FileStream pngFile = File.Create(pngPath))
                {
                    registry.Encode(new Document([pdfPages.Pages[i]]), DocumentFormat.Png, pngFile);
                }

                pngBytes += new FileInfo(pngPath).Length;
            }
        }

        pdfToPng.Stop();

        using (FileStream tiffCheck = File.OpenRead(backPath))
        using (Document roundTrip = registry.Decode(tiffCheck))
        {
            Assert.Equal(PageCount, roundTrip.PageCount);
            AssertPixelsEqual(ScanLikePage(0), roundTrip.Pages[0].RenderToRaster());
        }

        process.Refresh();
        output.WriteLine($"Configuration:     {(IsOptimized() ? "Release (optimized)" : "Debug (unoptimized)")}");
        output.WriteLine($"Input TIFF:        {tiffBytes:N0} bytes ({tiffBytes / 1e6:F2} MB, {Mb(tiffBytes):F2} MiB), {PageCount} pages, {Width} x {Height} px @ {Dpi} DPI, RGB24, uncompressed");
        output.WriteLine($"Output PDF:        {pdfBytes:N0} bytes ({pdfBytes / 1e6:F2} MB, {Mb(pdfBytes):F2} MiB), {pdf.PageCount} pages, ratio {(double)pdfBytes / tiffBytes:P1}");
        output.WriteLine($"TIFF generation:   {generation.Elapsed.TotalMilliseconds:F0} ms");
        output.WriteLine($"TIFF -> PDF:       {conversion.Elapsed.TotalMilliseconds:F0} ms ({tiffBytes / 1e6 / conversion.Elapsed.TotalSeconds:F1} MB/s)");
        output.WriteLine($"  TIFF decode:     {decodeTime.TotalMilliseconds:F0} ms");
        output.WriteLine($"  PDF encode+save: {(conversion.Elapsed - decodeTime).TotalMilliseconds:F0} ms");
        output.WriteLine($"PDF verification:  {verification.Elapsed.TotalMilliseconds:F0} ms");
        output.WriteLine($"Managed allocated during conversion: {Mb(allocated):F1} MiB");
        output.WriteLine($"PDF -> TIFF:       {pdfToTiff.Elapsed.TotalMilliseconds:F0} ms (forward-only output, {backBytes:N0} bytes, {Mb(allocatedPdfToTiff):F1} MiB allocated)");
        output.WriteLine($"PDF -> PNG pages:  {pdfToPng.Elapsed.TotalMilliseconds:F0} ms ({PageCount} files, {pngBytes:N0} bytes)");
        output.WriteLine($"Process peak working set: {Mb(process.PeakWorkingSet64):F1} MiB");
        output.WriteLine($"  before conversion (after TIFF generation): {Mb(peakBeforeConversion):F1} MiB");
        output.WriteLine($"  after conversion:                          {Mb(peakAfterConversion):F1} MiB");
        output.WriteLine($"  before PDF -> TIFF/PNG:                    {Mb(peakBeforeBack):F1} MiB");
    }

    /// <summary>
    /// A deterministic page that compresses like a photo/scan: smooth gradients with low-amplitude noise, plus
    /// dark "text" bars on a light background in the upper half.
    /// </summary>
    private static RasterImage ScanLikePage(int pageIndex)
    {
        var image = new RasterImage(Width, Height, PixelFormat.Rgb24, Dpi, Dpi);
        uint state = 0x9E3779B9u ^ (uint)(pageIndex * 7919 + 1);
        for (int y = 0; y < Height; y++)
        {
            Span<byte> row = image.GetRowSpan(y);
            bool textBand = y < Height / 2 && (y / 40) % 2 == 0 && y % 40 < 24;
            for (int x = 0; x < Width; x++)
            {
                state ^= state << 13;
                state ^= state >> 17;
                state ^= state << 5;
                int noise = (int)(state & 7) - 4;
                int offset = x * 3;
                if (y < Height / 2)
                {
                    bool ink = textBand && x > 150 && x < Width - 150 && (x / 18) % 5 != 0;
                    byte paper = (byte)Math.Clamp(240 + noise, 0, 255);
                    byte value = ink ? (byte)Math.Clamp(30 + noise, 0, 255) : paper;
                    row[offset] = value;
                    row[offset + 1] = value;
                    row[offset + 2] = value;
                }
                else
                {
                    row[offset] = (byte)Math.Clamp((x * 255 / Width) + noise, 0, 255);
                    row[offset + 1] = (byte)Math.Clamp((y * 255 / Height) + noise, 0, 255);
                    row[offset + 2] = (byte)Math.Clamp(((x + y + pageIndex * 300) % 256) + noise, 0, 255);
                }
            }
        }

        return image;
    }

    private static double Mb(long bytes) => bytes / (1024.0 * 1024.0);

    private static bool IsOptimized() =>
        typeof(PdfCodec).Assembly.GetCustomAttributes(typeof(DebuggableAttribute), false)
            .OfType<DebuggableAttribute>()
            .All(a => !a.IsJITOptimizerDisabled);
}
