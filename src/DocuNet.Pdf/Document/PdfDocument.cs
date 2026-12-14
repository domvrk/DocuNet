using System.Globalization;
using DocuNet.Pdf.Filters;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;

namespace DocuNet.Pdf;

/// <summary>
/// A parsed PDF file: the entry point for reading objects, streams and pages.
/// </summary>
/// <remarks>
/// <para>How a PDF file is organised (ISO 32000-1, §7.5):</para>
/// <code>
/// %PDF-1.4                      &lt;- header: version
/// 1 0 obj ... endobj            &lt;- body: numbered "indirect objects"
/// 2 0 obj ... endobj
/// xref ...                      &lt;- cross-reference table: object number -> byte offset
/// trailer &lt;&lt; /Root 4 0 R &gt;&gt;   &lt;- trailer: points to the document catalog
/// startxref 459                 &lt;- byte offset of the xref table
/// %%EOF
/// </code>
/// <para>
/// Opening a document reads only the header and cross-reference data. Objects are parsed on demand when first
/// resolved and then cached, so opening even a large file is cheap. Objects form a graph through indirect
/// references (<c>3 0 R</c>); <see cref="Resolve"/> follows them.
/// </para>
/// <para>Instances are safe to use from multiple threads; object loading is serialised internally.</para>
/// </remarks>
public sealed class PdfDocument : IPdfObjectResolver
{
    /// <summary>Maximum hops when following a chain of references to references.</summary>
    private const int MaxReferenceChain = 32;

    /// <summary>
    /// Maximum nesting of object loads. Loading a stream may load its indirect <c>/Length</c>, which may itself be a
    /// stream with an indirect <c>/Length</c>, and so on; this bounds such acyclic chains so they cannot overflow the
    /// stack (cycles are caught separately).
    /// </summary>
    private const int MaxLoadDepth = 64;

    private readonly ReadOnlyMemory<byte> _data;
    private readonly PdfFilterPipeline _filters;
    private readonly PdfObjectParser _parser;
    private readonly Dictionary<int, PdfObject> _objectCache = [];
    private readonly Dictionary<int, PdfObjectStream> _objectStreamCache = [];
    private readonly HashSet<int> _loading = []; // objects currently being parsed: guards against reference cycles
    private readonly Lock _sync = new();
    private readonly PdfCrossReferenceTable _xref;
    private PdfCrossReferenceTable? _repairXref; // built by scanning the file, the first time an xref offset is wrong
    private bool _repairAttempted;
    private int _loadDepth;
    private IReadOnlyList<PdfPage>? _pages;

    private PdfDocument(ReadOnlyMemory<byte> data, PdfFilterPipeline filters)
    {
        // Some files have junk before "%PDF-"; their offsets are then relative to the header, so start there.
        int headerOffset = FindHeader(data.Span, out string headerVersion);
        _data = data[headerOffset..];
        _filters = filters;
        HeaderVersion = headerVersion;

        // /Length values may be indirect references; let the parser resolve them through this document.
        _parser = new PdfObjectParser(_data, reference => GetObject(reference.Id));
        _xref = PdfXrefReader.Read(_data, filters);
        Trailer = _xref.Trailer;

        Catalog = Resolve(Trailer.Get("Root")) as PdfDictionary
            ?? throw new PdfParseException("The trailer has no valid /Root (document catalog)");

        // Since PDF 1.4 the catalog may raise the version declared in the header.
        Version = Catalog.TryGetName("Version", out PdfName catalogVersion, this) && IsNewerVersion(catalogVersion.Value, headerVersion)
            ? catalogVersion.Value
            : headerVersion;
    }

    /// <summary>The effective PDF version, e.g. <c>"1.4"</c> (the header version, or a newer catalog <c>/Version</c>).</summary>
    public string Version { get; }

    /// <summary>The version declared in the <c>%PDF-x.y</c> header.</summary>
    public string HeaderVersion { get; }

    /// <summary>The trailer dictionary (merged across incremental updates).</summary>
    public PdfDictionary Trailer { get; }

    /// <summary>The document catalog (<c>/Type /Catalog</c>), the root of the object graph.</summary>
    public PdfDictionary Catalog { get; }

    /// <summary>The merged cross-reference data.</summary>
    public PdfCrossReferenceTable CrossReferenceTable => _xref;

    /// <summary>The pages in reading order (loaded on first access).</summary>
    public IReadOnlyList<PdfPage> Pages
    {
        get
        {
            lock (_sync)
            {
                return _pages ??= LoadPages(int.MaxValue)!.AsReadOnly();
            }
        }
    }

    /// <summary>The number of pages.</summary>
    public int PageCount => Pages.Count;

    /// <summary>Opens a document from bytes already in memory (the memory is used directly, not copied).</summary>
    /// <exception cref="PdfParseException">The data is not a readable PDF.</exception>
    public static PdfDocument Open(ReadOnlyMemory<byte> data, PdfFilterPipeline? filters = null) =>
        new(data, filters ?? PdfFilterPipeline.Default);

    /// <summary>Opens a document by reading <paramref name="stream"/> to its end.</summary>
    /// <exception cref="PdfParseException">The data is not a readable PDF.</exception>
    public static PdfDocument Open(Stream stream, PdfFilterPipeline? filters = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return Open(buffer.GetBuffer().AsMemory(0, (int)buffer.Length), filters);
    }

    /// <summary>Opens a document from a file.</summary>
    /// <exception cref="PdfParseException">The file is not a readable PDF.</exception>
    public static PdfDocument OpenFile(string path, PdfFilterPipeline? filters = null) =>
        Open(File.ReadAllBytes(path), filters);

    /// <summary>Returns indirect object <paramref name="objectNumber"/> with generation 0 (see <see cref="GetObject(PdfObjectId)"/>).</summary>
    public PdfObject GetObject(int objectNumber) => GetObject(new PdfObjectId(objectNumber, 0));

    /// <summary>
    /// Returns indirect object <paramref name="id"/>, parsing and caching it on first use. Missing or free objects,
    /// objects whose current generation differs from <paramref name="id"/>'s, and objects that cannot be parsed are
    /// returned as <see cref="PdfNull"/>.
    /// </summary>
    /// <remarks>
    /// The generation must match because object numbers are reused: after object 5 generation 0 is deleted, a new
    /// <c>5 1 obj</c> may take its number, and a stale <c>5 0 R</c> must then resolve to null (§7.3.10). Objects in
    /// object streams always have generation 0 (§7.5.7).
    /// </remarks>
    public PdfObject GetObject(PdfObjectId id)
    {
        lock (_sync)
        {
            if (!_xref.TryGetEntry(id.Number, out PdfXrefEntry entry) || !IsCurrentGeneration(entry, id.Generation))
            {
                return PdfNull.Instance;
            }

            // Only the current generation of each number is ever cached, so the number alone is the key.
            if (_objectCache.TryGetValue(id.Number, out PdfObject? cached))
            {
                return cached;
            }

            // Re-entering an object that is still being parsed means a reference cycle (e.g. a stream whose
            // /Length points to itself); a very deep acyclic chain is cut off as well. Both answer null.
            if (_loadDepth >= MaxLoadDepth || !_loading.Add(id.Number))
            {
                return PdfNull.Instance;
            }

            _loadDepth++;
            try
            {
                PdfObject value = entry.Type switch
                {
                    PdfXrefEntryType.InUse => LoadDirectObject(id.Number, entry),
                    PdfXrefEntryType.Compressed => LoadCompressedObject(id.Number, entry),
                    _ => PdfNull.Instance,
                };

                _objectCache[id.Number] = value;
                return value;
            }
            finally
            {
                _loadDepth--;
                _loading.Remove(id.Number);
            }
        }
    }

    /// <summary>
    /// Follows <paramref name="obj"/> while it is an indirect reference and returns the direct object it points to.
    /// Direct objects are returned unchanged; <c>null</c>, dangling references and references whose generation does
    /// not match the object's current generation give <see cref="PdfNull"/>.
    /// </summary>
    /// <remarks>
    /// Only the outermost reference is followed; references nested inside the returned array or dictionary stay
    /// as they are (use the resolver-aware <c>TryGetXxx</c> helpers to follow those).
    /// </remarks>
    public PdfObject Resolve(PdfObject? obj)
    {
        int hops = 0;
        while (obj is PdfIndirectReference reference)
        {
            if (hops >= MaxReferenceChain)
            {
                return PdfNull.Instance;
            }

            obj = GetObject(reference.Id);
            hops++;
        }

        return obj ?? PdfNull.Instance;
    }

    /// <summary>Resolves <paramref name="obj"/> and returns it as <typeparamref name="T"/>, or null if it is another type.</summary>
    public T? Resolve<T>(PdfObject? obj)
        where T : PdfObject => Resolve(obj) as T;

    /// <summary>
    /// Decodes a stream by applying its <c>/Filter</c> chain. Image codecs such as <c>/DCTDecode</c> are passed
    /// through: for a JPEG image the result is the raw JPEG file.
    /// </summary>
    /// <exception cref="PdfFilterException">A filter is unsupported or the data is corrupt.</exception>
    public byte[] DecodeStream(PdfStream stream) => DecodeStreamDetailed(stream).Data;

    /// <summary>Like <see cref="DecodeStream"/>, but also reports which image codec filters were left unapplied.</summary>
    public PdfDecodedStream DecodeStreamDetailed(PdfStream stream) => _filters.Decode(stream, this);

    /// <summary>Like <see cref="DecodeStreamDetailed(PdfStream)"/>, with an explicit per-step output budget.</summary>
    internal PdfDecodedStream DecodeStreamDetailed(PdfStream stream, int maxDecodedBytes) => _filters.Decode(stream, this, maxDecodedBytes);

    /// <summary>The per-stream output budget of this document's filter pipeline.</summary>
    internal int MaxDecodedStreamBytes => _filters.MaxDecodedStreamBytes;

    /// <summary>
    /// Returns the pages, walking the page tree only until more than <paramref name="maxPages"/> pages are found, so
    /// a huge (or hostile) page tree is rejected without being loaded completely.
    /// </summary>
    /// <returns>False when the document has more than <paramref name="maxPages"/> pages.</returns>
    internal bool TryGetPages(int maxPages, out IReadOnlyList<PdfPage> pages)
    {
        lock (_sync)
        {
            if (_pages is null)
            {
                List<PdfPage>? loaded = LoadPages(maxPages);
                if (loaded is null)
                {
                    pages = [];
                    return false;
                }

                _pages = loaded.AsReadOnly();
            }

            pages = _pages;
            return _pages.Count <= maxPages;
        }
    }

    private static bool IsCurrentGeneration(PdfXrefEntry entry, int generation) => entry.Type switch
    {
        PdfXrefEntryType.InUse => entry.Generation == generation,
        PdfXrefEntryType.Compressed => generation == 0,
        _ => true, // free: resolves to null whatever the generation
    };

    private PdfObject LoadDirectObject(int objectNumber, PdfXrefEntry entry)
    {
        if (TryParseObjectAt(new PdfObjectId(objectNumber, entry.Generation), entry.Offset, out PdfObject value))
        {
            return value;
        }

        // The offset is wrong. Look the object up in a table rebuilt by scanning the file (built once, on first
        // need). Only this object is repaired: the original table, with its verified entries and its deletions,
        // stays authoritative for every other object.
        if (GetRepairTable() is { } repair && repair.TryGetEntry(objectNumber, out PdfXrefEntry rebuilt))
        {
            return rebuilt.Type switch
            {
                PdfXrefEntryType.InUse when TryParseObjectAt(new PdfObjectId(objectNumber, entry.Generation), rebuilt.Offset, out value) => value,
                PdfXrefEntryType.Compressed when entry.Generation == 0 => LoadCompressedObject(objectNumber, rebuilt),
                _ => PdfNull.Instance,
            };
        }

        return PdfNull.Instance;
    }

    private PdfCrossReferenceTable? GetRepairTable()
    {
        if (!_repairAttempted && !_xref.WasRebuilt)
        {
            _repairAttempted = true;
            try
            {
                _repairXref = PdfXrefReader.Rebuild(_data, _filters);
            }
            catch (PdfParseException)
            {
                // Nothing to repair from.
            }
        }

        return _repairXref;
    }

    private bool TryParseObjectAt(PdfObjectId expected, long offset, out PdfObject value)
    {
        value = PdfNull.Instance;
        if (offset < 0 || offset >= _data.Length)
        {
            return false;
        }

        // Reject offsets pointing into the middle of another token (e.g. the trailing digits of a larger object number).
        if (offset > 0 && !PdfLexer.IsWhitespace(_data.Span[(int)offset - 1]) && !PdfLexer.IsDelimiter(_data.Span[(int)offset - 1]))
        {
            return false;
        }

        try
        {
            PdfIndirectObject parsed = _parser.ParseIndirectObjectAt((int)offset);
            if (parsed.Id != expected)
            {
                return false;
            }

            value = parsed.Value;
            return true;
        }
        catch (PdfParseException)
        {
            return false;
        }
    }

    private PdfObject LoadCompressedObject(int objectNumber, PdfXrefEntry entry)
    {
        try
        {
            PdfObjectStream? objectStream = GetObjectStream(entry.ObjectStreamNumber);
            return objectStream is not null && objectStream.TryGetObject(objectNumber, entry.IndexInObjectStream, out PdfObject value)
                ? value
                : PdfNull.Instance;
        }
        catch (Exception ex) when (ex is PdfParseException or PdfFilterException)
        {
            return PdfNull.Instance;
        }
    }

    private PdfObjectStream? GetObjectStream(int number)
    {
        if (_objectStreamCache.TryGetValue(number, out PdfObjectStream? cached))
        {
            return cached;
        }

        // The containing object stream is an ordinary object; use whatever generation the table lists for it.
        int generation = _xref.TryGetEntry(number, out PdfXrefEntry entry) && entry.Type == PdfXrefEntryType.InUse ? entry.Generation : 0;
        if (GetObject(new PdfObjectId(number, generation)) is not PdfStream stream)
        {
            return null;
        }

        var objectStream = new PdfObjectStream(stream, _filters, this);
        _objectStreamCache[number] = objectStream;
        return objectStream;
    }

    /// <summary>
    /// Walks the page tree depth-first (iteratively, so deep trees cannot overflow the stack), passing inheritable
    /// attributes down from <c>/Pages</c> nodes to their <c>/Page</c> leaves.
    /// </summary>
    /// <returns>The pages, or null as soon as more than <paramref name="maxPages"/> pages are found.</returns>
    private List<PdfPage>? LoadPages(int maxPages)
    {
        var pages = new List<PdfPage>();
        if (!Catalog.TryGetDictionary("Pages", out PdfDictionary root, this))
        {
            return pages;
        }

        var visited = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance); // guards against cyclic /Kids
        var stack = new Stack<(PdfDictionary Node, PdfPageInheritance Inherited)>();
        stack.Push((root, default));

        while (stack.Count > 0)
        {
            (PdfDictionary node, PdfPageInheritance inherited) = stack.Pop();
            if (!visited.Add(node))
            {
                continue;
            }

            PdfPageInheritance attributes = inherited.Apply(node, this);
            bool hasKids = node.TryGetArray("Kids", out PdfArray kids, this);

            if (node.IsName("Type", "Page", this) || (!hasKids && !node.IsName("Type", "Pages", this)))
            {
                if (pages.Count >= maxPages)
                {
                    return null;
                }

                pages.Add(new PdfPage(this, pages.Count, node, attributes));
                continue;
            }

            if (!hasKids)
            {
                continue; // a /Pages node with a missing or malformed /Kids array contributes no pages
            }

            // Push children in reverse so they are popped (and numbered) in document order.
            for (int i = kids.Count - 1; i >= 0; i--)
            {
                if (kids.TryGetDictionary(i, out PdfDictionary kid, this))
                {
                    stack.Push((kid, attributes));
                }
            }
        }

        return pages;
    }

    /// <summary>Finds <c>%PDF-x.y</c> within the first kilobyte and returns its offset.</summary>
    private static int FindHeader(ReadOnlySpan<byte> data, out string version)
    {
        ReadOnlySpan<byte> window = data[..Math.Min(data.Length, 1024)];
        int index = window.IndexOf("%PDF-"u8);
        if (index < 0)
        {
            throw new PdfParseException("Missing '%PDF-' header: this is not a PDF file");
        }

        int start = index + 5;
        int end = start;
        while (end < window.Length && (char.IsAsciiDigit((char)window[end]) || window[end] == (byte)'.'))
        {
            end++;
        }

        version = end > start ? System.Text.Encoding.ASCII.GetString(window[start..end]) : "1.0";
        return index;
    }

    private static bool IsNewerVersion(string candidate, string current) =>
        double.TryParse(candidate, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double a)
        && double.TryParse(current, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double b)
        && a > b;
}
