using System.Globalization;
using DocuNet.Core.Documents;
using DocuNet.Imaging;
using DocuNet.Imaging.Internal;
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
/// <para>
/// Instances are safe to use from multiple threads, also to render several pages at once: loading objects (parsing them
/// and decoding object streams) is serialised under one internal lock, while content is decoded and drawn outside it. A document opened with
/// <see cref="OpenStreaming"/> over a caller's seekable stream moves that stream's <see cref="Stream.Position"/> whenever
/// it loads objects; the caller must not read or seek the stream concurrently, nor rely on its position, until the
/// document is disposed.
/// </para>
/// <para>
/// Encrypted documents (a trailer <c>/Encrypt</c> entry) are not supported: opening one throws
/// <see cref="NotSupportedException"/>, in strict and lenient mode alike.
/// </para>
/// <para>
/// A document opened from memory (<see cref="Open(ReadOnlyMemory{byte}, PdfOpenOptions)"/>, <see cref="OpenFile(string, PdfOpenOptions, long?)"/>,
/// or the <see cref="Stream"/> overloads, which copy the stream, up to a size limit) holds no resources: disposing it does nothing. A
/// document opened with <see cref="OpenStreaming"/> reads its input on demand and must be disposed; afterwards (or
/// once the caller closes a seekable input) loading objects throws <see cref="ObjectDisposedException"/>. Such a
/// document caches parsed objects except large streams (over <see cref="MaxCachedStreamBytes"/> of raw data, such
/// as page images), which are read again when needed, and bounds the total of the streams it keeps
/// (<see cref="MaxCachedStreamTotalBytes"/>, oldest evicted first), so its memory use does not grow with the number of
/// pages read. A stream that is not cached keeps its
/// identity while anything references it: looking the same object up again returns the same instance.
/// </para>
/// <para>
/// Every document bounds the decoded object streams it keeps (<see cref="MaxCachedObjectStreamTotalBytes"/>) and the
/// bytes it decodes from cross-reference and object streams in total (<see cref="MinStructuralDecodeBytes"/>, more for
/// large files). A crafted file that exceeds that total fails with a <see cref="PdfFilterException"/> whose
/// <see cref="PdfFilterException.IsLimitExceeded"/> is true.
/// </para>
/// </remarks>
public sealed class PdfDocument : IPdfObjectResolver, IConcurrentPageSource, IDisposable
{
    /// <summary>
    /// Streams with more raw (encoded) bytes than this are not kept in the object cache of a stream-backed document,
    /// so rendering many image pages does not accumulate every page's compressed image.
    /// </summary>
    internal const int MaxCachedStreamBytes = 64 * 1024;

    /// <summary>
    /// The most raw stream bytes a stream-backed document keeps in its object cache in total (8 MiB); beyond it the
    /// oldest cached streams are evicted.
    /// </summary>
    internal const long MaxCachedStreamTotalBytes = 8 * 1024 * 1024;

    /// <summary>
    /// The most decoded object stream (<c>/ObjStm</c>) bytes a document keeps in total (8 MiB), whether it was opened
    /// from memory or from a stream; beyond it the least recently used decoded object streams are evicted.
    /// </summary>
    internal const long MaxCachedObjectStreamTotalBytes = 8 * 1024 * 1024;

    /// <summary>
    /// The total budget of decoded cross-reference and object stream bytes, repeated decodes included, over the life of
    /// a document: this much, four times the per-stream budget, or <see cref="StructuralDecodeBytesPerFileByte"/> times
    /// the file size, whichever is largest. Exceeding it is a limit violation.
    /// </summary>
    internal const long MinStructuralDecodeBytes = 256L * 1024 * 1024;

    /// <summary>See <see cref="MinStructuralDecodeBytes"/>; intact files rarely expand more than tenfold.</summary>
    private const long StructuralDecodeBytesPerFileByte = 64;

    /// <summary>The source bytes of object stream members parsed ahead of need (see <c>CacheMembers</c>), at least.</summary>
    private const long MinAheadParsedBytes = 16 * 1024 * 1024;
    private const long AheadParsedBytesPerFileByte = 4;

    /// <summary>Maximum hops when following a chain of references to references.</summary>
    private const int MaxReferenceChain = 32;

    /// <summary>
    /// Maximum nesting of object loads. Loading a stream may load its indirect <c>/Length</c>, which may itself be a
    /// stream with an indirect <c>/Length</c>, and so on; this bounds such acyclic chains so they cannot overflow the
    /// stack (cycles are caught separately).
    /// </summary>
    private const int MaxLoadDepth = 64;

    /// <summary>How far into the file the <c>%PDF-</c> header is looked for (strict and lenient).</summary>
    private const int StrictHeaderWindow = 1024;
    private const int LenientHeaderWindow = 8 * 1024;

    /// <summary>The version assumed by lenient mode when a file has no readable header.</summary>
    private const string FallbackVersion = "1.4";

    /// <summary>Most <c>/Parent</c> links followed to collect inherited attributes of an orphan page.</summary>
    private const int MaxOrphanParentDepth = 32;

    /// <summary>The token of the operation (a page render) running on this thread, see <see cref="ObserveCancellation"/>.</summary>
    [ThreadStatic]
    private static CancellationToken t_cancellationToken;

    private readonly PdfFilterPipeline _filters;
    private readonly PdfStreamBackend? _backend; // the stream behind a stream-backed document, released by Dispose
    private PdfByteSource _source; // the file, from the offset basis chosen by ReadCrossReference
    private bool _disposed;
    private readonly Dictionary<int, PdfObject> _objectCache = [];

    // The decoded object streams, least recently used first; the numbers of those evicted, and of those that cannot be
    // read (with the message of a limit violation, or null for corrupt data).
    private readonly Dictionary<int, LinkedListNode<(int Number, PdfObjectStream Stream)>> _objectStreamCache = [];
    private readonly LinkedList<(int Number, PdfObjectStream Stream)> _objectStreamOrder = new();
    private readonly HashSet<int> _evictedObjectStreams = [];
    private readonly Dictionary<int, string?> _failedObjectStreams = [];
    private readonly PdfDecodeMeter _structuralMeter;
    private long _aheadParsedBytes;
    private long _cutOffLoads; // loads answered null by the cycle or depth guard

    // Stream-backed documents only: the cached streams in insertion order (for eviction) and their total size, plus a
    // weak map that keeps the identity of streams that are not (or no longer) cached.
    private readonly Queue<int> _cachedStreamOrder = new();
    private readonly Dictionary<int, WeakReference<PdfStream>> _liveStreams = [];
    private long _cachedStreamBytes;
    private long _cachedObjectStreamBytes;
    private int _liveStreamsPruneAt = 256;
    private long _objectParseCount;
    private long _indirectLengthLookupCount;
    private long _pageTreeKidsRead;
    private readonly HashSet<int> _loading = []; // objects currently being parsed: guards against reference cycles
    private readonly Lock _sync = new();
    private readonly PdfCrossReferenceTable _xref;
    private PdfCrossReferenceTable? _repairXref; // built by scanning the file, the first time an xref offset is wrong
    private bool _repairAttempted;
    private int _loadDepth;
    private IReadOnlyList<PdfPage>? _pages;
    private PageTreeWalk? _interruptedWalk; // see ContinueOn

    // For IConcurrentPageSource.OrderMattered: the deepest load so far within the current one, and how many loads objects
    // (where more than one) and object streams take on top of each other.
    private int _deepestLoad;
    private readonly Dictionary<int, int> _loadHeights = [];
    private readonly Dictionary<int, int> _objectStreamHeights = [];
    private bool _loadTooDeep;
    private bool _orderMatteredBefore; // it did when the state was restored
    private PageRun? _run; // the only one that may load objects now, if any

    private PdfDocument(PdfByteSource data, PdfStreamBackend? backend, PdfFilterPipeline filters, bool lenient, CancellationToken cancellationToken = default,
        PdfDecodeMemo? memo = null)
    {
        IsLenient = lenient;
        _backend = backend;
        int headerOffset = FindHeader(data.GetBytes(0, lenient ? LenientHeaderWindow : StrictHeaderWindow).Span, lenient, out string headerVersion);
        _filters = filters;
        HeaderVersion = headerVersion;
        long structuralLimit = Math.Max(MinStructuralDecodeBytes, 4L * filters.MaxDecodedStreamBytes);
        _structuralMeter = new PdfDecodeMeter(Math.Max(structuralLimit, data.Length * StructuralDecodeBytesPerFileByte), cancellationToken)
        {
            TolerateObjectStreamChecksums = lenient,
            Memo = memo,
        };
        (_source, _xref) = ReadCrossReference(data, headerOffset, filters, _structuralMeter, cancellationToken);
        Trailer = _xref.Trailer;

        // Strings and streams of an encrypted file cannot be read without decrypting them, which is not supported. Any
        // declared /Encrypt counts, even one that does not resolve; leniency does not relax this.
        if (Trailer.Get("Encrypt") is { } encrypt && encrypt is not PdfNull)
        {
            throw new NotSupportedException("Encrypted PDFs are not supported.");
        }

        // Lenient: a file whose catalog is lost can still show its pages (found by scanning, see LoadPages).
        Catalog = Resolve(Trailer.Get("Root")) as PdfDictionary
            ?? (lenient ? PdfDictionary.Empty : throw new PdfParseException("The trailer has no valid /Root (document catalog)"));

        // Since PDF 1.4 the catalog may raise the version declared in the header.
        Version = Catalog.TryGetName("Version", out PdfName catalogVersion, this) && IsNewerVersion(catalogVersion.Value, headerVersion)
            ? catalogVersion.Value
            : headerVersion;

        // The token only cancels opening, not the objects loaded later; those are never decoded twice for a second opening.
        _structuralMeter.Memo = null;
        _structuralMeter.CancellationToken = CancellationToken.None;
    }

    /// <summary>The effective PDF version, e.g. <c>"1.4"</c> (the header version, or a newer catalog <c>/Version</c>).</summary>
    public string Version { get; }

    /// <summary>The version declared in the <c>%PDF-x.y</c> header.</summary>
    public string HeaderVersion { get; }

    /// <summary>The trailer dictionary (merged across incremental updates).</summary>
    public PdfDictionary Trailer { get; }

    /// <summary>The document catalog (<c>/Type /Catalog</c>), the root of the object graph.</summary>
    public PdfDictionary Catalog { get; }

    /// <summary>True when the document was opened in lenient (error-recovering) mode, see <see cref="PdfOpenOptions.Lenient"/>.</summary>
    public bool IsLenient { get; }

    /// <summary>
    /// True when lenient mode has accepted an object stream whose data is complete but whose Adler-32 checksum is wrong or
    /// missing. Page renders report it as a warning.
    /// </summary>
    internal bool HasObjectStreamChecksumMismatch => _structuralMeter.ChecksumMismatchFound;

    /// <summary>The merged cross-reference data.</summary>
    internal PdfCrossReferenceTable CrossReferenceTable => _xref;

    /// <summary>The pages in reading order (loaded on first access).</summary>
    public IReadOnlyList<PdfPage> Pages
    {
        get
        {
            if (Volatile.Read(ref _pages) is { } loaded)
            {
                return loaded;
            }

            using (EnterLoads())
            {
                return _pages ??= LoadPages(int.MaxValue)!.AsReadOnly();
            }
        }
    }

    /// <summary>The number of pages.</summary>
    public int PageCount => Pages.Count;

    /// <summary>Opens a document from bytes already in memory (the memory is used directly, not copied).</summary>
    /// <param name="data">The PDF.</param>
    /// <param name="options">
    /// How the file is read: strict or lenient, and the stream filters and decode budget (default strict with
    /// <see cref="PdfFilterPipeline.Default"/>).
    /// </param>
    /// <exception cref="PdfParseException">The data is not a readable PDF (even in lenient mode, when nothing can be recovered).</exception>
    /// <exception cref="NotSupportedException">The document is encrypted.</exception>
    public static PdfDocument Open(ReadOnlyMemory<byte> data, PdfOpenOptions options = default) =>
        new(PdfByteSource.FromMemory(data), backend: null, options.Filters ?? PdfFilterPipeline.Default, options.Lenient);

    /// <summary>Opens a document by reading <paramref name="stream"/> (from its current position) to its end into memory.</summary>
    /// <param name="stream">The PDF. A seekable stream's remaining length is checked against the limit before anything is read.</param>
    /// <param name="options">
    /// How the file is read: strict or lenient, and the stream filters and decode budget (default strict with
    /// <see cref="PdfFilterPipeline.Default"/>).
    /// </param>
    /// <param name="maxInputBytes">
    /// The largest input accepted (default <see cref="ImageDecodeLimits.MaxInputBytes"/> of <see cref="ImageDecodeLimits.Default"/>,
    /// 256 MiB); inputs are also limited to <see cref="Array.MaxLength"/> bytes. Use <see cref="OpenStreaming"/> for larger files.
    /// </param>
    /// <exception cref="ImageCodecException">The input exceeds <paramref name="maxInputBytes"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxInputBytes"/> is negative.</exception>
    /// <exception cref="PdfParseException">The data is not a readable PDF.</exception>
    /// <exception cref="NotSupportedException">The document is encrypted.</exception>
    public static PdfDocument Open(Stream stream, PdfOpenOptions options = default, long? maxInputBytes = null) =>
        Open(ReadInput(stream, maxInputBytes), options);

    /// <summary>Opens a document by reading a file into memory.</summary>
    /// <param name="path">The file.</param>
    /// <param name="options">
    /// How the file is read: strict or lenient, and the stream filters and decode budget (default strict with
    /// <see cref="PdfFilterPipeline.Default"/>).
    /// </param>
    /// <param name="maxInputBytes">
    /// The largest file accepted (default <see cref="ImageDecodeLimits.MaxInputBytes"/> of <see cref="ImageDecodeLimits.Default"/>,
    /// 256 MiB), checked before the file is read. Use <see cref="OpenStreaming"/> on a <see cref="FileStream"/> for larger files.
    /// </param>
    /// <exception cref="ImageCodecException">The file exceeds <paramref name="maxInputBytes"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxInputBytes"/> is negative.</exception>
    /// <exception cref="PdfParseException">The file is not a readable PDF.</exception>
    /// <exception cref="NotSupportedException">The document is encrypted.</exception>
    public static PdfDocument OpenFile(string path, PdfOpenOptions options = default, long? maxInputBytes = null) =>
        Open(ReadFile(path, maxInputBytes), options);

    /// <summary>Reads the rest of <paramref name="stream"/> into memory within the input limit.</summary>
    private static byte[] ReadInput(Stream stream, long? maxInputBytes)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return ImageIO.ReadAll(stream, InputLimits(maxInputBytes), "PDF");
    }

    private static byte[] ReadFile(string path, long? maxInputBytes)
    {
        ImageDecodeLimits limits = InputLimits(maxInputBytes); // validated before the file is opened
        using FileStream file = File.OpenRead(path);
        return ImageIO.ReadAll(file, limits, "PDF");
    }

    private static ImageDecodeLimits InputLimits(long? maxInputBytes)
    {
        if (maxInputBytes is not { } limit)
        {
            return ImageDecodeLimits.Default;
        }

        if (limit < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxInputBytes), limit, "The input limit must not be negative.");
        }

        return ImageDecodeLimits.Default with { MaxInputBytes = limit };
    }

    /// <summary>
    /// Opens a document that reads <paramref name="input"/> on demand instead of loading it whole, so that memory use
    /// stays low for large files. The returned document must be disposed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A seekable input (a file, or a seekable blob or network stream) is read in place from its current position;
    /// the caller keeps owning it and must keep it open until the document is disposed. A non-seekable input is copied
    /// first, into memory up to 4 MiB and beyond that into a temporary file (owner-only on Unix) that is deleted when
    /// the document is disposed.
    /// </para>
    /// <para>
    /// A damaged file whose cross-reference data must be rebuilt is scanned in chunks, and a stream whose
    /// <c>/Length</c> is missing or wrong is delimited by scanning ahead for <c>endstream</c> (up to 64 MiB), so neither
    /// reads the file into memory whole.
    /// </para>
    /// </remarks>
    /// <param name="input">The PDF, from its current position to its end.</param>
    /// <param name="options">How the file is read (default strict).</param>
    /// <param name="maxInputBytes">The largest input accepted; inputs are also limited to <see cref="Array.MaxLength"/> bytes.</param>
    /// <exception cref="DocuNet.Imaging.ImageCodecException">The input exceeds <paramref name="maxInputBytes"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxInputBytes"/> is negative.</exception>
    /// <exception cref="PdfParseException">The data is not a readable PDF.</exception>
    /// <exception cref="NotSupportedException">The document is encrypted.</exception>
    public static PdfDocument OpenStreaming(Stream input, PdfOpenOptions options = default, long maxInputBytes = long.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentOutOfRangeException.ThrowIfNegative(maxInputBytes);
        return OpenBackend(PdfStreamBackend.Open(input, maxInputBytes), options);
    }

    /// <summary>Opens the document in <paramref name="backend"/>, which it owns from now on; when opening fails it is disposed.</summary>
    /// <param name="backend">The PDF.</param>
    /// <param name="options">How the file is read.</param>
    /// <param name="memo">Keeps the results of the caller's filters for another opening of the same PDF, or has those of an earlier one.</param>
    /// <param name="cancellationToken">Cancels reading (or rebuilding) the cross-reference data.</param>
    internal static PdfDocument OpenBackend(
        PdfStreamBackend backend, PdfOpenOptions options, PdfDecodeMemo? memo = null, CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new PdfDocument(
                PdfByteSource.FromBackend(backend), backend, options.Filters ?? PdfFilterPipeline.Default, options.Lenient, cancellationToken, memo);
        }
        catch
        {
            backend.Dispose();
            throw;
        }
    }

    /// <summary>
    /// After a <see cref="SparseReadMissException"/>, goes on reading from <paramref name="copy"/>, a complete copy of the same
    /// bytes, which this document owns from now on. All that was loaded is kept, and <see cref="TryGetPages"/> goes on at the
    /// child of the page tree that could not be read.
    /// </summary>
    internal void ContinueOn(PdfStreamBackend copy)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _backend!.TakeOver(copy);
        }
    }

    /// <summary>
    /// Asynchronous counterpart of <see cref="OpenStreaming"/> for inputs that only allow asynchronous reads, such as
    /// ASP.NET Core request bodies (<c>AllowSynchronousIO = false</c>) or network streams. The returned document must be
    /// disposed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Any input other than a <see cref="MemoryStream"/> or <see cref="FileStream"/> (non-seekable or not: a request
    /// body, a network or cloud blob stream, a seekable async-only stream) is copied with asynchronous I/O only
    /// (<see cref="Stream.ReadAsync(Memory{byte}, CancellationToken)"/> from the input; asynchronous writes and flushes
    /// to the temporary file beyond 4 MiB), then the cross-reference data is read from that copy, so the caller's stream
    /// is never read synchronously. The copy is deleted when the document is disposed, or straight away if copying or
    /// parsing fails or is cancelled. A seekable input's remaining length is checked against the limit up front.
    /// </para>
    /// <para>
    /// A <see cref="MemoryStream"/> or <see cref="FileStream"/> is read in place exactly as by <see cref="OpenStreaming"/>,
    /// with synchronous positioned reads now and whenever objects are loaded later; keep it open until the document is
    /// disposed.
    /// </para>
    /// </remarks>
    /// <param name="input">The PDF, from its current position to its end.</param>
    /// <param name="options">How the file is read (default strict).</param>
    /// <param name="maxInputBytes">The largest input accepted; inputs are also limited to <see cref="Array.MaxLength"/> bytes.</param>
    /// <param name="cancellationToken">Cancels copying the input and reading (or rebuilding) its cross-reference data.</param>
    /// <exception cref="DocuNet.Imaging.ImageCodecException">The input exceeds <paramref name="maxInputBytes"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxInputBytes"/> is negative.</exception>
    /// <exception cref="PdfParseException">The data is not a readable PDF.</exception>
    /// <exception cref="NotSupportedException">The document is encrypted.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static async Task<PdfDocument> OpenStreamingAsync(
        Stream input,
        PdfOpenOptions options = default,
        long maxInputBytes = long.MaxValue,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentOutOfRangeException.ThrowIfNegative(maxInputBytes);
        PdfStreamBackend backend = await PdfStreamBackend.OpenAsync(input, maxInputBytes, cancellationToken).ConfigureAwait(false);
        return OpenBackend(backend, options, memo: null, cancellationToken);
    }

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
    /// <para>
    /// In lenient mode (<see cref="IsLenient"/>) a generation mismatch is forgiven, as viewers do: the reference
    /// resolves to the live (in use or compressed) object with that number. A free entry still resolves to null, so
    /// deletions stay authoritative.
    /// </para>
    /// </remarks>
    public PdfObject GetObject(PdfObjectId id)
    {
        using (EnterLoads())
        {
            EnsureReadable();
            if (!_xref.TryGetEntry(id.Number, out PdfXrefEntry entry)
                || (!IsCurrentGeneration(entry, id.Generation) && !(IsLenient && entry.Type != PdfXrefEntryType.Free)))
            {
                return PdfNull.Instance;
            }

            // Only the current generation of each number is ever cached, so the number alone is the key.
            if (_objectCache.TryGetValue(id.Number, out PdfObject? cached))
            {
                NoteCachedLoad(id.Number, entry);
                return cached;
            }

            // A stream that was too large to cache, or was evicted, but is still referenced somewhere (a form being
            // drawn, an image cache, a content stream list): return that instance, so identity-keyed caches and cycle
            // checks see one object per indirect reference, as with an in-memory document.
            if (_liveStreams.TryGetValue(id.Number, out WeakReference<PdfStream>? weak) && weak.TryGetTarget(out PdfStream? live))
            {
                NoteCachedLoad(id.Number, entry);
                return live;
            }

            // Re-entering an object that is still being parsed means a reference cycle (e.g. a stream whose
            // /Length points to itself); a very deep acyclic chain is cut off as well. Both answer null.
            if (_loadDepth >= MaxLoadDepth || !_loading.Add(id.Number))
            {
                _cutOffLoads++;
                return PdfNull.Instance;
            }

            // Decodes and a rebuild made by this load observe the token of opening or walking the pages, else the render's.
            CancellationToken outerToken = _structuralMeter.CancellationToken;
            if (!outerToken.CanBeCanceled)
            {
                _structuralMeter.CancellationToken = t_cancellationToken;
            }

            int outerDeepestLoad = _deepestLoad;
            _deepestLoad = ++_loadDepth;
            try
            {
                PdfObject value = entry.Type switch
                {
                    PdfXrefEntryType.InUse => LoadDirectObject(id.Number, entry),
                    PdfXrefEntryType.Compressed => LoadCompressedObject(id.Number, entry),
                    _ => PdfNull.Instance,
                };

                if (_backend is null || value is not PdfStream stream)
                {
                    _objectCache[id.Number] = value;
                }
                else
                {
                    CacheStream(id.Number, stream);
                }

                return value;
            }
            finally
            {
                _structuralMeter.CancellationToken = outerToken;
                if (_deepestLoad > _loadDepth)
                {
                    _loadHeights[id.Number] = _deepestLoad - _loadDepth + 1;
                }

                _deepestLoad = Math.Max(outerDeepestLoad, _deepestLoad);
                _loadDepth--;
                _loading.Remove(id.Number);
            }
        }
    }

    /// <summary>
    /// Stream-backed documents: keeps a small stream in the object cache within the cumulative budget (evicting the
    /// oldest cached streams), never a large one (its data was read for this call alone), and remembers every stream
    /// weakly so that it keeps its identity while referenced.
    /// </summary>
    private void CacheStream(int number, PdfStream stream)
    {
        if (_liveStreams.Count >= _liveStreamsPruneAt)
        {
            foreach (int dead in _liveStreams.Where(e => !e.Value.TryGetTarget(out _)).Select(e => e.Key).ToList())
            {
                _liveStreams.Remove(dead);
            }

            _liveStreamsPruneAt = Math.Max(256, _liveStreams.Count * 2);
        }

        _liveStreams[number] = new WeakReference<PdfStream>(stream);
        if (stream.RawData.Length > MaxCachedStreamBytes)
        {
            return;
        }

        _objectCache[number] = stream;
        _cachedStreamOrder.Enqueue(number);
        _cachedStreamBytes += stream.RawData.Length;
        while (_cachedStreamBytes > MaxCachedStreamTotalBytes && _cachedStreamOrder.TryDequeue(out int oldest))
        {
            if (_objectCache.TryGetValue(oldest, out PdfObject? evicted) && evicted is PdfStream evictedStream)
            {
                _objectCache.Remove(oldest);
                _cachedStreamBytes -= evictedStream.RawData.Length;
            }
        }
    }

    /// <summary>
    /// Until the result is disposed, objects loaded and streams decoded on the current thread observe
    /// <paramref name="cancellationToken"/>. Objects are loaded lazily from everywhere in a render, through resolvers that
    /// take no token, and other threads may use the document meanwhile with tokens of their own.
    /// </summary>
    internal static CancellationScope ObserveCancellation(CancellationToken cancellationToken)
    {
        var scope = new CancellationScope(t_cancellationToken);
        t_cancellationToken = cancellationToken;
        return scope;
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
    internal PdfDecodedStream DecodeStreamDetailed(
        PdfStream stream, int maxDecodedBytes, CancellationToken cancellationToken = default, long expectedDecodedBytes = 0) =>
        _filters.Decode(stream, this, maxDecodedBytes, MeterFor(cancellationToken), expectedDecodedBytes);

    /// <summary>Decodes a stream rejecting damaged data (no partial result), with an explicit per-step output budget.</summary>
    internal byte[] DecodeStreamStrictly(PdfStream stream, int maxDecodedBytes, CancellationToken cancellationToken = default) =>
        _filters.DecodeStrictly(stream, this, maxDecodedBytes, MeterFor(cancellationToken)).Data;

    /// <summary>Like <see cref="DecodeStreamStrictly"/>, also reporting which image codec filters were left unapplied.</summary>
    internal PdfDecodedStream DecodeStreamStrictlyDetailed(PdfStream stream, int maxDecodedBytes) =>
        _filters.DecodeStrictly(stream, this, maxDecodedBytes, MeterFor(CancellationToken.None));

    /// <summary>A meter observing <paramref name="cancellationToken"/> or, without one, the token of the thread's operation.</summary>
    private static PdfDecodeMeter? MeterFor(CancellationToken cancellationToken) =>
        PdfDecodeMeter.ForCancellation(cancellationToken.CanBeCanceled ? cancellationToken : t_cancellationToken);

    /// <summary>The per-stream output budget of this document's filter pipeline.</summary>
    internal int MaxDecodedStreamBytes => _filters.MaxDecodedStreamBytes;

    /// <inheritdoc cref="PdfFilterPipeline.AllocatesDecodedData"/>
    internal bool AllocatesDecodedData(IReadOnlyList<PdfFilterStep> filters) => _filters.AllocatesDecodedData(filters);

    /// <summary>True when this document reads its input on demand (<see cref="OpenStreaming"/>).</summary>
    internal bool IsStreamBacked => _backend is not null;

    /// <summary>The backend of a stream-backed document (for tests).</summary>
    internal PdfStreamBackend? Backend => _backend;

    /// <summary>The number of objects in the object cache (for tests).</summary>
    internal int CachedObjectCount
    {
        get
        {
            lock (_sync)
            {
                return _objectCache.Count;
            }
        }
    }

    /// <summary>The total raw bytes of the streams in the object cache (for tests).</summary>
    internal long CachedStreamBytes
    {
        get
        {
            lock (_sync)
            {
                return _backend is null ? _objectCache.Values.OfType<PdfStream>().Sum(s => (long)s.RawData.Length) : _cachedStreamBytes;
            }
        }
    }

    /// <summary>The bytes decoded so far from cross-reference and object streams, repeated decodes included (for tests).</summary>
    internal long StructuralDecodedBytes
    {
        get
        {
            lock (_sync)
            {
                return _structuralMeter.Used;
            }
        }
    }

    /// <summary>The number and total size of the cached object streams (for tests).</summary>
    internal (int Count, long Bytes) CachedObjectStreams
    {
        get
        {
            lock (_sync)
            {
                return (_objectStreamCache.Count, _cachedObjectStreamBytes);
            }
        }
    }

    /// <summary>How many times an object was parsed from the file, and how many indirect <c>/Length</c> lookups that made (for tests).</summary>
    internal (long Parses, long LengthLookups) ParseStatistics
    {
        get
        {
            lock (_sync)
            {
                return (_objectParseCount, _indirectLengthLookupCount);
            }
        }
    }

    /// <summary>How many children page tree walks moved past (for tests).</summary>
    internal long PageTreeKidsRead
    {
        get
        {
            lock (_sync)
            {
                return _pageTreeKidsRead;
            }
        }
    }

    /// <summary>True when the object cache holds a stream with more than <paramref name="rawBytes"/> raw bytes (for tests).</summary>
    internal bool CachesStreamLargerThan(int rawBytes)
    {
        lock (_sync)
        {
            return _objectCache.Values.Any(o => o is PdfStream s && s.RawData.Length > rawBytes);
        }
    }

    /// <summary>
    /// Throws when a stream-backed document has been disposed or its caller-owned input closed. Documents opened from
    /// memory are always readable.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The document or its input stream is closed.</exception>
    internal void EnsureReadable()
    {
        if (_backend is not null)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _backend.EnsureReadable();
        }
    }

    /// <summary>
    /// Releases a stream-backed document's input: a temporary copy is closed and deleted, a caller's stream is no
    /// longer referenced (but not closed). Later object loads throw <see cref="ObjectDisposedException"/>. Documents
    /// opened from memory hold no resources and are unaffected. Safe to call more than once and from several threads.
    /// </summary>
    public void Dispose()
    {
        if (_backend is null)
        {
            return;
        }

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _objectCache.Clear();
            _objectStreamCache.Clear();
            _cachedStreamOrder.Clear();
            _objectStreamOrder.Clear();
            _evictedObjectStreams.Clear();
            _failedObjectStreams.Clear();
            _liveStreams.Clear();
            _interruptedWalk = null;
            _cachedStreamBytes = 0;
            _cachedObjectStreamBytes = 0;
            _source = PdfByteSource.FromMemory(ReadOnlyMemory<byte>.Empty);
            _backend.Dispose();
        }
    }

    /// <summary>
    /// Returns the pages, walking the page tree only until more than <paramref name="maxPages"/> pages are found, so
    /// a huge (or hostile) page tree is rejected without being loaded completely.
    /// </summary>
    /// <returns>False when the document has more than <paramref name="maxPages"/> pages.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled during the walk, which a later call starts over
    /// (but goes on with after a <see cref="SparseReadMissException"/>, see <see cref="ContinueOn"/>).</exception>
    internal bool TryGetPages(int maxPages, out IReadOnlyList<PdfPage> pages, CancellationToken cancellationToken = default)
    {
        using (EnterLoads())
        {
            if (_pages is null)
            {
                List<PdfPage>? loaded;
                _structuralMeter.CancellationToken = cancellationToken;
                try
                {
                    loaded = LoadPages(maxPages, cancellationToken);
                }
                finally
                {
                    _structuralMeter.CancellationToken = CancellationToken.None;
                }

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

    /// <summary>
    /// Chooses the offset basis and reads the cross-reference data. Some files have junk before <c>%PDF-</c>; their
    /// offsets are usually relative to the header, but writers that prepend data afterwards leave them relative to
    /// the start of the file. Both bases are tried before the xref is rebuilt by scanning, because a rebuild loses the
    /// table's <c>Free</c> entries and would resurrect deleted objects.
    /// </summary>
    private static (PdfByteSource Data, PdfCrossReferenceTable Xref) ReadCrossReference(
        PdfByteSource file, int headerOffset, PdfFilterPipeline filters, PdfDecodeMeter meter, CancellationToken cancellationToken)
    {
        PdfByteSource fromHeader = file.Slice(headerOffset);
        if (headerOffset > 0)
        {
            if (PdfXrefReader.TryReadChain(fromHeader, filters, out PdfCrossReferenceTable headerRelative, meter, cancellationToken))
            {
                return (fromHeader, headerRelative);
            }

            if (PdfXrefReader.TryReadChain(file, filters, out PdfCrossReferenceTable fileRelative, meter, cancellationToken))
            {
                return (file, fileRelative);
            }

            // If file-relative startxref points to a valid newest revision (even when an older /Prev fails),
            // Read(file) preserves those newer Free deletions before merging rebuilt entries.
            PdfCrossReferenceTable fileFallback = PdfXrefReader.Read(file, filters, meter, cancellationToken);
            if (fileFallback.Entries.Values.Any(e => e.Type == PdfXrefEntryType.Free))
            {
                return (file, fileFallback);
            }
        }

        return (fromHeader, PdfXrefReader.Read(fromHeader, filters, meter, cancellationToken));
    }

    /// <summary>
    /// Takes the lock for loading objects. When pages are being prepared ahead of their order, whatever is loaded may be
    /// undone again: a thread that has no part in that ends it first, without the lock, which those pages need.
    /// </summary>
    private Lock.Scope EnterLoads()
    {
        while (true)
        {
            Lock.Scope scope = _sync.EnterScope();
            if (_run is not { IsCurrent: false } run)
            {
                return scope;
            }

            scope.Dispose();
            run.Revoke();
        }
    }

    /// <summary>Counts an object found in the cache as if it had been loaded now, for <see cref="OrderMattered"/>.</summary>
    private void NoteCachedLoad(int number, PdfXrefEntry entry)
    {
        if (_loadDepth > 0)
        {
            NoteLoadDepth(entry.Type == PdfXrefEntryType.Compressed
                ? 1 + _objectStreamHeights.GetValueOrDefault(entry.ObjectStreamNumber)
                : _loadHeights.GetValueOrDefault(number, 1));
        }
    }

    private void NoteLoadDepth(int height)
    {
        _deepestLoad = Math.Max(_deepestLoad, _loadDepth + height);
        _loadTooDeep |= _loadDepth + height > MaxLoadDepth;
    }

    /// <summary>
    /// Objects are the same whatever they are loaded after, except where the loader gives up: on a reference cycle or a
    /// chain that is too deep (which depends on where it is entered), or when the total of the decoded object streams
    /// gets near its limit (evicted ones are decoded again). Without that, loading in any order gives what loading in
    /// page order gives.
    /// </summary>
    /// <remarks>
    /// As long as no more is decoded than may be parsed ahead (<see cref="MaxAheadParsedBytes"/>), every stream is decoded
    /// a few times at most in any order (see <see cref="CacheMembers"/>), which stays far below the limit. Only members
    /// found through a repaired table are not parsed ahead.
    /// </remarks>
    bool IConcurrentPageSource.OrderMattered
    {
        get
        {
            lock (_sync)
            {
                return OrderMattered;
            }
        }
    }

    private bool OrderMattered =>
        _orderMatteredBefore || _cutOffLoads > 0 || _loadTooDeep || _structuralMeter.Used > MaxAheadParsedBytes
        || (_repairXref is not null && _evictedObjectStreams.Count > 0);

    /// <summary>
    /// True when loading objects and decoding streams calls no code of the application: all filters are built in, and the
    /// file is in memory, in a file, or a copy.
    /// </summary>
    internal bool RendersWithoutApplicationCode => _filters.HasOnlyBuiltInFilters && _backend is not { ReadsCustomStream: true };

    /// <summary>The object caches and counters; null when another run has them or several pages at once could call code of the application.</summary>
    object? IConcurrentPageSource.TryBeginRun(PageRun run)
    {
        lock (_sync)
        {
            if (_run is not null || _disposed || OrderMattered || !RendersWithoutApplicationCode)
            {
                return null;
            }

            _run = run;
            return new LoadState(
                new(_objectCache),
                [.. _objectStreamOrder],
                [.. _evictedObjectStreams],
                new(_failedObjectStreams),
                _structuralMeter.Used,
                _structuralMeter.ChecksumMismatchFound,
                _aheadParsedBytes,
                [.. _cachedStreamOrder],
                new(_liveStreams),
                _cachedStreamBytes,
                _repairXref,
                _repairAttempted);
        }
    }

    void IConcurrentPageSource.EndRun(PageRun run)
    {
        lock (_sync)
        {
            if (_run == run)
            {
                _run = null;
            }
        }
    }

    void IConcurrentPageSource.RestoreState(object state)
    {
        var saved = (LoadState)state;
        lock (_sync)
        {
            _orderMatteredBefore = OrderMattered; // what follows may take back the reason
            if (_disposed)
            {
                return;
            }

            Refill(_objectCache, saved.Objects);
            Refill(_failedObjectStreams, saved.FailedObjectStreams);
            Refill(_liveStreams, saved.LiveStreams);
            _evictedObjectStreams.Clear();
            _evictedObjectStreams.UnionWith(saved.EvictedObjectStreams);
            _objectStreamCache.Clear();
            _objectStreamOrder.Clear();
            _cachedObjectStreamBytes = 0;
            foreach ((int number, PdfObjectStream stream) in saved.ObjectStreams)
            {
                CacheObjectStream(number, stream);
            }

            _cachedStreamOrder.Clear();
            foreach (int number in saved.CachedStreamOrder)
            {
                _cachedStreamOrder.Enqueue(number);
            }

            _cachedStreamBytes = saved.CachedStreamBytes;
            _structuralMeter.Used = saved.StructuralBytesUsed;
            _structuralMeter.ChecksumMismatchFound = saved.ChecksumMismatchFound;
            _aheadParsedBytes = saved.AheadParsedBytes;
            _repairXref = saved.RepairXref;
            _repairAttempted = saved.RepairAttempted;
        }

        static void Refill<TValue>(Dictionary<int, TValue> target, Dictionary<int, TValue> source)
        {
            target.Clear();
            foreach ((int key, TValue value) in source)
            {
                target.Add(key, value);
            }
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
                _repairXref = PdfXrefReader.Rebuild(_source, _filters, _structuralMeter, _structuralMeter.CancellationToken);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException || PdfParseException.IsInput(ex))
            {
                _repairAttempted = false; // a later load tries again
                throw;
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
        if (offset < 0 || offset >= _source.Length)
        {
            return false;
        }

        // Reject offsets pointing into the middle of another token (e.g. the trailing digits of a larger object number).
        if (offset > 0)
        {
            byte previous = _source.ReadByte(offset - 1);
            if (!PdfLexer.IsWhitespace(previous) && !PdfLexer.IsDelimiter(previous))
            {
                return false;
            }
        }

        _objectParseCount++;
        try
        {
            // /Length values may be indirect references; the parser resolves them through this document. The parse may
            // be retried on a larger window, so each reference is resolved once per call (null results included):
            // a retry must not repeat the lookup, which may itself parse objects.
            var lengths = new Dictionary<PdfObjectId, PdfObject>();
            PdfObject ResolveLength(PdfIndirectReference reference)
            {
                if (!lengths.TryGetValue(reference.Id, out PdfObject? length))
                {
                    _indirectLengthLookupCount++;
                    length = GetObject(reference.Id);
                    lengths[reference.Id] = length;
                }

                return length;
            }

            PdfIndirectObject parsed = _source.Parse(offset, lexer => new PdfObjectParser(lexer, ResolveLength).ParseIndirectObject());
            if (parsed.Id != expected)
            {
                return false;
            }

            value = parsed.Value;

            // Stream data read from a stream is a slice of the parse window; copy a small stream out of a large window
            // so that caching it does not keep the whole window alive.
            if (value is PdfStream stream && !_source.IsInMemory && PdfByteSource.IsSmallSliceOfLargerArray(stream.RawData))
            {
                value = new PdfStream(stream.Dictionary, stream.RawData.ToArray());
            }

            return true;
        }
        catch (PdfParseException ex) when (!ex.IsInputFailure)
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
        catch (Exception ex) when ((ex is PdfParseException or PdfFilterException) && !PdfFilterException.IsLimit(ex) && !PdfParseException.IsInput(ex))
        {
            return PdfNull.Instance;
        }
    }

    /// <summary>
    /// The decoded object stream <paramref name="number"/>, or null when it is not a usable object stream. A stream that
    /// fails to decode or parse is remembered and never decoded again; every decode counts against the document's
    /// budget (see <see cref="MinStructuralDecodeBytes"/>).
    /// </summary>
    /// <exception cref="PdfFilterException">A decode budget is exceeded.</exception>
    private PdfObjectStream? GetObjectStream(int number)
    {
        if (_objectStreamCache.ContainsKey(number) || _failedObjectStreams.ContainsKey(number))
        {
            NoteLoadDepth(_objectStreamHeights.GetValueOrDefault(number));
            return LoadObjectStream(number);
        }

        int outerDeepestLoad = _deepestLoad;
        _deepestLoad = _loadDepth;
        try
        {
            return LoadObjectStream(number);
        }
        finally
        {
            _objectStreamHeights[number] = _deepestLoad - _loadDepth;
            _deepestLoad = Math.Max(outerDeepestLoad, _deepestLoad);
        }
    }

    /// <inheritdoc cref="GetObjectStream"/>
    private PdfObjectStream? LoadObjectStream(int number)
    {
        if (_objectStreamCache.TryGetValue(number, out LinkedListNode<(int Number, PdfObjectStream Stream)>? cached))
        {
            _objectStreamOrder.Remove(cached); // most recently used last
            _objectStreamOrder.AddLast(cached);
            return cached.Value.Stream;
        }

        if (_failedObjectStreams.TryGetValue(number, out string? limitMessage))
        {
            return limitMessage is null ? null : throw new PdfFilterException(limitMessage) { IsLimitExceeded = true };
        }

        // The containing object stream is an ordinary object; use whatever generation the table lists for it.
        int generation = _xref.TryGetEntry(number, out PdfXrefEntry entry) && entry.Type == PdfXrefEntryType.InUse ? entry.Generation : 0;
        if (GetObject(new PdfObjectId(number, generation)) is not PdfStream stream)
        {
            return null;
        }

        long cutOffLoads = _cutOffLoads;
        PdfObjectStream objectStream;
        try
        {
            objectStream = new PdfObjectStream(stream, _filters, this, _structuralMeter);
        }
        catch (Exception ex) when (ex is PdfParseException { IsInputFailure: false } or PdfFilterException)
        {
            // An indirect /N, /First or /Filter that was cut off by the cycle or depth guard may resolve next time.
            if (cutOffLoads == _cutOffLoads)
            {
                _failedObjectStreams[number] = PdfFilterException.IsLimit(ex) ? ex.Message : null;
            }

            if (PdfFilterException.IsLimit(ex))
            {
                throw;
            }

            return null;
        }

        // A stream over the whole cache budget, or one that was evicted before and is needed again (pages whose objects
        // are interleaved over several streams), would be decoded over and over: parse its remaining members now, so
        // that later lookups are answered from the object cache.
        bool oversized = objectStream.RetainedBytes > MaxCachedObjectStreamTotalBytes;
        if (oversized)
        {
            _evictedObjectStreams.Add(number);
        }

        if (_evictedObjectStreams.Contains(number))
        {
            CacheMembers(number, objectStream);
        }

        // An oversized stream is never kept, even when some members could not be cached: looking those up decodes it
        // again, which the document's decode budget bounds.
        if (!oversized)
        {
            CacheObjectStream(number, objectStream);
        }

        return objectStream;
    }

    /// <summary>
    /// Keeps a decoded object stream, which must fit the budget on its own, evicting the least recently used ones beyond
    /// it (the objects parsed from evicted streams stay in the object cache).
    /// </summary>
    private void CacheObjectStream(int number, PdfObjectStream objectStream)
    {
        if (_objectStreamCache.Remove(number, out LinkedListNode<(int Number, PdfObjectStream Stream)>? previous))
        {
            _objectStreamOrder.Remove(previous); // loaded by a nested lookup in the meantime
            _cachedObjectStreamBytes -= previous.Value.Stream.RetainedBytes;
        }

        _objectStreamCache[number] = _objectStreamOrder.AddLast((number, objectStream));
        _cachedObjectStreamBytes += objectStream.RetainedBytes;
        while (_cachedObjectStreamBytes > MaxCachedObjectStreamTotalBytes)
        {
            (int oldest, PdfObjectStream evicted) = _objectStreamOrder.First!.Value;
            _objectStreamOrder.RemoveFirst();
            _objectStreamCache.Remove(oldest);
            _cachedObjectStreamBytes -= evicted.RetainedBytes;
            _evictedObjectStreams.Add(oldest);
        }
    }

    private long MaxAheadParsedBytes => Math.Max(MinAheadParsedBytes, _source.Length * AheadParsedBytesPerFileByte);

    /// <summary>
    /// Parses the members of an object stream that the cross-reference table reads from it into the object cache, within
    /// the document's budget for such look-ahead parsing. Malformed members are cached as null, as a lookup would.
    /// </summary>
    private void CacheMembers(int number, PdfObjectStream objectStream)
    {
        for (int i = 0; i < objectStream.Count; i++)
        {
            int member = objectStream.GetObjectNumber(i);
            if (!_xref.TryGetEntry(member, out PdfXrefEntry entry) || entry.Type != PdfXrefEntryType.Compressed
                || entry.ObjectStreamNumber != number || objectStream.IndexOf(member, entry.IndexInObjectStream) != i)
            {
                continue; // superseded by another definition; a repaired table may still ask for it
            }

            if (_objectCache.ContainsKey(member) || _loading.Contains(member))
            {
                continue;
            }

            int length = objectStream.MemberLength(i);
            if (_aheadParsedBytes + length > MaxAheadParsedBytes)
            {
                return;
            }

            _aheadParsedBytes += length;
            try
            {
                _objectCache[member] = objectStream.GetObject(i);
            }
            catch (PdfParseException ex) when (!ex.IsInputFailure)
            {
                _objectCache[member] = PdfNull.Instance;
            }
        }
    }

    /// <summary>
    /// Walks the page tree depth-first (iteratively, so deep trees cannot overflow the stack), passing inheritable
    /// attributes down from <c>/Pages</c> nodes to their <c>/Page</c> leaves.
    /// </summary>
    /// <returns>The pages, or null as soon as more than <paramref name="maxPages"/> pages are found.</returns>
    private List<PdfPage>? LoadPages(int maxPages, CancellationToken cancellationToken = default)
    {
        PageTreeWalk? walk = _interruptedWalk;
        _interruptedWalk = null;
        if (walk is null)
        {
            if (!Catalog.TryGetDictionary("Pages", out PdfDictionary root, this))
            {
                return IsLenient ? LoadOrphanPages(maxPages, cancellationToken) : [];
            }

            walk = new PageTreeWalk { Node = root };
        }

        try
        {
            if (!Walk(walk, maxPages, cancellationToken))
            {
                return null;
            }

            return walk.Pages.Count == 0 && IsLenient ? LoadOrphanPages(maxPages, cancellationToken) : walk.Pages;
        }
        catch (SparseReadMissException)
        {
            _interruptedWalk = walk;
            throw;
        }
    }

    /// <summary>
    /// Goes on with <paramref name="walk"/>, which moves past a node or a child only once all of it was read: when reading
    /// fails, the walk can be continued from there.
    /// </summary>
    /// <returns>False as soon as more than <paramref name="maxPages"/> pages are found.</returns>
    private bool Walk(PageTreeWalk walk, int maxPages, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested(); // each child may have to be read and parsed
            if (walk.Node is { } node)
            {
                if (!VisitNode(walk, node, maxPages))
                {
                    return false;
                }

                walk.Node = null;
            }
            else if (!walk.Parents.TryPeek(out PageTreeParent? parent))
            {
                return true;
            }
            else if (parent.NextKid >= parent.Kids.Count)
            {
                walk.Parents.Pop();
            }
            else
            {
                if (!parent.Prefetched && !_source.IsInMemory && !(_backend?.IsSparse ?? false))
                {
                    LoadInFileOrder(parent.Kids, cancellationToken);
                    parent.Prefetched = true;
                }

                bool isNode = parent.Kids.TryGetDictionary(parent.NextKid, out PdfDictionary kid, this);
                parent.NextKid++;
                _pageTreeKidsRead++;
                if (isNode)
                {
                    walk.Node = kid;
                    walk.Inherited = parent.Attributes;
                }
            }
        }
    }

    /// <summary>Adds <paramref name="node"/> to the pages or, when it has children, to the parents of <paramref name="walk"/>.</summary>
    /// <returns>False when there are <paramref name="maxPages"/> pages already.</returns>
    private bool VisitNode(PageTreeWalk walk, PdfDictionary node, int maxPages)
    {
        if (walk.Visited.Contains(node))
        {
            return true;
        }

        PdfPageInheritance attributes = walk.Inherited.Apply(node, this);
        bool hasKids = node.TryGetArray("Kids", out PdfArray kids, this);
        bool isPage = node.IsName("Type", "Page", this) || (!hasKids && !node.IsName("Type", "Pages", this) && IsUntypedLeafPage(node));

        if (isPage)
        {
            if (walk.Pages.Count >= maxPages)
            {
                return false;
            }

            // Construct PdfPage before marking visited: ReadUserUnit and MediaBox/CropBox element resolution may read
            // indirect objects and throw SparseReadMissException; marking visited first would drop the page on resume.
            var page = new PdfPage(this, walk.Pages.Count, node, attributes);
            walk.Visited.Add(node);
            walk.Pages.Add(page);
        }
        else
        {
            walk.Visited.Add(node);
            if (hasKids) // a /Pages node with a missing or malformed /Kids array contributes no pages
            {
                walk.Parents.Push(new PageTreeParent(kids, attributes));
            }
        }

        return true;
    }

    /// <summary>
    /// Stream-backed documents: loads the uncompressed objects <paramref name="kids"/> refers to into the object cache,
    /// in the order of their file offsets, so that neighbours share one read of the input. The page walk needs all of
    /// them anyway, but asks for them last to first, which would take a read for each.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    internal void LoadInFileOrder(PdfArray kids, CancellationToken cancellationToken)
    {
        var missing = new List<(long Offset, PdfObjectId Id)>();
        foreach (PdfObject kid in kids)
        {
            cancellationToken.ThrowIfCancellationRequested(); // a flat tree lists every page of the document here
            if (kid is PdfIndirectReference { Id: var id }
                && !_objectCache.ContainsKey(id.Number)
                && _xref.TryGetEntry(id.Number, out PdfXrefEntry entry)
                && entry.Type == PdfXrefEntryType.InUse
                && (IsLenient || IsCurrentGeneration(entry, id.Generation)))
            {
                missing.Add((entry.Offset, id));
            }
        }

        missing.Sort(static (a, b) => a.Offset.CompareTo(b.Offset));
        foreach ((long offset, PdfObjectId id) in missing)
        {
            cancellationToken.ThrowIfCancellationRequested(); // each object may have to be read and parsed
            try
            {
                _source.Prefetch(offset - 1, PdfByteSource.DefaultWindowSize + 1); // from the byte checked before the object
                cancellationToken.ThrowIfCancellationRequested(); // that read may have been slow, and parsing may need more
                GetObject(id);
            }
            catch (PdfParseException)
            {
                return; // the input is shorter than it claimed: leave it to the walk to report that
            }
        }
    }

    /// <summary>
    /// Whether a node with neither <c>/Type</c> nor <c>/Kids</c> counts as a page. Strict mode keeps the historical
    /// reading (any such leaf is a page). Lenient mode requires <c>/Contents</c> (since <c>/MediaBox</c> is also a
    /// tree-level inherited attribute), so a broken <c>/Pages</c> root does not hide orphan-page recovery.
    /// </summary>
    private bool IsUntypedLeafPage(PdfDictionary node) =>
        !IsLenient || node.ContainsKey("Contents");

    /// <summary>
    /// Lenient recovery for a missing or empty page tree: every live object that is a <c>/Type /Page</c> dictionary
    /// becomes a page, in object-number order, with the attributes it inherits through its <c>/Parent</c> chain.
    /// </summary>
    /// <returns>The pages, or null as soon as more than <paramref name="maxPages"/> pages are found.</returns>
    private List<PdfPage>? LoadOrphanPages(int maxPages, CancellationToken cancellationToken)
    {
        var pages = new List<PdfPage>();
        foreach ((int number, PdfXrefEntry entry) in _xref.Entries.OrderBy(e => e.Key))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.Type == PdfXrefEntryType.Free)
            {
                continue;
            }

            int generation = entry.Type == PdfXrefEntryType.InUse ? entry.Generation : 0;
            if (GetObject(new PdfObjectId(number, generation)) is not PdfDictionary dictionary || !dictionary.IsName("Type", "Page", this))
            {
                continue;
            }

            if (pages.Count >= maxPages)
            {
                return null;
            }

            pages.Add(new PdfPage(this, pages.Count, dictionary, InheritedAttributes(dictionary)));
        }

        return pages;
    }

    /// <summary>The attributes a page inherits, collected by walking its <c>/Parent</c> chain upwards (bounded, cycle-safe).</summary>
    private PdfPageInheritance InheritedAttributes(PdfDictionary page)
    {
        var chain = new List<PdfDictionary> { page };
        var visited = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance) { page };
        PdfDictionary node = page;
        while (chain.Count <= MaxOrphanParentDepth && node.TryGetDictionary("Parent", out PdfDictionary parent, this) && visited.Add(parent))
        {
            chain.Add(parent);
            node = parent;
        }

        PdfPageInheritance attributes = default;
        for (int i = chain.Count - 1; i >= 0; i--)
        {
            attributes = attributes.Apply(chain[i], this);
        }

        return attributes;
    }

    /// <summary>
    /// Finds <c>%PDF-x.y</c> within the first kilobyte (8 KiB when <paramref name="lenient"/>) and returns its offset.
    /// In lenient mode a missing header is tolerated (offset 0, version 1.4): opening then succeeds only if the
    /// cross-reference data or a scan of the file finds objects.
    /// </summary>
    private static int FindHeader(ReadOnlySpan<byte> data, bool lenient, out string version)
    {
        int index = data.IndexOf("%PDF-"u8);
        if (index < 0)
        {
            if (lenient)
            {
                version = FallbackVersion;
                return 0;
            }

            throw new PdfParseException("Missing '%PDF-' header: this is not a PDF file");
        }

        int start = index + 5;
        int end = start;
        while (end < data.Length && (char.IsAsciiDigit((char)data[end]) || data[end] == (byte)'.'))
        {
            end++;
        }

        version = end > start ? System.Text.Encoding.ASCII.GetString(data[start..end]) : "1.0";
        return index;
    }

    internal static bool IsNewerVersion(string candidate, string current) =>
        double.TryParse(candidate, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double a)
        && double.TryParse(current, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double b)
        && a > b;

    /// <summary>What loading objects depends on and changes, see <see cref="IConcurrentPageSource.TryBeginRun"/>.</summary>
    private sealed record LoadState(
        Dictionary<int, PdfObject> Objects,
        List<(int Number, PdfObjectStream Stream)> ObjectStreams,
        List<int> EvictedObjectStreams,
        Dictionary<int, string?> FailedObjectStreams,
        long StructuralBytesUsed,
        bool ChecksumMismatchFound,
        long AheadParsedBytes,
        List<int> CachedStreamOrder,
        Dictionary<int, WeakReference<PdfStream>> LiveStreams,
        long CachedStreamBytes,
        PdfCrossReferenceTable? RepairXref,
        bool RepairAttempted);

    /// <summary>How far <see cref="LoadPages"/> came.</summary>
    private sealed class PageTreeWalk
    {
        public List<PdfPage> Pages { get; } = [];

        /// <summary>The nodes seen: guards against cyclic /Kids.</summary>
        public HashSet<PdfDictionary> Visited { get; } = new(ReferenceEqualityComparer.Instance);

        /// <summary>The nodes whose children are being walked, the innermost on top.</summary>
        public Stack<PageTreeParent> Parents { get; } = new();

        /// <summary>The node to visit before the next child of the innermost parent, if any, and what it inherits.</summary>
        public PdfDictionary? Node { get; set; }

        public PdfPageInheritance Inherited { get; set; }
    }

    private sealed class PageTreeParent(PdfArray kids, PdfPageInheritance attributes)
    {
        public PdfArray Kids { get; } = kids;

        /// <summary>What the children inherit.</summary>
        public PdfPageInheritance Attributes { get; } = attributes;

        /// <summary>The index of the first child that was not read yet.</summary>
        public int NextKid { get; set; }

        /// <summary>True once <see cref="LoadInFileOrder"/> has prefetched <see cref="Kids"/>.</summary>
        public bool Prefetched { get; set; }
    }

    /// <summary>Restores the thread's previous token when disposed (see <see cref="ObserveCancellation"/>).</summary>
    internal readonly ref struct CancellationScope(CancellationToken previous)
    {
        public void Dispose() => Restore(previous);

        private static void Restore(CancellationToken token) => t_cancellationToken = token;
    }
}
