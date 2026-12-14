using DocuNet.Pdf.Filters;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;
using Xunit;
using static DocuNet.Pdf.Tests.TestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>Resource limits and strict validation in the stream filters.</summary>
public sealed class PdfFilterHardeningTests
{
    private static PdfDictionary Dict(string syntax) => Assert.IsType<PdfDictionary>(Parse(syntax));

    private static readonly PdfFilterPipeline SmallBudget =
        new([new FlateDecodeFilter(), new AsciiHexDecodeFilter(), new Ascii85DecodeFilter(), new LzwDecodeFilter(), new RunLengthDecodeFilter()])
        {
            MaxDecodedStreamBytes = 1024,
        };

    [Fact]
    public void Default_Budget_Is_64_MiB()
    {
        Assert.Equal(64 * 1024 * 1024, PdfFilterPipeline.Default.MaxDecodedStreamBytes);
        Assert.Throws<ArgumentOutOfRangeException>(() => new PdfFilterPipeline([]) { MaxDecodedStreamBytes = 0 });
    }

    [Fact]
    public void Flate_Bomb_Exceeding_The_Budget_Is_Rejected()
    {
        byte[] bomb = ZlibCompress(new byte[100_000]); // ~100 bytes that inflate to 100 KB
        var stream = new PdfStream(Dict("<< /Filter /FlateDecode >>"), bomb);

        Assert.Throws<PdfFilterException>(() => SmallBudget.Decode(stream));
        Assert.Equal(100_000, PdfFilterPipeline.Default.Decode(stream).Data.Length);
    }

    [Theory]
    [InlineData("/RunLengthDecode")]
    [InlineData("/ASCII85Decode")]
    [InlineData("/LZWDecode")]
    [InlineData("/ASCIIHexDecode")]
    public void Every_Filter_Enforces_The_Budget(string filter)
    {
        byte[] plain = new byte[5000];
        byte[] encoded = filter switch
        {
            "/RunLengthDecode" => [.. Enumerable.Repeat<byte[]>([129, 0], 39).SelectMany(x => x), 249, 0, 128], // 39 x 128 + 8 zeros
            "/ASCII85Decode" => Latin1(new string('z', 1250) + "~>"),
            "/LZWDecode" => LzwEncode(plain, earlyChange: 1),
            _ => Latin1(new string('0', 10_000) + ">"),
        };
        var stream = new PdfStream(Dict($"<< /Filter {filter} >>"), encoded);

        Assert.Throws<PdfFilterException>(() => SmallBudget.Decode(stream));
        Assert.Equal(plain, PdfFilterPipeline.Default.Decode(stream).Data); // within the default budget
    }

    [Fact]
    public void Corrupt_Zlib_Data_Is_Rejected_Without_Raw_Deflate_Fallback()
    {
        byte[] corrupt = [0x78, 0x9C, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF]; // valid zlib header, invalid deflate blocks
        Assert.Throws<PdfFilterException>(() => new FlateDecodeFilter().Decode(corrupt, null));
    }

    [Fact]
    public void Structural_Decoding_Rejects_Damaged_Flate_Data_That_Lenient_Decoding_Recovers()
    {
        byte[] large = Enumerable.Range(0, 200_000).Select(i => (byte)(i * 31 % 251)).ToArray();
        byte[] compressed = ZlibCompress(large);
        compressed[compressed.Length / 2] ^= 0xFF; // damage the middle of the stream
        var stream = new PdfStream(Dict("<< /Filter /FlateDecode >>"), compressed);

        Assert.Throws<PdfFilterException>(() => PdfFilterPipeline.Default.DecodeStructural(stream));
    }

    [Fact]
    public void Structural_Decoding_Rejects_Image_Codecs()
    {
        var stream = new PdfStream(Dict("<< /Filter /DCTDecode >>"), new byte[] { 0xFF, 0xD8 });
        Assert.Throws<PdfFilterException>(() => PdfFilterPipeline.Default.DecodeStructural(stream));
        Assert.False(PdfFilterPipeline.Default.Decode(stream).IsFullyDecoded); // normal decoding passes it through
    }

    [Theory]
    [InlineData("<< /Filter 5 >>")]
    [InlineData("<< /Filter (FlateDecode) >>")]
    [InlineData("<< /Filter << >> >>")]
    public void Filter_Of_The_Wrong_Type_Is_Rejected(string dictionary)
    {
        Assert.Throws<PdfFilterException>(() => PdfFilterPipeline.GetFilters(Dict(dictionary)));
    }

    [Fact]
    public void Null_Filter_Means_No_Filter()
    {
        Assert.Empty(PdfFilterPipeline.GetFilters(Dict("<< /Filter null >>")));
    }

    [Fact]
    public void Identity_Crypt_Filter_Is_A_No_Op_But_Other_Crypt_Filters_Are_Rejected()
    {
        byte[] data = Latin1("abc");
        Assert.Equal(data, PdfFilterPipeline.Default.Decode(new PdfStream(Dict("<< /Filter /Crypt >>"), data)).Data);
        Assert.Equal(data, PdfFilterPipeline.Default.Decode(
            new PdfStream(Dict("<< /Filter /Crypt /DecodeParms << /Name /Identity >> >>"), data)).Data);
        Assert.Throws<PdfFilterException>(() => PdfFilterPipeline.Default.Decode(
            new PdfStream(Dict("<< /Filter /Crypt /DecodeParms << /Name /StdCF >> >>"), data)));
    }

    [Theory]
    [InlineData("87cURD]i,\"Ebo80~")]   // '~' at the very end
    [InlineData("87cURD]i,\"Ebo80~x")]  // '~' followed by something other than '>'
    public void Ascii85_Requires_The_Full_End_Marker(string input)
    {
        Assert.Throws<PdfFilterException>(() => new Ascii85DecodeFilter().Decode(Latin1(input), null));
    }

    [Theory]
    [InlineData(new byte[] { 4, (byte)'a', (byte)'b' })] // literal run of 5 with only 2 bytes
    [InlineData(new byte[] { 0, (byte)'a', 250 })]         // repeat run without its byte
    public void RunLength_Rejects_Truncated_Runs(byte[] encoded)
    {
        Assert.Throws<PdfFilterException>(() => new RunLengthDecodeFilter().Decode(encoded, null));
    }

    [Fact]
    public void Png_Predictor_Rejects_Incomplete_Rows_And_Unknown_Row_Filters()
    {
        PdfDictionary parms = Dict("<< /Predictor 12 /Columns 4 >>");
        Assert.Throws<PdfFilterException>(() => PdfPredictor.Decode([0, 1, 2, 3, 4, 0, 1], parms)); // 1.4 rows
        Assert.Throws<PdfFilterException>(() => PdfPredictor.Decode([5, 1, 2, 3, 4], parms));       // filter type 5
        Assert.Equal([1, 2, 3, 4], PdfPredictor.Decode([0, 1, 2, 3, 4], parms));
    }

    [Fact]
    public void Predictor_Does_Not_Allocate_From_Hostile_Parameters()
    {
        // Two billion columns: the row buffer would need gigabytes. Empty input returns at once; other input is
        // rejected because it cannot hold even one such row.
        PdfDictionary huge = Dict("<< /Predictor 12 /Columns 2000000000 >>");
        Assert.Empty(PdfPredictor.Decode([], huge));
        Assert.Throws<PdfFilterException>(() => PdfPredictor.Decode([0, 1, 2], huge));
        Assert.Throws<PdfFilterException>(() => PdfPredictor.Decode([0, 1], Dict("<< /Predictor 12 /Colors 0 >>")));
        Assert.Throws<PdfFilterException>(() => PdfPredictor.Decode([0, 1], Dict("<< /Predictor 12 /BitsPerComponent 3 >>")));
        Assert.Throws<PdfFilterException>(() => PdfPredictor.Decode([0, 1], Dict("<< /Predictor 12 /Columns -4 >>")));
        Assert.Throws<PdfFilterException>(() => PdfPredictor.Decode([0, 1], Dict("<< /Predictor 12 /Colors 100000 >>")));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    public void Tiff_Predictor_Handles_More_Than_64_Sub_Byte_Components(int bitsPerComponent)
    {
        const int colors = 70;
        const int columns = 3;
        int samplesPerRow = colors * columns;
        int mask = (1 << bitsPerComponent) - 1;
        int[] samples = Enumerable.Range(0, samplesPerRow).Select(i => (i * 7 + i / 5) & mask).ToArray();

        // Encode: each sample becomes the difference from the same component one pixel to the left.
        int[] deltas = samples.Select((v, i) => i < colors ? v : (v - samples[i - colors]) & mask).ToArray();
        byte[] encoded = Pack(deltas, bitsPerComponent);

        PdfDictionary parms = Dict($"<< /Predictor 2 /Colors {colors} /BitsPerComponent {bitsPerComponent} /Columns {columns} >>");
        Assert.Equal(Pack(samples, bitsPerComponent), PdfPredictor.Decode(encoded, parms));
    }

    private static byte[] Pack(int[] samples, int bitsPerComponent)
    {
        byte[] packed = new byte[(samples.Length * bitsPerComponent + 7) / 8];
        for (int i = 0; i < samples.Length; i++)
        {
            int bit = i * bitsPerComponent;
            packed[bit >> 3] |= (byte)(samples[i] << (8 - bitsPerComponent - (bit & 7)));
        }

        return packed;
    }
}

/// <summary>LZW decoding across code-width changes, both <c>/EarlyChange</c> modes and table resets.</summary>
public sealed class PdfLzwTests
{
    // ~3000 varied bytes produce well over 255 codes (crossing 9 -> 10 bits) and over 767 (crossing 10 -> 11).
    private static readonly byte[] Data = Enumerable.Range(0, 3000).Select(i => (byte)((i * 7) ^ (i / 13) ^ (i >> 4))).ToArray();

    private static PdfDictionary Dict(string syntax) => Assert.IsType<PdfDictionary>(Parse(syntax));

    [Fact]
    public void Default_EarlyChange_1_Crosses_Code_Width_Boundaries()
    {
        byte[] encoded = LzwEncode(Data, earlyChange: 1);
        Assert.Equal(Data, new LzwDecodeFilter().Decode(encoded, null));
        Assert.Equal(Data, new LzwDecodeFilter().Decode(encoded, Dict("<< /EarlyChange 1 >>")));
    }

    [Fact]
    public void EarlyChange_0_Crosses_Code_Width_Boundaries()
    {
        byte[] encoded = LzwEncode(Data, earlyChange: 0);
        Assert.Equal(Data, new LzwDecodeFilter().Decode(encoded, Dict("<< /EarlyChange 0 >>")));

        // Decoding with the wrong schedule must not silently reproduce the data.
        byte[]? wrong = null;
        try
        {
            wrong = new LzwDecodeFilter().Decode(encoded, null);
        }
        catch (PdfFilterException)
        {
            // Throwing on wrong EarlyChange schedule is also valid.
            wrong = null;
        }

        Assert.NotEqual(Data, wrong);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Clear_Table_Code_Resets_Mid_Stream(int earlyChange)
    {
        byte[] encoded = LzwEncode(Data, earlyChange, clearBefore: 1500);
        Assert.Equal(Data, new LzwDecodeFilter().Decode(encoded, Dict($"<< /EarlyChange {earlyChange} >>")));
    }

    [Theory]
    [InlineData("<< /EarlyChange 2 >>")]
    [InlineData("<< /EarlyChange -1 >>")]
    [InlineData("<< /EarlyChange /Yes >>")]
    public void Invalid_EarlyChange_Is_Rejected(string parms)
    {
        Assert.Throws<PdfFilterException>(() => new LzwDecodeFilter().Decode(LzwEncode(Data, 1), Dict(parms)));
    }

    [Fact]
    public void Invalid_Codes_Are_Rejected()
    {
        // Clear (9 bits), then 'A', then code 300, which is far beyond the next code to be defined (258).
        Assert.Throws<PdfFilterException>(() => new LzwDecodeFilter().Decode(PackCodes(256, 65, 300, 257), null));
    }

    private static byte[] PackCodes(params int[] codes)
    {
        var output = new List<byte>();
        long buffer = 0;
        int count = 0;
        foreach (int code in codes)
        {
            buffer = (buffer << 9) | (uint)code;
            count += 9;
            while (count >= 8)
            {
                output.Add((byte)(buffer >> (count - 8)));
                count -= 8;
            }
        }

        if (count > 0)
        {
            output.Add((byte)(buffer << (8 - count)));
        }

        return [.. output];
    }
}

/// <summary>Cross-reference revisions, hybrid files and xref stream validation.</summary>
public sealed class PdfXrefRevisionTests
{
    private static PdfTestBuilder BaseFile(out long firstXref)
    {
        var pdf = new PdfTestBuilder("1.5");
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [] /Count 0 >>");
        pdf.Object(3, "(original)");
        firstXref = pdf.XrefTable(4, "/Root 1 0 R");
        return pdf;
    }

    [Fact]
    public void Deletion_In_Newer_Classic_Revision_Shadows_Older_Object()
    {
        PdfTestBuilder pdf = BaseFile(out long firstXref);
        long update = pdf.Position;
        pdf.Write($"xref\n0 1\n0000000000 65535 f \n3 1\n0000000000 00001 f \n" +
                  $"trailer\n<< /Size 4 /Root 1 0 R /Prev {firstXref} >>\nstartxref\n{update}\n%%EOF\n");

        PdfDocument document = PdfDocument.Open(pdf.ToArray());

        Assert.False(document.CrossReferenceTable.WasRebuilt);
        Assert.Equal(PdfXrefEntryType.Free, document.CrossReferenceTable.Entries[3].Type);
        Assert.Same(PdfNull.Instance, document.GetObject(3));
    }

    [Fact]
    public void Deletion_In_Newer_Xref_Stream_Shadows_Older_Object()
    {
        PdfTestBuilder pdf = BaseFile(out long firstXref);
        long update = pdf.Position;
        pdf.Stream(4, $"/Type /XRef /Size 5 /Root 1 0 R /Prev {firstXref} /W [1 2 1] /Index [3 1]", [0, 0, 0, 1]);
        pdf.Write($"startxref\n{update}\n%%EOF\n");

        PdfDocument document = PdfDocument.Open(pdf.ToArray());

        Assert.False(document.CrossReferenceTable.WasRebuilt);
        Assert.Equal(PdfXrefEntryType.Free, document.CrossReferenceTable.Entries[3].Type);
        Assert.Same(PdfNull.Instance, document.GetObject(3));
    }

    [Fact]
    public void Unknown_Xref_Stream_Entry_Type_Shadows_Older_Object()
    {
        PdfTestBuilder pdf = BaseFile(out long firstXref);
        long update = pdf.Position;
        pdf.Stream(4, $"/Type /XRef /Size 5 /Root 1 0 R /Prev {firstXref} /W [1 2 1] /Index [3 1]", [7, 0, 9, 0]);
        pdf.Write($"startxref\n{update}\n%%EOF\n");

        PdfCrossReferenceTable table = PdfXrefReader.Read(pdf.ToArray());

        Assert.False(table.WasRebuilt);
        Assert.Equal(PdfXrefEntryType.Free, table.Entries[3].Type);
    }

    [Fact]
    public void Hybrid_XRefStm_Supplies_Entries_The_Table_Lists_As_Free_In_The_Same_Revision()
    {
        var pdf = new PdfTestBuilder("1.5");
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [] /Count 0 >>");
        pdf.Object(3, "(only in the xref stream)");
        pdf.Object(4, "(in the table)");
        long offset3 = pdf.OffsetOf(3);
        long offset4 = pdf.OffsetOf(4);

        // The supplemental stream lists object 3 (which the table marks free) and a bogus entry for 4.
        long xrefStm = pdf.Position;
        pdf.Stream(5, "/Type /XRef /Size 6 /W [1 2 1] /Index [3 2]",
            [1, (byte)(offset3 >> 8), (byte)offset3, 0, 1, 0, 9, 0]);

        long table = pdf.Position;
        pdf.Write($"xref\n0 5\n0000000000 65535 f \n{pdf.OffsetOf(1):D10} 00000 n \n{pdf.OffsetOf(2):D10} 00000 n \n" +
                  $"0000000000 00000 f \n{offset4:D10} 00000 n \n" +
                  $"trailer\n<< /Size 6 /Root 1 0 R /XRefStm {xrefStm} >>\nstartxref\n{table}\n%%EOF\n");

        PdfDocument document = PdfDocument.Open(pdf.ToArray());

        Assert.False(document.CrossReferenceTable.WasRebuilt);
        Assert.Equal("only in the xref stream", Assert.IsType<PdfString>(document.GetObject(3)).GetText());
        Assert.Equal(offset4, document.CrossReferenceTable.Entries[4].Offset); // the table's in-use entry wins
    }

    [Theory]
    [InlineData("/W [0 0 0] /Size 1", new byte[] { })]                     // zero-width rows
    [InlineData("/W [1 2 1] /Index [0 1 5] /Size 6", new byte[] { 0, 0, 0, 0 })] // odd /Index
    [InlineData("/W [1 2 1] /Index [-1 1] /Size 6", new byte[] { 0, 0, 0, 0 })]  // negative first
    [InlineData("/W [1 2 1] /Size -1", new byte[] { })]                    // negative /Size
    [InlineData("/W [1 2 1] /Size 3", new byte[] { 0, 0, 0, 255, 1, 0 })]  // truncated: 3 rows need 12 bytes
    [InlineData("/W [1 2 1] /Size 1 /Filter /DCTDecode", new byte[] { 0, 0, 0, 0 })] // image codec
    [InlineData("/W [1 4 4] /Index [1 1] /Size 2", new byte[] { 2, 0xFF, 0xFF, 0xFF, 0xFF, 0, 0, 0, 0 })] // field 2 > int.MaxValue
    public void Malformed_Xref_Streams_Fall_Back_To_Rebuild(string entries, byte[] rows)
    {
        var pdf = new PdfTestBuilder("1.5");
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [] /Count 0 >>");
        long xref = pdf.Position;
        pdf.Stream(3, "/Type /XRef /Root 1 0 R " + entries, rows);
        pdf.Write($"startxref\n{xref}\n%%EOF\n");

        Assert.True(PdfXrefReader.Read(pdf.ToArray()).WasRebuilt);
    }

    [Fact]
    public void Rebuild_Ignores_Object_Headers_Inside_Stream_Data()
    {
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [] /Count 0 >>");
        pdf.Stream(3, "", Latin1("1 0 obj\n<< /Type /Fake >>\nendobj\n")); // looks like a newer object 1
        pdf.Write("%%EOF\n"); // no xref at all

        PdfCrossReferenceTable table = PdfXrefReader.Rebuild(pdf.ToArray());

        Assert.Equal(pdf.OffsetOf(1), table.Entries[1].Offset);
        Assert.Equal(pdf.OffsetOf(3), table.Entries[3].Offset);
    }

    [Fact]
    public void Rebuild_Ignores_Header_Fragments_That_Do_Not_Parse()
    {
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [] /Count 0 >>");
        pdf.Write("% a stray 1 0 obj >> in a comment\n");
        pdf.Write("%%EOF\n");

        PdfCrossReferenceTable table = PdfXrefReader.Rebuild(pdf.ToArray());

        Assert.Equal(pdf.OffsetOf(1), table.Entries[1].Offset);
    }

    [Fact]
    public void Entries_Are_Exposed_Read_Only()
    {
        PdfTestBuilder pdf = BaseFile(out _);
        PdfCrossReferenceTable table = PdfXrefReader.Read(pdf.ToArray());

        Assert.IsNotType<Dictionary<int, PdfXrefEntry>>(table.Entries);
        Assert.Throws<NotSupportedException>(() => ((IDictionary<int, PdfXrefEntry>)table.Entries)[3] = PdfXrefEntry.Free());
    }
}

/// <summary>Object stream bounds and member isolation.</summary>
public sealed class PdfObjectStreamHardeningTests
{
    private static PdfObjectStream Create(string dictionary, string body) =>
        new(new PdfStream(Assert.IsType<PdfDictionary>(Parse(dictionary)), Latin1(body)), PdfFilterPipeline.Default);

    [Fact]
    public void Huge_N_On_A_Tiny_Stream_Is_Rejected_Before_Allocating()
    {
        Assert.Throws<PdfParseException>(() => Create("<< /N 100000000 /First 4 >>", "1 0 (x)"));
    }

    [Theory]
    [InlineData("<< /N 1 /First 50 >>", "1 0 (x)")]         // /First beyond the data
    [InlineData("<< /N 1 /First 4 >>", "0 0 (x)")]          // object number 0
    [InlineData("<< /N 1 /First 5 >>", "1 -1 (x)")]         // negative offset
    [InlineData("<< /N 1 /First 4 >>", "1 9 (x)")]          // offset past the end
    [InlineData("<< /N 2 /First 4 >>", "1 0 (x) 2 3")]      // second pair lies outside the /First header
    [InlineData("<< /N 1 /First 4 /Filter /DCTDecode >>", "1 0 (x)")] // image codec on a structural stream
    public void Malformed_Headers_Are_Rejected(string dictionary, string body)
    {
        Assert.True(ThrowsParseOrFilterException(() => Create(dictionary, body)));
    }

    [Fact]
    public void Unterminated_Member_Cannot_Consume_The_Next_Member()
    {
        // Member 10 is an unterminated array; without bounds it would swallow member 11's tokens.
        PdfObjectStream stream = Create("<< /N 2 /First 10 >>", "10 0 11 3 [1 << /B true >>");

        Assert.Throws<PdfParseException>(() => stream.GetObject(0));
        Assert.True(Assert.IsType<PdfDictionary>(stream.GetObject(1)).ContainsKey("B"));
    }

    private static bool ThrowsParseOrFilterException(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (Exception ex) when (ex is PdfParseException or PdfFilterException)
        {
            return true;
        }
    }
}

/// <summary>Document-level robustness: generations, load depth, repair, page tree and inheritance.</summary>
public sealed class PdfDocumentHardeningTests
{
    [Fact]
    public void Old_Generation_Reference_Does_Not_Resolve_To_A_Reused_Object_Number()
    {
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R /Stale 5 0 R /Current 5 1 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [] /Count 0 >>");
        pdf.Object(5, 1, "(reused)");
        pdf.XrefTable(6, "/Root 1 0 R");

        PdfDocument document = PdfDocument.Open(pdf.ToArray());

        Assert.Same(PdfNull.Instance, document.Resolve(document.Catalog["Stale"]));
        Assert.Equal("reused", Assert.IsType<PdfString>(document.Resolve(document.Catalog["Current"])).GetText());
        Assert.Same(PdfNull.Instance, document.GetObject(5)); // the convenience overload asks for generation 0
        Assert.IsType<PdfString>(document.GetObject(new PdfObjectId(5, 1)));
    }

    [Fact]
    public void Object_With_Wrong_Generation_At_Its_Offset_Is_Not_Accepted()
    {
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [] /Count 0 >>");
        pdf.Object(3, 2, "(generation two)");
        long xref = pdf.Position;
        pdf.Write($"xref\n0 4\n0000000000 65535 f \n{pdf.OffsetOf(1):D10} 00000 n \n{pdf.OffsetOf(2):D10} 00000 n \n" +
                  $"{pdf.OffsetOf(3):D10} 00000 n \ntrailer\n<< /Size 4 /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");

        PdfDocument document = PdfDocument.Open(pdf.ToArray());

        Assert.Same(PdfNull.Instance, document.GetObject(3)); // the table says "3 0", the file has "3 2 obj"
    }

    [Fact]
    public void Long_Acyclic_Chain_Of_Indirect_Lengths_Does_Not_Overflow_The_Stack()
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

        PdfDocument document = PdfDocument.Open(pdf.ToArray());

        var first = Assert.IsType<PdfStream>(document.GetObject(3));
        Assert.Equal("data", Ascii(first.RawData.Span)); // found via the endstream scan once the depth limit hits
    }

    [Fact]
    public void Targeted_Repair_Keeps_Deletions_From_The_Original_Table()
    {
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [] /Count 0 >>");
        pdf.Object(3, "(moved)");
        pdf.Object(4, "(deleted)");
        long xref = pdf.Position;
        pdf.Write($"xref\n0 5\n0000000000 65535 f \n{pdf.OffsetOf(1):D10} 00000 n \n{pdf.OffsetOf(2):D10} 00000 n \n" +
                  $"0000000005 00000 n \n0000000000 00001 f \ntrailer\n<< /Size 5 /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");

        PdfDocument document = PdfDocument.Open(pdf.ToArray());

        Assert.Equal("moved", Assert.IsType<PdfString>(document.GetObject(3)).GetText()); // repaired on demand
        Assert.Same(PdfNull.Instance, document.GetObject(4)); // still deleted, though the scan found "4 0 obj"
        Assert.False(document.CrossReferenceTable.WasRebuilt);
    }

    [Theory]
    [InlineData("<< /Type /Pages /Count 0 >>")]         // no /Kids
    [InlineData("<< /Type /Pages /Kids 7 /Count 0 >>")] // /Kids is not an array
    public void Pages_Node_Without_Valid_Kids_Has_No_Pages(string pagesNode)
    {
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, pagesNode);
        pdf.XrefTable(3, "/Root 1 0 R");

        Assert.Equal(0, PdfDocument.Open(pdf.ToArray()).PageCount);
    }

    [Fact]
    public void Null_Values_Do_Not_Override_Inherited_Page_Attributes()
    {
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 500 600] /Rotate 90 /Resources << /Font << >> >> >>");
        pdf.Object(3, "<< /Type /Page /Parent 2 0 R /MediaBox null /Rotate 4 0 R /Resources 9 0 R >>");
        pdf.Object(4, "null");
        pdf.XrefTable(5, "/Root 1 0 R"); // object 9 does not exist: a dangling reference is null too

        PdfPage page = PdfDocument.Open(pdf.ToArray()).Pages[0];

        Assert.Equal(new PdfRectangle(0, 0, 500, 600), page.MediaBox); // direct null
        Assert.Equal(90, page.Rotation);                               // reference to a null object
        Assert.True(page.Resources.ContainsKey("Font"));               // dangling reference
    }

    [Fact]
    public void Pages_Are_Exposed_Read_Only()
    {
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        pdf.Object(3, "<< /Type /Page /Parent 2 0 R >>");
        pdf.XrefTable(4, "/Root 1 0 R");

        IReadOnlyList<PdfPage> pages = PdfDocument.Open(pdf.ToArray()).Pages;

        Assert.IsNotType<List<PdfPage>>(pages);
        Assert.Throws<NotSupportedException>(() => ((IList<PdfPage>)pages).Clear());
    }
}

/// <summary>Stream boundaries, names and text strings.</summary>
public sealed class PdfParserHardeningTests
{
    private static PdfStream ParseStream(string text) =>
        Assert.IsType<PdfStream>(new PdfObjectParser(Latin1(text)).ParseIndirectObject().Value);

    [Fact]
    public void Endstream_Must_End_At_A_Token_Boundary()
    {
        // /Length 3 lands on "endstreaming", which is not the keyword; the scan finds the real one.
        PdfStream stream = ParseStream("1 0 obj << /Length 3 >> stream\nabcendstreaming\nendstream\nendobj");
        Assert.Equal("abcendstreaming", Ascii(stream.RawData.Span));
    }

    [Fact]
    public void Endstream_Scan_Prefers_A_Keyword_Followed_By_Endobj()
    {
        PdfStream stream = ParseStream("1 0 obj << >> stream\nab\nendstream cd\nendstream\nendobj");
        Assert.Equal("ab\nendstream cd", Ascii(stream.RawData.Span));
    }

    [Fact]
    public void Huge_Length_Does_Not_Overflow()
    {
        PdfStream stream = ParseStream("1 0 obj << /Length 2147483647 >> stream\nabc\nendstream\nendobj");
        Assert.Equal("abc", Ascii(stream.RawData.Span));
    }

    [Fact]
    public void Out_Of_Range_Object_Header_Is_A_Parse_Error()
    {
        Assert.Throws<PdfParseException>(() => new PdfObjectParser(Latin1("99999999999 0 obj null endobj")).ParseIndirectObject());
    }

    [Fact]
    public void Unescaped_Names_Are_Read_Without_Copying()
    {
        byte[] input = Latin1("/Type /A#20B");
        var lexer = new PdfLexer(input);

        PdfToken plain = lexer.NextToken();
        PdfToken escaped = lexer.NextToken();

        Assert.Equal("Type", Ascii(plain.Bytes));
        Assert.Equal("A B", Ascii(escaped.Bytes));
        Assert.Equal(new PdfName("A B"), Parse("/A#20B"));
    }

    [Theory]
    [InlineData(new byte[] { 0x80 }, "•")]                     // bullet
    [InlineData(new byte[] { 0x81, 0x82, 0x83 }, "†‡…")]
    [InlineData(new byte[] { 0x8D, 0x8E, 0x92 }, "“”™")]
    [InlineData(new byte[] { 0x93, 0x94, 0x9E }, "ﬁﬂž")]
    [InlineData(new byte[] { 0xA0 }, "€")]                     // euro sign
    [InlineData(new byte[] { 0x18, 0x1F }, "˘˜")]         // breve, small tilde
    [InlineData(new byte[] { (byte)'A', 0xE9 }, "Aé")]         // Latin-1 range is unchanged
    public void Text_Strings_Without_Bom_Use_PdfDocEncoding(byte[] bytes, string expected)
    {
        Assert.Equal(expected, new PdfString(bytes).GetText());
    }

    [Fact]
    public void Byte_Order_Marks_Still_Select_Unicode()
    {
        Assert.Equal("•", new PdfString([0xFE, 0xFF, 0x20, 0x22]).GetText());
        Assert.Equal("•", new PdfString([0xEF, 0xBB, 0xBF, 0xE2, 0x80, 0xA2]).GetText());
        Assert.Equal(new byte[] { 0x80 }, new PdfString([0x80]).Bytes.ToArray());
    }

    // -------------------------------------------------------------------------
    // Re-review regression tests
    // -------------------------------------------------------------------------

    [Fact]
    public void Strict_Filters_Reject_Truncated_Zlib_And_Missing_Eod_Markers()
    {
        var strict = new PdfFilterContext(maxDecodedBytes: 4096, strict: true);

        // Truncated zlib Adler-32 trailer (drop last 2 bytes of valid zlib stream)
        byte[] validZlib = ZlibCompress(Latin1("hello strict zlib"));
        byte[] truncatedZlib = validZlib[..^2];
        Assert.Throws<PdfFilterException>(() => FlateDecodeFilter.Inflate(truncatedZlib, strict));

        // Missing EOD markers in strict mode
        Assert.Throws<PdfFilterException>(() => new AsciiHexDecodeFilter().Decode(Latin1("48656C6C6F"), null, strict));
        Assert.Throws<PdfFilterException>(() => new Ascii85DecodeFilter().Decode(Latin1("87cURD]j7BEbo80"), null, strict));
        Assert.Throws<PdfFilterException>(() => new RunLengthDecodeFilter().Decode(new byte[] { 2, (byte)'a', (byte)'b', (byte)'c' }, null, strict));
        Assert.Throws<PdfFilterException>(() => new LzwDecodeFilter().Decode(new byte[] { 0x80, 0x20 }, null, strict));
    }

    [Fact]
    public void Small_And_Max_Decode_Budgets_Succeed_When_Output_Fits()
    {
        byte[] compressed = ZlibCompress(Latin1("fits in 32 bytes"));
        byte[] flateOut = FlateDecodeFilter.Inflate(compressed, new PdfFilterContext(maxDecodedBytes: 32, strict: true));
        Assert.Equal("fits in 32 bytes", Ascii(flateOut));

        byte[] a85Out = new Ascii85DecodeFilter().Decode(Latin1("87cURD]~>"), null, new PdfFilterContext(maxDecodedBytes: 8, strict: true));
        Assert.Equal("Hello", Ascii(a85Out));

        byte[] hexOut = new AsciiHexDecodeFilter().Decode(Latin1("48656C6C6F>"), null, new PdfFilterContext(maxDecodedBytes: int.MaxValue, strict: true));
        Assert.Equal("Hello", Ascii(hexOut));
    }

    [Fact]
    public void Object_Stream_Rejects_Duplicate_Member_Offsets()
    {
        byte[] raw = Latin1("1 0 2 0\n(first)");
        var stream = new PdfStream(
            new PdfDictionary(new Dictionary<string, PdfObject>
            {
                ["Type"] = new PdfName("ObjStm"),
                ["N"] = new PdfInteger(2),
                ["First"] = new PdfInteger(8),
                ["Length"] = new PdfInteger(raw.Length),
            }),
            raw);

        Assert.Throws<PdfParseException>(() => new PdfObjectStream(stream, PdfFilterPipeline.Default));
    }

    [Fact]
    public void EndStream_Recovery_Handles_Comment_Before_EndObj_And_Ignores_EndObj_Prefix()
    {
        // Wrong /Length forces recovery; comment sits between real endstream and endobj.
        byte[] input = Latin1(
            "1 0 obj\n<< /Length 999 >>\nstream\nhello\nendstream % trailing comment\nendobj\n" +
            "2 0 obj\n<< /Length 5 >>\nstream\nworld\nendstream\nendobj\n");

        var parsed = new PdfObjectParser(input).ParseIndirectObjectAt(0);
        var stream = Assert.IsType<PdfStream>(parsed.Value);
        Assert.Equal("hello", Ascii(stream.RawData.Span));
    }

    [Fact]
    public void Xref_Stream_Rejects_Missing_Type_And_Overlapping_Or_OutOfRange_Index()
    {
        // Missing /Type /XRef
        var noType = new PdfStream(
            new PdfDictionary(new Dictionary<string, PdfObject>
            {
                ["Size"] = new PdfInteger(2),
                ["W"] = new PdfArray(new PdfInteger(1), new PdfInteger(1), new PdfInteger(1)),
                ["Root"] = new PdfIndirectReference(1, 0),
                ["Length"] = new PdfInteger(6),
            }),
            new byte[] { 0, 0, 0, 1, 10, 0 });
        byte[] pdfNoType = BuildRawXrefStreamPdf(noType);
        Assert.True(PdfXrefReader.Read(pdfNoType).WasRebuilt);

        // Overlapping /Index [0 2 1 2] with /Size 4
        var overlapping = new PdfStream(
            new PdfDictionary(new Dictionary<string, PdfObject>
            {
                ["Type"] = new PdfName("XRef"),
                ["Size"] = new PdfInteger(4),
                ["Index"] = new PdfArray(new PdfInteger(0), new PdfInteger(2), new PdfInteger(1), new PdfInteger(2)),
                ["W"] = new PdfArray(new PdfInteger(1), new PdfInteger(1), new PdfInteger(1)),
                ["Root"] = new PdfIndirectReference(1, 0),
                ["Length"] = new PdfInteger(12),
            }),
            new byte[12]);
        byte[] pdfOverlap = BuildRawXrefStreamPdf(overlapping);
        Assert.True(PdfXrefReader.Read(pdfOverlap).WasRebuilt);
    }

    private static byte[] BuildRawXrefStreamPdf(PdfStream xrefStream)
    {
        var sb = new System.Text.StringBuilder("%PDF-1.5\n");
        int offset = sb.Length;
        sb.Append("1 0 obj\n");
        sb.Append(xrefStream.Dictionary);
        sb.Append("\nstream\n");
        byte[] prefix = Latin1(sb.ToString());
        byte[] suffix = Latin1($"\nendstream\nendobj\nstartxref\n{offset}\n%%EOF\n");
        byte[] combined = new byte[prefix.Length + xrefStream.RawData.Length + suffix.Length];
        prefix.CopyTo(combined, 0);
        xrefStream.RawData.Span.CopyTo(combined.AsSpan(prefix.Length));
        suffix.CopyTo(combined, prefix.Length + xrefStream.RawData.Length);
        return combined;
    }
}
