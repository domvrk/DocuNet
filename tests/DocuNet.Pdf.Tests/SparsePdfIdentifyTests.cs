using System.Text;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Imaging;
using DocuNet.Imaging.Internal;
using DocuNet.Imaging.Tests;
using DocuNet.Pdf.Filters;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;
using Xunit;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// <c>IdentifyAsync</c> on large seekable async-only streams: a PDF whose cross-reference data and page tree are at its start
/// and end is identified from those (see <see cref="SparseReadStream"/>); any other is copied, for one more read elsewhere.
/// </summary>
public sealed class SparsePdfIdentifyTests
{
    private const long Size = SparseReadStream.MinInputBytes + 5L;
    private const int TailBytes = (int)(Size / SparseReadStream.TailShare);
    private const int Pages = 7;

    private static readonly PdfCodec StrictCodec = new();
    private static readonly PdfCodec LenientCodec = new(limits: null, imageOptions: null, PdfOpenOptions.LenientMode);
    private static readonly DocumentInfo Expected = DocumentInfo.FromVector(DocumentFormat.Pdf, 100, 200, Pages);

    public static TheoryData<bool, bool, int> Layouts => new()
    {
        { false, false, 0 },
        { false, true, 0 },
        { true, false, 0 },
        { true, true, 0 },
        { false, false, 4321 },
    };

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task Reads_Only_The_Start_And_The_End(bool nested, bool objectStreams, int origin)
    {
        (long, byte[])[] parts = Pdf(new Layout { Nested = nested, ObjectStreams = objectStreams }, origin);
        foreach (PdfCodec codec in new[] { StrictCodec, LenientCodec })
        {
            await using var input = new LargeInputStream(Size + origin, parts) { Position = origin };

            Assert.Equal(Expected, await codec.IdentifyAsync(input));

            Assert.Equal((2, TailBytes + SparseReadStream.HeadBytes), (input.Seeks, input.BytesRead));
        }
    }

    [Fact]
    public async Task Any_Other_File_Is_Copied_For_One_More_Read_Elsewhere()
    {
        foreach (Layout layout in new[] { new Layout { PageInside = true }, new Layout { PageInside = true, ObjectStreams = true }, new Layout { Previous = true } })
        {
            await using var input = new LargeInputStream(Size, Pdf(layout));

            Assert.Equal(Expected, await StrictCodec.IdentifyAsync(input));

            Assert.Equal((2, Size + TailBytes), (input.Seeks, input.BytesRead)); // a copy alone: 1 and Size
        }
    }

    [Fact]
    public async Task The_Registry_Puts_The_Stream_Back()
    {
        CodecRegistry registry = new CodecRegistry().RegisterDefaultImageCodecs().RegisterPdfCodec();
        foreach (bool inside in new[] { false, true })
        {
            await using var input = new LargeInputStream(Size + 3, Pdf(new Layout { PageInside = inside }, origin: 3)) { Position = 3 };

            Assert.Equal(Expected, await registry.IdentifyAsync(input));

            Assert.Equal(3, input.Position);
        }
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(1021, false)]
    [InlineData(1021, true)]
    public async Task Short_Reads_Are_Completed(int maxRead, bool pageInside)
    {
        await using var input = new LargeInputStream(Size, Pdf(new Layout { PageInside = pageInside })) { MaxRead = maxRead };

        Assert.Equal(Expected, await StrictCodec.IdentifyAsync(input));

        Assert.Equal(2, input.Seeks);
    }

    [Theory]
    [InlineData("startxref", "startxxxx")] // the table is rebuilt from all objects
    [InlineData("%PDF-1.5", "%PDX-1.5")]
    [InlineData("0000000009 00000 n", "0000000019 00000 n")] // one object is not where the table says
    [InlineData("/Type/Catalog/Pages 2 0 R", "/Type/Catalog/Pages 9 9 R")] // lenient: pages without a tree
    [InlineData("/Root 1 0 R", "/Root 1 0 9")]
    [InlineData("/Root 1 0 R", "/Encrypt 7 ")]
    [InlineData("/Kids[", "/Kidz[")]
    public async Task Damaged_Files_Give_The_Result_Of_Identify(string original, string replacement)
    {
        (long Start, byte[] Bytes)[] parts = Pdf(new Layout());
        byte[] part = parts.Last(p => p.Bytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes(original)) >= 0).Bytes;
        Encoding.ASCII.GetBytes(replacement).CopyTo(part, part.AsSpan().LastIndexOf(Encoding.ASCII.GetBytes(original)));

        await SameAsIdentify(Size, parts);
    }

    [Theory]
    [InlineData(20)]
    [InlineData(400)]
    [InlineData(2 * TailBytes)]
    public Task Truncated_Files_Give_The_Result_Of_Identify(int missing) => SameAsIdentify(Size, Pdf(new Layout(), size: Size + missing));

    [Fact]
    public async Task Limits_Apply()
    {
        (long, byte[])[] parts = Pdf(new Layout());
        foreach (ImageDecodeLimits limits in new[] { ImageDecodeLimits.Default with { MaxPages = Pages - 1 }, ImageDecodeLimits.Default with { MaxInputBytes = Size - 1 } })
        {
            await using var input = new LargeInputStream(Size, parts);

            var exception = await Assert.ThrowsAsync<ImageCodecException>(async () => await new PdfCodec(limits).IdentifyAsync(input));

            Assert.True(exception.IsLimitExceeded);
            Assert.InRange(input.BytesRead, 0, limits.MaxInputBytes < Size ? 0 : TailBytes + SparseReadStream.HeadBytes);
        }

        // The input is longer than it says, and too long.
        await using var longer = new LargeInputStream(Size, parts) { LengthError = -10 };
        var codec = new PdfCodec(ImageDecodeLimits.Default with { MaxInputBytes = Size - 1 });
        Assert.True((await Assert.ThrowsAsync<ImageCodecException>(async () => await codec.IdentifyAsync(longer))).IsLimitExceeded);
    }

    [Theory]
    [InlineData(-TailBytes)]
    [InlineData(-1)]
    [InlineData(1)]
    [InlineData(TailBytes)]
    public async Task A_Stream_With_A_Wrong_Length_Is_Copied_To_Its_Real_End(int error)
    {
        const long Longer = Size + TailBytes;
        await using var input = new LargeInputStream(Longer, Pdf(new Layout(), size: Longer)) { LengthError = error };

        Assert.Equal(Expected, await StrictCodec.IdentifyAsync(input));

        Assert.Equal(Longer, input.Position);
    }

    [Fact]
    public async Task A_Stream_That_Changes_While_It_Is_Read_Gives_One_Of_Its_States()
    {
        foreach (bool inside in new[] { false, true })
        {
            foreach (int changesAt in new[] { 1, 2, 3, 4, 5, 6, 100, 150 })
            {
                (long, byte[])[] before = Pdf(new Layout { PageInside = inside });
                (long, byte[])[] after = Pdf(new Layout { PageInside = inside, PageCount = Pages - 1 });
                LargeInputStream? input = null;
                await using (input = new LargeInputStream(Size, before) { MaxRead = 1_000_000, OnRead = reads => input!.Parts = reads < changesAt ? before : after })
                {
                    Assert.InRange((await LenientCodec.IdentifyAsync(input)).PageCount, Pages - 1, Pages);
                }
            }
        }
    }

    [Theory]
    [InlineData(1)] // reading the end
    [InlineData(4)] // reading the start
    [InlineData(5)] // copying
    [InlineData(50)]
    public async Task Read_Errors_And_Cancellation_Partway_Stop_It(int partway)
    {
        (long, byte[])[] parts = Pdf(new Layout { PageInside = true });
        await using var failing = new LargeInputStream(Size, parts)
        {
            MaxRead = 1_000_000,
            OnRead = reads => { if (reads == partway) { throw new IOException("reset"); } },
        };
        Assert.Equal("reset", (await Assert.ThrowsAsync<IOException>(async () => await LenientCodec.IdentifyAsync(failing))).Message);
        Assert.Equal(partway, failing.Reads);

        // The input itself does not look at the token.
        using var source = new CancellationTokenSource();
        await using var cancelled = new LargeInputStream(Size, parts) { MaxRead = 1_000_000, OnRead = reads => { if (reads == partway) { source.Cancel(); } } };
        var stopped = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await LenientCodec.IdentifyAsync(cancelled, source.Token));
        Assert.Equal((source.Token, partway), (stopped.CancellationToken, cancelled.Reads));
    }

    [Theory]
    [InlineData(4, 0, 4)] // the second node: its sibling's children were read
    [InlineData(5, 0, 1)] // the first child
    [InlineData(6, 0, 2)]
    [InlineData(11, 0, 8)] // the last child of the last node
    [InlineData(6, 4321, 2)]
    public async Task The_Page_Tree_Walk_Goes_On_At_The_Child_That_Was_Missed(int missing, int origin, int childrenBefore)
    {
        const int Kids = Pages + 2;
        foreach (bool objectStreams in new[] { false, true })
        {
            (long, byte[])[] parts = Pdf(new Layout { Nested = true, ObjectStreams = objectStreams, DirectInside = missing }, origin);
            await using var input = new LargeInputStream(Size + origin, parts) { Position = origin };
            SparseReadStream sparse = (await SparseReadStream.OpenAsync(input, long.MaxValue, CancellationToken.None))!;
            using PdfDocument pdf = PdfDocument.OpenBackend(PdfStreamBackend.Open(sparse, long.MaxValue), default);
            Assert.Throws<SparseReadMissException>(() => pdf.TryGetPages(int.MaxValue, out _));

            Assert.Equal(childrenBefore, pdf.PageTreeKidsRead);
            Assert.Throws<SparseReadMissException>(() => pdf.TryGetPages(int.MaxValue, out _));
            Assert.Equal(childrenBefore, pdf.PageTreeKidsRead);

            sparse.Position = 0;
            PdfStreamBackend copy = await PdfStreamBackend.OpenAsync(sparse, long.MaxValue, CancellationToken.None);
            Assert.False(sparse.EndsLike(copy.Length, (_, count) => new byte[count]));
            Assert.False(sparse.EndsLike(copy.Length + 1, PdfByteSource.FromBackend(copy).GetBytes));
            Assert.True(sparse.EndsLike(copy.Length, PdfByteSource.FromBackend(copy).GetBytes));
            pdf.ContinueOn(copy);
            (long parses, _) = pdf.ParseStatistics;
            Assert.True(pdf.TryGetPages(int.MaxValue, out IReadOnlyList<PdfPage> pages));

            Assert.Equal(Enumerable.Range(0, Pages).Select(i => (i, 100.0 + i)), pages.Select(p => (p.Index, p.MediaBox.Width)));
            Assert.Equal(Kids, pdf.PageTreeKidsRead);
            Assert.InRange(pdf.ParseStatistics.Parses - parses, 1, Kids - childrenBefore);
        }
    }

    [Theory]
    [InlineData(6, false, 2)] // the walk is interrupted
    [InlineData(4, false, 2)]
    [InlineData(1, false, 2)] // opening is interrupted: by the catalog,
    [InlineData(0, true, 2)] // or by the previous cross-reference table
    [InlineData(0, false, 2)] // nothing is
    public async Task Custom_Filters_Run_Once_For_Each_Stream(int missing, bool previous, int streams)
    {
        (long, byte[])[] parts = Pdf(new Layout { Nested = true, ObjectStreams = true, DirectInside = missing, Previous = previous, Custom = true });
        foreach (bool lenient in new[] { false, true })
        {
            var filter = new CountingFilter();
            await using var input = new LargeInputStream(Size, parts);

            Assert.Equal(Expected, await filter.Codec(lenient).IdentifyAsync(input));

            Assert.Equal(streams, filter.Calls);
            Assert.Equal(missing == 0 && !previous ? TailBytes + SparseReadStream.HeadBytes : Size + TailBytes, input.BytesRead);
        }
    }

    [Fact]
    public async Task A_Custom_Filter_That_Fails_Is_Not_Run_Again()
    {
        (long, byte[])[] parts = Pdf(new Layout { Nested = true, ObjectStreams = true, Custom = true });
        foreach (bool lenient in new[] { false, true })
        {
            var expected = new CountingFilter { FailingCall = 1 };
            string outcome = await Outcome(() => ValueTask.FromResult(
                expected.Codec(lenient).Identify(new LargeInputStream(Size, parts) { AllowsSynchronousReads = true })));
            var filter = new CountingFilter { FailingCall = 1 };
            await using var input = new LargeInputStream(Size, parts);

            // The cross-reference stream is unreadable, so the table is rebuilt, which takes the whole file.
            Assert.Equal(outcome, await Outcome(() => filter.Codec(lenient).IdentifyAsync(input)));

            Assert.Equal(Size + TailBytes, input.BytesRead);
            Assert.InRange(filter.Calls, 1, expected.Calls);
        }
    }

    [Fact]
    public async Task What_Was_Read_Of_An_End_That_Changes_Is_Not_Used()
    {
        (long, byte[])[] before = Pdf(new Layout { Nested = true, PageInside = true });
        (long, byte[])[] after = Pdf(new Layout { Nested = true, PageInside = true, PageCount = Pages - 1 });
        LargeInputStream? input = null;
        await using (input = new LargeInputStream(Size, before) { MaxRead = 1_000_000, OnRead = reads => input!.Parts = reads < 6 ? before : after })
        {
            Assert.Equal(Pages - 1, (await StrictCodec.IdentifyAsync(input)).PageCount);
        }
    }

    [Fact]
    public void Remembered_Decodes_Depend_On_All_That_The_Filter_Is_Given()
    {
        var filter = new CountingFilter();
        PdfFilterPipeline pipeline = filter.Pipeline;
        var memo = new PdfDecodeMemo();
        static PdfStream Stream(string data, string parameter) => new(
            new PdfDictionary([
                new("Filter", new PdfName(CountingFilter.FilterName)),
                new("DecodeParms", new PdfDictionary([new("K", new PdfArray(new PdfString(Encoding.ASCII.GetBytes(parameter)), new PdfInteger(1)))])),
            ]),
            Encoding.ASCII.GetBytes(data));
        long Decode(string data, string parameter, long limit = 1000)
        {
            var meter = new PdfDecodeMeter(limit) { Memo = memo };
            Assert.Equal(data, Encoding.ASCII.GetString(pipeline.DecodeStructural(Stream(data, parameter), null, meter)));
            return meter.Used;
        }

        Assert.Equal(3, Decode("abc", "x"));
        Assert.Equal(3, Decode("abc", "x")); // charged again, not run again
        Assert.Equal(1, filter.Calls);
        Assert.True(Assert.Throws<PdfFilterException>(() => Decode("abc", "x", limit: 2)).IsLimitExceeded);
        Assert.Equal(1, filter.Calls);
        Decode("abd", "x");
        Decode("abc", "y");
        Assert.Equal(3, filter.Calls);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Indirect_Page_Box_Or_UserUnit_In_Middle_Does_Not_Drop_The_Page(bool indirectUserUnit, bool indirectMediaBoxElement)
    {
        var offsets = new SortedDictionary<int, long>();
        static string Object(int number, string text) => $"{number} 0 obj\n{text}\nendobj\n";

        const string Header = "%PDF-1.5\n";
        offsets[1] = Header.Length;
        string start = Header + Object(1, "<</Type/Catalog/Pages 2 0 R>>");

        long at = Size / 2;
        string inside = "";
        if (indirectUserUnit)
        {
            offsets[20] = at + inside.Length;
            inside += Object(20, "2");
        }
        if (indirectMediaBoxElement)
        {
            offsets[21] = at + inside.Length;
            inside += Object(21, "123");
        }

        string widthToken = indirectMediaBoxElement ? "21 0 R" : "101";
        string userUnitEntry = indirectUserUnit ? "/UserUnit 20 0 R" : "";
        (int Number, string Text)[] tailObjects =
        [
            (2, "<</Type/Pages/Count 3/Kids[5 0 R 6 0 R 7 0 R]>>"),
            (5, $"<</Type/Page/MediaBox[0 0 {widthToken} 200]{userUnitEntry}>>"),
            (6, $"<</Type/Page/MediaBox[0 0 {widthToken} 200]{userUnitEntry}>>"),
            (7, "<</Type/Page/MediaBox[0 0 102 200]>>"),
        ];

        string end = "";
        long endStart = Size;
        for (int pass = 0; pass < 2; pass++)
        {
            endStart = Size - end.Length;
            end = "";
            foreach ((int number, string text) in tailObjects)
            {
                offsets[number] = endStart + end.Length;
                end += Object(number, text);
            }

            long tableStart = endStart + end.Length;
            end += "xref\n" + string.Concat(offsets.Select(o => $"{o.Key} 1\n{o.Value:D10} 00000 n \n"))
                + "trailer\n<</Size 22/Root 1 0 R>>\n"
                + $"startxref\n{tableStart}\n%%EOF\n";
        }

        (long, byte[])[] parts =
        [
            (0L, Encoding.Latin1.GetBytes(start)),
            (at, Encoding.Latin1.GetBytes(inside)),
            (endStart, Encoding.Latin1.GetBytes(end)),
        ];

        await SameAsIdentify(Size, parts);
        await using var verifyInput = new LargeInputStream(Size, parts);
        DocumentInfo info = await StrictCodec.IdentifyAsync(verifyInput);
        Assert.Equal(3, info.PageCount);
        double expectedWidth = (indirectMediaBoxElement ? 123 : 101) * (indirectUserUnit ? 2 : 1);
        Assert.Equal(expectedWidth, info.WidthPoints);
    }

    private static async Task SameAsIdentify(long size, (long, byte[])[] parts)
    {
        foreach (PdfCodec codec in new[] { StrictCodec, LenientCodec })
        {
            string expected = await Outcome(() => ValueTask.FromResult(codec.Identify(new LargeInputStream(size, parts) { AllowsSynchronousReads = true })));
            await using var input = new LargeInputStream(size, parts);

            Assert.Equal(expected, await Outcome(() => codec.IdentifyAsync(input)));

            Assert.InRange(input.Seeks, 2, 2);
            Assert.InRange(input.BytesRead, 1, size + TailBytes);
        }
    }

    private static async Task<string> Outcome(Func<ValueTask<DocumentInfo>> identify)
    {
        try
        {
            return (await identify()).ToString();
        }
        catch (Exception ex) when (ex is PdfParseException or ImageCodecException or NotSupportedException)
        {
            return $"{ex.GetType().Name}: {ex.Message}";
        }
    }

    /// <summary>
    /// The parts of a PDF of <paramref name="size"/> bytes that are not zero: the catalog at the start, and the rest at the
    /// end, or some of it in the middle. The first page is of 100 by 200 points, and
    /// each other one a point wider than the one before.
    /// </summary>
    private static (long Start, byte[] Bytes)[] Pdf(Layout layout, int origin = 0, long size = Size)
    {
        int stream = layout.PageCount + 5;
        int table = stream + 1;
        var offsets = new SortedDictionary<int, long>();
        string Object(int number, string text) => $"{number} 0 obj\n{text}\nendobj\n";

        const string Header = "%PDF-1.5\n";
        offsets[1] = Header.Length;
        string start = Header + Object(1, "<</Type/Catalog/Pages 2 0 R>>");

        // Objects 2 to 4 are the tree, those from 5 the pages.
        string Node(int first, int count) => $"<</Type/Pages/Count {count}/Kids[{string.Join(' ', Enumerable.Range(first, count).Select(k => $"{k} 0 R"))}]>>";
        List<(int Number, string Text)> objects = layout.Nested
            ? [(2, $"<</Type/Pages/Count {layout.PageCount}/Kids[3 0 R 4 0 R]>>"), (3, Node(5, 3)), (4, Node(8, layout.PageCount - 3))]
            : [(2, Node(5, layout.PageCount))];
        objects.AddRange(Enumerable.Range(5, layout.PageCount).Select(i => (i, $"<</Type/Page/MediaBox[0 0 {95 + i} 200]>>")));

        long at = size / 2;
        string inside = "";
        string end = "";
        long previous = -1;
        int direct = layout.PageInside && !layout.ObjectStreams ? 6 : layout.DirectInside;
        if (direct == 1)
        {
            offsets[1] = at;
            inside = start[Header.Length..];
            start = Header;
        }
        else if (direct != 0)
        {
            offsets[direct] = at;
            inside = Object(direct, objects.Find(o => o.Number == direct).Text);
            objects.RemoveAll(o => o.Number == direct);
        }

        (string streamFilter, string tableFilter) = layout.Custom
            ? ($"/Filter/{CountingFilter.FilterName}", $"/Filter[/ASCIIHexDecode/{CountingFilter.FilterName}]/DecodeParms[null<</K[1(a)]>>]")
            : ("", "/Filter/ASCIIHexDecode");

        string data = "";
        if (layout.ObjectStreams)
        {
            string index = "";
            objects.ForEach(o => { index += $"{o.Number} {data.Length} "; data += o.Text + "\n"; });
            data = Object(stream, $"<</Type/ObjStm/N {objects.Count}/First {index.Length}{streamFilter}/Length {index.Length + data.Length}>>stream\n{index}{data}\nendstream");
        }

        // The end is laid out twice: the second time where it starts is known.
        long endStart = size;
        for (int pass = 0; pass < 2; pass++)
        {
            endStart = size - end.Length;
            end = "";
            if (!layout.ObjectStreams)
            {
                foreach ((int number, string text) in objects)
                {
                    offsets[number] = endStart + end.Length;
                    end += Object(number, text);
                }
            }
            else if (layout.PageInside)
            {
                offsets[stream] = at;
                inside = data;
            }
            else
            {
                offsets[stream] = endStart;
                end = data;
            }

            if (layout.Previous)
            {
                previous = at;
                inside = $"xref\n0 1\n0000000000 65535 f \ntrailer\n<</Size {table}/Root 1 0 R>>\n";
            }

            long tableStart = endStart + end.Length;
            string link = previous < 0 ? "" : $"/Prev {previous}";
            if (layout.ObjectStreams)
            {
                offsets[table] = tableStart;
                string rows = string.Concat(offsets.Select(o => $"01{o.Value:X8}00")) + string.Concat(objects.Select((_, i) => $"02{stream:X8}{i:X2}")) + ">";
                string numbers = string.Join(' ', offsets.Keys.Concat(objects.Select(o => o.Number)).Select(n => $"{n} 1"));
                end += Object(table, $"<</Type/XRef/W[1 4 1]/Size {table + 1}/Index[{numbers}]/Root 1 0 R{link}{tableFilter}/Length {rows.Length}>>stream\n{rows}\nendstream");
            }
            else
            {
                end += "xref\n" + string.Concat(offsets.Select(o => $"{o.Key} 1\n{o.Value:D10} 00000 n \n")) + $"trailer\n<</Size {table}/Root 1 0 R{link}>>\n";
            }

            end += $"startxref\n{tableStart}\n%%EOF\n";
        }

        return [.. new[] { (0L, start), (at, inside), (endStart, end) }.Select(p => (p.Item1 + origin, Encoding.Latin1.GetBytes(p.Item2)))];
    }

    private sealed record Layout
    {
        public int PageCount { get; init; } = Pages;

        /// <summary>The pages are the children of two nodes rather than one.</summary>
        public bool Nested { get; init; }

        public bool ObjectStreams { get; init; }

        /// <summary>A page (or the object stream) is in the middle.</summary>
        public bool PageInside { get; init; }

        /// <summary>The number of an object that is stored on its own in the middle, or 0.</summary>
        public int DirectInside { get; init; }

        /// <summary>The object stream and the cross-reference stream need a <see cref="CountingFilter"/>.</summary>
        public bool Custom { get; init; }

        /// <summary>The file was updated: an older cross-reference table is in the middle.</summary>
        public bool Previous { get; init; }
    }

    /// <summary>A caller's filter that returns its input.</summary>
    private sealed class CountingFilter : IPdfStreamFilter
    {
        public const string FilterName = "Counted";

        public string Name => FilterName;

        public int Calls { get; private set; }

        /// <summary>The number of the call that fails, if any.</summary>
        public int FailingCall { get; init; }

        public PdfFilterPipeline Pipeline => new([new AsciiHexDecodeFilter(), this]);

        public PdfCodec Codec(bool lenient) => new(limits: null, imageOptions: null, new PdfOpenOptions { Lenient = lenient, Filters = Pipeline });

        public byte[] Decode(ReadOnlyMemory<byte> input, PdfDictionary? decodeParms, PdfFilterContext context) =>
            ++Calls == FailingCall ? throw new PdfFilterException("damaged") : input.ToArray();
    }
}
