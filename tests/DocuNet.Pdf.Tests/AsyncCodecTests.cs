using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Imaging.Bmp;
using DocuNet.Imaging.Gif;
using DocuNet.Imaging.Jpeg;
using DocuNet.Imaging.Png;
using DocuNet.Imaging.Tiff;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// The asynchronous codec API end to end, with inputs and outputs that throw on every synchronous operation (like
/// ASP.NET Core bodies with <c>AllowSynchronousIO = false</c>): results must match the synchronous API byte for byte,
/// large inputs must spill asynchronously and clean up, and cancellation must leave no temporary files behind.
/// </summary>
public sealed class AsyncCodecTests
{
    /// <summary>Uncompressed RGB noise of this size is just over the 4 MiB in-memory threshold for non-seekable inputs.</summary>
    private const int LargeWidth = 1400;
    private const int LargeHeight = 1100;

    private const int SpillThreshold = 4 * 1024 * 1024;

    [Fact]
    public async Task Multi_Page_Tiff_To_Pdf_Is_Byte_Identical_To_Sync_Convert()
    {
        byte[] tiff = Encode(new TiffCodec(), new Document(ThreePages().Select(DocumentPage.FromRaster)));
        byte[] expected = Convert(Registry(), tiff, DocumentFormat.Pdf);

        byte[] actual = await ConvertAsyncOnly(tiff, DocumentFormat.Pdf);

        Assert.Equal(expected, actual);
        using Document decoded = Decode(new PdfCodec(), actual);
        Assert.Equal(3, decoded.PageCount);
    }

    [Fact]
    public async Task Multi_Page_Pdf_To_Tiff_Round_Trips_And_Matches_Sync_Convert()
    {
        RasterImage[] pages = ThreePages();
        byte[] tiff = Encode(new TiffCodec(), new Document(pages.Select(DocumentPage.FromRaster)));
        byte[] pdf = Convert(Registry(), tiff, DocumentFormat.Pdf);
        byte[] expected = Convert(Registry(), pdf, DocumentFormat.Tiff);

        byte[] actual = await ConvertAsyncOnly(pdf, DocumentFormat.Tiff);

        Assert.Equal(expected, actual);
        using Document decoded = Decode(new TiffCodec(), actual);
        Assert.Equal(pages.Length, decoded.PageCount);
        for (int i = 0; i < pages.Length; i++)
        {
            // Image-only PDF pages render losslessly at their native resolution.
            AssertPixelsEqual(pages[i], decoded.Pages[i].RenderToRaster());
        }
    }

    public static TheoryData<DocumentFormat, DocumentFormat> SingleImageConversions => new()
    {
        { DocumentFormat.Tiff, DocumentFormat.Png },
        { DocumentFormat.Png, DocumentFormat.Pdf },
        { DocumentFormat.Jpeg, DocumentFormat.Pdf },
        { DocumentFormat.Bmp, DocumentFormat.Pdf },
        { DocumentFormat.Pdf, DocumentFormat.Png },
        { DocumentFormat.Pdf, DocumentFormat.Jpeg },
        { DocumentFormat.Pdf, DocumentFormat.Bmp },
        { DocumentFormat.Png, DocumentFormat.Tiff },
        { DocumentFormat.Bmp, DocumentFormat.Jpeg },
        { DocumentFormat.Gif, DocumentFormat.Pdf },
        { DocumentFormat.Pdf, DocumentFormat.Gif },
        { DocumentFormat.Tiff, DocumentFormat.Gif },
    };

    [Theory]
    [MemberData(nameof(SingleImageConversions))]
    public async Task Conversion_On_Async_Only_Streams_Matches_Sync_Convert(DocumentFormat from, DocumentFormat to)
    {
        byte[] input = Source(from);
        byte[] expected = Convert(Registry(), input, to);

        byte[] actual = await ConvertAsyncOnly(input, to);

        Assert.Equal(expected, actual);
        Assert.Equal(to, Registry().DetectFormat(actual));
    }

    [Fact]
    public async Task Codec_DecodeAsync_And_EncodeAsync_Never_Use_Synchronous_IO()
    {
        RasterImage image = Pattern(23, 19, PixelFormat.Rgb24, 96, 96);
        IFormatCodec[] codecs = [new PngCodec(), new JpegCodec(), new BmpCodec(), new TiffCodec(), new GifCodec(), new PdfCodec()];
        foreach (IFormatCodec codec in codecs)
        {
            await using AsyncOnlyStream output = AsyncOnlyStream.ForWriting();
            await codec.EncodeAsync(Document.FromRaster(image), output);
            Assert.True(output.AsyncFlushes > 0, $"{codec.Format}: the output should be flushed asynchronously");
            Assert.Equal(Encode(codec, Document.FromRaster(image)), output.ToArray());

            await using AsyncOnlyStream input = AsyncOnlyStream.ForReading(output.ToArray());
            using Document decoded = await codec.DecodeAsync(input);
            Assert.Equal(codec.Format, decoded.SourceFormat);
            RasterImage rendered = Assert.Single(decoded.Pages).RenderToRaster(96);
            Assert.Equal((image.Width, image.Height), (rendered.Width, rendered.Height));
        }
    }

    [Fact]
    public async Task Large_Non_Seekable_Tiff_Spills_Asynchronously_And_Is_Deleted_On_Dispose()
    {
        RasterImage page = Noise(LargeWidth, LargeHeight, seed: 1);
        byte[] tiff = Encode(new TiffCodec(compression: TiffCompression.None), Document.FromRaster(page));
        Assert.True(tiff.Length > SpillThreshold);

        var spills = new List<string>();
        TiffByteSource.TestTempFileCreated.Value = spills.Add;

        Document document;
        await using (AsyncOnlyStream input = AsyncOnlyStream.ForReading(tiff))
        {
            document = await Registry().DecodeAsync(input);
        }

        try
        {
            string spill = Assert.Single(spills);
            Assert.True(File.Exists(spill));
            AssertPixelsEqual(page, Assert.Single(document.Pages).RenderToRaster());
        }
        finally
        {
            document.Dispose();
        }

        Assert.False(File.Exists(spills[0]), "the spill file must be deleted when the document is disposed");
    }

    [Fact]
    public async Task Large_Non_Seekable_Pdf_Spills_Asynchronously_And_Is_Deleted_On_Dispose()
    {
        RasterImage page = Noise(LargeWidth, LargeHeight, seed: 2);
        byte[] pdf = LargePdf(page);

        var spills = new List<string>();
        PdfStreamBackend.TestTempFileCreated.Value = spills.Add;

        Document document;
        await using (AsyncOnlyStream input = AsyncOnlyStream.ForReading(pdf))
        {
            document = await Registry().DecodeAsync(input);
        }

        try
        {
            string spill = Assert.Single(spills);
            Assert.True(File.Exists(spill));
            AssertPixelsEqual(page, Assert.Single(document.Pages).RenderToRaster());
        }
        finally
        {
            document.Dispose();
        }

        Assert.False(File.Exists(spills[0]), "the spill file must be deleted when the document is disposed");
    }

    [Fact]
    public async Task Large_Non_Seekable_Conversions_Clean_Up_Their_Spill_Files()
    {
        RasterImage page = Noise(LargeWidth, LargeHeight, seed: 3);
        byte[] tiff = Encode(new TiffCodec(compression: TiffCompression.None), Document.FromRaster(page));
        byte[] pdf = LargePdf(page);

        var spills = new List<string>();
        TiffByteSource.TestTempFileCreated.Value = spills.Add;
        PdfStreamBackend.TestTempFileCreated.Value = spills.Add;

        byte[] tiffToPdf = await ConvertAsyncOnly(tiff, DocumentFormat.Pdf);
        byte[] pdfToTiff = await ConvertAsyncOnly(pdf, DocumentFormat.Tiff);

        Assert.Equal(2, spills.Count);
        Assert.DoesNotContain(spills, File.Exists);
        Assert.Equal(Convert(Registry(), tiff, DocumentFormat.Pdf), tiffToPdf);
        using Document decoded = Decode(new TiffCodec(), pdfToTiff);
        AssertPixelsEqual(page, Assert.Single(decoded.Pages).RenderToRaster());
    }

    [Theory]
    [InlineData(DocumentFormat.Tiff)]
    [InlineData(DocumentFormat.Pdf)]
    [InlineData(DocumentFormat.Png)]
    public async Task Pre_Cancelled_Token_Throws_Without_Touching_The_Streams(DocumentFormat target)
    {
        byte[] tiff = Encode(new TiffCodec(), new Document(ThreePages().Select(DocumentPage.FromRaster)));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await using AsyncOnlyStream input = AsyncOnlyStream.ForReading(tiff);
        await using AsyncOnlyStream output = AsyncOnlyStream.ForWriting();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Registry().ConvertAsync(input, output, target, cancellationToken: cts.Token));

        Assert.Equal(0, input.Transferred);
        Assert.Equal(0, output.Transferred);

        using Document document = Decode(new TiffCodec(), tiff);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Registry().EncodeAsync(document, target, output, cancellationToken: cts.Token));
        Assert.Equal(0, output.Transferred);
    }

    [Fact]
    public async Task Cancelling_While_A_Tiff_Spills_Deletes_The_Partial_Spill_File()
    {
        byte[] tiff = Encode(new TiffCodec(compression: TiffCompression.None), Document.FromRaster(Noise(LargeWidth, LargeHeight, seed: 4)));
        var spills = new List<string>();
        TiffByteSource.TestTempFileCreated.Value = spills.Add;

        using var cts = new CancellationTokenSource();
        await using AsyncOnlyStream input = AsyncOnlyStream.ForReading(tiff, cts, SpillThreshold + 100_000);
        await using AsyncOnlyStream output = AsyncOnlyStream.ForWriting();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Registry().ConvertAsync(input, output, DocumentFormat.Pdf, cancellationToken: cts.Token));

        string spill = Assert.Single(spills);
        Assert.False(File.Exists(spill), "the partial spill file must be deleted when the copy is cancelled");
        Assert.True(input.Transferred < tiff.Length, "the copy should have stopped early");
        Assert.Equal(0, output.Transferred);
    }

    [Fact]
    public async Task Cancelling_While_A_Pdf_Spills_Deletes_The_Partial_Spill_File()
    {
        byte[] pdf = LargePdf(Noise(LargeWidth, LargeHeight, seed: 5));
        var spills = new List<string>();
        PdfStreamBackend.TestTempFileCreated.Value = spills.Add;

        using var cts = new CancellationTokenSource();
        await using AsyncOnlyStream input = AsyncOnlyStream.ForReading(pdf, cts, SpillThreshold + 100_000);
        await using AsyncOnlyStream output = AsyncOnlyStream.ForWriting();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Registry().ConvertAsync(input, output, DocumentFormat.Tiff, cancellationToken: cts.Token));

        string spill = Assert.Single(spills);
        Assert.False(File.Exists(spill), "the partial spill file must be deleted when the copy is cancelled");
        Assert.Equal(0, output.Transferred);
    }

    [Theory]
    [InlineData(DocumentFormat.Pdf)]
    [InlineData(DocumentFormat.Tiff)]
    public async Task Cancelling_While_Encoding_Stops_Between_Pages(DocumentFormat target)
    {
        const int pageCount = 6;
        int rendered = 0;
        var pages = Enumerable.Range(0, pageCount).Select(i => DocumentPage.FromVector(72, 72, _ =>
        {
            Interlocked.Increment(ref rendered);
            return Pattern(64, 64, PixelFormat.Rgb24);
        }));
        using var document = new Document(pages, DocumentFormat.Unknown);

        using var cts = new CancellationTokenSource();

        // Cancel as soon as the first bytes of page data reach the output (the header comes first).
        await using AsyncOnlyStream output = AsyncOnlyStream.ForWriting(cts, cancelAfterBytes: 64);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Registry().EncodeAsync(document, target, output, new EncodeOptions { RenderDpi = 72 }, cts.Token));

        Assert.InRange(rendered, 1, pageCount - 1);
    }

    [Trait("Category", "Timing")] // GC- or scheduling-sensitive; filter with --filter "Category!=Timing" on noisy machines
    [Theory]
    [InlineData(DocumentFormat.Pdf)]
    [InlineData(DocumentFormat.Tiff)]
    public async Task Async_Encode_Drops_Each_Page_Raster_Before_Rendering_The_Next(DocumentFormat target)
    {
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

        using var document = new Document(pages, DocumentFormat.Unknown);
        await using AsyncOnlyStream output = AsyncOnlyStream.ForWriting();
        await Registry().EncodeAsync(document, target, output, new EncodeOptions { RenderDpi = 72 });

        Assert.Empty(stillAlive);
        using Document decoded = await Registry().DecodeAsync(new MemoryStream(output.ToArray(), writable: false));
        Assert.Equal(pageCount, decoded.PageCount);
    }

    [Fact]
    public async Task ConvertAsync_Rejects_The_Same_Stream_As_Input_And_Output()
    {
        byte[] tiff = Encode(new TiffCodec(), Document.FromRaster(Pattern(16, 16, PixelFormat.Rgb24)));
        using var stream = new MemoryStream(tiff, writable: false);

        await Assert.ThrowsAsync<ArgumentException>(() => Registry().ConvertAsync(stream, stream, DocumentFormat.Pdf));
        Assert.Equal(0, stream.Position); // rejected before anything was read
        await Assert.ThrowsAsync<ArgumentNullException>(() => Registry().ConvertAsync(null!, stream, DocumentFormat.Pdf));
        await Assert.ThrowsAsync<ArgumentNullException>(() => Registry().ConvertAsync(stream, null!, DocumentFormat.Pdf));
    }

    [Fact]
    public async Task Seekable_Input_Is_Rewound_After_Async_Sniffing()
    {
        RasterImage[] pages = ThreePages();
        byte[] tiff = Encode(new TiffCodec(), new Document(pages.Select(DocumentPage.FromRaster)));
        byte[] prefix = [.. "junk"u8];
        using var input = new MemoryStream([.. prefix, .. tiff], writable: false) { Position = prefix.Length };

        using Document document = await Registry().DecodeAsync(input);
        Assert.Equal(DocumentFormat.Tiff, document.SourceFormat);
        for (int i = 0; i < pages.Length; i++)
        {
            AssertPixelsEqual(pages[i], document.Pages[i].RenderToRaster());
        }
    }

    [Fact]
    public async Task Pdf_Builder_SaveAsync_Matches_Save()
    {
        var builder = new PdfDocumentBuilder { Title = "Async", CreationDate = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero) };
        builder.AddImagePage(Pattern(20, 10, PixelFormat.Rgba32));
        builder.AddTextPage("Hello async world");
        builder.AddImagePage(Pattern(8, 30, PixelFormat.Gray8));

        await using AsyncOnlyStream output = AsyncOnlyStream.ForWriting();
        await builder.SaveAsync(output);

        Assert.Equal(builder.ToArray(), output.ToArray());
        Assert.True(output.AsyncFlushes > 0);
        await Assert.ThrowsAsync<InvalidOperationException>(() => new PdfDocumentBuilder().SaveAsync(output));
    }

    [Fact]
    public async Task Pdf_Writer_Async_Methods_Match_The_Sync_Writer()
    {
        byte[] expected = WriteSampleSynchronously();

        await using AsyncOnlyStream output = AsyncOnlyStream.ForWriting();
        PdfWriter writer = await PdfWriter.CreateAsync(output);
        Assert.Equal(15, output.Transferred); // the header is written asynchronously straight away
        PdfIndirectReference pages = writer.Allocate();
        PdfIndirectReference root = await writer.WriteObjectAsync(D(("Type", N("Catalog")), ("Pages", pages)));
        PdfIndirectReference page = await writer.WriteObjectAsync(D(("Type", N("Page")), ("Parent", pages), ("MediaBox", A(I(0), I(0), I(10), I(10)))));
        await writer.WriteObjectAsync(pages, D(("Type", N("Pages")), ("Kids", A(page)), ("Count", I(1))));
        await writer.FinishAsync(root);

        Assert.True(writer.IsFinished);
        Assert.Equal(expected, output.ToArray());
    }

    [Fact]
    public async Task Pdf_Writer_Cancelled_Before_Writing_Keeps_Its_Queue()
    {
        await using AsyncOnlyStream output = AsyncOnlyStream.ForWriting();
        PdfWriter writer = await PdfWriter.CreateAsync(output);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        PdfIndirectReference pages = writer.Allocate();
#pragma warning disable S6966 // deliberately synchronous: on a CreateAsync writer it only queues the bytes
        writer.WriteObject(pages, D(("Type", N("Pages")), ("Kids", A()), ("Count", I(0))));
#pragma warning restore S6966
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writer.FlushAsync(cts.Token).AsTask());
        Assert.False(writer.IsFaulted);

        PdfIndirectReference root = await writer.WriteObjectAsync(D(("Type", N("Catalog")), ("Pages", pages)));
        await writer.FinishAsync(root);
        using PdfDocument document = PdfDocument.Open(output.ToArray());
        Assert.Equal(0, document.PageCount);
    }

    public static TheoryData<DocumentFormat, DocumentFormat> SeekableAsyncOnlyConversions => new()
    {
        { DocumentFormat.Tiff, DocumentFormat.Pdf },
        { DocumentFormat.Tiff, DocumentFormat.Png },
        { DocumentFormat.Pdf, DocumentFormat.Tiff },
        { DocumentFormat.Pdf, DocumentFormat.Png },
    };

    [Theory]
    [MemberData(nameof(SeekableAsyncOnlyConversions))]
    public async Task Seekable_Async_Only_Input_Is_Never_Read_Synchronously(DocumentFormat from, DocumentFormat to)
    {
        byte[] input = from == DocumentFormat.Tiff
            ? Encode(new TiffCodec(), new Document(ThreePages().Select(DocumentPage.FromRaster)))
            : new PdfDocumentBuilder().AddImagePage(ThreePages()[0]).AddImagePage(ThreePages()[1]).ToArray();
        int expectedPages = from == DocumentFormat.Tiff ? 3 : 2;

        // DecodeAsync, then render every page after the call returns (the lazily decoded codecs read pages later).
        await using (AsyncOnlyStream seekable = AsyncOnlyStream.ForSeekableReading(input))
        {
            using Document document = await Registry().DecodeAsync(seekable);
            Assert.Equal(expectedPages, document.PageCount);
            foreach (DocumentPage page in document.Pages)
            {
                Assert.True(page.RenderToRaster().Width > 0);
            }

            Assert.Equal(0, seekable.SyncReadAttempts);
        }

        // ConvertAsync must match the synchronous conversion of the same bytes.
        await using AsyncOnlyStream source = AsyncOnlyStream.ForSeekableReading(input);
        await using AsyncOnlyStream output = AsyncOnlyStream.ForWriting();
        await Registry().ConvertAsync(source, output, to);
        Assert.Equal(0, source.SyncReadAttempts);
        Assert.Equal(Convert(Registry(), input, to), output.ToArray());
    }

    [Fact]
    public async Task Seekable_Async_Only_Input_Over_The_Limit_Is_Rejected_Before_Copying()
    {
        byte[] tiff = Encode(new TiffCodec(), Document.FromRaster(Pattern(16, 16, PixelFormat.Rgb24)));
        byte[] pdf = new PdfDocumentBuilder().AddImagePage(Pattern(16, 16, PixelFormat.Rgb24)).ToArray();
        var limits = new ImageDecodeLimits { MaxInputBytes = 64 };

        await using AsyncOnlyStream tiffInput = AsyncOnlyStream.ForSeekableReading(tiff);
        ImageCodecException tiffError = await Assert.ThrowsAsync<ImageCodecException>(
            () => new TiffCodec(limits).DecodeAsync(tiffInput).AsTask());
        Assert.True(tiffError.IsLimitExceeded);
        Assert.Equal(0, tiffInput.Transferred);

        await using AsyncOnlyStream pdfInput = AsyncOnlyStream.ForSeekableReading(pdf);
        ImageCodecException pdfError = await Assert.ThrowsAsync<ImageCodecException>(
            () => new PdfCodec(limits).DecodeAsync(pdfInput).AsTask());
        Assert.True(pdfError.IsLimitExceeded);
        Assert.Equal(0, pdfInput.Transferred);
    }

    [Fact]
    public async Task Io_Failure_Mid_Spill_Deletes_The_Tiff_And_Pdf_Spill_Files()
    {
        byte[] tiff = Encode(new TiffCodec(compression: TiffCompression.None), Document.FromRaster(Noise(LargeWidth, LargeHeight, seed: 6)));
        byte[] pdf = LargePdf(Noise(LargeWidth, LargeHeight, seed: 7));
        var spills = new List<string>();
        TiffByteSource.TestTempFileCreated.Value = spills.Add;
        PdfStreamBackend.TestTempFileCreated.Value = spills.Add;

        foreach (byte[] input in new[] { tiff, pdf })
        {
            await using AsyncOnlyStream failing = FailingInput(input, SpillThreshold + 100_000);
            await using AsyncOnlyStream output = AsyncOnlyStream.ForWriting();
            await Assert.ThrowsAsync<IOException>(() => Registry().ConvertAsync(failing, output, DocumentFormat.Png));
            Assert.Equal(0, output.Transferred);
        }

        Assert.Equal(2, spills.Count);
        Assert.DoesNotContain(spills, File.Exists);
    }

    [Theory]
    [InlineData(DocumentFormat.Tiff)]
    [InlineData(DocumentFormat.Pdf)]
    public async Task Parse_Failure_After_Spilling_Deletes_The_Spill_File(DocumentFormat format)
    {
        // A valid header followed by more than 4 MiB of bytes that are not a readable file of that format.
        byte[] junk = new byte[SpillThreshold + 200_000];
        new Random(8).NextBytes(junk);
        byte[] header = format == DocumentFormat.Tiff ? [(byte)'I', (byte)'I', 42, 0, 0xFF, 0xFF, 0xFF, 0x7F] : [.. "%PDF-1.4\n"u8];
        header.CopyTo(junk, 0);
        if (format == DocumentFormat.Pdf)
        {
            // No "startxref" or "obj" anywhere, so even lenient recovery finds nothing.
            for (int i = header.Length; i < junk.Length; i++)
            {
                junk[i] = (byte)('a' + (junk[i] % 26));
            }
        }

        var spills = new List<string>();
        TiffByteSource.TestTempFileCreated.Value = spills.Add;
        PdfStreamBackend.TestTempFileCreated.Value = spills.Add;

        await using AsyncOnlyStream input = AsyncOnlyStream.ForReading(junk);
        Exception error = await Assert.ThrowsAnyAsync<Exception>(() => Registry().DecodeAsync(input));
        Assert.True(error is ImageCodecException or PdfParseException, $"unexpected {error.GetType().Name}: {error.Message}");
        Assert.Equal(junk.Length, input.Transferred); // the whole input was copied before parsing failed

        string spill = Assert.Single(spills);
        Assert.False(File.Exists(spill), "the spill file must be deleted when parsing fails");
    }

#pragma warning disable S5034 // false positive: each lambda call returns a new ValueTask, consumed once by AsTask
    [Fact]
    public async Task Pdf_Writer_Rejects_Overlapping_Calls_While_An_Async_Write_Is_In_Flight()
    {
        var output = new GatedStream();
        PdfWriter writer = await PdfWriter.CreateAsync(output);
        PdfIndirectReference pages = writer.Allocate();

        output.CloseGate();
        ValueTask<PdfIndirectReference> pending = writer.WriteObjectAsync(D(("Type", N("Catalog")), ("Pages", pages)));
        Assert.False(pending.IsCompleted);
        int size = writer.Size;
        long position = writer.Position;

#pragma warning disable S6966 // deliberately synchronous: overlapping sync calls must be refused too
        Assert.Throws<InvalidOperationException>(() => writer.Allocate());
        Assert.Throws<InvalidOperationException>(() => writer.WriteObject(I(1)));
        Assert.Throws<InvalidOperationException>(() => writer.WriteObject(pages, D(("Type", N("Pages")))));
        Assert.Throws<InvalidOperationException>(() => writer.Finish(pages));
#pragma warning restore S6966
        await Assert.ThrowsAsync<InvalidOperationException>(() => writer.WriteObjectAsync(I(1)).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => writer.WriteObjectAsync(pages, D(("Type", N("Pages")))).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => writer.FlushAsync().AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => writer.FinishAsync(pages).AsTask());
        Assert.Equal((size, position), (writer.Size, writer.Position)); // nothing was committed by the refused calls

        output.OpenGate();
        PdfIndirectReference root = await pending;
        Assert.False(writer.IsFaulted);
        await writer.WriteObjectAsync(pages, D(("Type", N("Pages")), ("Kids", A()), ("Count", I(0))));
        await writer.FinishAsync(root);

        using PdfDocument document = PdfDocument.Open(output.ToArray());
        Assert.Equal(0, document.PageCount);
    }

    [Fact]
    public async Task Pdf_Writer_Faults_When_The_Output_Accepts_Part_Of_A_Write_Then_Throws()
    {
        var output = new GatedStream();
        PdfWriter writer = await PdfWriter.CreateAsync(output);
        PdfIndirectReference pages = writer.Allocate();
#pragma warning disable S6966 // deliberately synchronous: on a CreateAsync writer it only queues the bytes
        writer.WriteObject(D(("Filler", I(1))));
#pragma warning restore S6966

        output.AcceptThenFail(byteCount: 5);
        await Assert.ThrowsAsync<IOException>(() => writer.WriteObjectAsync(D(("Type", N("Catalog")), ("Pages", pages))).AsTask());

        Assert.True(writer.IsFaulted);
        long written = output.ToArray().Length;
        Assert.Throws<InvalidOperationException>(() => writer.Allocate());
        await Assert.ThrowsAsync<InvalidOperationException>(() => writer.FlushAsync().AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => writer.WriteObjectAsync(I(1)).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => writer.FinishAsync(pages).AsTask());
        Assert.Equal(written, output.ToArray().Length); // nothing half-written is retried
    }

    [Fact]
    public async Task Pdf_Writer_Cancelled_Mid_Write_Faults_And_Pre_Cancelled_Calls_Commit_Nothing()
    {
        await using AsyncOnlyStream output = AsyncOnlyStream.ForWriting();
        PdfWriter writer = await PdfWriter.CreateAsync(output);
        PdfIndirectReference pages = writer.Allocate();

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        int size = writer.Size;
        long position = writer.Position;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writer.WriteObjectAsync(I(1), cancelled.Token).AsTask());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writer.WriteObjectAsync(pages, I(1), cancelled.Token).AsTask());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writer.FinishAsync(pages, cancellationToken: cancelled.Token).AsTask());
        Assert.Equal((size, position), (writer.Size, writer.Position));
        Assert.False(writer.IsFinished);
        Assert.False(writer.IsFaulted);

        // Cancelled once the write to the output has started: the output may hold part of it, so the writer faults.
        var gated = new GatedStream();
        PdfWriter second = await PdfWriter.CreateAsync(gated);
        using var cts = new CancellationTokenSource();
        gated.CloseGate();
        Task write = second.WriteObjectAsync(I(1), cts.Token).AsTask();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write);
        Assert.True(second.IsFaulted);
        Assert.Throws<InvalidOperationException>(() => second.Allocate());
    }

#pragma warning restore S5034

    private static byte[] WriteSampleSynchronously()
    {
        using var output = new MemoryStream();
        var writer = new PdfWriter(output);
        PdfIndirectReference pages = writer.Allocate();
        PdfIndirectReference root = writer.WriteObject(D(("Type", N("Catalog")), ("Pages", pages)));
        PdfIndirectReference page = writer.WriteObject(D(("Type", N("Page")), ("Parent", pages), ("MediaBox", A(I(0), I(0), I(10), I(10)))));
        writer.WriteObject(pages, D(("Type", N("Pages")), ("Kids", A(page)), ("Count", I(1))));
        writer.Finish(root);
        return output.ToArray();
    }

    /// <summary>Converts <paramref name="input"/> with <see cref="CodecRegistry.ConvertAsync"/> between two async-only streams.</summary>
    private static async Task<byte[]> ConvertAsyncOnly(byte[] input, DocumentFormat target)
    {
        await using AsyncOnlyStream source = AsyncOnlyStream.ForReading(input);
        await using AsyncOnlyStream output = AsyncOnlyStream.ForWriting();
        await Registry().ConvertAsync(source, output, target);
        Assert.Equal(input.Length, source.Transferred);
        return output.ToArray();
    }

    private static byte[] Source(DocumentFormat format)
    {
        RasterImage image = Pattern(37, 21, PixelFormat.Rgb24, 150, 150);
        return format switch
        {
            DocumentFormat.Tiff => Encode(new TiffCodec(), Document.FromRaster(image)),
            DocumentFormat.Png => Encode(new PngCodec(), Document.FromRaster(image)),
            DocumentFormat.Jpeg => Encode(new JpegCodec(), Document.FromRaster(image)),
            DocumentFormat.Bmp => Encode(new BmpCodec(), Document.FromRaster(image)),
            DocumentFormat.Gif => Encode(new GifCodec(), Document.FromRaster(image)),
            DocumentFormat.Pdf => new PdfDocumentBuilder().AddImagePage(image).ToArray(),
            _ => throw new ArgumentOutOfRangeException(nameof(format)),
        };
    }

    /// <summary>A one-page PDF over the 4 MiB spill threshold (noise does not compress).</summary>
    private static byte[] LargePdf(RasterImage page)
    {
        byte[] pdf = new PdfDocumentBuilder().AddImagePage(page).ToArray();
        Assert.True(pdf.Length > SpillThreshold, $"the test PDF ({pdf.Length} bytes) must exceed the spill threshold");
        return pdf;
    }

    private static RasterImage[] ThreePages() =>
    [
        Pattern(31, 17, PixelFormat.Rgb24, 300, 300),
        Pattern(12, 40, PixelFormat.Gray8, 200, 100),
        Pattern(45, 9, PixelFormat.Mono1, 72, 72),
    ];

    private static AsyncOnlyStream FailingInput(byte[] data, long failAfterBytes)
    {
        AsyncOnlyStream stream = AsyncOnlyStream.ForReading(data);
        stream.FailAfterBytes = failAfterBytes;
        return stream;
    }

    /// <summary>
    /// A non-seekable, async-only output whose writes can be held at a gate (to keep a write in flight) or made to accept
    /// part of the next write and then throw <see cref="IOException"/>.
    /// </summary>
    private sealed class GatedStream : Stream
    {
        private readonly MemoryStream _inner = new();
        private TaskCompletionSource _gate = CompletedGate();
        private int _acceptThenFail = -1;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public void CloseGate() => _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void OpenGate() => _gate.TrySetResult();

        public void AcceptThenFail(int byteCount) => _acceptThenFail = byteCount;

        public byte[] ToArray() => _inner.ToArray();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await _gate.Task.WaitAsync(cancellationToken);
            if (_acceptThenFail >= 0)
            {
                _inner.Write(buffer.Span[..Math.Min(_acceptThenFail, buffer.Length)]);
                _acceptThenFail = -1;
                throw new IOException("Simulated connection reset after a partial write.");
            }

            _inner.Write(buffer.Span);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override Task FlushAsync(CancellationToken cancellationToken) => _gate.Task.WaitAsync(cancellationToken);

        public override void Flush() => throw new NotSupportedException("sync flush");

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException("sync write");

        private static TaskCompletionSource CompletedGate()
        {
            var gate = new TaskCompletionSource();
            gate.SetResult();
            return gate;
        }
    }

    private static RasterImage Noise(int width, int height, int seed)
    {
        var image = new RasterImage(width, height, PixelFormat.Rgb24, 150, 150);
        new Random(seed).NextBytes(image.Data);
        return image;
    }
}
