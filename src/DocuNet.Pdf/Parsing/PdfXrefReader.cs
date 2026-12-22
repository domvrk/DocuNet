using System.Collections.Frozen;
using System.Globalization;
using DocuNet.Pdf.Filters;
using DocuNet.Pdf.Objects;

namespace DocuNet.Pdf.Parsing;

/// <summary>
/// Reads the cross-reference data of a PDF file: the map from object numbers to byte offsets (§7.5.4–§7.5.8).
/// </summary>
/// <remarks>
/// <para>A PDF is read from the end:</para>
/// <list type="number">
///   <item>The last lines are <c>startxref</c>, a byte offset, and <c>%%EOF</c>.</item>
///   <item>At that offset is either a classic <c>xref</c> table followed by a <c>trailer</c> dictionary,
///         or (PDF 1.5+) a cross-reference <em>stream</em> object <c>&lt;&lt; /Type /XRef ... &gt;&gt; stream</c>.</item>
///   <item>If the trailer has <c>/Prev</c>, an older section exists (the file was updated incrementally).
///         Sections are read newest-first and an object's newest entry always wins.</item>
/// </list>
/// <para>
/// If any of this is broken (wrong offsets are common in the wild), the reader falls back to
/// <see cref="Rebuild(PdfByteSource, PdfFilterPipeline?, PdfDecodeMeter?, CancellationToken)"/>, which scans the whole file for <c>N G obj</c> headers.
/// </para>
/// </remarks>
internal static class PdfXrefReader
{
    /// <summary>How far from the end of the file to look for <c>startxref</c>.</summary>
    private const int StartXrefSearchWindow = 4096;

    /// <summary>The first window used to read an xref section from a stream (tables are often tens of kilobytes).</summary>
    private const int XrefWindowSize = 64 * 1024;

    /// <summary>The first window used to verify each object found by <see cref="Rebuild(PdfByteSource, PdfFilterPipeline?, PdfDecodeMeter?, CancellationToken)"/>.</summary>
    private const int RebuildWindowSize = 4 * 1024;

    /// <summary>
    /// The work budget of a rebuild: the bytes all candidate objects and trailers together may look at, at least
    /// <see cref="MinRebuildScanBytes"/>. Parsing an intact file looks at each byte a few times (look-ahead tokens).
    /// </summary>
    private const long RebuildScanBytesPerFileByte = 16;
    private const long MinRebuildScanBytes = 32 * 1024 * 1024;

    /// <summary>Stream-only keys of an xref stream dictionary that do not belong in the merged trailer.</summary>
    private static readonly FrozenSet<string> XrefStreamOnlyKeys = FrozenSet.Create(
        StringComparer.Ordinal, "Type", "Length", "Filter", "DecodeParms", "W", "Index", "F", "FFilter", "FDecodeParms", "DL");

    /// <summary>
    /// Reads and merges all cross-reference sections. Falls back to <see cref="Rebuild(PdfByteSource, PdfFilterPipeline?, PdfDecodeMeter?, CancellationToken)"/> if they are damaged.
    /// </summary>
    /// <exception cref="PdfParseException">No usable cross-reference information could be found or rebuilt.</exception>
    public static PdfCrossReferenceTable Read(ReadOnlyMemory<byte> data, PdfFilterPipeline? filters = null) =>
        Read(PdfByteSource.FromMemory(data), filters);

    /// <inheritdoc cref="Read(ReadOnlyMemory{byte}, PdfFilterPipeline?)"/>
    internal static PdfCrossReferenceTable Read(
        PdfByteSource data, PdfFilterPipeline? filters = null, PdfDecodeMeter? meter = null, CancellationToken cancellationToken = default)
    {
        filters ??= PdfFilterPipeline.Default;
        var partialEntries = new Dictionary<int, PdfXrefEntry>();
        var partialTrailer = new Dictionary<string, PdfObject>(StringComparer.Ordinal);
        try
        {
            PdfCrossReferenceTable table = ReadChain(data, filters, partialEntries, partialTrailer, meter, cancellationToken);
            if (table.Trailer.ContainsKey("Root"))
            {
                return table;
            }
        }
        catch (Exception ex) when ((ex is PdfParseException or PdfFilterException or OverflowException) && !PdfFilterException.IsLimit(ex))
        {
            // Fall through to reconstruction below, preserving any newer revision entries already read.
        }

        PdfCrossReferenceTable rebuilt = Rebuild(data, filters, meter, cancellationToken);
        if (partialEntries.Count == 0 && partialTrailer.Count == 0)
        {
            return rebuilt;
        }

        // Preserve newer revisions (including confirmed Free deletions) and fill only gaps from the rebuild.
        foreach ((int number, PdfXrefEntry entry) in rebuilt.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            partialEntries.TryAdd(number, entry);
        }

        MergeTrailer(partialTrailer, rebuilt.Trailer);
        return new PdfCrossReferenceTable(partialEntries, new PdfDictionary(partialTrailer), wasRebuilt: true);
    }

    /// <summary>
    /// Reads the cross-reference chain without any reconstruction: succeeds only when every section parses and the
    /// merged trailer names a <c>/Root</c>. Used to pick the offset basis of a file with bytes before <c>%PDF-</c>.
    /// </summary>
    internal static bool TryReadChain(
        PdfByteSource data,
        PdfFilterPipeline filters,
        out PdfCrossReferenceTable table,
        PdfDecodeMeter? meter = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            table = ReadChain(data, filters, [], new Dictionary<string, PdfObject>(StringComparer.Ordinal), meter, cancellationToken);
            if (table.Trailer.ContainsKey("Root"))
            {
                return true;
            }
        }
        catch (Exception ex) when ((ex is PdfParseException or PdfFilterException or OverflowException) && !PdfFilterException.IsLimit(ex))
        {
            // Not a clean chain on this basis.
        }

        table = null!;
        return false;
    }

    /// <summary>Finds the byte offset stored after the last <c>startxref</c> keyword.</summary>
    /// <exception cref="PdfParseException">There is no <c>startxref</c> near the end of the file.</exception>
    public static int FindStartXref(ReadOnlyMemory<byte> data)
    {
        int windowStart = Math.Max(0, data.Length - StartXrefSearchWindow);
        int index = data.Span[windowStart..].LastIndexOf("startxref"u8);
        if (index < 0)
        {
            throw new PdfParseException("Could not find 'startxref' near the end of the file");
        }

        int pos = windowStart + index + "startxref"u8.Length;
        var lexer = new PdfLexer(data, pos);
        PdfToken offset = lexer.NextToken();
        if (offset.Kind != PdfTokenKind.Integer || offset.IntegerValue < 0 || offset.IntegerValue >= data.Length)
        {
            throw new PdfParseException("'startxref' is not followed by a valid byte offset", pos);
        }

        return (int)offset.IntegerValue;
    }

    /// <summary>Finds the byte offset stored after the last <c>startxref</c>, reading only the end of the file.</summary>
    private static int FindStartXref(PdfByteSource data)
    {
        if (data.IsInMemory)
        {
            return FindStartXref(data.Memory);
        }

        // Only the tail is read; offsets found in it are checked against the length of the whole file.
        long tailStart = Math.Max(0, data.Length - StartXrefSearchWindow);
        ReadOnlyMemory<byte> tail = data.GetBytes(tailStart, StartXrefSearchWindow);
        int index = tail.Span.LastIndexOf("startxref"u8);
        if (index < 0)
        {
            throw new PdfParseException("Could not find 'startxref' near the end of the file");
        }

        int pos = index + "startxref"u8.Length;
        PdfToken offset = new PdfLexer(tail, pos).NextToken();
        if (offset.Kind != PdfTokenKind.Integer || offset.IntegerValue < 0 || offset.IntegerValue >= data.Length)
        {
            throw new PdfParseException("'startxref' is not followed by a valid byte offset", tailStart + pos);
        }

        return (int)offset.IntegerValue;
    }

    /// <summary>Follows <c>startxref</c> and the <c>/Prev</c> chain, merging every revision newest-first.</summary>
    /// <remarks>
    /// Each revision (one xref table or stream, plus a hybrid file's <c>/XRefStm</c>) is first collected into its own
    /// map, then merged into the result with "first writer wins". Because revisions are visited newest-first, the
    /// newest entry for an object always wins, <em>including</em> a free entry: an object deleted in a newer
    /// revision is not resurrected by an older one.
    /// </remarks>
    private static PdfCrossReferenceTable ReadChain(
        PdfByteSource data,
        PdfFilterPipeline filters,
        Dictionary<int, PdfXrefEntry> entries,
        Dictionary<string, PdfObject> trailer,
        PdfDecodeMeter? meter,
        CancellationToken cancellationToken)
    {
        var visitedOffsets = new HashSet<long>(); // cycle guard: a /Prev pointing back must not loop forever
        var revision = new Dictionary<int, PdfXrefEntry>();

        long? offset = FindStartXref(data);
        while (offset is long current && visitedOffsets.Add(current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            revision.Clear();
            PdfDictionary sectionTrailer = ReadSection(data, current, filters, revision, meter, cancellationToken);
            MergeTrailer(trailer, sectionTrailer);

            // Hybrid-reference files (PDF 1.5) keep compressed objects in an extra xref stream named by /XRefStm.
            // It belongs to the same revision and supplies entries the table lacks or lists as free.
            if (sectionTrailer.TryGetLong("XRefStm", out long xrefStm) && visitedOffsets.Add(xrefStm))
            {
                CheckOffset(data, xrefStm);
                ReadXrefStream(data, (int)xrefStm, filters, revision, isSupplement: true, meter, cancellationToken);
            }

            foreach ((int number, PdfXrefEntry entry) in revision)
            {
                cancellationToken.ThrowIfCancellationRequested();
                entries.TryAdd(number, entry);
            }

            offset = sectionTrailer.TryGetLong("Prev", out long prev) ? prev : null;
        }

        return new PdfCrossReferenceTable(entries, new PdfDictionary(trailer), wasRebuilt: false);
    }

    /// <summary>Reads one xref section (table or stream) at <paramref name="offset"/> into <paramref name="revision"/>.</summary>
    private static PdfDictionary ReadSection(
        PdfByteSource data,
        long offset,
        PdfFilterPipeline filters,
        Dictionary<int, PdfXrefEntry> revision,
        PdfDecodeMeter? meter,
        CancellationToken cancellationToken)
    {
        CheckOffset(data, offset);

        // The table is collected into a fresh map on each attempt, since a parse window may be retried.
        (PdfDictionary Trailer, Dictionary<int, PdfXrefEntry> Entries)? table = data.Parse(
            offset,
            lexer =>
            {
                if (!lexer.PeekToken().IsKeyword("xref"u8))
                {
                    return ((PdfDictionary, Dictionary<int, PdfXrefEntry>)?)null;
                }

                var entries = new Dictionary<int, PdfXrefEntry>();
                return (ReadXrefTable(lexer, entries, cancellationToken), entries);
            },
            XrefWindowSize);

        if (table is { } found)
        {
            foreach ((int number, PdfXrefEntry entry) in found.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                revision.TryAdd(number, entry);
            }

            return found.Trailer;
        }

        return ReadXrefStream(data, (int)offset, filters, revision, isSupplement: false, meter, cancellationToken);
    }

    private static void CheckOffset(PdfByteSource data, long offset)
    {
        if (offset < 0 || offset >= data.Length)
        {
            throw new PdfParseException("Cross-reference offset is outside the file", (int)Math.Clamp(offset, 0, int.MaxValue));
        }
    }

    /// <summary>
    /// Parses a classic table:
    /// <code>
    /// xref
    /// 0 3                    &lt;- subsection: first object number, entry count
    /// 0000000000 65535 f     &lt;- 10-digit offset, 5-digit generation, n (in use) or f (free)
    /// 0000000017 00000 n
    /// 0000000081 00000 n
    /// trailer
    /// &lt;&lt; /Size 3 /Root 1 0 R &gt;&gt;
    /// </code>
    /// Entries are read as tokens rather than fixed 20-byte records, which tolerates sloppy line endings.
    /// </summary>
    private static PdfDictionary ReadXrefTable(PdfLexer lexer, Dictionary<int, PdfXrefEntry> revision, CancellationToken cancellationToken)
    {
        lexer.NextToken(); // 'xref'
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PdfToken token = lexer.NextToken();
            if (token.IsKeyword("trailer"u8))
            {
                if (new PdfObjectParser(lexer).ParseObject() is not PdfDictionary trailer)
                {
                    throw new PdfParseException("'trailer' is not followed by a dictionary", token.Offset);
                }

                return trailer;
            }

            PdfToken countToken = lexer.NextToken();
            if (token.Kind != PdfTokenKind.Integer || countToken.Kind != PdfTokenKind.Integer)
            {
                throw new PdfParseException("Malformed xref subsection header", token.Offset);
            }

            long firstNumber = token.IntegerValue;
            if (firstNumber < 0 || countToken.IntegerValue < 0 || firstNumber + countToken.IntegerValue - 1 > int.MaxValue)
            {
                throw new PdfParseException("Xref subsection header is out of range", token.Offset);
            }

            for (long i = 0; i < countToken.IntegerValue; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                PdfToken entryOffset = lexer.NextToken();
                PdfToken generation = lexer.NextToken();
                PdfToken kind = lexer.NextToken();
                if (entryOffset.Kind != PdfTokenKind.Integer || generation.Kind != PdfTokenKind.Integer)
                {
                    throw new PdfParseException("Malformed xref entry", entryOffset.Offset);
                }

                int objectNumber = checked((int)(firstNumber + i));
                int gen = (int)Math.Min(generation.IntegerValue, int.MaxValue);
                PdfXrefEntry entry;
                if (kind.IsKeyword("n"u8) && entryOffset.IntegerValue > 0)
                {
                    entry = PdfXrefEntry.InUse(entryOffset.IntegerValue, gen);
                }
                else if (kind.IsKeyword("n"u8) || kind.IsKeyword("f"u8))
                {
                    entry = PdfXrefEntry.Free(gen); // an 'n' entry at offset 0 is a writer bug: treat as free
                }
                else
                {
                    throw new PdfParseException("Xref entry type must be 'n' or 'f'", kind.Offset);
                }

                revision.TryAdd(objectNumber, entry); // a duplicate within one table: the first wins
            }
        }
    }

    /// <summary>
    /// Parses a cross-reference stream (§7.5.8). Its decoded data is a binary table: each row has three fields
    /// whose byte widths are given by <c>/W</c>; <c>/Index</c> lists <c>[firstNumber count ...]</c> subsections.
    /// <list type="bullet">
    ///   <item>Type 0: free object (field 2 = next free object, field 3 = generation).</item>
    ///   <item>Type 1: in-use object (field 2 = byte offset, field 3 = generation).</item>
    ///   <item>Type 2: compressed object (field 2 = object stream number, field 3 = index within it).</item>
    /// </list>
    /// </summary>
    /// <param name="data">The file.</param>
    /// <param name="offset">The offset of the stream object.</param>
    /// <param name="filters">Decoders for the stream data.</param>
    /// <param name="revision">The current revision's entries; filled in by this method.</param>
    /// <param name="isSupplement">
    /// True for a hybrid file's <c>/XRefStm</c>: its entries may replace the same revision's free table entries.
    /// </param>
    /// <param name="meter">The document's budget for decoded structural streams, if any.</param>
    /// <param name="cancellationToken">Checked for every row.</param>
    private static PdfDictionary ReadXrefStream(
        PdfByteSource data,
        int offset,
        PdfFilterPipeline filters,
        Dictionary<int, PdfXrefEntry> revision,
        bool isSupplement,
        PdfDecodeMeter? meter,
        CancellationToken cancellationToken)
    {
        PdfIndirectObject obj = data.Parse(offset, lexer => new PdfObjectParser(lexer).ParseIndirectObject(), XrefWindowSize);
        if (obj.Value is not PdfStream stream)
        {
            throw new PdfParseException("Expected 'xref' or a cross-reference stream", offset);
        }

        PdfDictionary dict = stream.Dictionary;
        if (!dict.IsName("Type", "XRef"))
        {
            throw new PdfParseException("Cross-reference stream is missing /Type /XRef", offset);
        }

        if (!dict.TryGetArray("W", out PdfArray w) || w.Count < 3
            || !w.TryGetInt(0, out int w0) || !w.TryGetInt(1, out int w1) || !w.TryGetInt(2, out int w2)
            || w0 is < 0 or > 8 || w1 is < 0 or > 8 || w2 is < 0 or > 8)
        {
            throw new PdfParseException("Cross-reference stream has an invalid /W array", offset);
        }

        int rowWidth = w0 + w1 + w2;
        if (rowWidth == 0)
        {
            throw new PdfParseException("Cross-reference stream /W describes zero-width rows", offset);
        }

        List<(int First, int Count)> subsections = ReadSubsections(dict, offset);
        long totalRows = 0;
        foreach ((_, int count) in subsections)
        {
            totalRows += count;
        }

        byte[] rows = filters.DecodeStructural(stream, resolver: null, meter);
        if (totalRows > rows.Length / rowWidth)
        {
            throw new PdfParseException(
                $"Cross-reference stream is truncated: {totalRows} rows of {rowWidth} bytes need more than {rows.Length} bytes", offset);
        }

        int rowStart = 0;
        foreach ((int first, int count) in subsections)
        {
            for (int i = 0; i < count; i++, rowStart += rowWidth)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ReadOnlySpan<byte> row = rows.AsSpan(rowStart, rowWidth);
                ulong type = w0 == 0 ? 1UL : ReadBigEndian(row[..w0]); // type defaults to 1 when its width is 0
                ulong field2 = ReadBigEndian(row.Slice(w0, w1));
                ulong field3 = ReadBigEndian(row.Slice(w0 + w1, w2));
                int objectNumber = first + i;

                // Unknown types must be treated as references to null; recording them as free (rather than skipping
                // them) keeps an older revision from filling the gap.
                PdfXrefEntry entry = type switch
                {
                    0 => PdfXrefEntry.Free(ToInt(field3, "generation", offset)),
                    1 => PdfXrefEntry.InUse(ToLong(field2, "offset", offset), ToInt(field3, "generation", offset)),
                    2 => PdfXrefEntry.Compressed(ToInt(field2, "object stream number", offset), ToInt(field3, "object stream index", offset)),
                    _ => PdfXrefEntry.Free(),
                };

                // In a hybrid file the table may list an object as free while the stream has the real entry.
                if (!revision.TryAdd(objectNumber, entry) && isSupplement
                    && revision[objectNumber].Type == PdfXrefEntryType.Free && entry.Type != PdfXrefEntryType.Free)
                {
                    revision[objectNumber] = entry;
                }
            }
        }

        // The xref stream dictionary doubles as the trailer; drop the keys that only describe the stream itself.
        return new PdfDictionary(dict.Where(kv => !XrefStreamOnlyKeys.Contains(kv.Key)));
    }

    /// <summary>Reads <c>/Index</c> (pairs of first object number and count), defaulting to <c>[0 /Size]</c>.</summary>
    private static List<(int First, int Count)> ReadSubsections(PdfDictionary dict, int offset)
    {
        if (!dict.TryGetLong("Size", out long size) || size < 0 || size > int.MaxValue)
        {
            throw new PdfParseException("Cross-reference stream has a missing or invalid /Size", offset);
        }

        List<(int First, int Count)> subsections = [];
        if (dict.ContainsKey("Index"))
        {
            if (!dict.TryGetArray("Index", out PdfArray index) || index.Count % 2 != 0)
            {
                throw new PdfParseException("Cross-reference stream /Index must be an array of number pairs", offset);
            }

            for (int i = 0; i < index.Count; i += 2)
            {
                if (!index.TryGetLong(i, out long first) || !index.TryGetLong(i + 1, out long count))
                {
                    throw new PdfParseException("Cross-reference stream /Index contains a non-integer", offset);
                }

                (int f, int c) = CheckSubsection(first, count, size, offset);
                subsections.Add((f, c));
            }

            // Ensure /Index subsections do not overlap.
            if (subsections.Count > 1)
            {
                List<(int First, int Count)> ordered = [.. subsections.Where(s => s.Count > 0)];
                ordered.Sort((a, b) => a.First.CompareTo(b.First));
                for (int i = 1; i < ordered.Count; i++)
                {
                    if ((long)ordered[i - 1].First + ordered[i - 1].Count > ordered[i].First)
                    {
                        throw new PdfParseException("Cross-reference stream /Index subsections overlap", offset);
                    }
                }
            }
        }
        else
        {
            subsections.Add(CheckSubsection(0, size, size, offset));
        }

        return subsections;
    }

    private static (int First, int Count) CheckSubsection(long first, long count, long size, int offset)
    {
        if (first < 0 || count < 0 || first > int.MaxValue || count > int.MaxValue - first || first + count > size)
        {
            throw new PdfParseException($"Cross-reference stream subsection [{first} {count}] is out of range for /Size {size}", offset);
        }

        return ((int)first, (int)count);
    }

    private static int ToInt(ulong value, string field, int offset) =>
        value <= int.MaxValue
            ? (int)value
            : throw new PdfParseException($"Cross-reference stream {field} {value} is out of range", offset);

    private static long ToLong(ulong value, string field, int offset) =>
        value <= long.MaxValue
            ? (long)value
            : throw new PdfParseException($"Cross-reference stream {field} {value} is out of range", offset);

    /// <summary>Reads an unsigned big-endian integer of up to 8 bytes (an empty field reads as 0).</summary>
    private static ulong ReadBigEndian(ReadOnlySpan<byte> bytes)
    {
        ulong value = 0;
        foreach (byte b in bytes)
        {
            value = (value << 8) | b;
        }

        return value;
    }

    /// <summary>Adds the keys of an older trailer that the newer trailers did not define.</summary>
    private static void MergeTrailer(Dictionary<string, PdfObject> merged, PdfDictionary sectionTrailer)
    {
        foreach ((string key, PdfObject value) in sectionTrailer)
        {
            merged.TryAdd(key, value);
        }
    }

    /// <summary>
    /// Reconstructs cross-reference data for a damaged file by scanning the bytes for <c>N G obj</c> headers
    /// and <c>trailer</c> dictionaries. Later definitions of the same object win, mirroring incremental updates.
    /// Objects inside object streams are indexed too, and a catalog is located if no trailer names one.
    /// </summary>
    /// <remarks>
    /// Every candidate header is verified by actually parsing the object there, and the scan then continues
    /// <em>after</em> that object. So the bytes <c>1 0 obj</c> occurring inside a stream's data, or a fragment that
    /// does not parse, cannot replace a real definition.
    /// </remarks>
    /// <exception cref="PdfParseException">No objects were found.</exception>
    public static PdfCrossReferenceTable Rebuild(ReadOnlyMemory<byte> data, PdfFilterPipeline? filters = null) =>
        Rebuild(PdfByteSource.FromMemory(data), filters);

    /// <summary>
    /// <see cref="Rebuild(ReadOnlyMemory{byte}, PdfFilterPipeline?)"/> for any source. The file is scanned in
    /// overlapping chunks and each candidate object is parsed through its own window, so a stream-backed file is never
    /// read into memory whole: only the chunk being scanned and the object being verified are held at a time (the
    /// result holds offsets and dictionaries, not stream data).
    /// </summary>
    /// <remarks>
    /// The total work is linear in the file size: candidates that do not parse (each of which may read to the end of
    /// the file, e.g. <c>1 0 obj(</c>) share a <see cref="PdfScanBudget"/>, and a file that exhausts it is rejected.
    /// </remarks>
    /// <exception cref="PdfParseException">No objects were found, or the file is too damaged to scan within the budget.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    internal static PdfCrossReferenceTable Rebuild(
        PdfByteSource data, PdfFilterPipeline? filters = null, PdfDecodeMeter? meter = null, CancellationToken cancellationToken = default)
    {
        filters ??= PdfFilterPipeline.Default;
        var budget = new PdfScanBudget(Math.Max(MinRebuildScanBytes, data.Length * RebuildScanBytesPerFileByte), cancellationToken);
        var entries = new Dictionary<int, PdfXrefEntry>();
        var dictionaries = new Dictionary<int, (PdfDictionary? Dictionary, bool IsStream)>();
        var objectRanges = new List<(long Start, long End)>();
        var trailer = new Dictionary<string, PdfObject>(StringComparer.Ordinal);

        // 1. Find and verify every "N G obj" header; a later definition replaces an earlier one.
        long pos = 0;
        long chunkStart = 0;
        ReadOnlyMemory<byte> chunk = ReadOnlyMemory<byte>.Empty;
        while (pos < data.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // The chunk being searched; a keyword cut by its end is found in the next one, which overlaps by two bytes.
            if (pos < chunkStart || pos >= chunkStart + chunk.Length)
            {
                chunkStart = pos;
                chunk = data.GetBytes(pos, PdfByteSource.EndStreamScanChunk);
            }

            int relative = chunk.Span[(int)(pos - chunkStart)..].IndexOf("obj"u8);
            if (relative < 0)
            {
                long chunkEnd = chunkStart + chunk.Length;
                if (chunkEnd >= data.Length)
                {
                    break;
                }

                pos = chunkEnd - 2;
                chunk = ReadOnlyMemory<byte>.Empty; // force a read at pos
                continue;
            }

            long objPos = pos + relative;
            pos = objPos + 3;
            if (!TryMatchObjectHeader(data, objPos, out long headerStart, out int number, out int generation))
            {
                continue;
            }

            try
            {
                (PdfIndirectObject parsed, long consumed) = data.Parse(headerStart, lexer =>
                {
                    int startPosition = lexer.Position;
                    PdfIndirectObject value = new PdfObjectParser(lexer).ParseIndirectObject();
                    return (value, (long)(lexer.Position - startPosition));
                },
                RebuildWindowSize,
                budget);

                if (parsed.Id != new PdfObjectId(number, generation))
                {
                    continue;
                }

                entries[number] = PdfXrefEntry.InUse(headerStart, generation);
                dictionaries[number] = parsed.Value switch
                {
                    PdfStream stream => (stream.Dictionary, true), // the data is read again if it is needed (object streams)
                    PdfDictionary dictionary => (dictionary, false),
                    _ => (null, false),
                };

                long bodyEnd = Math.Max(pos, headerStart + consumed);
                objectRanges.Add((headerStart, bodyEnd));
                pos = bodyEnd; // skip the object's body, including stream data
            }
            catch (PdfParseException) when (!budget.IsExhausted)
            {
                // Not a real object header (or a damaged object): keep scanning right after this 'obj'.
            }
        }

        if (entries.Count == 0)
        {
            throw new PdfParseException("No PDF objects found; the file is not a PDF or is severely damaged");
        }

        // 2. Classic trailers outside verified object bodies and comments, newest (last in the file) first.
        var comments = new CommentLineScanner(data);
        foreach (long t in FindTrailerKeywords(data))
        {
            cancellationToken.ThrowIfCancellationRequested();
            long afterTrailer = t + "trailer"u8.Length;
            if (IsInsideRange(objectRanges, t) || comments.IsInsideComment(t) || !MayStartDictionary(data, afterTrailer))
            {
                continue;
            }

            try
            {
                if (data.Parse(afterTrailer, lexer => new PdfObjectParser(lexer).ParseObject(), RebuildWindowSize, budget) is PdfDictionary dict)
                {
                    MergeTrailer(trailer, dict);
                }
            }
            catch (PdfParseException) when (!budget.IsExhausted)
            {
                // Ignore unreadable trailers.
            }
        }

        // 3. Inspect the objects themselves: xref streams act as trailers, object streams contain more objects,
        //    and the catalog is the fallback /Root.
        PdfIndirectReference? catalog = null;
        var compressed = new Dictionary<int, PdfXrefEntry>();
        foreach ((int number, PdfXrefEntry entry) in entries.OrderByDescending(e => e.Value.Offset))
        {
            cancellationToken.ThrowIfCancellationRequested();
            (PdfDictionary? dict, bool isStream) = dictionaries[number];
            if (dict is null)
            {
                continue;
            }

            if (dict.IsName("Type", "XRef"))
            {
                MergeTrailer(trailer, new PdfDictionary(dict.Where(kv => !XrefStreamOnlyKeys.Contains(kv.Key) && kv.Key != "Prev")));
            }
            else if (dict.IsName("Type", "Catalog"))
            {
                catalog ??= new PdfIndirectReference(number, entry.Generation);
            }
            else if (isStream && dict.IsName("Type", "ObjStm"))
            {
                try
                {
                    if (data.Parse(entry.Offset, lexer => new PdfObjectParser(lexer).ParseIndirectObject()).Value is not PdfStream objectStream)
                    {
                        continue;
                    }

                    var objStm = new PdfObjectStream(objectStream, filters, resolver: null, meter);
                    for (int i = 0; i < objStm.Count; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        compressed.TryAdd(objStm.GetObjectNumber(i), PdfXrefEntry.Compressed(number, i));
                        if (catalog is null && objStm.GetObject(i) is PdfDictionary inner && inner.IsName("Type", "Catalog"))
                        {
                            catalog = new PdfIndirectReference(objStm.GetObjectNumber(i), 0);
                        }
                    }
                }
                catch (Exception ex) when ((ex is PdfParseException or PdfFilterException) && !PdfFilterException.IsLimit(ex))
                {
                    // Skip unreadable object streams (or the unreadable rest of one).
                }
            }
        }

        // Directly stored objects take precedence over compressed copies.
        foreach ((int number, PdfXrefEntry entry) in compressed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            entries.TryAdd(number, entry);
        }

        trailer.Remove("Prev");
        trailer.Remove("XRefStm");
        if (catalog is not null && !trailer.ContainsKey("Root"))
        {
            trailer["Root"] = catalog;
        }

        return new PdfCrossReferenceTable(entries, new PdfDictionary(trailer), wasRebuilt: true);
    }

    /// <summary>
    /// The positions of every <c>trailer</c> keyword that stands as a token on its own, last in the file first,
    /// scanning backwards in overlapping chunks.
    /// </summary>
    private static IEnumerable<long> FindTrailerKeywords(PdfByteSource data)
    {
        const int KeywordLength = 7; // "trailer"
        long end = data.Length; // keywords starting at or after 'end' were reported already
        while (end > 0)
        {
            long regionStart = Math.Max(0, end - PdfByteSource.EndStreamScanChunk);

            // One byte before the region and the keyword plus one byte after it, for the token boundary checks.
            long bufferStart = Math.Max(0, regionStart - 1);
            long bufferEnd = Math.Min(data.Length, end + KeywordLength);
            ReadOnlyMemory<byte> buffer = data.GetBytes(bufferStart, (int)(bufferEnd - bufferStart));
            int searchEnd = (int)Math.Min(buffer.Length, end - bufferStart + KeywordLength - 1);
            for (int t = buffer.Span[..searchEnd].LastIndexOf("trailer"u8); t >= 0; t = buffer.Span[..t].LastIndexOf("trailer"u8))
            {
                long position = bufferStart + t;
                if (position < regionStart)
                {
                    break;
                }

                ReadOnlySpan<byte> span = buffer.Span;
                int after = t + KeywordLength;
                if ((position > 0 && PdfLexer.IsRegular(span[t - 1]))
                    || (bufferStart + after < data.Length && PdfLexer.IsRegular(span[after])))
                {
                    continue;
                }

                yield return position;
            }

            end = regionStart;
        }
    }

    /// <summary>
    /// <see cref="TryMatchObjectHeader(ReadOnlySpan{byte}, int, bool, out int, out int, out int, out bool)"/> on a
    /// source: reads a little before <paramref name="objPos"/>, and more when the header could reach further back.
    /// </summary>
    private static bool TryMatchObjectHeader(PdfByteSource data, long objPos, out long headerStart, out int number, out int generation)
    {
        int lookBack = 64;
        while (true)
        {
            long bufferStart = Math.Max(0, objPos - lookBack);
            ReadOnlySpan<byte> buffer = data.GetBytes(bufferStart, (int)(objPos - bufferStart) + 4).Span;
            if (TryMatchObjectHeader(buffer, (int)(objPos - bufferStart), bufferStart == 0, out int start, out number, out generation, out bool needMore))
            {
                headerStart = bufferStart + start;
                return true;
            }

            headerStart = 0;
            if (!needMore)
            {
                return false;
            }

            lookBack = (int)Math.Min((long)lookBack * 4, Array.MaxLength);
        }
    }

    /// <summary>
    /// Checks whether the <c>obj</c> at <paramref name="objPos"/> is preceded by "<c>number whitespace generation
    /// whitespace</c>" and followed by a non-regular byte (so <c>endobj</c> and <c>objects</c> do not match).
    /// </summary>
    /// <param name="span">Bytes around the keyword, including the byte after it when the file has one.</param>
    /// <param name="objPos">The keyword's index in <paramref name="span"/>.</param>
    /// <param name="startsFile">True when <paramref name="span"/> starts at the beginning of the file.</param>
    /// <param name="headerStart">The index of the object number.</param>
    /// <param name="number">The object number.</param>
    /// <param name="generation">The generation.</param>
    /// <param name="needMore">True when the answer depends on bytes before <paramref name="span"/>.</param>
    private static bool TryMatchObjectHeader(
        ReadOnlySpan<byte> span, int objPos, bool startsFile, out int headerStart, out int number, out int generation, out bool needMore)
    {
        headerStart = number = generation = 0;
        needMore = false;
        int after = objPos + 3;
        if (after < span.Length && PdfLexer.IsRegular(span[after]))
        {
            return false;
        }

        int pos = objPos - 1;
        bool matched = SkipWhitespaceBackwards(span, ref pos) && ReadDigitsBackwards(span, ref pos, out generation)
            && SkipWhitespaceBackwards(span, ref pos) && ReadDigitsBackwards(span, ref pos, out number);

        // The scan reached the start of the bytes given: earlier bytes of the file could change the answer.
        if (pos < 0 && !startsFile)
        {
            needMore = true;
            return false;
        }

        // The object number must start a token.
        if (!matched || (pos >= 0 && PdfLexer.IsRegular(span[pos])))
        {
            return false;
        }

        headerStart = pos + 1;
        return number > 0;
    }

    private static bool SkipWhitespaceBackwards(ReadOnlySpan<byte> span, ref int pos)
    {
        int start = pos;
        while (pos >= 0 && PdfLexer.IsWhitespace(span[pos]))
        {
            pos--;
        }

        return pos < start && pos >= 0;
    }

    private static bool ReadDigitsBackwards(ReadOnlySpan<byte> span, ref int pos, out int value)
    {
        int end = pos;
        while (pos >= 0 && char.IsAsciiDigit((char)span[pos]) && end - pos < 10)
        {
            pos--;
        }

        value = 0;
        return pos < end && int.TryParse(span[(pos + 1)..(end + 1)], NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static bool IsInsideRange(List<(long Start, long End)> ranges, long offset)
    {
        int lo = 0;
        int hi = ranges.Count - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) / 2);
            (long start, long end) = ranges[mid];
            if (offset < start)
            {
                hi = mid - 1;
            }
            else if (offset >= end)
            {
                lo = mid + 1;
            }
            else
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// False when the next token at <paramref name="offset"/> is clearly no dictionary: a cheap check that avoids a failed
    /// parse (and its exception) for each of many stray <c>trailer</c> keywords.
    /// </summary>
    private static bool MayStartDictionary(PdfByteSource data, long offset)
    {
        const int Peek = 32;
        ReadOnlySpan<byte> bytes = data.GetBytes(offset, (int)Math.Min(Peek, data.Length - offset)).Span;
        int first = bytes.IndexOfAnyExcept("\0\t\n\f\r "u8);
        return first < 0 || bytes[first] is (byte)'<' or (byte)'%';
    }

    /// <summary>
    /// Tells whether a <c>%</c> precedes an offset on its line, for offsets asked for in descending order. The file is
    /// read backwards in small chunks; what was found for one offset (a line end, a <c>%</c> or the start of the file)
    /// also answers every offset after that position, so all queries together read each byte at most once.
    /// </summary>
    private sealed class CommentLineScanner(PdfByteSource data)
    {
        private const int Chunk = 256;

        private long _foundAt = long.MaxValue; // the nearest line end or '%' before the last offset asked for
        private bool _isComment;

        public bool IsInsideComment(long offset)
        {
            if (_foundAt >= offset)
            {
                Scan(offset);
            }

            return _isComment;
        }

        private void Scan(long end)
        {
            while (end > 0)
            {
                long start = Math.Max(0, end - Chunk);
                ReadOnlySpan<byte> bytes = data.GetBytes(start, (int)(end - start)).Span;
                int index = bytes.LastIndexOfAny((byte)'\r', (byte)'\n', (byte)'%');
                if (index >= 0)
                {
                    _foundAt = start + index;
                    _isComment = bytes[index] == (byte)'%';
                    return;
                }

                end = start;
            }

            _foundAt = -1;
            _isComment = false;
        }
    }
}
