using System.Globalization;
using DocuNet.Imaging;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;
using Xunit;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// How the page tree of a stream-backed document is read: neighbouring page objects share a read of the input whatever
/// order <c>/Kids</c> lists them in, and an input that is slow, short, failing or cancelled behaves as it would with a
/// read per page.
/// </summary>
public sealed class StreamingPageWalkTests
{
    private const int WindowSize = 64 * 1024;

    /// <summary>Reads made besides those of the page objects: header, startxref, cross-reference table and tree nodes.</summary>
    private const int OtherReads = 12;

    public enum KidOrder
    {
        File,
        Reversed,
        Shuffled,
    }

    [Theory]
    [InlineData(KidOrder.File, false)]
    [InlineData(KidOrder.File, true)]
    [InlineData(KidOrder.Reversed, false)]
    [InlineData(KidOrder.Reversed, true)]
    [InlineData(KidOrder.Shuffled, false)]
    [InlineData(KidOrder.Shuffled, true)]
    public void Neighbouring_Pages_Share_Reads(KidOrder order, bool lenient)
    {
        const int PageCount = 1000;
        byte[] pdf = FlatPdf(PageCount, order, gap: 900);
        var options = new PdfOpenOptions { Lenient = lenient };
        using var input = new ScriptedStream(pdf);
        using PdfDocument document = PdfDocument.OpenStreaming(input, options);

        Assert.Equal(PageWidths(PdfDocument.Open(pdf, options)), PageWidths(document));

        // Each window but the last serves all its bytes except the length of one parse window.
        int windows = (pdf.Length / (WindowSize - PdfByteSource.DefaultWindowSize)) + 1;
        Assert.InRange(input.Reads, 1, windows + OtherReads);
        Assert.InRange(input.BytesRead, 1, (long)(windows + OtherReads) * WindowSize);
    }

    [Fact]
    public void Identify_Shares_Reads_Between_Neighbouring_Pages()
    {
        byte[] pdf = FlatPdf(1000, KidOrder.File, gap: 900);
        using var input = new ScriptedStream(pdf);

        Assert.Equal(1000, new PdfCodec().Identify(input).PageCount);
        Assert.InRange(input.Reads, 1, (pdf.Length / (WindowSize - PdfByteSource.DefaultWindowSize)) + 1 + OtherReads);
    }

    [Fact]
    public void Pages_Far_Apart_Take_One_Window_Each()
    {
        const int PageCount = 20;
        byte[] pdf = FlatPdf(PageCount, KidOrder.File, gap: 300_000);
        using var input = new ScriptedStream(pdf);
        using PdfDocument document = PdfDocument.OpenStreaming(input);
        input.Reset();

        Assert.Equal(PageCount, document.PageCount);
        Assert.InRange(input.Reads, PageCount - 1, PageCount + 1); // OpenStreaming may already cache the last page's block
        Assert.InRange(input.BytesRead, 1, (PageCount + 1L) * WindowSize);
        Assert.Equal(WindowSize, input.LargestRead);
    }

    [Fact]
    public void A_Kid_With_The_Wrong_Generation_Is_Not_Read()
    {
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(4, "<< /Type /Page /MediaBox [0 0 7 7] >>");
        pdf.Write("%" + new string('x', 2 * WindowSize) + "\n");
        pdf.Object(2, "<< /Type /Pages /Kids [3 0 R 4 5 R] /Count 2 >>");
        pdf.Object(3, "<< /Type /Page /MediaBox [0 0 5 5] >>");
        pdf.XrefTable(5, "/Root 1 0 R");
        using var input = new ScriptedStream(pdf.ToArray());
        using PdfDocument document = PdfDocument.OpenStreaming(input);
        input.Reset();

        Assert.Equal([5], PageWidths(document));
        Assert.InRange(input.Reads, 0, 2); // the tree root and page 3 are neighbours; object 4 is far away
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1400)]
    public void Inputs_Returning_Few_Bytes_Per_Read_Give_The_Same_Pages(int bytesPerRead)
    {
        byte[] pdf = FlatPdf(60, KidOrder.Shuffled, gap: 900);
        using var input = new ScriptedStream(pdf) { MaxBytesPerRead = bytesPerRead };
        using PdfDocument document = PdfDocument.OpenStreaming(input);

        Assert.Equal(PageWidths(PdfDocument.Open(pdf)), PageWidths(document));
    }

    /// <summary>An input that ends before its declared length fails the walk, every time, instead of losing pages.</summary>
    [Theory]
    [InlineData(KidOrder.File)]
    [InlineData(KidOrder.Reversed)]
    [InlineData(KidOrder.Shuffled)]
    public void Input_Shorter_Than_Its_Length_Is_Reported(KidOrder order)
    {
        byte[] pdf = FlatPdf(300, order, gap: 900);
        for (int end = pdf.Length / 3; end < pdf.Length * 2 / 3; end += 9_973)
        {
            using var input = new ScriptedStream(pdf);
            using PdfDocument document = PdfDocument.OpenStreaming(input);
            input.End = end; // cut off after opening, which needs the end of the file

            Assert.Throws<PdfParseException>(() => document.PageCount);
            Assert.Throws<PdfParseException>(() => document.PageCount);

            input.End = pdf.Length;
            Assert.Equal(PageWidths(PdfDocument.Open(pdf)), PageWidths(document));
        }
    }

    [Fact]
    public void A_Failing_Read_Reaches_The_Caller_And_The_Walk_Can_Be_Repeated()
    {
        byte[] pdf = FlatPdf(12, KidOrder.Shuffled, gap: 300_000);
        int[] expected = PageWidths(PdfDocument.Open(pdf));
        for (int read = 1; read <= 4; read++)
        {
            using var input = new ScriptedStream(pdf);
            using PdfDocument document = PdfDocument.OpenStreaming(input);
            input.Reset();
            input.OnRead = count => _ = count == read ? throw new IOException("disconnected") : count;

            Assert.Equal("disconnected", Assert.Throws<IOException>(() => document.PageCount).Message);
            Assert.Equal(read, input.Reads); // not retried behind the caller's back
            Assert.Equal(expected, PageWidths(document));
        }
    }

    [Fact]
    public void No_Read_Follows_Cancellation_Whichever_Read_Cancels()
    {
        const int PageCount = 12;
        byte[] pdf = FlatPdf(PageCount, KidOrder.Shuffled, gap: 300_000);
        for (int read = 1; read < PageCount; read++)
        {
            using var cancellation = new CancellationTokenSource();
            using var input = new ScriptedStream(pdf);
            using PdfDocument document = PdfDocument.OpenStreaming(input);
            input.Reset();
            input.OnRead = count =>
            {
                if (count == read)
                {
                    cancellation.Cancel();
                }
            };

            Assert.ThrowsAny<OperationCanceledException>(() => document.TryGetPages(int.MaxValue, out _, cancellation.Token));
            Assert.Equal(read, input.Reads);
            Assert.Equal(PageCount, document.PageCount);
        }
    }

    /// <summary>The scan of <c>/Kids</c> that precedes the first read stops too, even when it finds nothing to load.</summary>
    [Fact]
    public void Cancellation_Interrupts_The_Scan_Of_Kids()
    {
        using var input = new ScriptedStream(FlatPdf(3, KidOrder.File, gap: 900));
        using PdfDocument document = PdfDocument.OpenStreaming(input);
        var kids = new PdfArray([.. Enumerable.Range(1000, 1000).Select(n => new PdfIndirectReference(n, 0))]);
        input.Reset();

        document.LoadInFileOrder(kids, CancellationToken.None); // no such objects: nothing to load
        Assert.ThrowsAny<OperationCanceledException>(() => document.LoadInFileOrder(kids, new CancellationToken(canceled: true)));
        Assert.Equal(0, input.Reads);
    }

    /// <summary>A page object too long for one window is not read on once the read of its start was cancelled.</summary>
    [Fact]
    public void Cancellation_During_A_Prefetch_Stops_Before_The_Object_Is_Parsed()
    {
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Write("%" + new string('y', 2 * WindowSize) + "\n"); // keep object 3 outside the header block cached by OpenStreaming
        pdf.Object(3, $"<< /Type /Page /MediaBox [0 0 5 5] /Note ({new string('x', 4 * WindowSize)}) >>");
        pdf.Object(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        pdf.XrefTable(4, "/Root 1 0 R");
        using var cancellation = new CancellationTokenSource();
        using var input = new ScriptedStream(pdf.ToArray());
        using PdfDocument document = PdfDocument.OpenStreaming(input);
        Assert.IsType<PdfDictionary>(document.GetObject(new PdfObjectId(2, 0)), exactMatch: false);
        input.Reset();
        input.OnRead = _ => cancellation.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => document.TryGetPages(int.MaxValue, out _, cancellation.Token));
        Assert.Equal(1, input.Reads);
        Assert.Equal([5], PageWidths(document));
    }

    [Fact]
    public void Pages_Can_Be_Loaded_From_Several_Threads()
    {
        byte[] pdf = FlatPdf(500, KidOrder.Shuffled, gap: 900);
        int[] expected = PageWidths(PdfDocument.Open(pdf));
        using var input = new ScriptedStream(pdf);
        using PdfDocument document = PdfDocument.OpenStreaming(input);

        Parallel.For(0, 8, i =>
        {
            Assert.IsType<PdfDictionary>(document.GetObject(new PdfObjectId(3 + (i * 50), 0)), exactMatch: false);
            Assert.Equal(expected, PageWidths(document));
        });
    }

    private static int[] PageWidths(PdfDocument document) => [.. document.Pages.Select(p => (int)p.MediaBox.Width)];

    /// <summary>
    /// Pages 3, 4, … in file order, <paramref name="gap"/> bytes of comment apart and each with a width of its own,
    /// under one <c>/Pages</c> node after them that lists them in <paramref name="order"/>.
    /// </summary>
    private static byte[] FlatPdf(int pageCount, KidOrder order, int gap)
    {
        var pdf = new PdfTestBuilder();
        string filler = "%" + new string('x', gap) + "\n";
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        for (int i = 0; i < pageCount; i++)
        {
            pdf.Object(3 + i, string.Create(CultureInfo.InvariantCulture, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {i + 1} 10] >>"));
            pdf.Write(filler);
        }

        int[] kids = [.. Enumerable.Range(3, pageCount)];
        switch (order)
        {
            case KidOrder.Reversed:
                Array.Reverse(kids);
                break;
            case KidOrder.Shuffled:
                new Random(5).Shuffle(kids);
                break;
        }

        pdf.Object(2, $"<< /Type /Pages /Count {pageCount} /Kids [{string.Join(' ', kids.Select(k => $"{k} 0 R"))}] >>");
        pdf.XrefTable(3 + pageCount, "/Root 1 0 R");
        return pdf.ToArray();
    }

    /// <summary>A seekable input that counts its reads and can return few bytes, end early or run code on a read.</summary>
    private sealed class ScriptedStream(byte[] data) : MemoryStream(data, writable: false)
    {
        public int Reads { get; private set; }

        public long BytesRead { get; private set; }

        public int LargestRead { get; private set; }

        public int MaxBytesPerRead { get; init; } = int.MaxValue;

        public int End { get; set; } = data.Length;

        public Action<int>? OnRead { get; set; }

        public void Reset() => (Reads, BytesRead, LargestRead) = (0, 0, 0);

        public override int Read(byte[] buffer, int offset, int count) // MemoryStream's other overloads call this one
        {
            Reads++;
            OnRead?.Invoke(Reads);
            int allowed = (int)Math.Clamp(End - Position, 0, Math.Min(count, MaxBytesPerRead));
            int read = base.Read(buffer, offset, allowed);
            BytesRead += read;
            LargestRead = Math.Max(LargestRead, read);
            return read;
        }
    }
}
