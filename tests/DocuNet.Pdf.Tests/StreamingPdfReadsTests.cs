using System.Runtime.CompilerServices;
using DocuNet.Core.Imaging;
using DocuNet.Pdf.Parsing;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;
using static DocuNet.Pdf.Tests.TestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// How often a PDF that is read in place reads its stream, and what it does when the stream returns less than asked for, ends
/// early or fails, or when many threads use it.
/// </summary>
public sealed class StreamingPdfReadsTests
{
    private const int BlockSize = 64 * 1024;

    /// <summary>300 pages of text whose objects lie in the file in the order in which they are not needed.</summary>
    private static readonly Lazy<byte[]> ManyPages = new(() =>
    {
        const int pages = 300;
        var pdf = new PdfTestBuilder();
        for (int i = pages - 1; i >= 0; i--)
        {
            pdf.Stream(4 + (2 * i), "", Latin1($"BT /F1 12 Tf 10 50 Td (Page {i}) Tj ET{new string(' ', 1000)}"));
        }

        for (int i = 0; i < pages; i++)
        {
            pdf.Object(5 + (2 * i), $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Contents {4 + (2 * i)} 0 R /Resources << /Font << /F1 3 0 R >> >> >>");
        }

        pdf.Object(3, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
        pdf.Object(2, $"<< /Type /Pages /Count {pages} /Kids [{string.Join(' ', Enumerable.Range(0, pages).Select(i => $"{5 + (2 * i)} 0 R"))}] >>");
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.XrefTable(4 + (2 * pages), "/Root 1 0 R");
        return pdf.ToArray();
    });

    [Fact]
    public void Rendering_Every_Page_Of_A_Small_File_Reads_It_Once()
    {
        byte[] pdf = ManyPages.Value;
        using var input = new TestStream(pdf);
        using PdfDocument streamed = PdfDocument.OpenStreaming(input);
        PdfDocument inMemory = PdfDocument.Open(pdf);
        Assert.Equal(300, streamed.PageCount);
        for (int i = 0; i < 300; i += 10)
        {
            AssertPixelsEqual(inMemory.Pages[i].Render(72), streamed.Pages[i].Render(72));
        }

        Assert.True(input.BytesRead <= pdf.Length, $"{input.BytesRead} bytes of {pdf.Length} read");
        Assert.True(input.Reads <= (pdf.Length / BlockSize) + 3, $"{input.Reads} reads");
    }

    [Fact]
    public void Merging_A_Small_File_Reads_It_Once()
    {
        byte[] pdf = ManyPages.Value;
        using var input = new TestStream(pdf);
        using var output = new MemoryStream();
        PdfMerger.Merge([input], output);
        Assert.Equal(300, PdfDocument.Open(output.ToArray()).PageCount);
        Assert.True(input.BytesRead <= pdf.Length, $"{input.BytesRead} bytes of {pdf.Length} read");
        Assert.True(input.Reads <= (pdf.Length / BlockSize) + 3, $"{input.Reads} reads");
    }

    [Fact]
    public void Opening_A_Large_File_Reads_Only_Its_Structure()
    {
        byte[] pdf = LargePages(12);
        using var input = new TestStream(pdf);
        using PdfDocument document = PdfDocument.OpenStreaming(input);
        Assert.Equal(12, document.PageCount);

        // The header, the end with the cross-reference table, and one block for every page object.
        Assert.True(input.Reads <= 14, $"{input.Reads} reads");
        Assert.True(input.BytesRead <= 14 * BlockSize, $"{input.BytesRead} bytes of {pdf.Length} read");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1400)]
    public void A_Stream_That_Returns_Few_Bytes_At_A_Time_Gives_The_Same_Pages(int maxRead)
    {
        byte[] pdf = LargePages(2);
        byte[] shifted = [.. new byte[100], .. pdf];
        using var input = new TestStream(shifted) { MaxRead = maxRead, Position = 100 };
        using PdfDocument document = PdfDocument.OpenStreaming(input);
        AssertPixelsEqual(PdfDocument.Open(pdf).Pages[1].Render(36), document.Pages[1].Render(36));
    }

    [Fact]
    public void A_Stream_That_Ends_Early_Is_Reported_With_The_Position_Up_To_Which_It_Was_Needed()
    {
        byte[] pdf = LargePages(1);
        using var input = new TestStream([.. new byte[100], .. pdf]) { Position = 100 };
        using PdfStreamBackend backend = PdfStreamBackend.Open(input, long.MaxValue);
        input.EndsAt = 200_100;
        byte[] read = new byte[10];
        backend.Read(134_464, read); // looks ahead to 200,000
        Assert.Equal(pdf.AsSpan(134_464, 10).ToArray(), read);

        foreach ((int position, int length, int neededEnd) in new[] { (199_995, 10, 265_531), (150_001, 100_000, 250_001), (pdf.Length - 5, 5, pdf.Length) })
        {
            PdfParseException error = Assert.Throws<PdfParseException>(() => backend.Read(position, new byte[length]));
            Assert.Equal($"PDF: the input ended before offset {neededEnd}", error.Message);
            Assert.IsType<EndOfStreamException>(error.InnerException);
        }

        input.EndsAt = 100 + pdf.Length;
        backend.Read(pdf.Length - 10, read);
        Assert.Equal(pdf.AsSpan(pdf.Length - 10).ToArray(), read);
    }

    [Fact]
    public void A_Read_Of_A_Block_That_Fails_Is_Reported_And_Not_Remembered()
    {
        byte[] pdf = ManyPages.Value;
        using var input = new TestStream(pdf);
        using PdfDocument document = PdfDocument.OpenStreaming(input);
        _ = document.PageCount;

        input.FailAt = 150_000; // among the contents, which nothing has needed yet
        int failed = 0;
        for (int i = 0; i < 300; i++)
        {
            try
            {
                document.Pages[i].Render(18);
            }
            catch (IOException error)
            {
                Assert.Equal("unreadable", error.Message);
                failed++;
            }
        }

        Assert.InRange(failed, 1, 100); // the others can be read

        input.FailAt = -1;
        PdfDocument inMemory = PdfDocument.Open(pdf);
        for (int i = 0; i < 300; i++)
        {
            AssertPixelsEqual(inMemory.Pages[i].Render(18), document.Pages[i].Render(18));
        }
    }

    [Fact]
    public void Threads_That_Share_A_Document_And_Documents_That_Share_Nothing_Give_The_Same_Pages()
    {
        byte[] pdf = ManyPages.Value;
        PdfDocument inMemory = PdfDocument.Open(pdf);
        byte[][] expected = [.. inMemory.Pages.Select(page => page.Render(18).ReadOnlyData.ToArray())];
        using var sharedInput = new TestStream(pdf);
        using PdfDocument shared = PdfDocument.OpenStreaming(sharedInput);
        IReadOnlyList<PdfPage> pages = shared.Pages;
        Parallel.For(0, 8, new ParallelOptions { MaxDegreeOfParallelism = 8 }, thread =>
        {
            using var input = new TestStream(pdf);
            using PdfDocument own = PdfDocument.OpenStreaming(input);
            for (int i = thread; i < 300; i += 3)
            {
                Assert.Equal(expected[i], pages[i].Render(18).ReadOnlyData.ToArray());
                Assert.Equal(expected[i], own.Pages[i].Render(18).ReadOnlyData.ToArray());
            }
        });
        Assert.True(sharedInput.BytesRead <= pdf.Length, $"{sharedInput.BytesRead} bytes of {pdf.Length} read");
    }

    [Fact]
    public void Threads_That_Read_The_Same_Stream_Get_The_Bytes_They_Asked_For()
    {
        byte[] pdf = LargePages(12);
        using var input = new TestStream(pdf);
        using PdfStreamBackend backend = PdfStreamBackend.Open(input, long.MaxValue);
        Parallel.For(0, 8, new ParallelOptions { MaxDegreeOfParallelism = 8 }, thread =>
        {
            var random = new Random(thread);
            for (int i = 0; i < 2000; i++)
            {
                byte[] read = new byte[random.Next(1, 3000)];
                int position = random.Next(pdf.Length - read.Length);
                backend.Read(position, read);
                Assert.True(pdf.AsSpan(position, read.Length).SequenceEqual(read), $"{read.Length} bytes at {position}");
            }
        });
    }

    [Trait("Category", "Timing")] // GC-sensitive; filter with --filter "Category!=Timing" on noisy machines
    [Fact]
    public void A_Disposed_Document_Retains_Neither_The_Stream_Nor_Its_Bytes()
    {
        (PdfDocument document, WeakReference input) = OpenUnreferenced();
        document.Dispose();

#pragma warning disable S1215 // the test is about reachability: it must force a collection
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
#pragma warning restore S1215

        Assert.False(input.IsAlive, "the disposed document still references the caller's input stream");
        GC.KeepAlive(document);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (PdfDocument Document, WeakReference Input) OpenUnreferenced()
    {
        var input = new MemoryStream(ManyPages.Value, writable: false);
        PdfDocument document = PdfDocument.OpenStreaming(input);
        document.Pages[0].Render(18);
        return (document, new WeakReference(input));
    }

    public static TheoryData<string, bool> TruncatedFiles => new()
    {
        { "table", false },
        { "table", true },
        { "rebuilt", false },
        { "rebuilt", true },
        { "wrong offsets", false },
        { "wrong offsets", true },
        { "object streams", false },
        { "object streams", true },
        { "images", false },
        { "images", true },
    };

    /// <summary>A stream that ends before the length it reported must not turn what it lacks into missing pages or content.</summary>
    [Theory]
    [MemberData(nameof(TruncatedFiles))]
    public void A_File_Whose_Stream_Ends_Early_Fails_Or_Gives_The_Intact_Pages(string kind, bool lenient)
    {
        byte[] pdf = TruncatedFile(kind);
        var options = new PdfOpenOptions { Lenient = lenient };
        byte[][] expected = [.. PdfDocument.Open(pdf, options).Pages.Select(page => page.Render(18).ReadOnlyData.ToArray())];
        Assert.Contains(expected, page => page.AsSpan().ContainsAnyExcept((byte)255)); // something is painted

        int failures = 0;
        const int cuts = 60;
        for (int i = 0; i < cuts; i++)
        {
            // Cut before anything is read, and when the document is open already.
            int cut = (int)((long)pdf.Length * i / cuts);
            for (int cutWhenOpen = 0; cutWhenOpen < 2; cutWhenOpen++)
            {
                using var input = new TestStream(pdf);
                if (cutWhenOpen == 0)
                {
                    input.EndsAt = cut;
                }

                PdfDocument document;
                try
                {
                    document = PdfDocument.OpenStreaming(input, options);
                }
                catch (PdfParseException ex)
                {
                    AssertEndedEarly(ex);
                    failures++;
                    continue;
                }

                using (document)
                {
                    input.EndsAt = cut;
                    failures += RenderAll(document, expected) > 0 ? 1 : 0;

                    // Nothing that could not be read is remembered as missing.
                    input.EndsAt = pdf.Length;
                    Assert.Equal(0, RenderAll(document, expected));
                }
            }
        }

        Assert.True(failures >= cuts, $"{failures} failures");
    }

    /// <summary>Counts the pages that fail because the stream ended; the others must be as in the intact file.</summary>
    private static int RenderAll(PdfDocument document, byte[][] expected)
    {
        int failed = 0;
        try
        {
            Assert.Equal(expected.Length, document.PageCount);
        }
        catch (PdfParseException ex)
        {
            AssertEndedEarly(ex);
            return 1;
        }

        for (int i = 0; i < expected.Length; i++)
        {
            try
            {
                Assert.Equal(expected[i], document.Pages[i].Render(18).ReadOnlyData.ToArray());
            }
            catch (PdfParseException ex)
            {
                AssertEndedEarly(ex);
                failed++;
            }
        }

        return failed;
    }

    private static void AssertEndedEarly(PdfParseException error)
    {
        Assert.StartsWith("PDF: the input ended before offset", error.Message);
        Assert.IsType<EndOfStreamException>(error.InnerException);
    }

    private static byte[] TruncatedFile(string kind)
    {
        if (kind == "images")
        {
            return LargePages(3);
        }

        // The page tree comes first and what it needs comes last, 300 KB later.
        const int pages = 6;
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, $"<< /Type /Pages /Count {pages} /Kids [{string.Join(' ', Enumerable.Range(0, pages).Select(i => $"{10 + (3 * i)} 0 R"))}] >>");
        string font = "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>";
        string Page(int i) => $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Contents {11 + (3 * i)} 0 R /Resources << /Font << /F1 3 0 R >> >> >>";
        bool inObjectStreams = kind == "object streams";
        for (int i = 0; i < pages; i++)
        {
            // An indirect /Length, which is looked up in the middle of parsing the stream.
            string content = $"0.5 g 10 10 {20 + (10 * i)} 50 re f BT /F1 12 Tf 10 70 Td (Page {i}) Tj ET{new string(' ', 50_000)}";
            pdf.Object(11 + (3 * i), $"<< /Length {12 + (3 * i)} 0 R >>\nstream\n{content}\nendstream");
            pdf.Object(12 + (3 * i), $"{content.Length}");
            if (!inObjectStreams)
            {
                pdf.Object(10 + (3 * i), Page(i));
            }
        }

        if (!inObjectStreams)
        {
            pdf.Object(3, font);
            pdf.XrefTable(10 + (3 * pages), "/Root 1 0 R");
            byte[] file = pdf.ToArray();
            return kind switch
            {
                "rebuilt" => Replace(file, "startxref", "startxxxx"),
                "wrong offsets" => WithWrongOffsets(file),
                _ => file,
            };
        }

        // Only the cross-reference rebuild finds the members: there is no cross-reference stream.
        (int Number, string Body)[] objects = [(3, font), .. Enumerable.Range(0, pages).Select(i => (10 + (3 * i), Page(i)))];
        string header = "", bodies = "";
        foreach ((int number, string body) in objects)
        {
            header += $"{number} {bodies.Length} ";
            bodies += body + " ";
        }

        pdf.Stream(40, $"/Type /ObjStm /N {objects.Length} /First {header.Length}", Latin1(header + bodies));
        return pdf.ToArray();
    }

    /// <summary>Moves the last entries of the cross-reference table, so that those objects have to be searched for.</summary>
    private static byte[] WithWrongOffsets(byte[] pdf)
    {
        string text = System.Text.Encoding.Latin1.GetString(pdf);
        int table = text.LastIndexOf("\nxref", StringComparison.Ordinal);
        char[] chars = text.ToCharArray();
        foreach (System.Text.RegularExpressions.Match entry in System.Text.RegularExpressions.Regex.Matches(text[table..], @"\d{10} 00000 n"))
        {
            int last = table + entry.Index + 9;
            chars[last] = chars[last] == '9' ? '8' : (char)(chars[last] + 1);
        }

        return Latin1(new string(chars));
    }

    private static byte[] Replace(byte[] data, string old, string with)
    {
        return Latin1(System.Text.Encoding.Latin1.GetString(data).Replace(old, with, StringComparison.Ordinal));
    }

    /// <summary>Pages with an uncompressed image of about 480 KB each.</summary>
    private static byte[] LargePages(int count)
    {
        const int side = 400;
        byte[] samples = new byte[side * side * 3];
        new Random(1).NextBytes(samples);
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, $"<< /Type /Pages /Count {count} /Kids [{string.Join(' ', Enumerable.Range(0, count).Select(i => $"{3 + (3 * i)} 0 R"))}] >>");
        for (int i = 0; i < count; i++)
        {
            int page = 3 + (3 * i);
            pdf.Object(page, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents {page + 1} 0 R /Resources << /XObject << /Im0 {page + 2} 0 R >> >> >>");
            pdf.Stream(page + 1, "", Latin1("q 200 0 0 200 0 0 cm /Im0 Do Q"));
            pdf.Stream(page + 2, $"/Type /XObject /Subtype /Image /Width {side} /Height {side} /ColorSpace /DeviceRGB /BitsPerComponent 8", samples);
        }

        pdf.XrefTable(3 + (3 * count), "/Root 1 0 R");
        return pdf.ToArray();
    }

    private sealed class TestStream(byte[] data) : MemoryStream(data, writable: false)
    {
        public int MaxRead { get; init; } = int.MaxValue;

        /// <summary>A read that takes in this position fails.</summary>
        public long FailAt { get; set; } = -1;

        public long EndsAt { get; set; } = data.Length;

        public int Reads { get; private set; }

        public long BytesRead { get; private set; }

        public override int Read(Span<byte> buffer)
        {
            Reads++;
            int count = (int)Math.Clamp(EndsAt - Position, 0, Math.Min(buffer.Length, MaxRead));
            if (FailAt >= Position && FailAt < Position + count)
            {
                throw new IOException("unreadable");
            }

            int read = base.Read(buffer[..count]);
            BytesRead += read;
            return read;
        }
    }
}
