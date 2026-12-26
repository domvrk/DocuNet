using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Pdf.Filters;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;
using DocuNet.Pdf.Rendering;
using Xunit;
using FillRule = DocuNet.Pdf.Rendering.FillRule;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;
using static DocuNet.Pdf.Tests.RenderTestHelpers;
using static DocuNet.Pdf.Tests.TestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// Crafted files must not make DocuNet use memory or time out of proportion: object stream decoding, cross-reference
/// rebuilding, color space resolution, and cancellation of renders.
/// </summary>
public class PdfSecurityRegressionTests
{
    private const int MiB = 1024 * 1024;

    /// <summary>Generous for a loaded build machine; each case takes well under a second alone, and took 4 to 60 seconds before the fixes.</summary>
    private static readonly TimeSpan Fast = TimeSpan.FromSeconds(3);

    // ---------------------------------------------------------------- H1: object stream memory and decode budget

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Decoded_Object_Streams_Stay_Within_The_Cache_Budget(bool streaming)
    {
        const int Containers = 20; // 20 × 1 MiB decoded: over the 8 MiB budget
        byte[] pdf = ObjectStreamPdf(Containers, membersPerContainer: 1, padding: MiB);
        using PdfDocument document = Open(pdf, streaming);

        Assert.False(document.CrossReferenceTable.WasRebuilt);
        for (int i = 0; i < Containers; i++)
        {
            Assert.Equal($"c{i} m0", Text(document, Member(i, 0, 1)));
            Assert.InRange(document.CachedObjectStreams.Bytes, 1, PdfDocument.MaxCachedObjectStreamTotalBytes);
        }

        Assert.True(document.CachedObjectStreams.Count < Containers, "older object streams were evicted");
        Assert.InRange(document.StructuralDecodedBytes, Containers * (long)MiB, (Containers + 1) * (long)MiB);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Object_Stream_Bombs_Stop_At_The_Document_Decode_Budget(bool streaming)
    {
        // 40 × 8 MiB from a file of well under 1 MiB: each stream is within the per-stream budget, the total is not.
        const int Containers = 40;
        byte[] pdf = ObjectStreamPdf(Containers, membersPerContainer: 1, padding: 8 * MiB);
        Assert.True(pdf.Length < MiB);
        using PdfDocument document = Open(pdf, streaming);

        var failure = Assert.Throws<PdfFilterException>(() =>
        {
            for (int i = 0; i < Containers; i++)
            {
                document.GetObject(Member(i, 0, 1));
            }
        });

        Assert.True(failure.IsLimitExceeded);
        Assert.InRange(document.StructuralDecodedBytes, 200L * MiB, PdfDocument.MinStructuralDecodeBytes + (16L * MiB));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Oversized_Object_Streams_Are_Never_Retained(bool streaming)
    {
        // One 9 MiB stream, over the whole cache budget. Its second member is superseded by a direct object, so not every
        // member can be answered from the object cache.
        byte[] pdf = ObjectStreamPdf(1, membersPerContainer: 2, padding: 9 * MiB, superseded: Member(0, 1, 2));
        using PdfDocument document = Open(pdf, streaming);

        Assert.Equal("c0 m0", Text(document, Member(0, 0, 2)));
        Assert.InRange(document.CachedObjectStreams.Bytes, 0, PdfDocument.MaxCachedObjectStreamTotalBytes);
        Assert.Equal(0, document.CachedObjectStreams.Count);
        Assert.InRange(document.StructuralDecodedBytes, 9L * MiB, 10L * MiB);
        Assert.Equal("direct", Text(document, Member(0, 1, 2)));
    }

    [Fact]
    public void Retained_Object_Stream_Bytes_Include_The_Position_Lookup()
    {
        const int Members = 1_000;
        var header = new StringBuilder();
        for (int i = 0; i < Members; i++)
        {
            header.Append($"{i + 1} {i * 2} ");
        }

        byte[] data = Latin1(header + Repeat("1 ", Members * 2));
        var stream = new PdfObjectStream(new PdfStream(D(("N", I(Members)), ("First", I(header.Length))), data), PdfFilterPipeline.Default);
        long retained = stream.RetainedBytes;
        Assert.True(retained >= data.Length + (Members * (12 + 20)), $"{retained} bytes");

        Assert.Equal(499, stream.IndexOf(500, indexHint: 0)); // a wrong hint builds the lookup
        Assert.Equal(retained, stream.RetainedBytes); // so that the cache's running total stays right
    }

    // ---------------------------------------------------------------- decode and scan accounting of failures

    [Fact]
    public void Failed_Hex_Decodes_Are_Charged()
    {
        var stream = new PdfStream(D(("Filter", N("ASCIIHexDecode"))), Latin1("414243")); // no '>'
        var meter = new PdfDecodeMeter(100);
        Assert.Throws<PdfFilterException>(() => PdfFilterPipeline.Default.DecodeStructural(stream, resolver: null, meter));
        Assert.Equal(3, meter.Used);

        var failure = Assert.Throws<PdfFilterException>(() => PdfFilterPipeline.Default.DecodeStructural(stream, resolver: null, new PdfDecodeMeter(2)));
        Assert.True(failure.IsLimitExceeded);
    }

    [Fact]
    public void Hex_Decodes_Without_Output_Observe_Cancellation()
    {
        var context = new PdfFilterContext(100) { Meter = new PdfDecodeMeter(100, new CancellationToken(canceled: true)) };
        Assert.ThrowsAny<OperationCanceledException>(() => new AsciiHexDecodeFilter().Decode(Latin1(Repeat(" ", 10_000) + ">"), null, context));
    }

    [Theory]
    [InlineData("%comment ignored\n)", 17)]
    [InlineData("   >", 3)]
    [InlineData("  /A#00", 7)]
    [InlineData("  (abc", 6)] // strings charge themselves: counted once
    [InlineData("  <41", 5)]
    [InlineData("  <4x41>", 5)]
    public void Failed_Tokens_Are_Charged_To_The_Scan_Budget(string source, int examined)
    {
        foreach (int limit in new[] { 3, examined - 1, examined })
        {
            var budget = new PdfScanBudget(limit);
            var lexer = new PdfLexer(Latin1(source)) { ScanBudget = budget };
            Assert.Throws<PdfParseException>(() => lexer.NextToken());
            Assert.Equal(examined > limit, budget.IsExhausted);
        }
    }

    // ---------------------------------------------------------------- H2: cross-reference rebuild

    [Theory]
    [Trait("Category", "Timing")] // GC- or scheduling-sensitive; filter with --filter "Category!=Timing" on noisy machines
    [InlineData("1 0 obj(", false)]
    [InlineData("1 0 obj(", true)]
    [InlineData("1 0 obj%", false)]
    [InlineData("1 0 obj%", true)]
    [InlineData("1 0 obj<", false)]
    [InlineData("1 0 obj[", false)]
    [InlineData("1 0 obj<<", true)]
    [InlineData("1 0 obj<<>>stream\n", true)]
    [InlineData("trailer ", false)]
    [InlineData("trailer ", true)]
    [InlineData("trailer<<", true)]
    [InlineData("% trailer ", false)]
    [InlineData("xref ", true)]
    public void Rebuilding_The_Xref_Of_Pathological_Input_Is_Fast(string pattern, bool lenient)
    {
        // The intact object makes the rebuild go on to look for trailers.
        byte[] pdf = Latin1("%PDF-1.4\n9 0 obj\n<< /Type /Catalog >>\nendobj\n" + Repeat(pattern, 400_000));
        var clock = Stopwatch.StartNew();
        Exception? failure = Record.Exception(() =>
        {
            using PdfDocument document = PdfDocument.Open(pdf, new PdfOpenOptions { Lenient = lenient });
            _ = document.Pages.Count;
        });
        clock.Stop();

        Assert.True(failure is null or PdfParseException or PdfFilterException, $"unexpected {failure}");
        Assert.True(clock.Elapsed < Fast, $"took {clock.Elapsed}");
    }

    [Theory]
    [InlineData("1 0 obj(")]
    [InlineData("trailer ")]
    public void Intact_Objects_After_A_Moderate_Amount_Of_Garbage_Are_Still_Recovered(string garbage)
    {
        string text = "%PDF-1.4\n" + Repeat(garbage, 2_000)
            + "\n1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n"
            + "3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 10 20] >>\nendobj\ntrailer\n<< /Root 1 0 R >>\n";
        using PdfDocument document = PdfDocument.Open(Latin1(text), new PdfOpenOptions { Lenient = true });

        Assert.Equal(20, Assert.Single(document.Pages).MediaBox.Height);
    }

    [Fact]
    public void Trailers_In_Comments_Are_Not_Recovered()
    {
        const string Source = "%PDF-1.4\n1 0 obj\n<< /Type /Pages /Kids [] /Count 0 >>\nendobj\n2 0 obj\n<< /Pages 1 0 R /Real true >>\nendobj\n"
            + "3 0 obj\n<< /Pages 1 0 R >>\nendobj\n"
            + "trailer << /Root 2 0 R >> % trailer << /Root 3 0 R >> trailer << /Root 3 0 R >>\n%\r\n";
        using PdfDocument document = PdfDocument.Open(Latin1(Source));

        Assert.True(document.CrossReferenceTable.WasRebuilt);
        Assert.Equal(new PdfIndirectReference(2, 0), document.CrossReferenceTable.Trailer["Root"]);
    }

    [Fact]
    public void Rebuilding_The_Xref_Observes_Cancellation()
    {
        // Cancelled by the scan's own reads: the parse of a candidate has just reached the middle of the file.
        byte[] pdf = Latin1("%PDF-1.4\n" + Repeat("1 0 obj(", 400_000));
        using var cancellation = new CancellationTokenSource();
        using var input = new CancelOnReadStream(pdf, cancellation) { CancelAt = 100_000 };
        using PdfStreamBackend backend = PdfStreamBackend.Open(input, long.MaxValue);

        Assert.ThrowsAny<OperationCanceledException>(
            () => PdfXrefReader.Read(PdfByteSource.FromBackend(backend), cancellationToken: cancellation.Token));
        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal(0, input.ReadsAfterCancellation);
    }

    [Fact]
    public void Reading_A_Classic_Xref_Table_Observes_Cancellation()
    {
        // 100 KB of entries. Cancelled by the read of the table's first window; without /Prev nothing after it would notice.
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>").Object(2, "<< /Type /Pages /Kids [] /Count 0 >>");
        long xref = pdf.XrefTable(5_000, "/Root 1 0 R");
        byte[] data = pdf.ToArray();

        using var cancellation = new CancellationTokenSource();
        using var input = new CancelOnReadStream(data, cancellation);
        using PdfStreamBackend backend = PdfStreamBackend.Open(input, long.MaxValue);
        PdfByteSource source = PdfByteSource.FromBackend(backend);
        Assert.True(PdfXrefReader.TryReadChain(source, PdfFilterPipeline.Default, out _, cancellationToken: cancellation.Token));

        input.CancelAt = xref;
        Assert.ThrowsAny<OperationCanceledException>(
            () => PdfXrefReader.TryReadChain(source, PdfFilterPipeline.Default, out _, cancellationToken: cancellation.Token));
        Assert.Equal(0, input.ReadsAfterCancellation);
    }

    [Fact]
    public void A_Cancelled_Render_Stops_The_Lazy_Repair_Which_A_Later_One_Repeats()
    {
        // The offset of the content stream (4) is wrong: rendering scans the file, past 1 MB of comments, to find it.
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>")
            .Object(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Object(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 10 10] /Contents 4 0 R >>")
            .Write(Repeat("% padding padding\n", 1_000_000))
            .Stream(4, string.Empty, Latin1("1 0 0 rg 0 0 10 10 re f"));
        long xref = pdf.Position;
        pdf.Write($"xref\n0 5\n0000000000 65535 f \n{pdf.OffsetOf(1):D10} 00000 n \n{pdf.OffsetOf(2):D10} 00000 n \n{pdf.OffsetOf(3):D10} 00000 n \n"
            + $"{pdf.OffsetOf(3) + 4:D10} 00000 n \ntrailer\n<< /Size 5 /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");

        using var cancellation = new CancellationTokenSource();
        using var input = new CancelOnReadStream(pdf.ToArray(), cancellation);
        using PdfDocument document = PdfDocument.OpenStreaming(input);
        PdfPage page = document.Pages[0];
        Assert.False(document.CrossReferenceTable.WasRebuilt);

        input.CancelAt = 300_000;
        Assert.ThrowsAny<OperationCanceledException>(() => page.Render(72, cancellationToken: cancellation.Token));
        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal(0, input.ReadsAfterCancellation);

        Assert.True(IsRed(page.Render(72).GetPixel(5, 5)));
    }

    [Fact]
    public async Task Decoding_Observes_Cancellation_While_Walking_The_Page_Tree()
    {
        // The only /Kids entry lies in an object stream, whose decoding (by the walk, after opening) cancels.
        using var cancellation = new CancellationTokenSource();
        byte[] pdf = ObjectStreamPdf(1, 1, padding: 10, filter: "[/CancelTest /FlateDecode]", kids: "[100 0 R]");
        var codec = new PdfCodec(null, null, new PdfOpenOptions { Filters = CancellingFilters(cancellation) });
        using var input = new MemoryStream(pdf, writable: false);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await codec.DecodeAsync(input, cancellationToken: cancellation.Token));
        Assert.True(cancellation.IsCancellationRequested);
    }

    // ---------------------------------------------------------------- H3: object streams decoded once

    [Theory]
    [Trait("Category", "Timing")] // GC- or scheduling-sensitive; filter with --filter "Category!=Timing" on noisy machines
    [InlineData(false)]
    [InlineData(true)]
    public void A_Broken_Object_Stream_Is_Decoded_Once(bool streaming)
    {
        // The data inflates to 4 MiB, but /First lies beyond its end: the stream cannot be used by any of its members.
        const int Members = 5_000;
        byte[] pdf = ObjectStreamPdf(1, Members, padding: 4 * MiB, first: 100 * MiB);
        using PdfDocument document = Open(pdf, streaming);

        var clock = Stopwatch.StartNew();
        for (int m = 0; m < Members; m++)
        {
            Assert.IsType<PdfNull>(document.GetObject(Member(0, m, Members)));
        }

        clock.Stop();
        Assert.InRange(document.StructuralDecodedBytes, 4L * MiB, 6L * MiB); // one decode, plus the xref stream
        Assert.True(clock.Elapsed < Fast, $"took {clock.Elapsed}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Interleaved_Object_Streams_Do_Not_Thrash(bool streaming)
    {
        // Three 4 MiB streams do not fit the 8 MiB cache together, and every access moves on to the next one.
        const int Containers = 3;
        const int Members = 200;
        byte[] pdf = ObjectStreamPdf(Containers, Members, padding: 4 * MiB);
        using PdfDocument document = Open(pdf, streaming);

        for (int m = 0; m < Members; m++)
        {
            for (int c = 0; c < Containers; c++)
            {
                Assert.Equal($"c{c} m{m}", Text(document, Member(c, m, Members)));
            }
        }

        Assert.InRange(document.StructuralDecodedBytes, 1, 2L * Containers * 5 * MiB); // at most two decodes of each
        Assert.InRange(document.CachedObjectStreams.Bytes, 0, PdfDocument.MaxCachedObjectStreamTotalBytes);
    }

    // ---------------------------------------------------------------- H4: color spaces and cancellation

    [Theory]
    [Trait("Category", "Timing")] // GC- or scheduling-sensitive; filter with --filter "Category!=Timing" on noisy machines
    [InlineData("cs")]
    [InlineData("CS")]
    public void Repeated_Color_Space_Operators_Resolve_It_Once(string op)
    {
        // Without a cache, each of the 1,000,000 operators would decode the palette stream.
        byte[] palette = ZlibCompress(new byte[8000]);
        byte[] pdf = PagePdf(
            Repeat($"/P {op} ", 1_000_000 * (4 + op.Length)) + "1 0 0 rg 0 0 100 100 re f",
            writer => [("ColorSpace", D(("P", A(N("Indexed"), N("DeviceRGB"), I(255), writer.WriteObject(new PdfStream(D(("Filter", N("FlateDecode"))), palette))))))]);
        PdfPage page = PdfDocument.Open(pdf).Pages[0];

        var clock = Stopwatch.StartNew();
        RasterImage image = page.Render(72);
        clock.Stop();

        Assert.True(IsRed(At(image, 50, 50)));
        Assert.True(clock.Elapsed < Fast, $"took {clock.Elapsed}");
    }

    [Fact]
    public void Resolving_Many_Distinct_Color_Spaces_Is_Charged_To_The_Work_Budget()
    {
        const int Spaces = 3_000;
        var content = new StringBuilder();
        var spaces = new (string, PdfObject)[Spaces];
        for (int i = 0; i < Spaces; i++)
        {
            content.Append($"/S{i} cs ");
            spaces[i] = ($"S{i}", A(N("Indexed"), N("DeviceRGB"), I(255), new PdfString(new byte[768])));
        }

        PdfPage page = PdfDocument.Open(PagePdf(content.ToString(), _ => [("ColorSpace", D(spaces))], width: 10, height: 10)).Pages[0];

        page.Render(72); // within the default budget
        var budget = new RenderBudget(ImageDecodeLimits.Default, canvasPixels: 100);
        var failure = Assert.Throws<ImageCodecException>(() =>
        {
            for (int i = 0; i < 1_000_000; i++)
            {
                PdfColorSpace.Resolve(spaces[0].Item2, PdfDictionary.Empty, page.Document, budget: budget);
            }
        });
        Assert.True(failure.IsLimitExceeded);
    }

    [Fact]
    public void Decoding_A_Palette_Observes_Cancellation()
    {
        using var cancellation = new CancellationTokenSource();
        PdfDocument document = PdfDocument.Open(PagePdf(string.Empty), new PdfOpenOptions { Filters = CancellingFilters(cancellation) });
        PdfArray space = A(N("Indexed"), N("DeviceRGB"), I(1), new PdfStream(D(("Filter", N("CancelTest"))), new byte[6]));
        var budget = new RenderBudget(ImageDecodeLimits.Default, canvasPixels: 100, cancellation.Token);

        Assert.ThrowsAny<OperationCanceledException>(() => PdfColorSpace.Resolve(space, PdfDictionary.Empty, document, budget: budget));
        Assert.True(cancellation.IsCancellationRequested);
    }

    [Fact]
    public void Render_Throws_For_A_Cancelled_Token()
    {
        PdfPage page = PdfDocument.Open(PagePdf("0 0 10 10 re f")).Pages[0];
        var cancelled = new CancellationToken(canceled: true);

        Assert.ThrowsAny<OperationCanceledException>(() => page.Render(72, cancellationToken: cancelled));
        Assert.ThrowsAny<OperationCanceledException>(() => page.Render(new PdfRenderOptions(), cancelled));
        Assert.ThrowsAny<OperationCanceledException>(() => page.RenderWithDiagnostics(null, cancelled));
        Assert.Equal(100, page.Render(72, null).Width); // the original overload
        Assert.Equal(100, page.Render(dpi: 72).Width);
        Assert.Throws<ArgumentOutOfRangeException>(() => page.Render(default, default)); // compiles: the original overload, at 0 DPI
    }

    [Fact]
    public void No_Operator_Runs_After_The_Cancellation()
    {
        PdfDocument document = PdfDocument.Open(PagePdf(string.Empty));
        using var cancellation = new CancellationTokenSource();
        var device = new CancelOnFillDevice(cancellation);
        var context = new RenderContext(
            new RenderCache(document, PdfWarnings.Strict, ImageDecodeLimits.Default),
            device,
            new RenderBudget(ImageDecodeLimits.Default, canvasPixels: 100, cancellation.Token));

        Assert.ThrowsAny<OperationCanceledException>(
            () => new ContentInterpreter(context, PdfDictionary.Empty, new GraphicsState(), formDepth: 0).Run(Latin1(Repeat("0 0 1 1 re f ", 13 * 100))));
        Assert.Equal(1, device.Fills);
    }

    [Fact]
    [Trait("Category", "Timing")] // GC- or scheduling-sensitive; filter with --filter "Category!=Timing" on noisy machines
    public void Render_Stops_Promptly_When_Cancelled()
    {
        using var cancellation = new CancellationTokenSource();
        PdfPage page = PdfDocument.Open(SlowPdf(), new PdfOpenOptions { Filters = CancellingFilters(cancellation) }).Pages[0];
        var clock = new Stopwatch();
        using CancellationTokenRegistration registration = cancellation.Token.Register(clock.Start);

        Assert.ThrowsAny<OperationCanceledException>(() => page.Render(300, cancellationToken: cancellation.Token));
        Assert.True(cancellation.IsCancellationRequested);
        Assert.True(clock.Elapsed < Fast, $"stopped {clock.Elapsed} after the cancellation");
    }

    [Theory]
    [Trait("Category", "Timing")] // GC- or scheduling-sensitive; filter with --filter "Category!=Timing" on noisy machines
    [InlineData(DocumentFormat.Png)]
    [InlineData(DocumentFormat.Tiff)]
    public async Task ConvertAsync_Stops_Promptly_When_Cancelled(DocumentFormat target)
    {
        byte[] pdf = SlowPdf();
        using var cancellation = new CancellationTokenSource();
        CodecRegistry registry = new CodecRegistry().RegisterDefaultImageCodecs()
            .RegisterPdfCodec(null, null, new PdfOpenOptions { Filters = CancellingFilters(cancellation) });
        using var input = new MemoryStream(pdf, writable: false);
        using var output = new MemoryStream();
        var clock = new Stopwatch();
        using CancellationTokenRegistration registration = cancellation.Token.Register(clock.Start);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => registry.ConvertAsync(input, output, target, cancellationToken: cancellation.Token));
        Assert.True(cancellation.IsCancellationRequested);
        Assert.True(clock.Elapsed < Fast, $"stopped {clock.Elapsed} after the cancellation");
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>The default filters plus <c>/CancelTest</c>, which cancels <paramref name="cancellation"/> when a stream using it is decoded.</summary>
    private static PdfFilterPipeline CancellingFilters(CancellationTokenSource cancellation) =>
        new([new FlateDecodeFilter(), new CancelFilter(cancellation)]);

    /// <summary>
    /// A page that takes a second or more to render within the limits: millions of operators, then full-page fills. The
    /// form drawn first cancels (see <see cref="CancellingFilters"/>), so the render has always started by then.
    /// </summary>
    private static byte[] SlowPdf() =>
        PagePdf(
            "/Cancel Do " + Repeat("0.5 g ", 6 * 3_500_000) + "/G gs " + Repeat("0 0 612 792 re f ", 17 * 40),
            writer =>
            [
                ("ExtGState", D(("G", D(("ca", new PdfReal(0.5)))))),
                ("XObject", D(("Cancel", writer.WriteObject(new PdfStream(
                    D(("Type", N("XObject")), ("Subtype", N("Form")), ("BBox", A(I(0), I(0), I(1), I(1))), ("Filter", N("CancelTest"))), Latin1("0 g")))))),
            ],
            width: 612,
            height: 792);

    private static string Repeat(string pattern, int length) => new StringBuilder().Insert(0, pattern, length / pattern.Length).ToString();

    private static PdfDocument Open(byte[] pdf, bool streaming) =>
        streaming ? PdfDocument.OpenStreaming(new MemoryStream(pdf, writable: false)) : PdfDocument.Open(pdf);

    private static string Text(PdfDocument document, int number) => Assert.IsType<PdfString>(document.GetObject(number)).GetText();

    private static int Member(int container, int member, int membersPerContainer) => 100 + (container * membersPerContainer) + member;

    /// <summary>
    /// An empty document plus Flate-compressed object streams 10, 11, ... Member <c>m</c> of stream <c>c</c> is the string
    /// <c>(cC mM)</c>; <paramref name="padding"/> spaces are spread over the members. Object <paramref name="superseded"/> is
    /// the direct object <c>(direct)</c> instead of the member with its number.
    /// </summary>
    private static byte[] ObjectStreamPdf(
        int containers, int membersPerContainer, int padding, int? first = null, int superseded = 0, string filter = "/FlateDecode", string kids = "[]")
    {
        var pdf = new PdfTestBuilder("1.5");
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>").Object(2, $"<< /Type /Pages /Kids {kids} /Count 0 >>");
        if (superseded > 0)
        {
            pdf.Object(superseded, "(direct)");
        }

        for (int c = 0; c < containers; c++)
        {
            var header = new StringBuilder();
            var body = new StringBuilder();
            for (int m = 0; m < membersPerContainer; m++)
            {
                header.Append($"{Member(c, m, membersPerContainer)} {body.Length} ");
                body.Append($"(c{c} m{m})").Append(' ', padding / membersPerContainer);
            }

            pdf.Stream(
                10 + c,
                $"/Type /ObjStm /N {membersPerContainer} /First {first ?? header.Length} /Filter {filter}",
                ZlibCompress(Latin1(header.ToString() + body)));
        }

        // An xref stream with /W [1 4 2]: direct objects 1, 2 and the containers, then the compressed members.
        int size = Member(containers, 0, membersPerContainer);
        byte[] table = new byte[(size + 1) * 7];
        for (int n = 1; n < size; n++)
        {
            Span<byte> row = table.AsSpan(n * 7, 7);
            if (n <= 2 || n == superseded || (n >= 10 && n < 10 + containers))
            {
                row[0] = 1;
                BinaryPrimitives.WriteUInt32BigEndian(row[1..], (uint)pdf.OffsetOf(n));
            }
            else if (n >= 100)
            {
                row[0] = 2;
                BinaryPrimitives.WriteUInt32BigEndian(row[1..], (uint)(10 + ((n - 100) / membersPerContainer)));
                BinaryPrimitives.WriteUInt16BigEndian(row[5..], (ushort)((n - 100) % membersPerContainer));
            }
        }

        long xref = pdf.Position;
        pdf.Stream(size, $"/Type /XRef /Size {size + 1} /W [1 4 2] /Root 1 0 R", table);
        return pdf.Write($"startxref\n{xref}\n%%EOF\n").ToArray();
    }

    /// <summary>Cancels when a read covers offset <see cref="CancelAt"/>, and counts the reads made after that.</summary>
    private sealed class CancelOnReadStream(byte[] data, CancellationTokenSource cancellation) : MemoryStream(data, writable: false)
    {
        public long CancelAt { get; set; } = -1;

        public int ReadsAfterCancellation { get; private set; }

        // The span overload of a derived MemoryStream calls this one.
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (cancellation.IsCancellationRequested)
            {
                ReadsAfterCancellation++;
            }

            long start = Position;
            int read = base.Read(buffer, offset, count);
            if (CancelAt >= start && CancelAt < start + read)
            {
                cancellation.Cancel();
            }

            return read;
        }
    }

    private sealed class CancelFilter(CancellationTokenSource cancellation) : IPdfStreamFilter
    {
        public string Name => "CancelTest";

        public byte[] Decode(ReadOnlyMemory<byte> input, PdfDictionary? decodeParms, PdfFilterContext context)
        {
            cancellation.Cancel();
            return input.ToArray();
        }
    }

    /// <summary>Cancels on the first fill; paints nothing.</summary>
    private sealed class CancelOnFillDevice(CancellationTokenSource cancellation) : IRenderDevice
    {
        public int Fills { get; private set; }

        public void FillPath(PdfPath path, GraphicsState state, FillRule rule)
        {
            Fills++;
            cancellation.Cancel();
        }

        public void StrokePath(PdfPath path, GraphicsState state)
        {
        }

        public ClipRegion? IntersectClip(PdfPath path, GraphicsState state, FillRule rule) => state.Clip;

        public ClipRegion? IntersectClipPolygons(List<Polyline> polygons, GraphicsState state) => state.Clip;

        public void DrawImage(PdfImageXObject image, GraphicsState state, bool isInline)
        {
        }

        public void FillGlyph(GlyphOutline glyph, PdfMatrix glyphToUser, GraphicsState state, bool useStrokeColor)
        {
        }
    }
}
