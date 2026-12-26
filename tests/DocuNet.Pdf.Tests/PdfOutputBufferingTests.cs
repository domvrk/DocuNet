using System.IO.Compression;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Pdf.Html;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// The writers behind <see cref="PdfMerger"/> and <see cref="PdfDocumentBuilder"/> collect small writes into blocks of
/// about 64 KB, without changing the bytes, the order of the writes and the flush, or how a failing output is reported. A
/// <see cref="PdfWriter"/> made by a user of the library writes at once.
/// </summary>
public sealed class PdfOutputBufferingTests
{
    private const int BufferSize = 64 * 1024;

    /// <summary>The most one collected block can hold: a full buffer plus a small last piece.</summary>
    private const int MaxBlock = BufferSize * 5 / 4;

    private static readonly Lazy<byte[]> SmallPdf = new(() => TextPages(3).ToArray());
    private static readonly Lazy<byte[]> LargePdf = new(() => TextPages(400).ToArray());

    /// <summary>Each way the library writes a whole PDF made of many small objects.</summary>
    public static TheoryData<string, bool> Writers()
    {
        var data = new TheoryData<string, bool>();
        foreach (string kind in (string[])["merge", "merge-documents", "save", "html", "codec"])
        {
            data.Add(kind, false);
            data.Add(kind, true);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Writers))]
    public async Task Small_Writes_Are_Collected_And_The_Bytes_Do_Not_Change(string kind, bool useAsync)
    {
        using var expected = new MemoryStream();
        await WriteDocumentAsync(kind, expected, useAsync: false);
        var output = new RecordingStream(useAsync);

        await WriteDocumentAsync(kind, output, useAsync);

        Assert.Equal(expected.ToArray(), output.ToArray());
        Assert.True(expected.Length > 2 * BufferSize, $"only {expected.Length} bytes");
        Assert.InRange(output.Writes.Count, 2, (int)(expected.Length / (BufferSize / 2)) + 2);
        Assert.InRange(output.Writes.Max(), BufferSize / 2, MaxBlock);
        Assert.Equal(1, output.Flushes);
        Assert.Equal(expected.Length, output.LengthAtFlush);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Small_Document_Is_One_Write(bool useAsync)
    {
        var output = new RecordingStream(useAsync);
        await MergeAsync([SmallPdf.Value], output, useAsync);
        Assert.Equal(output.ToArray().Length, Assert.Single(output.Writes));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Large_Objects_Go_Straight_Through_In_Order(bool useAsync)
    {
        var uncompressed = new PdfImageEncodingOptions { FlateLevel = CompressionLevel.NoCompression };
        PdfDocumentBuilder builder = TextPages(2)
            .AddImagePage(Pattern(600, 500, PixelFormat.Gray8), uncompressed)
            .AddTextPage("between")
            .AddImagePage(Pattern(700, 500, PixelFormat.Gray8), uncompressed);
        byte[] expected = builder.ToArray();

        var saved = new RecordingStream(useAsync);
        await SaveAsync(builder, saved, useAsync);
        var merged = new RecordingStream(useAsync);
        await MergeAsync([expected], merged, useAsync);

        Assert.Equal(expected, saved.ToArray());
        Assert.Equal(MergeInMemory(expected), merged.ToArray());
        foreach (RecordingStream output in (RecordingStream[])[saved, merged])
        {
            Assert.Equal(2, output.Writes.Count(size => size > MaxBlock)); // each image in one piece of its own
            Assert.InRange(output.Writes.Count, 3, 5);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Seekable_Output_Is_Continued_From_And_Left_At_The_Right_Position(bool useAsync)
    {
        byte[] prefix = new byte[1000];
        byte[] expected = MergeInMemory(LargePdf.Value, prefix);
        var output = new RecordingStream(useAsync, seekable: true, prefix);

        await MergeAsync([LargePdf.Value], output, useAsync);

        Assert.Equal(expected, output.ToArray()); // the offsets count from the start of the stream
        Assert.Equal(expected.Length, output.Position);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Rejected_First_Input_Never_Touches_The_Output(bool useAsync)
    {
        var output = new RecordingStream(useAsync);
        await Assert.ThrowsAsync<PdfParseException>(() => MergeAsync([TestHelpers.Latin1("not a PDF"), SmallPdf.Value], output, useAsync));
        Assert.Empty(output.Writes);
        Assert.Equal(0, output.Flushes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Rejected_Later_Input_Leaves_The_Blocks_Written_So_Far(bool useAsync)
    {
        byte[] garbage = TestHelpers.Latin1("not a PDF");
        byte[] complete = MergeInMemory(LargePdf.Value);

        var output = new RecordingStream(useAsync);
        await Assert.ThrowsAsync<PdfParseException>(() => MergeAsync([LargePdf.Value, garbage], output, useAsync));
        byte[] written = output.ToArray();
        Assert.InRange(written.Length, BufferSize / 2, complete.Length - 1);
        Assert.Equal(complete[..written.Length], written);
        Assert.Equal(0, output.Flushes);

        var small = new RecordingStream(useAsync);
        await Assert.ThrowsAsync<PdfParseException>(() => MergeAsync([SmallPdf.Value, garbage], small, useAsync));
        Assert.Empty(small.Writes);

        // A plain MemoryStream is written directly, so it holds every finished object.
        using var memory = new MemoryStream();
        await Assert.ThrowsAsync<PdfParseException>(() => MergeAsync([SmallPdf.Value, garbage], memory, useAsync));
        Assert.Equal(TestHelpers.Latin1("\nendobj\n"), memory.ToArray()[^8..]);
    }

    [Theory]
    [MemberData(nameof(Writers))]
    public async Task A_Failed_Write_Or_Flush_Is_Reported_As_It_Is_And_Never_Retried(string kind, bool useAsync)
    {
        var complete = new RecordingStream(useAsync);
        await WriteDocumentAsync(kind, complete, useAsync);

        for (int failing = 1; failing <= complete.Writes.Count; failing++)
        {
            var output = new RecordingStream(useAsync) { FailAtWrite = failing };
            IOException error = await Assert.ThrowsAsync<IOException>(() => WriteDocumentAsync(kind, output, useAsync));
            Assert.Same(output.Failure, error);
            Assert.Equal(failing, output.Attempts);
            Assert.Equal(0, output.Flushes);
        }

        var unflushed = new RecordingStream(useAsync) { FailAtFlush = true };
        Assert.Same(unflushed.Failure, await Assert.ThrowsAsync<IOException>(() => WriteDocumentAsync(kind, unflushed, useAsync)));
        Assert.Equal((complete.Writes.Count, 1), (unflushed.Attempts, unflushed.Flushes));
    }

    [Theory]
    [InlineData("merge")]
    [InlineData("save")]
    [InlineData("codec")]
    public async Task Cancelling_During_A_Write_Stops_There(string kind)
    {
        using var cancellation = new CancellationTokenSource();
        var output = new RecordingStream(useAsync: true) { CancelAtWrite = 1, Cancellation = cancellation };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WriteDocumentAsync(kind, output, useAsync: true, cancellation.Token));
        Assert.Equal(1, output.Attempts);
        Assert.Equal(0, output.Flushes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Encoding_Small_Pages_That_Stops_Part_Way_Leaves_The_Output_Empty(bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        int rendered = 0;
        var pages = Enumerable.Range(0, 6).Select(_ => DocumentPage.FromVector(72, 72, _ =>
        {
            if (++rendered == 3)
            {
                if (!cancel)
                {
                    throw new InvalidDataException("Simulated render failure.");
                }

                cancellation.Cancel();
            }

            return Pattern(8, 8, PixelFormat.Rgb24);
        }));
        using var document = new Document(pages, DocumentFormat.Unknown);
        var output = new RecordingStream(useAsync: true);

        Exception? error = await Record.ExceptionAsync(() => new PdfCodec().EncodeAsync(document, output, cancellationToken: cancellation.Token).AsTask());

        Assert.True(cancel ? error is OperationCanceledException : error is InvalidDataException, $"unexpected: {error}");
        Assert.Equal(3, rendered);
        Assert.Equal(0, output.Attempts); // two finished pages were still in the buffer
        Assert.Equal(0, output.Flushes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Buffered_Writer_Faults_And_Drops_Its_Bytes_When_The_Output_Fails(bool useAsync)
    {
        var output = new RecordingStream(useAsync) { FailAtWrite = 1 };
        PdfWriter writer = PdfWriter.CreateBuffered(output, deferOutput: useAsync);
        var filler = new PdfStream(PdfDictionary.Empty, new byte[30_000]);

        await Assert.ThrowsAsync<IOException>(async () =>
        {
            for (int i = 0; i < 4; i++)
            {
                await WriteObjectAsync(filler);
            }
        });

        Assert.True(writer.IsFaulted);
        await Assert.ThrowsAsync<InvalidOperationException>(() => WriteObjectAsync(filler));
        await Assert.ThrowsAsync<InvalidOperationException>(() => writer.FlushAsync().AsTask());
        Assert.Equal((1, 0), (output.Attempts, output.Flushes));

        async Task WriteObjectAsync(PdfObject value)
        {
            if (useAsync)
            {
                await writer.WriteObjectAsync(value);
            }
            else
            {
#pragma warning disable S6966 // deliberately synchronous: this is the synchronous half of the test
                writer.WriteObject(value);
#pragma warning restore S6966
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Writer_Made_By_The_User_Writes_At_Once(bool useAsync)
    {
        var output = new RecordingStream(useAsync);
#pragma warning disable S6966 // deliberately synchronous: this is the synchronous half of the test
        PdfWriter writer = useAsync ? await PdfWriter.CreateAsync(output) : new PdfWriter(output);
        Assert.Equal(15, output.ToArray().Length); // the header

        for (int i = 0; i < 3; i++)
        {
            _ = useAsync ? await writer.WriteObjectAsync(new PdfInteger(i)) : writer.WriteObject(new PdfInteger(i));
            Assert.Equal(writer.Position, output.ToArray().Length);
            Assert.Equal(3 + i, output.Writes.Count);
        }
#pragma warning restore S6966
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unusable_Outputs_Are_Refused_As_Before(bool useAsync)
    {
        var closed = new BufferedStream(new MemoryStream());
        await closed.DisposeAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => SaveAsync(TextPages(1), closed, useAsync));
        await Assert.ThrowsAsync<ArgumentException>(() => SaveAsync(TextPages(1), new MemoryStream([], writable: false), useAsync));

        // The output given again as a later input.
        var output = new RecordingStream(useAsync);
        IEnumerable<Stream> inputs = [new MemoryStream(SmallPdf.Value), output];
        ArgumentException error = await Assert.ThrowsAsync<ArgumentException>(async () =>
        {
            if (useAsync)
            {
                await PdfMerger.MergeAsync(inputs, output);
            }
            else
            {
#pragma warning disable S6966 // deliberately synchronous: this is the synchronous half of the test
                PdfMerger.Merge(inputs, output);
#pragma warning restore S6966
            }
        });
        Assert.Equal("inputs", error.ParamName);
    }

    private static PdfDocumentBuilder TextPages(int count)
    {
        var builder = new PdfDocumentBuilder();
        for (int page = 0; page < count; page++)
        {
            int number = page;
            builder.AddPage(graphics =>
            {
                for (int line = 0; line < 20; line++)
                {
                    graphics.DrawText($"Page {number}, line {line}: {(number * 7919) + (line * 31)}", 50, 40 + (line * 18), 10);
                }
            });
        }

        return builder;
    }

    private static async Task WriteDocumentAsync(string kind, Stream output, bool useAsync, CancellationToken cancellationToken = default)
    {
        switch (kind)
        {
            case "merge":
                await MergeAsync([LargePdf.Value], output, useAsync, cancellationToken);
                break;
            case "merge-documents":
                using (PdfDocument document = PdfDocument.Open(LargePdf.Value))
                {
                    await RunAsync(
                        useAsync,
                        () => PdfMerger.Merge([document], output),
                        () => PdfMerger.MergeAsync([document], output, cancellationToken: cancellationToken));
                }

                break;
            case "save":
                await SaveAsync(TextPages(400), output, useAsync, cancellationToken);
                break;
            case "html":
                string html = string.Concat(Enumerable.Range(0, 6000).Select(i => $"<p>Paragraph {i} <b>{i * 7919}</b></p>"));
                await RunAsync(
                    useAsync,
                    () => HtmlToPdfConverter.Convert(html, output),
                    () => HtmlToPdfConverter.ConvertAsync(html, output, cancellationToken: cancellationToken));
                break;
            case "codec":
                var pages = new Document(Enumerable.Range(0, 200).Select(i => DocumentPage.FromRaster(Pattern(40 + i, 30, PixelFormat.Rgb24))));
                await RunAsync(
                    useAsync,
                    () => new PdfCodec().Encode(pages, output),
                    () => new PdfCodec().EncodeAsync(pages, output, cancellationToken: cancellationToken).AsTask());
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }
    }

    private static byte[] MergeInMemory(byte[] input, byte[]? prefix = null)
    {
        using var output = new MemoryStream();
        output.Write(prefix ?? []);
        PdfMerger.Merge([new MemoryStream(input, writable: false)], output);
        return output.ToArray();
    }

    private static Task MergeAsync(byte[][] inputs, Stream output, bool useAsync, CancellationToken cancellationToken = default)
    {
        IEnumerable<Stream> streams = inputs.Select(input => new MemoryStream(input, writable: false));
        return RunAsync(
            useAsync,
            () => PdfMerger.Merge(streams, output),
            () => PdfMerger.MergeAsync(streams, output, cancellationToken: cancellationToken));
    }

    private static Task SaveAsync(PdfDocumentBuilder builder, Stream output, bool useAsync, CancellationToken cancellationToken = default) =>
        RunAsync(useAsync, () => builder.Save(output), () => builder.SaveAsync(output, cancellationToken));

    private static async Task RunAsync(bool useAsync, Action synchronous, Func<Task> asynchronous)
    {
        if (useAsync)
        {
            await asynchronous();
        }
        else
        {
            synchronous();
        }
    }

    /// <summary>
    /// Records every write and flush, and refuses synchronous calls when it is asynchronous and the other way round. It
    /// can fail at a given write or at the flush, or cancel a token during a write.
    /// </summary>
    private sealed class RecordingStream(bool useAsync, bool seekable = false, byte[]? prefix = null) : Stream
    {
        private readonly List<byte> _data = [.. prefix ?? []];

        public List<int> Writes { get; } = [];

        public int Attempts { get; private set; }

        public int Flushes { get; private set; }

        public long LengthAtFlush { get; private set; }

        public int FailAtWrite { get; init; }

        public bool FailAtFlush { get; init; }

        public IOException Failure { get; } = new("Simulated network failure.");

        public int CancelAtWrite { get; init; }

        public CancellationTokenSource? Cancellation { get; init; }

        public override bool CanRead => false;

        public override bool CanSeek => seekable;

        public override bool CanWrite => true;

        public override long Length => seekable ? _data.Count : throw new NotSupportedException();

        public override long Position
        {
            get => seekable ? _data.Count : throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public byte[] ToArray() => [.. _data];

        public override void Write(byte[] buffer, int offset, int count) => Record(buffer.AsSpan(offset, count), isAsync: false);

        public override void Write(ReadOnlySpan<byte> buffer) => Record(buffer, isAsync: false);

        public override void Flush() => RecordFlush(isAsync: false);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            Record(buffer.Span, isAsync: true);
            cancellationToken.ThrowIfCancellationRequested();
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            await Task.Yield();
            RecordFlush(isAsync: true);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        private void Record(ReadOnlySpan<byte> bytes, bool isAsync)
        {
            RequireMode(isAsync);
            Attempts++;
            if (Attempts == FailAtWrite)
            {
                throw Failure;
            }

            if (Attempts == CancelAtWrite)
            {
                Cancellation!.Cancel();
            }

            Writes.Add(bytes.Length);
            _data.AddRange(bytes);
        }

        private void RecordFlush(bool isAsync)
        {
            RequireMode(isAsync);
            Flushes++;
            LengthAtFlush = _data.Count;
            if (FailAtFlush)
            {
                throw Failure;
            }
        }

        private void RequireMode(bool isAsync)
        {
            if (isAsync != useAsync)
            {
                throw new NotSupportedException(isAsync ? "Unexpected asynchronous call." : "Synchronous operations are disallowed.");
            }
        }
    }
}
