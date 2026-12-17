using System.Reflection;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Imaging.Tiff;
using DocuNet.Pdf.Parsing;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// The temporary files that large non-seekable inputs spill to, for every reader that spills (TIFF and PDF decoding, and
/// <see cref="PdfMerger"/>), synchronous and asynchronous: they are used while the document is open and deleted whatever
/// the outcome: success, cancellation, an I/O failure, unreadable data, or an input over the limit.
/// </summary>
/// <remarks>
/// Asynchronous cases run on <see cref="AsyncOnlyStream"/>, so they also prove that spilling never falls back to
/// synchronous I/O. Cancellation has no synchronous case: the synchronous API takes no token.
/// </remarks>
public sealed class SpillFileLifecycleTests
{
    private const int SpillThreshold = PdfStreamBackend.SpillThresholdBytes;

    /// <summary>A point in the input at which the spill file already exists, but is far from complete.</summary>
    private const int MidSpill = SpillThreshold + 100_000;

    /// <summary>Two RGB noise pages, about 4.8 MB uncompressed (and noise does not compress).</summary>
    private static readonly Lazy<RasterImage[]> LargePages = new(() => [Noise(1000, 800, seed: 1), Noise(1000, 800, seed: 2)]);

    private static readonly Lazy<byte[]> LargeTiff = new(() =>
        Encode(new TiffCodec(compression: TiffCompression.None), new Document(LargePages.Value.Select(DocumentPage.FromRaster))));

    private static readonly Lazy<byte[]> LargePdf = new(() =>
    {
        var builder = new PdfDocumentBuilder();
        foreach (RasterImage page in LargePages.Value)
        {
            builder.AddImagePage(page, new PdfImageEncodingOptions { UsePngPredictor = false });
        }

        return builder.ToArray();
    });

    /// <summary>What reads the spilled input.</summary>
    public enum Reader
    {
        /// <summary>TIFF decoding (converted to PDF).</summary>
        Tiff,

        /// <summary>PDF decoding (converted to TIFF).</summary>
        Pdf,

        /// <summary><see cref="PdfMerger"/>.</summary>
        PdfMerger,
    }

    public static TheoryData<Reader, bool> Decoders => new()
    {
        { Reader.Tiff, false },
        { Reader.Tiff, true },
        { Reader.Pdf, false },
        { Reader.Pdf, true },
    };

    public static TheoryData<Reader, bool> Readers => new()
    {
        { Reader.Tiff, false },
        { Reader.Tiff, true },
        { Reader.Pdf, false },
        { Reader.Pdf, true },
        { Reader.PdfMerger, false },
        { Reader.PdfMerger, true },
    };

    // ---- Lifetime of a decoded document ----

    [Theory]
    [MemberData(nameof(Decoders))]
    public async Task A_Decoded_Document_Reads_Its_Spill_File_Until_It_Is_Disposed(Reader reader, bool asynchronous)
    {
        using var spills = new SpillRecorder();
        Document document;
        await using (Stream input = Input(LargeInput(reader), asynchronous))
        {
            document = await Decode(reader, input, asynchronous);
        }

        string spill;
        try
        {
            spill = Assert.Single(spills.Created);
            Assert.True(File.Exists(spill));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(spill));
            }

            if (reader == Reader.Pdf)
            {
                PdfStreamBackend backend = Backend(document);
                Assert.True(backend.IsFileBacked);
                Assert.Equal(spill, backend.TempFilePath);
            }

            // The input stream is gone; pages are read back from the spilled copy.
            AssertPages(LargePages.Value, document);
        }
        finally
        {
            document.Dispose();
        }

        Assert.False(File.Exists(spill), "the spill file must be deleted when the document is disposed");
        Assert.Throws<ObjectDisposedException>(() => document.Pages[0].RenderToRaster());
        document.Dispose(); // idempotent
    }

    [Theory]
    [MemberData(nameof(Decoders))]
    public async Task A_Small_Input_Stays_In_Memory(Reader reader, bool asynchronous)
    {
        RasterImage[] pages =
        [
            Pattern(31, 17, PixelFormat.Rgb24, 300, 300),
            Pattern(12, 40, PixelFormat.Gray8, 200, 100),
            Pattern(45, 9, PixelFormat.Mono1, 72, 72),
        ];
        byte[] data = Encode(reader == Reader.Tiff ? new TiffCodec() : new PdfCodec(), new Document(pages.Select(DocumentPage.FromRaster)));

        using var spills = new SpillRecorder();
        using Stream input = Input(data, asynchronous);
        using Document document = await Decode(reader, input, asynchronous);
        Assert.Empty(spills.Created);
        AssertPages(pages, document);

        PdfStreamBackend? backend = reader == Reader.Pdf ? Backend(document) : null;
        if (backend is not null)
        {
            Assert.False(backend.IsFileBacked);
            Assert.True(backend.OwnsStream);
        }

        document.Dispose();
        Assert.Throws<ObjectDisposedException>(() => document.Pages[0].RenderToRaster());
        Assert.True(backend is null || backend.IsDisposed);
    }

    // ---- Outcomes of a whole operation ----

    [Theory]
    [MemberData(nameof(Readers))]
    public async Task Success_Deletes_Every_Spill_File(Reader reader, bool asynchronous)
    {
        // The merger reads a small input between two large ones; only the large ones spill.
        byte[] large = LargeInput(reader);
        byte[] small = await File.ReadAllBytesAsync(TestHelpers.FixturePath("04-multipage-text-and-state.pdf"));
        byte[][] data = reader == Reader.PdfMerger ? [large, small, large] : [large];
        Stream[] inputs = [.. data.Select(d => Input(d, asynchronous))];
        using var output = new OutputStream(asynchronous);

        using var spills = new SpillRecorder();
        await Run(reader, inputs, output.Target, asynchronous);

        Assert.Equal(reader == Reader.PdfMerger ? 2 : 1, spills.Created.Count);
        Assert.Empty(spills.StillPresentAtNextCreation); // one input was released before the next was opened
        AssertDeleted(spills);
        if (asynchronous)
        {
            Assert.Equal(data.Select(d => (long)d.Length), inputs.Select(i => ((AsyncOnlyStream)i).Transferred));
        }

        byte[] result = output.ToArray();
        if (reader == Reader.PdfMerger)
        {
            using PdfDocument merged = PdfDocument.Open(result);
            using PdfDocument original = PdfDocument.Open(large);
            Assert.Equal(7, merged.PageCount);
            foreach ((int from, int to) in new[] { (0, 0), (1, 1), (0, 5), (1, 6) })
            {
                Assert.True(
                    ImageData(original, from).SequenceEqual(ImageData(merged, to)),
                    $"page {to} of the merged file should hold the image of page {from} of the large input");
            }

            return;
        }

        // The same bytes as from an input read in place, and the same pixels.
        DocumentFormat target = reader == Reader.Tiff ? DocumentFormat.Pdf : DocumentFormat.Tiff;
        Assert.Equal(PdfImageTestHelpers.Convert(Registry(), large, target), result);
        using Document decoded = await Registry().DecodeAsync(new MemoryStream(result, writable: false));
        AssertPages(LargePages.Value, decoded);

        static ReadOnlySpan<byte> ImageData(PdfDocument document, int page) => document.Pages[page].GetImageXObjects()[0].Stream.RawData.Span;
    }

    [Theory]
    [InlineData(Reader.Tiff, false)]
    [InlineData(Reader.Tiff, true)]
    [InlineData(Reader.Pdf, false)]
    [InlineData(Reader.Pdf, true)]
    [InlineData(Reader.PdfMerger, false)]
    [InlineData(Reader.PdfMerger, true)]
    public async Task Cancellation_While_Spilling_Or_Writing_Deletes_Every_Spill_File(Reader reader, bool whileWriting)
    {
        byte[] large = LargeInput(reader);
        using var cts = new CancellationTokenSource();
        using AsyncOnlyStream first = whileWriting ? AsyncOnlyStream.ForReading(large) : AsyncOnlyStream.ForReading(large, cts, MidSpill);
        using AsyncOnlyStream output = whileWriting ? AsyncOnlyStream.ForWriting(cts, cancelAfterBytes: 1_000_000) : AsyncOnlyStream.ForWriting();
        Stream[] inputs = reader == Reader.PdfMerger ? [first, AsyncOnlyStream.ForReading(large)] : [first];

        using var spills = new SpillRecorder();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(reader, inputs, output, asynchronous: true, cancellationToken: cts.Token));

        Assert.NotEmpty(spills.Created);
        AssertDeleted(spills);
        if (!whileWriting)
        {
            Assert.Single(spills.Created);
            Assert.True(first.Transferred < large.Length, "the copy should have stopped early");
            Assert.Equal(0, output.Transferred);
        }
    }

    [Theory]
    [MemberData(nameof(Readers))]
    public async Task An_Io_Failure_While_Spilling_Deletes_The_Partial_Spill_File(Reader reader, bool asynchronous)
    {
        using Stream input = Input(LargeInput(reader), asynchronous, failAfterBytes: MidSpill);
        using var output = new OutputStream(asynchronous);

        using var spills = new SpillRecorder();
        await Assert.ThrowsAsync<IOException>(() => Run(reader, [input], output.Target, asynchronous));

        Assert.Single(spills.Created);
        AssertDeleted(spills);
        Assert.Empty(output.ToArray());
    }

    [Theory]
    [MemberData(nameof(Readers))]
    public async Task Unreadable_Data_Deletes_The_Spill_File(Reader reader, bool asynchronous)
    {
        // A valid header followed by more than 4 MiB of bytes that are not a readable file of that format.
        byte[] junk = new byte[SpillThreshold + 200_000];
        new Random(8).NextBytes(junk);
        byte[] header = reader == Reader.Tiff ? [(byte)'I', (byte)'I', 42, 0, 0xFF, 0xFF, 0xFF, 0x7F] : [.. "%PDF-1.4\n"u8];
        header.CopyTo(junk, 0);
        if (reader != Reader.Tiff)
        {
            // No "startxref" or "obj" anywhere, so even lenient recovery finds nothing.
            for (int i = header.Length; i < junk.Length; i++)
            {
                junk[i] = (byte)('a' + (junk[i] % 26));
            }
        }

        using Stream input = Input(junk, asynchronous);
        using var output = new OutputStream(asynchronous);

        using var spills = new SpillRecorder();
        Exception error = await Assert.ThrowsAnyAsync<Exception>(() => Run(reader, [input], output.Target, asynchronous));
        Assert.True(error is ImageCodecException or PdfParseException, $"unexpected {error.GetType().Name}: {error.Message}");

        Assert.Equal(junk.Length, InputBytesRead(input)); // the whole input was copied before parsing failed
        Assert.Single(spills.Created);
        AssertDeleted(spills);
        Assert.Empty(output.ToArray());
    }

    [Theory]
    [MemberData(nameof(Readers))]
    public async Task An_Input_Over_The_Limit_Deletes_The_Partial_Spill_File(Reader reader, bool asynchronous)
    {
        byte[] large = LargeInput(reader);
        using Stream input = Input(large, asynchronous);
        using var output = new OutputStream(asynchronous);

        using var spills = new SpillRecorder();
        ImageCodecException error = await Assert.ThrowsAsync<ImageCodecException>(
            () => Run(reader, [input], output.Target, asynchronous, maxInputBytes: large.Length - 1));
        Assert.True(error.IsLimitExceeded);
        Assert.Single(spills.Created);
        AssertDeleted(spills);
        Assert.Empty(output.ToArray());

        // A seekable input is rejected from its length, without spilling anything.
        using Stream seekable = asynchronous ? AsyncOnlyStream.ForSeekableReading(large) : new MemoryStream(large, writable: false);
        error = await Assert.ThrowsAsync<ImageCodecException>(
            () => Run(reader, [seekable], output.Target, asynchronous, maxInputBytes: large.Length - 1));
        Assert.True(error.IsLimitExceeded);
        Assert.Single(spills.Created);
    }

    // ---- Helpers ----

    private static byte[] LargeInput(Reader reader)
    {
        byte[] data = reader == Reader.Tiff ? LargeTiff.Value : LargePdf.Value;
        Assert.True(data.Length > MidSpill, $"the test input ({data.Length} bytes) must exceed the spill threshold");
        return data;
    }

    /// <summary>A non-seekable input, async-only or sync, optionally failing once <paramref name="failAfterBytes"/> were read.</summary>
    private static Stream Input(byte[] data, bool asynchronous, long failAfterBytes = 0)
    {
        if (!asynchronous)
        {
            return new SyncInputStream(data, failAfterBytes);
        }

        AsyncOnlyStream stream = AsyncOnlyStream.ForReading(data);
        stream.FailAfterBytes = failAfterBytes;
        return stream;
    }

    private static long InputBytesRead(Stream input) => input is AsyncOnlyStream asyncOnly ? asyncOnly.Transferred : ((SyncInputStream)input).BytesRead;

    /// <summary>Decodes directly through the codec (sync) or through the registry, which sniffs first (async).</summary>
    private static async Task<Document> Decode(Reader reader, Stream input, bool asynchronous)
    {
        if (asynchronous)
        {
            return await Registry().DecodeAsync(input);
        }

        return DecodeSync(reader, input);
    }

    private static Document DecodeSync(Reader reader, Stream input) =>
        reader == Reader.Tiff ? new TiffCodec().Decode(input) : new PdfCodec().Decode(input);

    /// <summary>Converts (or merges) the inputs. Synchronous calls throw before a task is returned, which the assertions accept.</summary>
    private static Task Run(
        Reader reader, Stream[] inputs, Stream output, bool asynchronous, long? maxInputBytes = null, CancellationToken cancellationToken = default)
    {
        if (reader == Reader.PdfMerger)
        {
            PdfMergeOptions? options = maxInputBytes is { } max ? new PdfMergeOptions { MaxInputBytes = max } : null;
            if (asynchronous)
            {
                return PdfMerger.MergeAsync(inputs, output, options, cancellationToken);
            }

            PdfMerger.Merge(inputs, output, options);
            return Task.CompletedTask;
        }

        CodecRegistry registry = Registry();
        if (maxInputBytes is { } limit)
        {
            var limits = new ImageDecodeLimits { MaxInputBytes = limit };
            registry.Register(new TiffCodec(limits)).Register(new PdfCodec(limits));
        }

        DocumentFormat target = reader == Reader.Tiff ? DocumentFormat.Pdf : DocumentFormat.Tiff;
        Stream input = Assert.Single(inputs);
        if (asynchronous)
        {
            return registry.ConvertAsync(input, output, target, cancellationToken: cancellationToken);
        }

        registry.Convert(input, output, target);
        return Task.CompletedTask;
    }

    private static void AssertPages(RasterImage[] expected, Document document)
    {
        Assert.Equal(expected.Length, document.PageCount);
        for (int i = 0; i < expected.Length; i++)
        {
            AssertPixelsEqual(expected[i], document.Pages[i].RenderToRaster());
        }
    }

    private static void AssertDeleted(SpillRecorder spills) =>
        Assert.All(spills.Created, path => Assert.False(File.Exists(path), $"spill file {path} was not deleted"));

    /// <summary>The stream backend of the <see cref="PdfDocument"/> that a decoded <see cref="Document"/> owns as its backing resource.</summary>
    private static PdfStreamBackend Backend(Document document) =>
        ((PdfDocument)typeof(Document).GetField("_backingResource", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(document)!).Backend!;

    private static RasterImage Noise(int width, int height, int seed)
    {
        var image = new RasterImage(width, height, PixelFormat.Rgb24, 150, 150);
        new Random(seed).NextBytes(image.Data);
        return image;
    }

    /// <summary>
    /// Records the spill files created by the current test only. Listing the shared temp directory instead would also see
    /// the files of other tests and test processes.
    /// </summary>
    private sealed class SpillRecorder : IDisposable
    {
        public SpillRecorder()
        {
            TiffByteSource.TestTempFileCreated.Value = Add;
            PdfStreamBackend.TestTempFileCreated.Value = Add;
        }

        public List<string> Created { get; } = [];

        /// <summary>Earlier spill files that still existed when another was created.</summary>
        public List<string> StillPresentAtNextCreation { get; } = [];

        public void Dispose()
        {
            TiffByteSource.TestTempFileCreated.Value = null;
            PdfStreamBackend.TestTempFileCreated.Value = null;
        }

        private void Add(string path)
        {
            StillPresentAtNextCreation.AddRange(Created.Where(File.Exists));
            Created.Add(path);
        }
    }

    /// <summary>A forward-only output: async-only, or a synchronous <see cref="ForwardOnlyStream"/>.</summary>
    private sealed class OutputStream : IDisposable
    {
        private readonly MemoryStream _sink = new();

        public OutputStream(bool asynchronous) =>
            Target = asynchronous ? AsyncOnlyStream.ForWriting() : new ForwardOnlyStream(_sink, readable: false);

        public Stream Target { get; }

        public byte[] ToArray() => Target is AsyncOnlyStream asyncOnly ? asyncOnly.ToArray() : _sink.ToArray();

        public void Dispose()
        {
            Target.Dispose();
            _sink.Dispose();
        }
    }

    /// <summary>A synchronous, non-seekable input that counts what is read and can fail part-way.</summary>
    private sealed class SyncInputStream(byte[] data, long failAfterBytes) : MemoryStream(data, writable: false)
    {
        public long BytesRead { get; private set; }

        public override bool CanSeek => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override long Seek(long offset, SeekOrigin loc) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) // MemoryStream's other overloads call this one
        {
            if (failAfterBytes > 0 && BytesRead >= failAfterBytes)
            {
                throw new IOException("Simulated connection reset.");
            }

            int read = base.Read(buffer, offset, failAfterBytes > 0 ? (int)Math.Min(count, failAfterBytes - BytesRead) : count);
            BytesRead += read;
            return read;
        }
    }
}
