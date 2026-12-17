using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Imaging.Bmp;
using DocuNet.Imaging.Jpeg;
using DocuNet.Imaging.Png;
using DocuNet.Imaging.Tiff;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;

#pragma warning disable S6966 // the tests deliberately run the synchronous and asynchronous APIs side by side

namespace DocuNet.Pdf.Tests;

/// <summary><c>Identify</c> for PDF files, and for every built-in format on async-only streams.</summary>
public sealed class PdfIdentifyTests
{
    public static TheoryData<string> Formats => ["png", "jpeg", "jpeg-progressive", "bmp", "tiff", "tiff-pages", "pdf"];

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task Async_Never_Reads_Synchronously(string name)
    {
        byte[] data = Sample(name);
        DocumentInfo expected = Registry().Identify(new MemoryStream(data));
        Assert.Equal(name is "tiff-pages" or "pdf" ? 2 : 1, expected.PageCount);

        await using AsyncOnlyStream forward = AsyncOnlyStream.ForReading(data);
        Assert.Equal(expected, await Registry().IdentifyAsync(forward));
        Assert.Equal(0, forward.SyncReadAttempts);

        await using AsyncOnlyStream seekable = AsyncOnlyStream.ForSeekableReading(data);
        Assert.Equal(expected, await Registry().IdentifyAsync(seekable));
        Assert.Equal(0, seekable.SyncReadAttempts);
        Assert.Equal(0, seekable.Position);

        Assert.Equal(expected, Registry().Identify(new ForwardOnlyStream(new MemoryStream(data), readable: true)));
    }

    [Fact]
    public async Task Reports_The_Page_Count_And_First_Page_Size()
    {
        byte[] pdf = new PdfDocumentBuilder()
            .AddTextPage("one", new PdfPageSize(300.5, 400))
            .AddTextPage("two", new PdfPageSize(200, 200))
            .AddTextPage("three", new PdfPageSize(200, 200))
            .ToArray();
        DocumentInfo expected = DocumentInfo.FromVector(DocumentFormat.Pdf, 300.5, 400, 3);

        Assert.Equal(expected, new PdfCodec().Identify(new MemoryStream(pdf)));
        Assert.Equal(expected, await new PdfCodec().IdentifyAsync(new MemoryStream(pdf)));
        Assert.Null(expected.PixelFormat);
    }

    [Fact]
    public void Reports_The_Visible_Rotated_Size_Like_Decode()
    {
        byte[] pdf = ImagePdfBytes(
            WriteGrayPixel,
            "",
            ("CropBox", A(I(10), I(20), I(90), I(50))),
            ("Rotate", I(90)));

        DocumentInfo info = new PdfCodec().Identify(new MemoryStream(pdf));

        Assert.Equal((30.0, 80.0), (info.WidthPoints, info.HeightPoints));
        Assert.Equal((30, 80, 72.0), (info.Width, info.Height, info.DpiX));
        using Document document = new PdfCodec().Decode(new MemoryStream(pdf));
        Assert.Equal((info.WidthPoints, info.HeightPoints), (document.Pages[0].WidthPoints, document.Pages[0].HeightPoints));
    }

    [Fact]
    public void Does_Not_Touch_Page_Content()
    {
        // The content stream names a filter that cannot be decoded; only rendering the page would notice.
        byte[] pdf = ImagePdfBytes(writer => writer.WriteObject(new PdfStream(
            D([.. ImageHeader(1000, 1000, N("DeviceRGB"), 8), ("Filter", N("FlateDecode"))]), new byte[] { 1, 2, 3 })));

        Assert.Equal((100, 100), (new PdfCodec().Identify(new MemoryStream(pdf)).Width, new PdfCodec().Identify(new MemoryStream(pdf)).Height));
    }

    [Fact]
    public async Task Rejects_Corrupt_Truncated_And_Empty_Files()
    {
        byte[] pdf = Sample("pdf");
        foreach (byte[] bad in new[] { pdf[..(pdf.Length / 2)], pdf[..20], [.. "%PDF-1.7\n"u8], EmptyPdf() })
        {
            Assert.Throws<PdfParseException>(() => new PdfCodec().Identify(new MemoryStream(bad)));
            await Assert.ThrowsAsync<PdfParseException>(async () => await new PdfCodec().IdentifyAsync(AsyncOnlyStream.ForReading(bad)));
        }
    }

    [Fact]
    public void Enforces_The_Page_And_Input_Limits()
    {
        byte[] pdf = Sample("pdf");

        Assert.Equal(2, new PdfCodec(new ImageDecodeLimits { MaxPages = 2 }).Identify(new MemoryStream(pdf)).PageCount);
        Assert.True(Assert.Throws<ImageCodecException>(
            () => new PdfCodec(new ImageDecodeLimits { MaxPages = 1 }).Identify(new MemoryStream(pdf))).IsLimitExceeded);
        Assert.True(Assert.Throws<ImageCodecException>(
            () => new PdfCodec(new ImageDecodeLimits { MaxInputBytes = pdf.Length - 1 }).Identify(new MemoryStream(pdf))).IsLimitExceeded);
    }

    [Fact]
    public async Task Async_Observes_Cancellation()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await new PdfCodec().IdentifyAsync(AsyncOnlyStream.ForReading(Sample("pdf")), cancelled.Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the page tree is missing, so lenient mode scans all objects for pages
    public void Page_Loading_Observes_Cancellation(bool orphanPages)
    {
        // Filler between the page objects makes each of them take a read of its own.
        const int PageCount = 12;
        byte[] pdf = SpreadOutPdf(PageCount, orphanPages);
        using var cancellation = new CancellationTokenSource();
        using var input = new CancellingStream(pdf, cancellation);
        using PdfDocument document = PdfDocument.OpenStreaming(input, new PdfOpenOptions { Lenient = orphanPages }, long.MaxValue);

        input.ReadsUntilCancel = 3;
        Assert.ThrowsAny<OperationCanceledException>(() => document.TryGetPages(int.MaxValue, out _, cancellation.Token));
        Assert.Equal(0, input.ReadsUntilCancel); // cancelled by the third read, and not read from again

        // The interrupted walk left no partial page list behind.
        Assert.True(document.TryGetPages(int.MaxValue, out IReadOnlyList<PdfPage> pages));
        Assert.Equal(PageCount, pages.Count);
    }

    private static byte[] SpreadOutPdf(int pageCount, bool orphanPages)
    {
        using var output = new MemoryStream();
        var writer = new PdfWriter(output);
        PdfIndirectReference catalog = writer.Allocate();
        PdfIndirectReference pages = writer.Allocate();
        var kids = new PdfObject[pageCount];
        for (int i = 0; i < pageCount; i++)
        {
            kids[i] = writer.WriteObject(D(("Type", N("Page")), ("Parent", pages), ("MediaBox", A(I(0), I(0), I(100), I(100)))));
            writer.WriteObject(new PdfStream(PdfDictionary.Empty, new byte[300_000]));
        }

        writer.WriteObject(pages, D(("Type", N("Pages")), ("Kids", A(orphanPages ? [] : kids)), ("Count", I(pageCount))));
        writer.WriteObject(catalog, D(("Type", N("Catalog")), ("Pages", pages)));
        writer.Finish(catalog);
        return output.ToArray();
    }

    private static PdfIndirectReference WriteGrayPixel(PdfWriter writer) =>
        writer.WriteObject(new PdfStream(D([.. ImageHeader(1, 1, N("DeviceGray"), 8)]), new byte[] { 128 }));

    private static byte[] EmptyPdf()
    {
        using var output = new MemoryStream();
        var writer = new PdfWriter(output);
        PdfIndirectReference pages = writer.WriteObject(D(("Type", N("Pages")), ("Kids", A()), ("Count", I(0))));
        writer.Finish(writer.WriteObject(D(("Type", N("Catalog")), ("Pages", pages))));
        return output.ToArray();
    }

    private static byte[] Sample(string name)
    {
        RasterImage image = Pattern(60, 40, PixelFormat.Rgb24, dpiX: 144, dpiY: 144);
        using var pages = new Document([DocumentPage.FromRaster(image), DocumentPage.FromRaster(Pattern(8, 8, PixelFormat.Gray8))]);
        return name switch
        {
            "png" => Encode(new PngCodec(), pages),
            "jpeg" => Encode(new JpegCodec(), pages),
            "jpeg-progressive" => Encode(new JpegCodec(encoderOptions: new JpegEncoderOptions { Progressive = true }), pages),
            "bmp" => Encode(new BmpCodec(), pages),
            "tiff" => Encode(new TiffCodec(), Document.FromRaster(image)),
            "tiff-pages" => Encode(new TiffCodec(), pages),
            _ => Encode(new PdfCodec(), pages),
        };
    }

    /// <summary>A seekable stream that, once armed, cancels a token with the given read; later reads go below zero.</summary>
    private sealed class CancellingStream(byte[] data, CancellationTokenSource cancellation) : MemoryStream(data, writable: false)
    {
        public int? ReadsUntilCancel { get; set; }

        public override int Read(byte[] buffer, int offset, int count) // MemoryStream's other overloads call this one
        {
            if (--ReadsUntilCancel == 0)
            {
                cancellation.Cancel();
            }

            return base.Read(buffer, offset, count);
        }
    }
}
