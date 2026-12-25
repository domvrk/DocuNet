using System.Text;
using DocuNet.Core.Imaging;
using DocuNet.Pdf.Filters;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;
using static DocuNet.Pdf.Tests.TestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// Bounds of stream-backed documents (<see cref="PdfDocument.OpenStreaming"/>): uncached large streams keep their
/// identity, damaged files are recovered without reading them whole, caches stay within their byte budgets, and a
/// disposed document cannot be rendered.
/// </summary>
public sealed class StreamingPdfBoundsTests
{
    /// <summary>Over <see cref="PdfDocument.MaxCachedStreamBytes"/>, so the stream is never kept in the object cache.</summary>
    private const int LargeStreamPadding = PdfDocument.MaxCachedStreamBytes + 4096;

    // ---------------------------------------------------------------- identity of uncached streams

    [Fact]
    public void Repeated_Contents_Reference_To_A_Large_Stream_Is_Loaded_Once_And_Hits_The_Budget_Early()
    {
        byte[] content = PaddedContent("0 0 1 rg 10 10 30 30 re f");
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [3 0 R 5 0 R] /Count 2 >>");
        pdf.Object(3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Contents [{Repeat("4 0 R", 5000)}] >>");
        pdf.Stream(4, "", content);
        pdf.Object(5, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Contents [4 0 R 4 0 R 4 0 R] >>");
        pdf.XrefTable(6, "/Root 1 0 R");
        byte[] bytes = pdf.ToArray();
        var filters = new PdfFilterPipeline([new FlateDecodeFilter()]) { MaxDecodedStreamBytes = 1024 * 1024 };

        using PdfDocument streamed = PdfDocument.OpenStreaming(new MemoryStream(bytes, writable: false), new PdfOpenOptions { Filters = filters });
        _ = streamed.Pages; // load the page tree first: only the content streams are counted below

        // 5000 × 70 KB exceeds the 1 MiB budget after a few parts; the stream is read once, not 5000 times.
        long before = streamed.ParseStatistics.Parses;
        PdfFilterException limit = Assert.Throws<PdfFilterException>(() => streamed.Pages[0].GetDecodedContentBytes());
        Assert.True(limit.IsLimitExceeded);
        Assert.InRange(streamed.ParseStatistics.Parses - before, 0, 1);

        // Within the budget, the repeated stream renders as from memory and is still loaded once.
        before = streamed.ParseStatistics.Parses;
        RasterImage expected = PdfDocument.Open(bytes, new PdfOpenOptions { Filters = filters }).Pages[1].Render(72);
        AssertPixelsEqual(expected, streamed.Pages[1].Render(72));
        Assert.InRange(streamed.ParseStatistics.Parses - before, 0, 2);
    }

    [Fact]
    public void Cyclic_Large_Form_XObject_Is_Detected_When_Streaming()
    {
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        pdf.Object(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Contents 4 0 R /Resources << /XObject << /Fm0 5 0 R >> >> >>");
        pdf.Stream(4, "", Latin1("/Fm0 Do"));
        pdf.Stream(5, "/Type /XObject /Subtype /Form /BBox [0 0 100 100] /Resources << /XObject << /Fm0 5 0 R >> >>",
            PaddedContent("0 0 1 rg 10 10 50 50 re f\n/Fm0 Do"));
        pdf.XrefTable(6, "/Root 1 0 R");
        byte[] bytes = pdf.ToArray();

        RasterImage expected = PdfDocument.Open(bytes).Pages[0].Render(72);
        using PdfDocument streamed = PdfDocument.OpenStreaming(new MemoryStream(bytes, writable: false));
        _ = streamed.Pages; // load the page tree first: only what rendering loads is counted below
        long before = streamed.ParseStatistics.Parses;

        // Without stable identity every nested lookup is a new instance: the cycle would run into the form depth limit.
        AssertPixelsEqual(expected, streamed.Pages[0].Render(72));
        Assert.InRange(streamed.ParseStatistics.Parses - before, 0, 4);
    }

    [Fact]
    public void Repeated_Large_Image_And_Form_XObjects_Are_Loaded_Once_Per_Render_When_Streaming()
    {
        var image = new byte[300 * 300];
        for (int i = 0; i < image.Length; i++)
        {
            image[i] = (byte)((i * 7) ^ (i / 300));
        }

        var content = new StringBuilder();
        for (int i = 0; i < 40; i++)
        {
            content.Append($"q 10 0 0 10 {i % 8 * 12} {i / 8 * 12} cm /Im0 Do Q\n/Fm0 Do\n");
        }

        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        pdf.Object(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Contents 4 0 R /Resources << /XObject << /Im0 5 0 R /Fm0 6 0 R >> >> >>");
        pdf.Stream(4, "", Latin1(content.ToString()));
        pdf.Stream(5, "/Type /XObject /Subtype /Image /Width 300 /Height 300 /ColorSpace /DeviceGray /BitsPerComponent 8", image);
        pdf.Stream(6, "/Type /XObject /Subtype /Form /BBox [0 0 100 100]", PaddedContent("1 0 0 RG 0 0 m 100 100 l S"));
        pdf.XrefTable(7, "/Root 1 0 R");
        byte[] bytes = pdf.ToArray();
        Assert.True(image.Length > PdfDocument.MaxCachedStreamBytes);

        RasterImage expected = PdfDocument.Open(bytes).Pages[0].Render(72);
        using PdfDocument streamed = PdfDocument.OpenStreaming(new MemoryStream(bytes, writable: false));
        _ = streamed.Pages; // load the page tree first: only what rendering loads is counted below
        long before = streamed.ParseStatistics.Parses;
        AssertPixelsEqual(expected, streamed.Pages[0].Render(72));

        // The content stream, the image and the form (each at most once per pass), not once per 'Do'.
        Assert.InRange(streamed.ParseStatistics.Parses - before, 0, 8);
        Assert.False(streamed.CachesStreamLargerThan(PdfDocument.MaxCachedStreamBytes));
    }

    // ---------------------------------------------------------------- damaged files are not read whole

    [Fact]
    public void Missing_Length_Is_Recovered_Without_Reading_A_Large_Unrelated_Tail()
    {
        (byte[] bytes, byte[] content) = MissingLengthPdfWithLargeTail(validXref: true);
        var input = new CountingStream(bytes);
        using PdfDocument streamed = PdfDocument.OpenStreaming(input);
        input.Reset();

        var stream = Assert.IsType<PdfStream>(streamed.GetObject(4));

        Assert.Equal(content, stream.RawData.ToArray());
        Assert.InRange(input.MaxRead, 0, 512 * 1024);
        Assert.InRange(input.TotalRead, 0, 1024 * 1024); // the file is over 8 MiB
    }

    [Theory]
    [InlineData(100)]          // fits inside the initial window; declared /Length is still bogus and huge
    [InlineData(100 * 1024)]   // larger than the initial window; requires chunked endstream scan
    public void Oversized_Wrong_Length_Falls_Back_To_Endstream_Scan_Without_Reading_Large_Tail(int contentSize)
    {
        byte[] content = PaddedContent("0 0 1 rg 0 0 10 10 re f", contentSize);
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        pdf.Object(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 20 20] /Contents 4 0 R >>");
        pdf.RawStream(4, "<< /Length 6000000 >>", content);
        pdf.Write("%").Write(Encoding.Latin1.GetBytes(new string('t', 8 * 1024 * 1024))).Write("\n");
        pdf.XrefTable(5, "/Root 1 0 R");

        var input = new CountingStream(pdf.ToArray());
        using PdfDocument streamed = PdfDocument.OpenStreaming(input);
        input.Reset();

        var stream = Assert.IsType<PdfStream>(streamed.GetObject(4));

        Assert.Equal(content, stream.RawData.ToArray());
        Assert.InRange(input.MaxRead, 0, 512 * 1024);
        Assert.InRange(input.TotalRead, 0, 1024 * 1024); // must not double up to the bogus 6 MiB /Length
    }

    [Fact]
    public void Xref_Rebuild_Scans_A_Large_File_In_Chunks()
    {
        (byte[] bytes, byte[] content) = MissingLengthPdfWithLargeTail(validXref: false);
        var input = new CountingStream(bytes);

        using PdfDocument streamed = PdfDocument.OpenStreaming(input);

        Assert.True(streamed.CrossReferenceTable.WasRebuilt);
        Assert.Equal(1, streamed.PageCount);
        Assert.Equal(content, Assert.IsType<PdfStream>(streamed.GetObject(4)).RawData.ToArray());
        Assert.True(input.TotalRead >= bytes.Length / 2, "the rebuild scans the file");
        Assert.InRange(input.MaxRead, 0, 512 * 1024); // but never holds it whole

        // Same result as rebuilding the file in memory.
        PdfDocument inMemory = PdfDocument.Open(bytes);
        Assert.Equal(inMemory.CrossReferenceTable.Entries.OrderBy(e => e.Key), streamed.CrossReferenceTable.Entries.OrderBy(e => e.Key));
    }

    [Fact]
    public void Stream_Without_Endstream_Fails_Without_Reading_The_File_Into_One_Window()
    {
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [] /Count 0 >>");
        pdf.Object(3, "(before)");
        long offset = pdf.Position;
        pdf.Write("4 0 obj\n<< >>\nstream\n").Write(new byte[2 * 1024 * 1024]).Write("\nendobj\n");
        long xref = pdf.Position;
        pdf.Write($"xref\n0 5\n0000000000 65535 f \n{pdf.OffsetOf(1):D10} 00000 n \n{pdf.OffsetOf(2):D10} 00000 n \n" +
                  $"{pdf.OffsetOf(3):D10} 00000 n \n{offset:D10} 00000 n \ntrailer\n<< /Size 5 /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        var input = new CountingStream(pdf.ToArray());

        using PdfDocument streamed = PdfDocument.OpenStreaming(input);
        input.Reset();

        Assert.Same(PdfNull.Instance, streamed.GetObject(4));
        Assert.InRange(input.MaxRead, 0, 512 * 1024);
    }

    // ---------------------------------------------------------------- cache budgets

    [Fact]
    public void Cached_Small_Streams_Stay_Within_The_Total_Budget_Across_Many_Pages()
    {
        const int Pages = 200; // 200 × 48 KB content streams: about 9.6 MB, over the 8 MiB budget
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, $"<< /Type /Pages /Kids [{string.Join(" ", Enumerable.Range(0, Pages).Select(i => $"{3 + (2 * i)} 0 R"))}] /Count {Pages} >>");
        for (int i = 0; i < Pages; i++)
        {
            pdf.Object(3 + (2 * i), $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 10 10] /Contents {4 + (2 * i)} 0 R >>");
            pdf.Stream(4 + (2 * i), "", PaddedContent($"0 0 {i % 10} 1 re f", 48 * 1024));
        }

        pdf.XrefTable(3 + (2 * Pages), "/Root 1 0 R");

        using PdfDocument streamed = PdfDocument.OpenStreaming(new MemoryStream(pdf.ToArray(), writable: false));
        for (int i = 0; i < Pages; i++)
        {
            Assert.NotEmpty(streamed.Pages[i].GetDecodedContentBytes());
            Assert.InRange(streamed.CachedStreamBytes, 0, PdfDocument.MaxCachedStreamTotalBytes);
        }

        Assert.True(streamed.CachedStreamBytes > PdfDocument.MaxCachedStreamTotalBytes / 2, "small streams are still cached");

        // Evicted streams are read again and give the same content.
        Assert.Equal(PdfDocument.Open(pdf.ToArray()).Pages[0].GetDecodedContentBytes(), streamed.Pages[0].GetDecodedContentBytes());
    }

    [Fact]
    public void Decoded_Object_Streams_Stay_Within_The_Total_Budget()
    {
        const int ObjectStreams = 20; // 20 × 1 MiB decoded: over the 8 MiB budget
        const int Padding = 1024 * 1024;
        var pdf = new PdfTestBuilder("1.5");
        var offsets = new Dictionary<int, long>();
        offsets[1] = pdf.Position;
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        offsets[2] = pdf.Position;
        pdf.Object(2, "<< /Type /Pages /Kids [] /Count 0 >>");
        for (int i = 0; i < ObjectStreams; i++)
        {
            int container = 10 + i;
            string header = $"{100 + i} 0 ";
            byte[] body = Latin1(header + $"(member {i})" + new string(' ', Padding));
            offsets[container] = pdf.Position;
            pdf.Stream(container, $"/Type /ObjStm /N 1 /First {header.Length}", body);
        }

        // An xref stream (W [1 4 2]): direct objects 1, 2 and the containers; members compressed in their container.
        int size = 100 + ObjectStreams + 1;
        byte[] table = new byte[size * 7];
        for (int n = 0; n < size; n++)
        {
            Span<byte> row = table.AsSpan(n * 7, 7);
            if (offsets.TryGetValue(n, out long offset))
            {
                row[0] = 1;
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(row[1..], (uint)offset);
            }
            else if (n >= 100 && n < 100 + ObjectStreams)
            {
                row[0] = 2;
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(row[1..], (uint)(10 + n - 100));
            }
        }

        long xref = pdf.Position;
        pdf.Stream(size, $"/Type /XRef /Size {size + 1} /W [1 4 2] /Index [0 {size}] /Root 1 0 R", table);
        pdf.Write($"startxref\n{xref}\n%%EOF\n");

        using PdfDocument streamed = PdfDocument.OpenStreaming(new MemoryStream(pdf.ToArray(), writable: false));
        Assert.False(streamed.CrossReferenceTable.WasRebuilt);
        for (int i = 0; i < ObjectStreams; i++)
        {
            Assert.Equal($"member {i}", Assert.IsType<PdfString>(streamed.GetObject(100 + i)).GetText());
            (int count, long bytes) = streamed.CachedObjectStreams;
            Assert.InRange(bytes, 1, PdfDocument.MaxCachedObjectStreamTotalBytes);
            Assert.InRange(count, 1, ObjectStreams);
        }

        Assert.True(streamed.CachedObjectStreams.Count < ObjectStreams, "older object streams were evicted");
    }

    // ---------------------------------------------------------------- lifetime and arguments

    [Fact]
    public void Retained_Blank_Page_Cannot_Be_Rendered_After_Dispose_Or_Input_Close()
    {
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        pdf.Object(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 20 20] >>");
        pdf.XrefTable(4, "/Root 1 0 R");
        byte[] bytes = pdf.ToArray();

        PdfDocument disposed = PdfDocument.OpenStreaming(new MemoryStream(bytes, writable: false));
        PdfPage page = disposed.Pages[0];
        Assert.NotNull(page.Render(72));
        disposed.Dispose();
        Assert.Throws<ObjectDisposedException>(() => page.RenderWithDiagnostics());
        Assert.Throws<ObjectDisposedException>(() => page.Render(72));

        var input = new MemoryStream(bytes, writable: false);
        using PdfDocument closed = PdfDocument.OpenStreaming(input);
        PdfPage retained = closed.Pages[0];
        Assert.NotNull(retained.Render(72));
        input.Dispose();
        Assert.Throws<ObjectDisposedException>(() => retained.RenderWithDiagnostics());
    }

    [Fact]
    public void Negative_MaxInputBytes_Is_Rejected_For_Every_Input()
    {
        byte[] bytes = Latin1("%PDF-1.4\n");
        Assert.Throws<ArgumentOutOfRangeException>(() => PdfDocument.OpenStreaming(new MemoryStream(bytes), maxInputBytes: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => PdfDocument.OpenStreaming(
            new ForwardOnlyStream(new MemoryStream(bytes), readable: true), maxInputBytes: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => PdfStreamBackend.Open(new MemoryStream(bytes), -1));
    }

    [Fact]
    public void Long_Acyclic_Chain_Of_Indirect_Lengths_Is_Looked_Up_Once_Per_Parse_When_Streaming()
    {
        const int chain = 3000;
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [] /Count 0 >>");
        for (int n = 3; n < 3 + chain; n++)
        {
            pdf.RawStream(n, $"<< /Length {n + 1} 0 R >>", Latin1("data"));
        }

        pdf.Object(3 + chain, "4");
        pdf.XrefTable(4 + chain, "/Root 1 0 R");

        // Tiny windows force many retries of every parse; each retry must reuse the /Length already resolved.
        PdfByteSource.TestInitialWindowOverride = 1;
        try
        {
            using PdfDocument document = PdfDocument.OpenStreaming(new MemoryStream(pdf.ToArray(), writable: false));
            var first = Assert.IsType<PdfStream>(document.GetObject(3));
            Assert.Equal("data", Ascii(first.RawData.Span));

            (long parses, long lookups) = document.ParseStatistics;
            Assert.InRange(lookups, 1, parses);
            Assert.InRange(parses, 1, 200); // bounded by the load depth limit, not by the 3000-object chain
        }
        finally
        {
            PdfByteSource.TestInitialWindowOverride = 0;
        }
    }

    [Fact]
    public void Declared_Length_With_Long_Trailing_Whitespace_Before_Endstream_Matches_Buffered_Parser()
    {
        byte[] payload = Latin1(new string('a', 20_000));
        byte[] paddedStream = [.. payload, .. Latin1(new string(' ', 300) + "\n")];
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        pdf.Object(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 20 20] /Contents 4 0 R >>");
        pdf.RawStream(4, $"<< /Length {payload.Length} >>", paddedStream);
        pdf.XrefTable(5, "/Root 1 0 R");
        byte[] bytes = pdf.ToArray();

        using PdfDocument buffered = PdfDocument.Open(bytes);
        using PdfDocument streaming = PdfDocument.OpenStreaming(new MemoryStream(bytes, writable: false));

        var bufferedStream = Assert.IsType<PdfStream>(buffered.GetObject(4));
        var streamingStream = Assert.IsType<PdfStream>(streaming.GetObject(4));
        Assert.Equal(payload.Length, bufferedStream.RawData.Length);
        Assert.Equal(bufferedStream.RawData.Length, streamingStream.RawData.Length);
        Assert.True(bufferedStream.RawData.Span.SequenceEqual(streamingStream.RawData.Span));
    }

    // ---------------------------------------------------------------- helpers

    private static string Repeat(string text, int count) => string.Join(" ", Enumerable.Repeat(text, count));

    /// <summary>Content operators followed by a comment that pads the stream past the stream cache threshold.</summary>
    private static byte[] PaddedContent(string operators, int size = LargeStreamPadding) =>
        Latin1(operators + "\n%" + new string('x', Math.Max(0, size - operators.Length - 3)) + "\n");

    /// <summary>
    /// A one-page PDF whose content stream (object 4, 100 KB, larger than the first parse window) has no /Length,
    /// followed by 8 MiB of unrelated bytes. With <paramref name="validXref"/> false, <c>startxref</c> points nowhere,
    /// so opening it rebuilds the cross-reference data by scanning.
    /// </summary>
    private static (byte[] Pdf, byte[] Content) MissingLengthPdfWithLargeTail(bool validXref)
    {
        byte[] content = PaddedContent("0 0 1 rg 0 0 10 10 re f", 100 * 1024);
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        pdf.Object(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 20 20] /Contents 4 0 R >>");
        pdf.RawStream(4, "<< >>", content);
        pdf.Write("%").Write(Encoding.Latin1.GetBytes(new string('t', 8 * 1024 * 1024))).Write("\n");
        long xref = pdf.XrefTable(5, "/Root 1 0 R");
        byte[] bytes = pdf.ToArray();
        if (!validXref)
        {
            // Point startxref at the middle of the tail.
            string tail = $"startxref\n{xref}\n%%EOF\n";
            string digits = xref.ToString(System.Globalization.CultureInfo.InvariantCulture);
            string wrong = (xref - 1000).ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(digits.Length, '0');
            byte[] broken = Latin1($"startxref\n{wrong}\n%%EOF\n");
            Assert.Equal(tail.Length, broken.Length);
            broken.CopyTo(bytes, bytes.Length - broken.Length);
        }

        return (bytes, content);
    }

    /// <summary>A seekable read-only stream that records how much is read, and the largest single read.</summary>
    private sealed class CountingStream(byte[] data) : MemoryStream(data, writable: false)
    {
        public long TotalRead { get; private set; }

        public int MaxRead { get; private set; }

        public void Reset()
        {
            TotalRead = 0;
            MaxRead = 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => Record(base.Read(buffer, offset, count), count);

        public override int Read(Span<byte> buffer) => Record(base.Read(buffer), buffer.Length);

        private int Record(int read, int requested)
        {
            TotalRead += read;
            MaxRead = Math.Max(MaxRead, requested);
            return read;
        }
    }
}
