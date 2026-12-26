using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;
using Xunit;
using static DocuNet.Pdf.Tests.TestHelpers;

namespace DocuNet.Pdf.Tests;

public sealed class PdfXrefReaderTests
{
    [Fact]
    public void Finds_Startxref_Near_End_Of_File()
    {
        byte[] data = Latin1("%PDF-1.4\n...\nstartxref\n1234\n%%EOF\n");
        Assert.Throws<PdfParseException>(() => PdfXrefReader.FindStartXref(data)); // 1234 is past the end of this tiny file

        byte[] valid = Latin1("%PDF-1.4\nstartxref\n5\n%%EOF");
        Assert.Equal(5, PdfXrefReader.FindStartXref(valid));
    }

    [Theory]
    [InlineData(")", 0)] // unbalanced parenthesis
    [InlineData(">", 0)] // stray '>'
    [InlineData("(abc", 0)] // unterminated literal string
    [InlineData("<12", 0)] // unterminated hex string
    [InlineData("<1x>", 2)] // the invalid hex digit
    [InlineData("/A#00", 2)] // the invalid name escape
    [InlineData("/Name", -1)] // a valid token that is not an offset: reported just after the keyword
    public void Malformed_Token_After_Startxref_Reports_The_Absolute_File_Offset(string token, int errorInToken)
    {
        // Longer than the 4096-byte tail that is searched for startxref.
        string prefix = "%PDF-1.4\n" + new string(' ', 10_000) + "\nstartxref\n";
        byte[] data = Latin1(prefix + token);
        long expected = prefix.Length + errorInToken;

        PdfParseException inMemory = Assert.Throws<PdfParseException>(() => PdfXrefReader.FindStartXref(data));
        Assert.Equal(expected, inMemory.Offset);
        Assert.Contains($"(at byte offset {expected})", inMemory.Message, StringComparison.Ordinal);

        using var stream = new SparseStream(data.Length, (0, data));
        using PdfStreamBackend backend = PdfStreamBackend.OpenUnboundedForTest(stream);
        PdfByteSource source = PdfByteSource.FromBackend(backend);
        Assert.False(source.IsInMemory);
        PdfParseException streamed = Assert.Throws<PdfParseException>(() => PdfXrefReader.FindStartXref(source));
        Assert.Equal(expected, streamed.Offset);
    }

    [Fact]
    public void Reads_Classic_Table_With_Multiple_Subsections()
    {
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [] /Count 0 >>");
        pdf.Object(5, "(five)");
        long xref = pdf.Position;
        pdf.Write(
            "xref\n" +
            "0 3\n" +
            "0000000000 65535 f \n" +
            $"{pdf.OffsetOf(1):D10} 00000 n \n" +
            $"{pdf.OffsetOf(2):D10} 00000 n\r\n" + // sloppy line endings are tolerated
            "5 1\n" +
            $"{pdf.OffsetOf(5):D10} 00000 n \n" +
            $"trailer\n<< /Size 6 /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");

        PdfCrossReferenceTable table = PdfXrefReader.Read(pdf.ToArray());

        Assert.False(table.WasRebuilt);
        Assert.Equal(4, table.Count);
        Assert.True(table.TryGetEntry(0, out PdfXrefEntry free) && free.Type == PdfXrefEntryType.Free && free.Generation == 65535);
        Assert.True(table.TryGetEntry(5, out PdfXrefEntry five) && five.Offset == pdf.OffsetOf(5));
        Assert.False(table.TryGetEntry(3, out _));
        Assert.True(table.Trailer.TryGetReference("Root", out PdfIndirectReference root) && root.ObjectNumber == 1);
    }

    [Fact]
    public void Newer_Incremental_Sections_Take_Precedence()
    {
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [] /Count 0 >>");
        pdf.Object(3, "(original)");
        long firstXref = pdf.XrefTable(4, "/Root 1 0 R /Info 9 0 R");

        long updatedOffset = pdf.Position;
        pdf.Write("3 0 obj\n(updated)\nendobj\n");
        long secondXref = pdf.Position;
        pdf.Write($"xref\n3 1\n{updatedOffset:D10} 00000 n \ntrailer\n<< /Size 4 /Root 1 0 R /Prev {firstXref} >>\nstartxref\n{secondXref}\n%%EOF\n");

        byte[] data = pdf.ToArray();
        PdfCrossReferenceTable table = PdfXrefReader.Read(data);

        Assert.True(table.TryGetEntry(3, out PdfXrefEntry entry));
        Assert.Equal(updatedOffset, entry.Offset);
        Assert.True(table.Trailer.ContainsKey("Info")); // keys only present in older trailers are kept

        PdfDocument document = PdfDocument.Open(data);
        Assert.Equal("updated", Assert.IsType<PdfString>(document.GetObject(3)).GetText());
    }

    [Fact]
    public void Prev_Cycles_Do_Not_Loop_Forever()
    {
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [] /Count 0 >>");
        long xref = pdf.Position;

        // The section's /Prev points at itself.
        pdf.Write(
            $"xref\n0 3\n0000000000 65535 f \n{pdf.OffsetOf(1):D10} 00000 n \n{pdf.OffsetOf(2):D10} 00000 n \n" +
            $"trailer\n<< /Size 3 /Root 1 0 R /Prev {xref} >>\nstartxref\n{xref}\n%%EOF\n");

        PdfCrossReferenceTable table = PdfXrefReader.Read(pdf.ToArray());
        Assert.Equal(3, table.Count);
        Assert.False(table.WasRebuilt);
    }

    [Fact]
    public void Wrong_Startxref_Triggers_Rebuild_By_Scanning()
    {
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        pdf.Object(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 200] >>");
        pdf.Write("trailer\n<< /Size 4 /Root 1 0 R >>\nstartxref\n999999\n%%EOF\n");

        PdfDocument document = PdfDocument.Open(pdf.ToArray());

        Assert.True(document.CrossReferenceTable.WasRebuilt);
        Assert.Equal(1, document.PageCount);
        Assert.Equal(200, document.Pages[0].MediaBox.Height);
    }

    [Fact]
    public void Wrong_Object_Offsets_Are_Recovered_On_Demand()
    {
        var pdf = new PdfTestBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        pdf.Object(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 400] >>");
        long xref = pdf.Position;
        pdf.Write(
            $"xref\n0 4\n0000000000 65535 f \n{pdf.OffsetOf(1):D10} 00000 n \n{pdf.OffsetOf(2):D10} 00000 n \n0000000003 00000 n \n" +
            $"trailer\n<< /Size 4 /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");

        PdfDocument document = PdfDocument.Open(pdf.ToArray());

        Assert.Equal(400, document.Pages[0].MediaBox.Height);

        // Repair is targeted: the original table stays in place, only the broken object was looked up elsewhere.
        Assert.False(document.CrossReferenceTable.WasRebuilt);
        Assert.Equal(3, document.CrossReferenceTable.Entries[3].Offset);
    }

    [Fact]
    public void Reads_Xref_Stream_With_Png_Predictor_And_Index()
    {
        var pdf = new PdfTestBuilder("1.5");
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [] /Count 0 >>");
        long xrefOffset = pdf.Position;

        // Entries for objects 0-2 and 7 (via /Index [0 3 7 1]); /W [1 2 1]; each row PNG "Up"-filtered.
        byte[][] rows =
        [
            [0, 0, 0, 255],
            [1, (byte)(pdf.OffsetOf(1) >> 8), (byte)pdf.OffsetOf(1), 0],
            [1, (byte)(pdf.OffsetOf(2) >> 8), (byte)pdf.OffsetOf(2), 0],
            [2, 0, 9, 4],
        ];
        var encoded = new List<byte>();
        byte[] previous = new byte[4];
        foreach (byte[] row in rows)
        {
            encoded.Add(2);
            encoded.AddRange(row.Select((b, i) => (byte)(b - previous[i])));
            previous = row;
        }

        pdf.Stream(8, "/Type /XRef /Size 9 /Root 1 0 R /W [1 2 1] /Index [0 3 7 1] /Filter /FlateDecode /DecodeParms << /Predictor 12 /Columns 4 >>",
            ZlibCompress([.. encoded]));
        pdf.Write($"startxref\n{xrefOffset}\n%%EOF\n");

        PdfCrossReferenceTable table = PdfXrefReader.Read(pdf.ToArray());

        Assert.False(table.WasRebuilt);
        Assert.True(table.TryGetEntry(2, out PdfXrefEntry two) && two.Type == PdfXrefEntryType.InUse && two.Offset == pdf.OffsetOf(2));
        Assert.True(table.TryGetEntry(7, out PdfXrefEntry seven) && seven.Type == PdfXrefEntryType.Compressed);
        Assert.Equal(9, seven.ObjectStreamNumber);
        Assert.Equal(4, seven.IndexInObjectStream);
        Assert.False(table.Trailer.ContainsKey("W")); // stream-only keys are not part of the trailer
        Assert.True(table.Trailer.ContainsKey("Root"));
    }

    [Fact]
    public void Object_Stream_Objects_Are_Found_By_Index_Or_By_Search()
    {
        byte[] body = Latin1("10 0 11 6 (ten) << /Eleven true >>");
        var stream = new PdfStream(
            Assert.IsType<PdfDictionary>(Parse("<< /Type /ObjStm /N 2 /First 10 >>")),
            body);

        var objectStream = new PdfObjectStream(stream, Filters.PdfFilterPipeline.Default);

        Assert.Equal(2, objectStream.Count);
        Assert.True(objectStream.TryGetObject(10, 0, out PdfObject ten));
        Assert.Equal("ten", Assert.IsType<PdfString>(ten).GetText());
        Assert.True(objectStream.TryGetObject(11, indexHint: 0, out PdfObject eleven)); // wrong hint, found by search
        Assert.True(Assert.IsType<PdfDictionary>(eleven).TryGetBoolean("Eleven", out bool flag) && flag);
        Assert.False(objectStream.TryGetObject(12, 0, out _));
    }

    [Theory]
    [InlineData("9223372036854775807 10")]  // firstNumber + count - 1 overflows long negative
    [InlineData("10 9223372036854775807")]  // count overflows long negative
    [InlineData("2147483647 2")]            // last object number exceeds int.MaxValue
    [InlineData("2147483648 0")]            // firstNumber exceeds int.MaxValue
    public void Xref_Table_Subsection_Overflow_Throws_PdfParseException(string subsectionHeader)
    {
        byte[] bytes = Latin1($"xref\n{subsectionHeader}\n0000000000 00000 n \ntrailer\n<< /Size 1 >>\n");
        var lexer = new PdfLexer(bytes);

        PdfParseException ex = Assert.Throws<PdfParseException>(() => PdfXrefReader.ReadXrefTable(lexer, [], CancellationToken.None));
        Assert.Contains("subsection", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Reads_Xref_Stream_And_XRefStm_At_64Bit_Offsets_Past_Int_MaxValue()
    {
        const long baseHighOffset = (long)int.MaxValue + 1024;
        byte[] header = Latin1("%PDF-1.5\n1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n2 0 obj\n<< /Type /Pages /Kids [] /Count 0 >>\nendobj\n");
        long obj1Offset = "%PDF-1.5\n".Length;
        long obj2Offset = header.AsSpan().IndexOf("2 0 obj"u8);

        // Xref stream at > 2 GiB (W [1 2 1]) listing objects 0, 1, 2.
        byte[] rows =
        [
            0, 0, 0, 255,
            1, (byte)(obj1Offset >> 8), (byte)obj1Offset, 0,
            1, (byte)(obj2Offset >> 8), (byte)obj2Offset, 0,
        ];
        byte[] xrefStreamObj =
        [
            .. Latin1($"3 0 obj\n<< /Type /XRef /Size 4 /Root 1 0 R /W [1 2 1] /Index [0 3] /Length {rows.Length} >>\nstream\n"),
            .. rows,
            .. Latin1($"\nendstream\nendobj\nstartxref\n{baseHighOffset}\n%%EOF\n"),
        ];

        using var sparse = new SparseStream(baseHighOffset + xrefStreamObj.Length, (0, header), (baseHighOffset, xrefStreamObj));
        using PdfStreamBackend backend = PdfStreamBackend.OpenUnboundedForTest(sparse);
        PdfByteSource source = PdfByteSource.FromBackend(backend);

        Assert.Equal(baseHighOffset, PdfXrefReader.FindStartXref(source));

        PdfCrossReferenceTable table = PdfXrefReader.Read(source);
        Assert.False(table.WasRebuilt);
        Assert.True(table.TryGetEntry(1, out PdfXrefEntry one) && one.Offset == obj1Offset);
        Assert.True(table.TryGetEntry(2, out PdfXrefEntry two) && two.Offset == obj2Offset);

        // Also verify hybrid /XRefStm pointing past int.MaxValue.
        byte[] supplementRows = [2, 0, 9, 4]; // object 5 compressed in object stream 9 index 4
        byte[] supplementObj =
        [
            .. Latin1($"4 0 obj\n<< /Type /XRef /Size 6 /W [1 2 1] /Index [5 1] /Length {supplementRows.Length} >>\nstream\n"),
            .. supplementRows,
            .. Latin1("\nendstream\nendobj\n"),
        ];
        long hybridTableOffset = baseHighOffset + supplementObj.Length;
        byte[] hybridTable = Latin1(
            $"xref\n0 3\n0000000000 65535 f \n{obj1Offset:D10} 00000 n \n{obj2Offset:D10} 00000 n \n" +
            $"trailer\n<< /Size 6 /Root 1 0 R /XRefStm {baseHighOffset} >>\nstartxref\n{hybridTableOffset}\n%%EOF\n");

        using var hybridSparse = new SparseStream(
            hybridTableOffset + hybridTable.Length,
            (0, header),
            (baseHighOffset, supplementObj),
            (hybridTableOffset, hybridTable));
        using PdfStreamBackend hybridBackend = PdfStreamBackend.OpenUnboundedForTest(hybridSparse);
        PdfCrossReferenceTable hybrid = PdfXrefReader.Read(PdfByteSource.FromBackend(hybridBackend));

        Assert.False(hybrid.WasRebuilt);
        Assert.True(hybrid.TryGetEntry(5, out PdfXrefEntry five) && five.Type == PdfXrefEntryType.Compressed);
        Assert.Equal(9, five.ObjectStreamNumber);
        Assert.Equal(4, five.IndexInObjectStream);
    }

    /// <summary>A seekable virtual stream backed by a few mapped byte ranges, so offsets past <see cref="int.MaxValue"/> cost no RAM.</summary>
    private sealed class SparseStream(long length, params (long Offset, byte[] Bytes)[] segments) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get; set; }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (Position >= length || buffer.IsEmpty)
            {
                return 0;
            }

            int toRead = (int)Math.Min(buffer.Length, length - Position);
            Span<byte> slice = buffer[..toRead];
            slice.Clear();
            long readStart = Position;
            long readEnd = Position + toRead;
            foreach ((long segStart, byte[] bytes) in segments)
            {
                long segEnd = segStart + bytes.Length;
                long overlapStart = Math.Max(readStart, segStart);
                long overlapEnd = Math.Min(readEnd, segEnd);
                if (overlapStart < overlapEnd)
                {
                    bytes.AsSpan((int)(overlapStart - segStart), (int)(overlapEnd - overlapStart))
                        .CopyTo(slice.Slice((int)(overlapStart - readStart)));
                }
            }

            Position = readEnd;
            return toRead;
        }

        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => Position + offset,
            SeekOrigin.End => length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
