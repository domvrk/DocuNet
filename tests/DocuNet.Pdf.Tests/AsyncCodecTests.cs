using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Imaging.Bmp;
using DocuNet.Imaging.Gif;
using DocuNet.Imaging.Jpeg;
using DocuNet.Imaging.Png;
using DocuNet.Imaging.Tiff;
using DocuNet.Imaging.Webp;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// The asynchronous codec API end to end, with inputs and outputs that throw on every synchronous operation (like
/// ASP.NET Core bodies with <c>AllowSynchronousIO = false</c>): results must match the synchronous API byte for byte,
/// and cancellation must stop promptly. Spilling large inputs is covered by <see cref="SpillFileLifecycleTests"/>.
/// </summary>
public sealed class AsyncCodecTests
{
    private static readonly DocumentFormat[] Formats =
        [DocumentFormat.Tiff, DocumentFormat.Pdf, DocumentFormat.Png, DocumentFormat.Jpeg, DocumentFormat.Bmp, DocumentFormat.Gif, DocumentFormat.WebP];

    public static TheoryData<DocumentFormat, DocumentFormat, bool> Conversions()
    {
        var data = new TheoryData<DocumentFormat, DocumentFormat, bool>();
        foreach (DocumentFormat source in Formats)
        {
            foreach (DocumentFormat target in Formats.Where(target => target != source))
            {
                data.Add(source, target, false);
                data.Add(source, target, true);
            }
        }

        return data;
    }

    /// <summary>Every source, target and kind of input stream: three pages for the multi-page formats, one for the others.</summary>
    [Theory]
    [MemberData(nameof(Conversions))]
    public async Task ConvertAsync_Is_Byte_Identical_To_Convert(DocumentFormat source, DocumentFormat target, bool seekable)
    {
        RasterImage[] pages = SourcePages(source);
        byte[] input = Encode(CodecFor(source), new Document(pages.Select(DocumentPage.FromRaster)));
        byte[] expected = Convert(Registry(), input, target);

        await using AsyncOnlyStream stream = seekable ? AsyncOnlyStream.ForSeekableReading(input) : AsyncOnlyStream.ForReading(input);
        await using AsyncOnlyStream output = AsyncOnlyStream.ForWriting();
        await Registry().ConvertAsync(stream, output, target);

        Assert.Equal(0, stream.SyncReadAttempts);
        if (!seekable)
        {
            Assert.Equal(input.Length, stream.Transferred);
        }

        byte[] actual = output.ToArray();
        Assert.Equal(expected, actual);
        Assert.Equal(target, Registry().DetectFormat(actual));

        if (IsMultiPage(source) && IsMultiPage(target))
        {
            using Document decoded = Decode(CodecFor(target), actual);
            Assert.Equal(pages.Length, decoded.PageCount);
            for (int i = 0; i < pages.Length; i++)
            {
                // Image-only PDF pages render losslessly at their native resolution.
                AssertPixelsEqual(pages[i], decoded.Pages[i].RenderToRaster());
            }
        }
    }

    /// <summary>Pages decoded lazily are read after <c>DecodeAsync</c> returns, which must not need synchronous reads either.</summary>
    [Theory]
    [InlineData(DocumentFormat.Tiff)]
    [InlineData(DocumentFormat.Pdf)]
    public async Task Pages_Of_A_Seekable_Async_Only_Input_Render_Without_Synchronous_Reads(DocumentFormat format)
    {
        RasterImage[] pages = SourcePages(format);
        byte[] input = Encode(CodecFor(format), new Document(pages.Select(DocumentPage.FromRaster)));

        await using AsyncOnlyStream seekable = AsyncOnlyStream.ForSeekableReading(input);
        using Document document = await Registry().DecodeAsync(seekable);
        Assert.Equal(pages.Length, document.PageCount);
        for (int i = 0; i < pages.Length; i++)
        {
            AssertPixelsEqual(pages[i], document.Pages[i].RenderToRaster());
        }

        Assert.Equal(0, seekable.SyncReadAttempts);
    }

    /// <summary>The PDF counterpart is in <see cref="PdfOpenLimitsAndEncryptionTests"/>.</summary>
    [Fact]
    public async Task Seekable_Async_Only_Tiff_Over_The_Limit_Is_Rejected_Before_Copying()
    {
        byte[] tiff = Encode(new TiffCodec(), Document.FromRaster(Pattern(16, 16, PixelFormat.Rgb24)));
        var limits = new ImageDecodeLimits { MaxInputBytes = 64 };

        await using AsyncOnlyStream tiffInput = AsyncOnlyStream.ForSeekableReading(tiff);
        ImageCodecException tiffError = await Assert.ThrowsAsync<ImageCodecException>(
            () => new TiffCodec(limits).DecodeAsync(tiffInput).AsTask());
        Assert.True(tiffError.IsLimitExceeded);
        Assert.Equal(0, tiffInput.Transferred);
    }

    [Fact]
    public async Task Codec_DecodeAsync_And_EncodeAsync_Never_Use_Synchronous_IO()
    {
        RasterImage image = Pattern(23, 19, PixelFormat.Rgb24, 96, 96);
        IFormatCodec[] codecs = [new PngCodec(), new JpegCodec(), new BmpCodec(), new TiffCodec(), new GifCodec(), new WebpCodec(), new PdfCodec()];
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

    private static bool IsMultiPage(DocumentFormat format) => format is DocumentFormat.Tiff or DocumentFormat.Pdf;

    private static RasterImage[] SourcePages(DocumentFormat format) =>
        IsMultiPage(format) ? ThreePages() : [Pattern(37, 21, PixelFormat.Rgb24, 150, 150)];

    private static IFormatCodec CodecFor(DocumentFormat format)
    {
        Assert.True(Registry().TryGetCodec(format, out IFormatCodec codec));
        return codec;
    }

    private static RasterImage[] ThreePages() =>
    [
        Pattern(31, 17, PixelFormat.Rgb24, 300, 300),
        Pattern(12, 40, PixelFormat.Gray8, 200, 100),
        Pattern(45, 9, PixelFormat.Mono1, 72, 72),
    ];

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
}
