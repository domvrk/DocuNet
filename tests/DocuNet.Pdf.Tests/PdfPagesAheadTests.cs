using System.Buffers.Binary;
using System.Text;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Imaging.Tiff;
using DocuNet.Pdf.Filters;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;
using static DocuNet.Pdf.Tests.TestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// Writing several pages of a PDF at once (<see cref="PagesAhead{T}"/>) gives what rendering and writing one page after
/// another gives: the same bytes, errors and calls of application code.
/// </summary>
public sealed class PdfPagesAheadTests
{
    private const double Dpi = 60;

    public static TheoryData<string, bool> Documents
    {
        get
        {
            var data = new TheoryData<string, bool>();
            foreach (string name in new[]
            {
                "built", "repeated pages", "cyclic lengths", "01-minimal-uncompressed.pdf", "04-multipage-text-and-state.pdf", "05-embedded-images.pdf",
                "06-incremental-update.pdf", "07-xref-stream-pdf15.pdf",
            })
            {
                data.Add(name, false);
                data.Add(name, true);
            }

            data.Add("large images", false);
            data.Add("large JPEG images", false);
            data.Add("truncated", true);
            data.Add("wrong offsets", false);
            data.Add("wrong offsets", true);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Documents))]
    public async Task Output_Is_That_Of_Rendering_One_Page_After_Another(string name, bool lenient)
    {
        byte[] pdf = Load(name);
        var decoder = new PdfCodec(lenient);

        // The reference: pages rendered in order beforehand. Writers take raster pages one by one.
        var rasters = new List<RasterImage>();
        using (Document document = Decode(decoder, pdf))
        {
            rasters.AddRange(document.Pages.Select(page => page.RenderToRaster(Dpi)));
        }

        using var reference = new Document(rasters.Select(DocumentPage.FromRaster));
        foreach (IFormatCodec encoder in Encoders())
        {
            byte[] expected = Encode(encoder, reference);
            foreach (Func<byte[], Stream> open in Sources())
            {
                var capacity = new RenderCapacity(4, long.MaxValue);
                Assert.Equal(expected, EncodeNow(pdf, decoder, encoder, open, capacity));
                Assert.Equal(expected, await EncodeAheadAsync(pdf, decoder, encoder, open, capacity));
                AssertIdle(capacity);
            }
        }
    }

    [Fact]
    public void Rotated_And_Flipped_Pages_Give_The_Same_Output()
    {
        byte[] pdf = BuiltPdf();
        var encoder = new TiffCodec(compression: TiffCompression.Deflate);
        foreach (Func<Document, Document> change in new Func<Document, Document>[]
        {
            d => d.Rotate(RotationAngle.Clockwise90),
            d => d.Flip(FlipMode.Vertical).AutoOrient(),
            d => d.RotatePage(3, RotationAngle.Clockwise180),
        })
        {
            using Document document = Decode(new PdfCodec(), pdf);
            Document changed = change(document);
            Assert.All(changed.Pages, page => Assert.NotNull(page.Concurrency));
            byte[] expected = Encode(encoder, new Document(changed.Pages.Select(page => DocumentPage.FromRaster(page.RenderToRaster(Dpi)))));

            using IDisposable scope = Use(new RenderCapacity(4, long.MaxValue));
            Assert.Equal(expected, Encode(encoder, changed, new EncodeOptions { RenderDpi = Dpi }));
        }
    }

    [Fact]
    public async Task Transforms_Run_In_Order_On_The_Calling_Thread()
    {
        var calls = new List<int>();
        var images = new List<(RasterImage Image, byte[] Pixels)>();
        using Document document = Decode(new PdfCodec(), BuiltPdf());
        using Document all = document.Transform(Record);
        using Document one = document.TransformPage(document.PageCount - 1, Record);
        foreach (Document changed in new[] { all, one })
        {
            foreach (IFormatCodec encoder in new IFormatCodec[] { new TiffCodec(), new PdfCodec() })
            {
                int expectedCalls = changed == all ? document.PageCount : 1;
                int thread = Environment.CurrentManagedThreadId;
                using (Use(new RenderCapacity(4, long.MaxValue)))
                {
                    Encode(encoder, changed, new EncodeOptions { RenderDpi = Dpi });
                    Assert.Equal(Enumerable.Repeat(thread, expectedCalls), calls);
                    calls.Clear();

                    ValueTask encoding = encoder.EncodeAsync(changed, new MemoryStream(), new EncodeOptions { RenderDpi = Dpi });
                    Assert.Equal(Enumerable.Repeat(thread, expectedCalls), calls);
                    calls.Clear();
                    await encoding;
                }
            }
        }

        Assert.All(images, image => Assert.True(image.Image.ReadOnlyData.SequenceEqual(image.Pixels), "an image the application kept has changed"));

        RasterImage Record(RasterImage image)
        {
            images.Add((image, image.ReadOnlyData.ToArray()));
            calls.Add(Environment.CurrentManagedThreadId);
            return image;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Page_That_Fails_Leaves_The_Pages_Before_It_And_The_Same_Error(bool toPdf)
    {
        // Page 8 is too large for the limits.
        byte[] pdf = Pdf(12, i => $"0 0 {10 + i} 20 re f", i => i == 7 ? 5000 : 100);
        var decoder = new PdfCodec(ImageDecodeLimits.Default with { MaxWidth = 1000 });
        IFormatCodec encoder = toPdf ? new PdfCodec() : new TiffCodec(compression: TiffCompression.Lzw);

        (byte[] expected, Exception expectedError) = await Fail(new RenderCapacity(1, long.MaxValue), asynchronous: false);
        Assert.NotEmpty(expected);
        foreach (bool asynchronous in new[] { false, true })
        {
            var capacity = new RenderCapacity(4, long.MaxValue);
            (byte[] actual, Exception error) = await Fail(capacity, asynchronous);

            Assert.Equal(expected, actual);
            Assert.IsType<ImageCodecException>(error);
            Assert.Equal(expectedError.Message, error.Message);
            AssertIdle(capacity);
        }

        async Task<(byte[] Output, Exception Error)> Fail(RenderCapacity capacity, bool asynchronous)
        {
            using IDisposable scope = Use(capacity);
            using Document document = Decode(decoder, pdf);
            using var output = new MemoryStream();
            var options = new EncodeOptions { RenderDpi = 72 };
            Exception? error = asynchronous
                ? await Record.ExceptionAsync(() => encoder.EncodeAsync(document, output, options).AsTask())
                : Record.Exception(() => encoder.Encode(document, output, options));
            return (output.ToArray(), Assert.IsAssignableFrom<Exception>(error));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task No_Page_Is_Being_Rendered_Once_The_Output_Has_Failed(bool toPdf)
    {
        IFormatCodec encoder = toPdf ? new PdfCodec() : new TiffCodec();
        foreach (bool asynchronous in new[] { false, true })
        {
            var capacity = new RenderCapacity(4, long.MaxValue);
            using IDisposable scope = Use(capacity);
            Document document = Decode(new PdfCodec(), BuiltPdf());
            using var output = new FailingStream(failAfter: 3000);

            IOException? error = asynchronous
                ? await Assert.ThrowsAsync<IOException>(() => encoder.EncodeAsync(document, output).AsTask())
                : Assert.Throws<IOException>(() => encoder.Encode(document, output));

            Assert.Equal("full", error.Message);
            AssertIdle(capacity);
            document.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancelling_While_Writing_Stops_The_Pages_Being_Rendered(bool toPdf)
    {
        IFormatCodec encoder = toPdf ? new PdfCodec() : new TiffCodec();
        var capacity = new RenderCapacity(4, long.MaxValue);
        using IDisposable scope = Use(capacity);
        using var cancellation = new CancellationTokenSource();
        using Document document = Decode(new PdfCodec(), BuiltPdf());
        using AsyncOnlyStream output = AsyncOnlyStream.ForWriting(cancellation, cancelAfterBytes: 3000);

        OperationCanceledException error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => encoder.EncodeAsync(document, output, cancellationToken: cancellation.Token).AsTask());

        Assert.Equal(cancellation.Token, error.CancellationToken);
        AssertIdle(capacity);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Pixel_Buffers_Are_Kept_For_Later_Pages_Until_The_Output_Is_Written(bool toPdf)
    {
        const long MaxBytes = 40_000_000;
        var capacity = new RenderCapacity(4, MaxBytes);
        using IDisposable scope = Use(capacity);
        using Document document = Decode(new PdfCodec(), LargeImagesPdf(new PdfImageEncodingOptions()));
        var free = new List<long>();
        using var output = new ObservedStream(() => free.Add(capacity.Buffers.FreeBytes));

        IFormatCodec encoder = toPdf ? new PdfCodec() : new TiffCodec();
        encoder.Encode(document, output, new EncodeOptions { RenderDpi = Dpi });

        Assert.InRange(free.Max(), 1, MaxBytes);
        Assert.Equal(0, capacity.Buffers.FreeBytes);
        AssertIdle(capacity);
    }

    [Fact]
    public async Task One_Document_Can_Be_Converted_Several_Times_At_Once()
    {
        // All conversions use the same objects, file and buffers; the cancelled ones must not disturb the others.
        foreach (string name in new[] { "built", "large images", "wrong offsets", "07-xref-stream-pdf15.pdf" })
        {
            byte[] pdf = Load(name);
            var options = new EncodeOptions { RenderDpi = Dpi };
            IFormatCodec[] encoders = [new TiffCodec(), new PdfCodec()];
            byte[][] expected = [.. encoders.Select(encoder =>
            {
                using Document alone = Decode(new PdfCodec(lenient: true), pdf);
                return Encode(encoder, new Document(alone.Pages.Select(page => DocumentPage.FromRaster(page.RenderToRaster(Dpi)))));
            })];

            var capacity = new RenderCapacity(4, 40_000_000);
            using IDisposable scope = Use(capacity);
            using var file = new MemoryStream(pdf);
            using Document document = await new PdfCodec(lenient: true).DecodeAsync(file);
            Task[] conversions = [.. Enumerable.Range(0, 12).Select(i => Task.Run(async () =>
            {
                using var output = new MemoryStream();
                if (i % 4 == 3)
                {
                    using var cancellation = new CancellationTokenSource();
                    using AsyncOnlyStream cancelled = AsyncOnlyStream.ForWriting(cancellation, cancelAfterBytes: 200 * i);
                    await Record.ExceptionAsync(() => encoders[i % 2].EncodeAsync(document, cancelled, options, cancellation.Token).AsTask());
                    return;
                }

                await encoders[i % 2].EncodeAsync(document, output, options);
                Assert.Equal(expected[i % 2], output.ToArray());
            }))];
            await Task.WhenAll(conversions);
            AssertIdle(capacity);
        }
    }

    [Fact]
    public void Streams_And_Filters_Of_The_Application_Are_Only_Called_On_The_Calling_Thread()
    {
        byte[] pdf = BuiltPdf();
        var threads = new HashSet<int>();
        var filters = new PdfFilterPipeline([new RecordingFilter(threads)]);
        using IDisposable scope = Use(new RenderCapacity(4, long.MaxValue));

        using (var input = new RecordingStream(pdf, threads))
        using (Document document = new PdfCodec().Decode(input))
        {
            Encode(new TiffCodec(), document, new EncodeOptions { RenderDpi = Dpi });
        }

        using (Document document = Decode(new PdfCodec(null, null, new PdfOpenOptions { Filters = filters }), pdf))
        {
            Encode(new TiffCodec(), document, new EncodeOptions { RenderDpi = Dpi });
        }

        Assert.Equal([Environment.CurrentManagedThreadId], threads);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Streams_And_Filters_Of_The_Application_Stay_On_The_Calling_Thread_After_Pages_Of_Other_Files(bool toPdf, bool customStream)
    {
        // Pages that take a while and could be prepared ahead come first: waiting for one would move the rest to another thread.
        byte[] slow = Pdf(8, i => string.Concat(Enumerable.Repeat("0 0 50 50 re f\n", 20_000 + i)), _ => 100);
        var threads = new HashSet<int>();
        PdfOpenOptions options = customStream ? default : new PdfOpenOptions { Filters = new([new RecordingFilter(threads)]) };
        using IDisposable scope = Use(new RenderCapacity(4, long.MaxValue));
        using Document ordinary = Decode(new PdfCodec(), slow);
        byte[] file = LargeImagesPdf(new PdfImageEncodingOptions()); // too large for the first read, so rendering reads on
        using Stream input = customStream ? new RecordingStream(file, threads) : new MemoryStream(file);
        using Document custom = DecodeInPlace(new PdfCodec(null, null, options), input);
        Assert.All(ordinary.Pages, page => Assert.NotNull(page.Concurrency));
        Assert.All(custom.Pages, page => Assert.Null(page.Concurrency));
        var mixed = new Document([.. ordinary.Pages, .. custom.Pages]);
        IFormatCodec encoder = toPdf ? new PdfCodec() : new TiffCodec();

        threads.Clear();
        int caller = Environment.CurrentManagedThreadId;
        ValueTask encoding = encoder.EncodeAsync(mixed, new MemoryStream(), new EncodeOptions { RenderDpi = Dpi });
        int[] called;
        lock (threads)
        {
            called = [.. threads];
        }

        await encoding;
        Assert.Equal([caller], called);
        Assert.Equal([caller], threads);

        // DecodeAsync would copy the stream.
        static Document DecodeInPlace(PdfCodec decoder, Stream input) => decoder.Decode(input);
    }

    [Fact]
    public void Only_Files_Read_Without_Code_Of_The_Application_Are_Rendered_Concurrently()
    {
        byte[] pdf = BuiltPdf();
        Assert.True(CanRunConcurrently(PdfDocument.Open(pdf)));
        Assert.True(CanRunConcurrently(PdfDocument.Open(pdf, new PdfOpenOptions { Filters = new([new FlateDecodeFilter()]) { MaxDecodedStreamBytes = 1 << 20 } })));
        Assert.True(CanRunConcurrently(PdfDocument.OpenStreaming(new MemoryStream(pdf))));
        Assert.True(CanRunConcurrently(PdfDocument.OpenStreaming(new ForwardOnlyStream(new MemoryStream(pdf), readable: true))));
        using (FileStream file = File.OpenRead(FixturePath("04-multipage-text-and-state.pdf")))
        {
            Assert.True(CanRunConcurrently(PdfDocument.OpenStreaming(file)));
        }

        Assert.False(CanRunConcurrently(PdfDocument.OpenStreaming(new RecordingStream(pdf, []))));
        Assert.False(CanRunConcurrently(PdfDocument.Open(pdf, new PdfOpenOptions { Filters = new([new RecordingFilter([])]) })));

        static bool CanRunConcurrently(PdfDocument document)
        {
            using (document)
            {
                return ((IConcurrentPageSource)document).TryBeginRun(new TestRun()) is not null;
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_Reference_Cycle_Entered_Elsewhere_Is_Noticed_And_Undone(bool streaming)
    {
        // Page 1 loads font 20 first, whose object stream needs font 21 for its /Length: that lookup ends the cycle, and
        // font 21 stays null. Page 2 on its own loads font 21 first and gets it.
        byte[] pdf = CyclicLengthPdf(pages: 2);
        byte[][] InOrder(PdfDocument document) => [.. document.Pages.Select(page => page.Render(Dpi).ReadOnlyData.ToArray())];
        byte[][] expected;
        using (PdfDocument document = Open())
        {
            expected = InOrder(document);
        }

        using (PdfDocument document = Open())
        {
            IConcurrentPageSource source = document;
            var run = new TestRun();
            object state = Assert.IsAssignableFrom<object>(source.TryBeginRun(run));
            byte[] alone;
            using (run.Enter())
            {
                alone = document.Pages[1].Render(Dpi).ReadOnlyData.ToArray();
            }

            Assert.NotEqual(expected[1], alone);
            Assert.True(source.OrderMattered);

            source.RestoreState(state);
            source.EndRun(run);
            Assert.Equal(expected, InOrder(document));
            Assert.True(source.OrderMattered);
            Assert.Null(source.TryBeginRun(new TestRun()));
        }

        PdfDocument Open() => streaming ? PdfDocument.OpenStreaming(new MemoryStream(pdf)) : PdfDocument.Open(pdf);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task A_Cancelled_Conversion_Leaves_Nothing_Of_The_Pages_Ahead(bool toPdf, bool streaming) =>
        AssertCleanAfterFailure(toPdf, streaming, cancel: true);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task A_Conversion_Whose_Output_Fails_Leaves_Nothing_Of_The_Pages_Ahead(bool toPdf, bool streaming) =>
        AssertCleanAfterFailure(toPdf, streaming, cancel: false);

    /// <summary>
    /// Ends a conversion while it writes its first page, once a page ahead has come across the reference cycle from its other end.
    /// </summary>
    private static async Task AssertCleanAfterFailure(bool toPdf, bool streaming, bool cancel)
    {
        byte[] pdf = CyclicLengthPdf(pages: 12, firstPageUsesFonts: false);
        byte[][] expected;
        using (PdfDocument fresh = Open())
        {
            expected = InOrder(fresh);
        }

        IFormatCodec encoder = toPdf ? new PdfCodec() : new TiffCodec();
        foreach (bool asynchronous in cancel ? [true] : new[] { true, false })
        {
            using PdfDocument document = Open();
            IConcurrentPageSource source = document;
            using Document pages = PagesOf(document);
            var capacity = new RenderCapacity(4, long.MaxValue);
            using IDisposable scope = Use(capacity);
            using var cancellation = new CancellationTokenSource();
            using var output = new InterruptedStream(() =>
            {
                var probe = new TestRun();
                if (source.TryBeginRun(probe) is not null)
                {
                    source.EndRun(probe);
                    return; // the header, before any page: the conversion has not started its run yet
                }

                Assert.True(SpinWait.SpinUntil(() => source.OrderMattered, TimeSpan.FromSeconds(60)));
                if (!cancel)
                {
                    throw new IOException("full");
                }

                cancellation.Cancel();
            });

            Exception? error = asynchronous
                ? await Record.ExceptionAsync(() => encoder.EncodeAsync(pages, output, new EncodeOptions { RenderDpi = Dpi }, cancellation.Token).AsTask())
                : Record.Exception(() => encoder.Encode(pages, output, new EncodeOptions { RenderDpi = Dpi }));

            Assert.True(cancel ? error is OperationCanceledException : error is IOException, $"{error}");
            Assert.True(source.OrderMattered);
            AssertIdle(capacity);
            Assert.Equal(expected, InOrder(document));
            Assert.Equal(await Convert(Open()), await Convert(document));
        }

        PdfDocument Open() => streaming ? PdfDocument.OpenStreaming(new MemoryStream(pdf)) : PdfDocument.Open(pdf);

        static byte[][] InOrder(PdfDocument document) => [.. document.Pages.Select(page => page.Render(Dpi).ReadOnlyData.ToArray())];

        async Task<byte[]> Convert(PdfDocument document)
        {
            using var result = new MemoryStream();
            await encoder.EncodeAsync(PagesOf(document), result, new EncodeOptions { RenderDpi = Dpi });
            return result.ToArray();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Others_Never_See_Or_Disturb_What_Is_Loaded_Ahead(bool streaming)
    {
        // Renders, conversions and lookups of the application enter the reference cycle while a conversion is at it.
        byte[] pdf = CyclicLengthPdf(pages: 12, firstPageUsesFonts: false);
        var options = new EncodeOptions { RenderDpi = Dpi };
        byte[][] pageOrder;
        byte[] expected;
        using (PdfDocument fresh = Open())
        {
            pageOrder = [.. fresh.Pages.Select(page => page.Render(Dpi).ReadOnlyData.ToArray())];
            using Document pages = PagesOf(fresh);
            expected = Encode(new TiffCodec(), pages, options);
        }

        for (int round = 0; round < 9; round++)
        {
            using IDisposable scope = Use(new RenderCapacity(4, long.MaxValue));
            using PdfDocument document = Open();
            using Document pages = PagesOf(document);
            int part = round % 3;
            using var writing = new ObservedStream(() =>
            {
                if (part < 0)
                {
                    return;
                }

                // On another thread, while the first page is being written and those ahead have come to the cycle.
                IConcurrentPageSource source = document;
                Assert.Null(source.TryBeginRun(new TestRun()));
                Assert.True(SpinWait.SpinUntil(() => source.OrderMattered, TimeSpan.FromSeconds(60)));

                int what = part;
                part = -1;
                Task.Run(() =>
                {
                    if (what == 0)
                    {
                        // Page 1 has no fonts; page 2 enters the cycle as rendering in order does.
                        Assert.Equal(pageOrder[1], document.Pages[1].Render(Dpi).ReadOnlyData.ToArray());
                    }
                    else if (what == 1)
                    {
                        Assert.Equal(expected, Encode(new TiffCodec(), pages, options));
                    }
                    else
                    {
                        Assert.IsNotType<Objects.PdfNull>(document.GetObject(20));
                        Assert.IsType<Objects.PdfNull>(document.GetObject(21));
                    }
                }).GetAwaiter().GetResult();
            }, skip: 1);

            new TiffCodec().Encode(pages, writing, options);

            Assert.Equal(expected, writing.ToArray());
            Assert.Equal(-1, part);
            Assert.Equal(pageOrder, document.Pages.Select(page => page.Render(Dpi).ReadOnlyData.ToArray()));
        }

        PdfDocument Open() => streaming ? PdfDocument.OpenStreaming(new MemoryStream(pdf)) : PdfDocument.Open(pdf);
    }

    [Theory]
    [InlineData("image", 10, 300 * 200 * 3)]
    [InlineData("JPEG image", 10, 300 * 200 * 3)]
    [InlineData("image on a page", 10, (300 * 200 * 4) + (10 * 20 * 3))]
    [InlineData("page", 400, 400 * 800 * 3)]
    public void A_Page_Ahead_Gives_Up_Before_It_Allocates_Pixels_There_Is_No_Room_For(string content, int width, long needed)
    {
        var options = new PdfImageEncodingOptions { Compression = content.StartsWith("JPEG", StringComparison.Ordinal) ? PdfImageCompression.Jpeg : PdfImageCompression.Flate };
        byte[] pdf = new PdfDocumentBuilder().AddPage(
            p =>
            {
                if (content.Contains("image", StringComparison.Ordinal))
                {
                    p.DrawImage(Pattern(300, 200, PixelFormat.Rgb24), 0, 0, content.EndsWith("on a page", StringComparison.Ordinal) ? 5 : 10, 20, options);
                }
            },
            new PdfPageSize(width, 2 * width)).ToArray();
        using Document document = Decode(new PdfCodec(), pdf);

        var tooSmall = new RenderCapacity(4, needed - 1);
        using (var reservation = new PageReservation(tooSmall, 0, ahead: true))
        {
            Assert.Throws<PageDeniedException>(() => document.Pages[0].RenderToRaster(72));
            Assert.InRange(reservation.DeniedBytes, needed, needed * 11 / 10);
            Assert.Equal(reservation.Bytes, tooSmall.Bytes);
        }

        var enough = new RenderCapacity(4, needed * 11 / 10);
        using (var reservation = new PageReservation(enough, 0, ahead: true))
        {
            document.Pages[0].RenderToRaster(72);
            Assert.InRange(reservation.Bytes, needed, needed * 11 / 10);
        }

        // The page that is due gets what it needs.
        using (var reservation = new PageReservation(tooSmall, 0, ahead: false))
        {
            document.Pages[0].RenderToRaster(72);
        }
    }

    [Fact]
    public void Native_Images_On_Small_Pages_Stay_Within_The_Byte_Budget()
    {
        // 1000 x 1000 pixels on pages of 10 x 10 points: what the pages claim is a tiny part of what they need.
        const long Needed = 1000 * 1000 * 3;
        RasterImage image = Pattern(1000, 1000, PixelFormat.Rgb24);
        var builder = new PdfDocumentBuilder();
        for (int i = 0; i < 16; i++)
        {
            builder.AddPage(p => p.DrawImage(image, 0, 0, 10, 10), new PdfPageSize(10, 10));
        }

        using Document document = Decode(new PdfCodec(), builder.ToArray());
        Assert.All(document.Pages, page => Assert.True(page.Concurrency!.RasterMayBeLarger));
        Assert.Equal(1000, document.Pages[0].RenderToRaster(72).Width);

        var capacity = new RenderCapacity(4, 2 * Needed);
        long most = 0;
        using IDisposable scope = Use(capacity);
        using var done = new CancellationTokenSource();
        var watch = new Thread(() =>
        {
            while (!done.IsCancellationRequested)
            {
                most = Math.Max(most, capacity.Bytes);
            }
        });
        watch.Start();
        byte[] actual = Encode(new TiffCodec(), document);
        done.Cancel();
        watch.Join();

        // The page that is due may come on top.
        Assert.InRange(most, Needed, (3 * Needed) + (Needed / 100));
        AssertIdle(capacity);
        Assert.Equal(Encode(new TiffCodec(), new Document(document.Pages.Select(page => DocumentPage.FromRaster(page.RenderToRaster(72))))), actual);
    }

    [Theory]
    [InlineData(64, false)]
    [InlineData(65, true)]
    public void A_Chain_Too_Deep_From_One_End_Is_Noticed_When_Loaded_From_The_Other(int length, bool orderMatters)
    {
        // Each stream has the next one as its /Length.
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>").Object(2, "<< /Type /Pages /Kids [] /Count 0 >>");
        for (int i = 0; i < length; i++)
        {
            pdf.Object(10 + i, $"<< /Length {11 + i} 0 R >>\nstream\n0 g\nendstream");
        }

        pdf.XrefTable(10 + length, "/Root 1 0 R");
        PdfDocument document = PdfDocument.Open(pdf.ToArray());
        IConcurrentPageSource source = document;
        for (int i = length - 1; i >= 0; i--)
        {
            Assert.False(source.OrderMattered);
            document.GetObject(10 + i);
        }

        Assert.Equal(orderMatters, source.OrderMattered);

        PdfDocument other = PdfDocument.Open(pdf.ToArray());
        other.GetObject(10);
        Assert.Equal(orderMatters, ((IConcurrentPageSource)other).OrderMattered);
    }

    [Theory]
    [InlineData("cancelled", false)]
    [InlineData("cancelled", true)]
    [InlineData("failed", false)]
    [InlineData("failed", true)]
    [InlineData("revoked", false)]
    [InlineData("revoked", true)]
    public async Task A_Chain_Too_Deep_Is_Cut_Off_As_Ever_After_A_Page_Ahead_Loaded_Its_End(string end, bool streaming)
    {
        // Streams 100 to 163 have the next one as their /Length, the last one the number 164, which is one load too deep from
        // stream 100. Without it, the last stream also keeps the blank line before "endstream". Pages other than the first load the number
        // alone, which exceeds no limit, so nothing tells that the order matters until the chain is loaded.
        const int First = 100;
        const int Last = 163;
        const int Length = 3;
        const int LengthWhenCutOff = 5;
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>").Object(2, "<< /Type /Pages /Kids [3 0 R 5 0 R 7 0 R] /Count 3 >>");
        for (int i = 0; i < 3; i++)
        {
            string resources = i == 0 ? "" : $"/Resources << /ExtGState << /G {Last + 1} 0 R >> >>";
            pdf.Object(3 + (2 * i), $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] {resources} /Contents {4 + (2 * i)} 0 R >>");
            pdf.Stream(4 + (2 * i), "", Latin1(i == 0 ? "0 0 50 50 re f" : "/G gs 0 0 20 20 re f"));
        }

        for (int number = First; number <= Last; number++)
        {
            pdf.Object(number, $"<< /Length {number + 1} 0 R >>\nstream\n{(number == Last ? "abc\n\n" : "0 g")}\nendstream");
        }

        pdf.Object(Last + 1, $"{Length}");
        pdf.XrefTable(Last + 2, "/Root 1 0 R");
        byte[] file = pdf.ToArray();
        using (PdfDocument fresh = Open())
        {
            AssertCutOff(fresh);
        }

        using (PdfDocument other = Open())
        {
            // What a page ahead must not leave behind.
            other.Pages[1].Render(Dpi);
            Assert.False(((IConcurrentPageSource)other).OrderMattered);
            other.GetObject(First);
            Assert.Equal(Length, Assert.IsType<Objects.PdfStream>(other.GetObject(Last)).RawData.Length);
        }

        using PdfDocument document = Open();
        IConcurrentPageSource source = document;
        using var loadedAhead = new ManualResetEventSlim();
        var concurrency = new PageConcurrency(document, RasterMayBeLarger: false);
        using var pages = new Document(document.Pages.Select((page, i) => DocumentPage.FromCancellableVector(
            100,
            100,
            (dpi, token) =>
            {
                RasterImage image = page.Render(new PdfRenderOptions { Dpi = dpi }, token);
                if (i == 1)
                {
                    loadedAhead.Set();
                }

                return image;
            },
            concurrency)));
        using IDisposable scope = Use(new RenderCapacity(4, long.MaxValue));
        using var cancellation = new CancellationTokenSource();
        bool interrupted = false;
        using var output = new InterruptedStream(() =>
        {
            var probe = new TestRun();
            if (interrupted || source.TryBeginRun(probe) is not null)
            {
                source.EndRun(probe);
                return; // before the first page, or after the interruption
            }

            Assert.True(loadedAhead.Wait(TimeSpan.FromSeconds(60)));
            Assert.False(source.OrderMattered);
            interrupted = true;
            switch (end)
            {
                case "cancelled":
                    cancellation.Cancel();
                    break;
                case "failed":
                    throw new IOException("full");
                default:
                    Task.Run(() => AssertCutOff(document)).GetAwaiter().GetResult();
                    break;
            }
        });

        Exception? error = await Record.ExceptionAsync(
            () => new TiffCodec().EncodeAsync(pages, output, new EncodeOptions { RenderDpi = Dpi }, cancellation.Token).AsTask());

        Assert.True(interrupted);
        Assert.True(end switch { "cancelled" => error is OperationCanceledException, "failed" => error is IOException, _ => error is null }, $"{error}");
        if (end != "revoked")
        {
            // Nothing has gone wrong, so the next conversion may prepare pages ahead again.
            Assert.False(source.OrderMattered);
            AssertCutOff(document);
        }

        PdfDocument Open() => streaming ? PdfDocument.OpenStreaming(new MemoryStream(file)) : PdfDocument.Open(file);

        static void AssertCutOff(PdfDocument document)
        {
            document.GetObject(First);
            Assert.Equal(LengthWhenCutOff, Assert.IsType<Objects.PdfStream>(document.GetObject(Last)).RawData.Length);
            Assert.True(((IConcurrentPageSource)document).OrderMattered);
        }
    }

    [Fact]
    public void An_Explicit_Mask_Larger_Than_Its_Image_Is_Reserved_On_Top_Of_What_The_Page_Keeps()
    {
        // The page keeps its canvas and a first image when the 1 x 1 image grows to the size of its mask.
        const long Kept = (100 * 100 * 3) + (200 * 200 * 4);
        const long Needed = Kept + (400 * 400 * 4);
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>").Object(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        pdf.Object(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Resources << /XObject << /A 5 0 R /B 6 0 R >> >> /Contents 4 0 R >>");
        pdf.Stream(4, "", Latin1("q 50 0 0 50 0 0 cm /A Do Q q 50 0 0 50 50 50 cm /B Do Q"));
        pdf.Stream(5, "/Type /XObject /Subtype /Image /Width 200 /Height 200 /ColorSpace /DeviceGray /BitsPerComponent 8", new byte[200 * 200]);
        pdf.Stream(6, "/Type /XObject /Subtype /Image /Width 1 /Height 1 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Mask 7 0 R", new byte[3]);
        pdf.Stream(7, "/Type /XObject /Subtype /Image /Width 400 /Height 400 /ImageMask true /BitsPerComponent 1", new byte[50 * 400]);
        pdf.XrefTable(8, "/Root 1 0 R");
        using Document document = Decode(new PdfCodec(), pdf.ToArray());

        var tooSmall = new RenderCapacity(4, Needed - 1);
        using (var reservation = new PageReservation(tooSmall, 0, ahead: true))
        {
            Assert.Throws<PageDeniedException>(() => document.Pages[0].RenderToRaster(72));
            Assert.Equal(Needed, reservation.DeniedBytes);
        }

        using (var reservation = new PageReservation(new RenderCapacity(4, Needed), 0, ahead: true))
        {
            document.Pages[0].RenderToRaster(72);
            Assert.Equal(Needed, reservation.Bytes);
        }
    }

    [Fact]
    public void Decoding_More_Object_Stream_Data_Than_May_Be_Parsed_Ahead_Makes_The_Order_Matter()
    {
        // Two object streams of 10 MiB, compressed; a small file may parse 16 MiB ahead.
        string[] members = ["(x)" + new string(' ', 10 << 20)];
        PdfDocument document = PdfDocument.Open(ObjectStreams([(members, ""), (members, "")], [], compress: true));
        IConcurrentPageSource source = document;

        document.GetObject(20);
        Assert.False(source.OrderMattered);
        var run = new TestRun();
        Assert.NotNull(source.TryBeginRun(run));
        Assert.Null(source.TryBeginRun(new TestRun())); // one at a time
        source.EndRun(run);

        document.GetObject(21);
        Assert.True(source.OrderMattered);
        Assert.Null(source.TryBeginRun(new TestRun()));
    }

    private static IEnumerable<IFormatCodec> Encoders() =>
    [
        .. Enum.GetValues<TiffCompression>().Select(compression => new TiffCodec(compression: compression)),
        new PdfCodec(),
        new PdfCodec(imageOptions: new PdfImageEncodingOptions { Compression = PdfImageCompression.Jpeg }),
    ];

    /// <summary>In memory, as a copy of a stream that cannot seek, and a stream of the application.</summary>
    private static IEnumerable<Func<byte[], Stream>> Sources() =>
    [
        pdf => new MemoryStream(pdf, writable: false),
        pdf => new ForwardOnlyStream(new MemoryStream(pdf, writable: false), readable: true),
        pdf => new RecordingStream(pdf, []),
    ];

    private static byte[] EncodeNow(byte[] pdf, PdfCodec decoder, IFormatCodec encoder, Func<byte[], Stream> open, RenderCapacity capacity)
    {
        using IDisposable scope = Use(capacity);
        using Stream input = open(pdf);
        using Document document = decoder.Decode(input);
        return Encode(encoder, document, new EncodeOptions { RenderDpi = Dpi });
    }

    private static async Task<byte[]> EncodeAheadAsync(
        byte[] pdf, PdfCodec decoder, IFormatCodec encoder, Func<byte[], Stream> open, RenderCapacity capacity)
    {
        using IDisposable scope = Use(capacity);
        using Stream input = open(pdf);
        using Document document = await decoder.DecodeAsync(input);
        using AsyncOnlyStream output = AsyncOnlyStream.ForWriting();
        await encoder.EncodeAsync(document, output, new EncodeOptions { RenderDpi = Dpi });
        return output.ToArray();
    }

    private static byte[] Load(string name)
    {
        switch (name)
        {
            case "built":
                return BuiltPdf();
            case "large images":
                return LargeImagesPdf(new PdfImageEncodingOptions());
            case "large JPEG images":
                return LargeImagesPdf(new PdfImageEncodingOptions { Compression = PdfImageCompression.Jpeg });
            case "repeated pages":
                return Pdf(20, i => $"0 0 {10 + (i / 9)} 20 re f", _ => 100);
            case "cyclic lengths":
                return CyclicLengthPdf(pages: 12);
            case "truncated":
                byte[] whole = BuiltPdf();
                return whole[..(whole.Length * 3 / 4)];
            case "wrong offsets":
                return Pdf(12, i => $"0 0 {10 + i} 20 re f", _ => 100, offsetError: 3);
            default:
                return File.ReadAllBytes(FixturePath(name));
        }
    }

    /// <summary>Text, shapes, an image shared by pages, and pages that are one image.</summary>
    private static byte[] BuiltPdf()
    {
        RasterImage logo = Pattern(40, 30, PixelFormat.Rgb24);
        var builder = new PdfDocumentBuilder();
        for (int i = 0; i < 14; i++)
        {
            int page = i;
            if (i % 5 == 4)
            {
                builder.AddImagePage(Pattern(60 + i, 50, i % 2 == 0 ? PixelFormat.Gray8 : PixelFormat.Rgba32));
                continue;
            }

            builder.AddPage(
                p =>
                {
                    for (int line = 0; line < 3 + (page * 3 % 20); line++)
                    {
                        p.DrawText($"Page {page}, line {line}", 10, 280 - (12 * line), 10, PdfStandardFont.Courier);
                    }

                    p.DrawImage(logo, 120, 20, 60, 45);
                    p.DrawRectangle(20, 20, 10 + (page * 5), 30, fillColor: new RgbaColor((byte)(page * 15), 80, 160));
                },
                new PdfPageSize(200, 300));
        }

        return builder.ToArray();
    }

    /// <summary>
    /// Pages whose pixels, and those of their images, are large enough for <see cref="PageBuffers"/>, in all formats and in sizes
    /// that differ: images alone on a page, and with others.
    /// </summary>
    private static byte[] LargeImagesPdf(PdfImageEncodingOptions options)
    {
        PixelFormat[] formats = [PixelFormat.Rgb24, PixelFormat.Gray8, PixelFormat.Rgba32, PixelFormat.Mono1];
        var builder = new PdfDocumentBuilder();
        for (int i = 0; i < 8; i++)
        {
            int size = 400 - (i / 4 * 20);
            RasterImage image = Pattern(size, i % 3 == 0 ? size : 380, formats[i % 4]);
            if (i % 2 == 0)
            {
                builder.AddImagePage(image, options);
                continue;
            }

            builder.AddPage(
                p =>
                {
                    p.DrawImage(image, 10, 10, 200, 250, options);
                    p.DrawText("over the image", 20, 100, 20);
                },
                new PdfPageSize(300, 300));
        }

        return builder.ToArray();
    }

    /// <summary>Pages with the given content and width; every third content stream has a cross-reference offset that is off by <paramref name="offsetError"/>.</summary>
    private static byte[] Pdf(int pages, Func<int, string> content, Func<int, int> width, int offsetError = 0)
    {
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, $"<< /Type /Pages /Kids [{string.Join(' ', Enumerable.Range(0, pages).Select(i => $"{3 + (2 * i)} 0 R"))}] /Count {pages} >>");
        for (int i = 0; i < pages; i++)
        {
            pdf.Object(3 + (2 * i), $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {width(i)} 50] /Contents {4 + (2 * i)} 0 R >>");
            pdf.Stream(4 + (2 * i), "", Latin1(content(i)));
        }

        pdf.XrefTable(3 + (2 * pages), "/Root 1 0 R");
        string text = Encoding.Latin1.GetString(pdf.ToArray());
        for (int i = 0; offsetError > 0 && i < pages; i += 3)
        {
            long offset = pdf.OffsetOf(4 + (2 * i));
            text = text.Replace($"{offset:D10} 00000 n", $"{offset + offsetError:D10} 00000 n", StringComparison.Ordinal);
        }

        return Latin1(text);
    }

    /// <summary>
    /// Fonts 20 and 21 are in an object stream whose <c>/Length</c> is font 21. Even pages use font 20 first, odd ones font 21;
    /// the other way round after a first page without fonts, which leaves the cycle to the pages ahead. Pages 2 to 4,
    /// prepared at the same time, take a while to get to their fonts: page 3 less than the others, so that it enters the cycle
    /// first, from the wrong end, but after page 1 is finished.
    /// </summary>
    private static byte[] CyclicLengthPdf(int pages, bool firstPageUsesFonts = true)
    {
        const string Fonts = "/Resources << /Font << /A 20 0 R /B 21 0 R >> >>";
        const string FirstA = "BT /A 20 Tf 5 60 Td (iWi) Tj /B 20 Tf 0 -40 Td (iWi) Tj ET";
        const string FirstB = "BT /B 20 Tf 5 60 Td (iWi) Tj /A 20 Tf 0 -40 Td (iWi) Tj ET";
        string[] contents = [.. Enumerable.Range(0, pages).Select(i => (i % 2 == 0) == firstPageUsesFonts ? FirstA : FirstB)];
        if (!firstPageUsesFonts)
        {
            contents[0] = "0 0 50 50 re f";
            contents[1] = Delay(100_000) + contents[1];
            contents[2] = Delay(20_000) + contents[2];
            contents[3] = Delay(100_000) + contents[3];
        }

        return ObjectStreams(
            [(["<< /Type /Font /Subtype /Type1 /BaseFont /Courier >>", "<< /Type /Font /Subtype /Type1 /BaseFont /Courier-Bold >>"], "21 0 R")],
            [.. contents.Select(content => (Fonts, content))]);

        static string Delay(int paths) => string.Concat(Enumerable.Repeat("0 0 1 1 re f\n", paths));
    }

    /// <summary>
    /// Pages (with extra page entries and content) and object streams (their members, numbered from 20, and the
    /// <c>/Length</c> each states, or none for the correct one).
    /// </summary>
    private static byte[] ObjectStreams(
        (string[] Members, string Length)[] streams, (string Entries, string Content)[] pages, bool compress = false)
    {
        int firstStream = 20 + streams.Sum(s => s.Members.Length);
        int firstPage = firstStream + streams.Length;
        int size = firstPage + (2 * pages.Length);
        byte[] table = new byte[(size + 1) * 7];
        var pdf = new PdfTestBuilder("1.5");
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, $"<< /Type /Pages /Kids [{string.Join(' ', Enumerable.Range(0, pages.Length).Select(i => $"{firstPage + (2 * i)} 0 R"))}] /Count {pages.Length} >>");
        for (int i = 0; i < pages.Length; i++)
        {
            pdf.Object(firstPage + (2 * i), $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] {pages[i].Entries} /Contents {firstPage + (2 * i) + 1} 0 R >>");
            pdf.Stream(firstPage + (2 * i) + 1, "", Latin1(pages[i].Content));
        }

        int member = 20;
        for (int s = 0; s < streams.Length; s++)
        {
            var header = new StringBuilder();
            var body = new StringBuilder();
            for (int m = 0; m < streams[s].Members.Length; m++, member++)
            {
                header.Append($"{member} {body.Length} ");
                body.Append(streams[s].Members[m]).Append('\n');
                Row(member, 2, firstStream + s, m);
            }

            string data = $"{header}{body}";
            if (compress)
            {
                data = Encoding.Latin1.GetString(ZlibCompress(Latin1(data)));
            }

            string length = streams[s].Length.Length > 0 ? streams[s].Length : $"{data.Length}";
            string filter = compress ? "/Filter /FlateDecode " : "";
            pdf.Object(
                firstStream + s,
                $"<< /Type /ObjStm /N {streams[s].Members.Length} /First {header.Length} {filter}/Length {length} >>\nstream\n{data}\nendstream");
            Row(firstStream + s, 1, pdf.OffsetOf(firstStream + s), 0);
        }

        foreach (int number in Enumerable.Range(firstPage, 2 * pages.Length).Concat([1, 2]))
        {
            Row(number, 1, pdf.OffsetOf(number), 0);
        }

        long xref = pdf.Position;
        pdf.Stream(size, $"/Type /XRef /Size {size + 1} /W [1 4 2] /Root 1 0 R", table);
        return pdf.Write($"startxref\n{xref}\n%%EOF\n").ToArray();

        void Row(int number, byte type, long field2, int field3)
        {
            Span<byte> row = table.AsSpan(number * 7, 7);
            row[0] = type;
            BinaryPrimitives.WriteUInt32BigEndian(row[1..], (uint)field2);
            BinaryPrimitives.WriteUInt16BigEndian(row[5..], (ushort)field3);
        }
    }

    private static void AssertIdle(RenderCapacity capacity)
    {
        Assert.Equal(capacity.MaxThreads, capacity.FreeThreads);
        Assert.Equal(0, capacity.Bytes);
    }

    /// <summary>Replaces <see cref="RenderCapacity.Shared"/>, which other tests use at the same time.</summary>
    private static CapacityScope Use(RenderCapacity capacity)
    {
        RenderCapacity.TestOverride.Value = capacity;
        return new CapacityScope();
    }

    private sealed class CapacityScope : IDisposable
    {
        public void Dispose() => RenderCapacity.TestOverride.Value = null;
    }

    private sealed class RecordingStream(byte[] data, HashSet<int> threads) : MemoryStream(data, writable: false)
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            lock (threads)
            {
                threads.Add(Environment.CurrentManagedThreadId);
            }

            return base.Read(buffer, offset, count);
        }
    }

    private sealed class RecordingFilter(HashSet<int> threads) : IPdfStreamFilter
    {
        private readonly FlateDecodeFilter _flate = new();

        public string Name => _flate.Name;

        public byte[] Decode(ReadOnlyMemory<byte> input, Objects.PdfDictionary? decodeParms, PdfFilterContext context)
        {
            lock (threads)
            {
                threads.Add(Environment.CurrentManagedThreadId);
            }

            return _flate.Decode(input, decodeParms, context);
        }
    }

    /// <summary>The pages of <paramref name="document"/> as <see cref="PdfCodec"/> gives them, for tests that also need the PDF itself.</summary>
    private static Document PagesOf(PdfDocument document) => new(document.Pages.Select(page => DocumentPage.FromCancellableVector(
        page.MediaBox.Width,
        page.MediaBox.Height,
        (dpi, token) => page.Render(new PdfRenderOptions { Dpi = dpi }, token),
        new PageConcurrency(document, RasterMayBeLarger: false))));

    private sealed class TestRun : PageRun
    {
        public override void Revoke() => throw new InvalidOperationException("nobody else uses the document");
    }

    /// <summary>Calls <paramref name="onWrite"/> before every write, which may throw.</summary>
    private sealed class InterruptedStream(Action onWrite) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            onWrite();
            base.Write(buffer.ToArray(), 0, buffer.Length);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ObservedStream(Action onWrite, int skip = 0) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (skip-- <= 0)
            {
                skip = 0;
                onWrite();
            }

            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer) => Write(buffer.ToArray(), 0, buffer.Length);
    }

    private sealed class FailingStream(long failAfter) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (Length + buffer.Length > failAfter)
            {
                throw new IOException("full");
            }

            base.Write(buffer.ToArray(), 0, buffer.Length);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }
    }
}
