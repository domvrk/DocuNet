using System.Globalization;
using DocuNet.Imaging;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;

namespace DocuNet.Pdf.Writing;

/// <summary>Options for <see cref="PdfMerger"/>.</summary>
public sealed record PdfMergeOptions
{
    private readonly long _maxInputBytes = ImageDecodeLimits.Default.MaxInputBytes;
    private readonly int _maxPages = ImageDecodeLimits.Default.MaxPages;

    /// <summary>The default options: strict parsing, the default input and page limits, <c>/Producer (DocuNet)</c>.</summary>
    public static PdfMergeOptions Default { get; } = new();

    /// <summary>How each input stream is opened (default <see cref="PdfOpenOptions.Strict"/>).</summary>
    public PdfOpenOptions OpenOptions { get; init; } = PdfOpenOptions.Strict;

    /// <summary>The largest accepted input stream, in bytes, per input (default <see cref="ImageDecodeLimits.MaxInputBytes"/>).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public long MaxInputBytes
    {
        get => _maxInputBytes;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _maxInputBytes = value;
        }
    }

    /// <summary>The most pages the merged document may have, across all inputs (default <see cref="ImageDecodeLimits.MaxPages"/>).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
    public int MaxPages
    {
        get => _maxPages;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _maxPages = value;
        }
    }

    /// <summary>The output's <c>/Title</c> (none by default).</summary>
    public string? Title { get; init; }

    /// <summary>The output's <c>/Author</c> (none by default).</summary>
    public string? Author { get; init; }

    /// <summary>The output's <c>/Subject</c> (none by default).</summary>
    public string? Subject { get; init; }

    /// <summary>The output's <c>/Creator</c> (none by default).</summary>
    public string? Creator { get; init; }

    /// <summary>The output's <c>/Producer</c> (default <c>DocuNet</c>; null or empty omits it).</summary>
    public string? Producer { get; init; } = "DocuNet";

    /// <summary>The output's <c>/CreationDate</c> (unset by default, so output is deterministic).</summary>
    public DateTimeOffset? CreationDate { get; init; }
}

/// <summary>
/// Combines several PDFs into one, losslessly: pages are copied as PDF objects (content streams, fonts, images, ICC
/// profiles, annotations), never rasterized, and every stream's encoded bytes are copied verbatim (no decompression or
/// recompression).
/// </summary>
/// <remarks>
/// <para>
/// The stream overloads enumerate <c>inputs</c> lazily: each stream is taken from the sequence, opened with
/// <see cref="PdfDocument.OpenStreaming"/> (or <see cref="PdfDocument.OpenStreamingAsync"/>), its pages are copied
/// straight to the output and the document is disposed (releasing its caches and any temporary spill file) before the
/// sequence is advanced, so an iterator may open each stream in a <c>using</c> block and <c>yield return</c> it. The
/// streams themselves are not disposed by the merger. Only one input is open at a time: a seekable input is read in
/// place, and a non-seekable one (and, for <c>MergeAsync</c>, any stream that is not exactly a local
/// <see cref="MemoryStream"/> or <see cref="FileStream"/>) is copied first, into memory up to 4 MiB and into a
/// temporary file beyond that. Apart from that copy,
/// memory use is bounded by the objects of the page being copied rather than the size of the inputs. The output is
/// written forward only and need not be seekable.
/// <see cref="MergeAsync(IEnumerable{Stream}, Stream, PdfMergeOptions?, CancellationToken)"/> never reads non-local
/// inputs or writes the output synchronously, so async-only streams (ASP.NET Core bodies, blob streams) work.
/// </para>
/// <para>
/// Each page is written with its inherited <c>/MediaBox</c>, <c>/CropBox</c>, <c>/Rotate</c> and <c>/Resources</c>
/// flattened onto it. Objects shared by pages of the same input (fonts, ICC profiles, images, graphics states) are
/// written once. Document-level structures (outlines, named destinations, forms, structure trees, article threads) are
/// not carried over; references from a page to <em>other</em> pages or to the page tree become <c>null</c>, and the
/// page-level back-pointers <c>/StructParents</c> and <c>/B</c> are dropped. Annotation <c>/P</c> entries are rewritten
/// to the page's new reference; a <c>/Dest</c> explicit destination, or a <c>/GoTo</c> action in <c>/A</c>, whose target
/// page was not carried over is omitted as a whole.
/// </para>
/// <para>
/// Optional content (layers) keeps its default visibility: the optional content groups the copied pages use are listed
/// in the output catalog's <c>/OCProperties</c>, and those an input hides by default (<c>/D /OFF</c>) stay hidden.
/// Inputs whose default configuration uses <c>/BaseState /OFF</c> or <c>/Unchanged</c>, or automatic <c>/AS</c> state
/// rules, are rejected with <see cref="NotSupportedException"/>.
/// </para>
/// <para>
/// The header is written as <c>%PDF-1.4</c> (when merging already-open documents, the highest input version); if an input
/// has a newer version, the catalog's <c>/Version</c> records it (ISO 32000-1, §7.5.2); only well-formed versions
/// (<c>1.0</c> to <c>1.7</c>, <c>2.0</c>) are carried over. Encrypted inputs (any trailer <c>/Encrypt</c> entry) are
/// rejected. When merging fails part-way (including an invalid stream found later in a lazily enumerated sequence), the
/// output holds an incomplete PDF.
/// </para>
/// </remarks>
public static class PdfMerger
{
    /// <summary>Maximum nesting (direct and through references) followed while copying an object graph.</summary>
    internal const int MaxCloneDepth = 128;

    private const string BaseVersion = "1.4";

    /// <summary>Merges the PDFs in <paramref name="inputs"/>, in order, into <paramref name="output"/>.</summary>
    /// <param name="inputs">
    /// The PDFs, each read from its current position; enumerated lazily, each is opened, copied and released before the
    /// next is requested. The streams are not disposed.
    /// </param>
    /// <param name="output">The destination; written forward only, it need not be seekable, and is not disposed.</param>
    /// <param name="options">Limits, open options and output metadata (default <see cref="PdfMergeOptions.Default"/>).</param>
    /// <exception cref="ArgumentNullException"><paramref name="inputs"/> or <paramref name="output"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// There are no inputs or no pages, an input is null, or an input is the output stream.
    /// </exception>
    /// <exception cref="ImageCodecException">An input exceeds <see cref="PdfMergeOptions.MaxInputBytes"/> or the pages exceed <see cref="PdfMergeOptions.MaxPages"/>.</exception>
    /// <exception cref="PdfParseException">An input is not a readable PDF.</exception>
    /// <exception cref="NotSupportedException">An input is encrypted or uses unsupported optional content settings.</exception>
    public static void Merge(IEnumerable<Stream> inputs, Stream output, PdfMergeOptions? options = null)
    {
        ValidateStreamArguments(inputs, output);
        Run(MergeCoreAsync(StreamSources(inputs, output), output, options ?? PdfMergeOptions.Default, BaseVersion, useAsync: false, default));
    }

    /// <summary>Merges already-open <paramref name="documents"/>, in order, into <paramref name="output"/>. The documents are not disposed.</summary>
    /// <param name="documents">The documents; they stay owned (and must stay open) by the caller.</param>
    /// <param name="output">The destination; written forward only, it need not be seekable, and is not disposed.</param>
    /// <param name="options">Limits and output metadata (default <see cref="PdfMergeOptions.Default"/>).</param>
    /// <exception cref="ArgumentNullException"><paramref name="documents"/> or <paramref name="output"/> is null.</exception>
    /// <exception cref="ArgumentException">There are no documents or no pages, or a document is null.</exception>
    /// <exception cref="ImageCodecException">The pages exceed <see cref="PdfMergeOptions.MaxPages"/>.</exception>
    /// <exception cref="NotSupportedException">A document is encrypted or uses unsupported optional content settings.</exception>
    public static void Merge(IEnumerable<PdfDocument> documents, Stream output, PdfMergeOptions? options = null)
    {
        options ??= PdfMergeOptions.Default;
        List<PdfDocument> list = ValidateDocuments(documents, output, options, out string version);
        Run(MergeCoreAsync(list.Select(InputSource.FromDocument), output, options, version, useAsync: false, default));
    }

    /// <summary>
    /// Asynchronously merges the PDFs in <paramref name="inputs"/>, in order, into <paramref name="output"/>, reading the
    /// inputs (other than local <see cref="MemoryStream"/> and <see cref="FileStream"/> instances) and writing the output
    /// with asynchronous I/O only. Cancellation is checked before each input is requested from the sequence and between
    /// pages and objects.
    /// </summary>
    /// <inheritdoc cref="Merge(IEnumerable{Stream}, Stream, PdfMergeOptions?)"/>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static Task MergeAsync(
        IEnumerable<Stream> inputs, Stream output, PdfMergeOptions? options = null, CancellationToken cancellationToken = default)
    {
        ValidateStreamArguments(inputs, output);
        return MergeCoreAsync(StreamSources(inputs, output), output, options ?? PdfMergeOptions.Default, BaseVersion, useAsync: true, cancellationToken)
            .AsTask();
    }

    /// <summary>
    /// Asynchronously merges already-open <paramref name="documents"/>, in order, into <paramref name="output"/>, writing
    /// the output with asynchronous I/O only. The documents are not disposed.
    /// </summary>
    /// <inheritdoc cref="Merge(IEnumerable{PdfDocument}, Stream, PdfMergeOptions?)"/>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static Task MergeAsync(
        IEnumerable<PdfDocument> documents, Stream output, PdfMergeOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= PdfMergeOptions.Default;
        List<PdfDocument> list = ValidateDocuments(documents, output, options, out string version);
        return MergeCoreAsync(list.Select(InputSource.FromDocument), output, options, version, useAsync: true, cancellationToken).AsTask();
    }

    private static void Run(ValueTask task)
    {
        // With useAsync: false every await in the core completes synchronously, so this never blocks on I/O.
        task.AsTask().GetAwaiter().GetResult();
    }

    private static void ValidateStreamArguments(IEnumerable<Stream> inputs, Stream output)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(output);
        EnsureWritable(output);
    }

    /// <summary>
    /// Validates each stream as it is taken from <paramref name="inputs"/>. Lazy, so a stream an iterator disposes once
    /// it is advanced is still open while it is merged.
    /// </summary>
    private static IEnumerable<InputSource> StreamSources(IEnumerable<Stream> inputs, Stream output) =>
        inputs.Select(input => ValidateStream(input, output, nameof(inputs)));

    private static InputSource ValidateStream(Stream input, Stream output, string parameterName)
    {
        if (input is null)
        {
            throw new ArgumentException("The input sequence contains a null stream.", parameterName);
        }

        if (ReferenceEquals(input, output))
        {
            throw new ArgumentException("An input stream cannot also be the output stream.", parameterName);
        }

        return InputSource.FromStream(input);
    }

    private static List<PdfDocument> ValidateDocuments(IEnumerable<PdfDocument> documents, Stream output, PdfMergeOptions options, out string version)
    {
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentNullException.ThrowIfNull(output);
        var list = new List<PdfDocument>();
        long pages = 0;
        version = BaseVersion;
        foreach (PdfDocument document in documents)
        {
            if (document is null)
            {
                throw new ArgumentException("The document sequence contains a null document.", nameof(documents));
            }

            EnsureNotEncrypted(document);
            OptionalContentMerger.Validate(document);
            if (!document.TryGetPages(options.MaxPages, out IReadOnlyList<PdfPage> documentPages) || pages + documentPages.Count > options.MaxPages)
            {
                throw PageLimitExceeded(options);
            }

            pages += documentPages.Count;
            if (IsValidVersion(document.Version) && IsNewerVersion(document.Version, version))
            {
                version = document.Version;
            }

            list.Add(document);
        }

        if (list.Count == 0)
        {
            throw new ArgumentException("At least one input PDF is required.", nameof(documents));
        }

        if (pages == 0)
        {
            throw new ArgumentException("The input documents contain no pages.", nameof(documents));
        }

        EnsureWritable(output);
        return list;
    }

    private static void EnsureWritable(Stream output)
    {
        if (!output.CanWrite)
        {
            throw new ArgumentException("The output stream must be writable.", nameof(output));
        }
    }

    private static async ValueTask MergeCoreAsync(
        IEnumerable<InputSource> inputs, Stream output, PdfMergeOptions options, string headerVersion, bool useAsync, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var io = new MergeOutput(useAsync, cancellationToken);
        PdfWriter? writer = null;
        PdfIndirectReference? pagesRoot = null;
        var kids = new List<PdfObject>();
        var optionalContent = new OptionalContentMerger();
        string version = headerVersion;
        int inputCount = 0;

        using (IEnumerator<InputSource> enumerator = inputs.GetEnumerator())
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!enumerator.MoveNext())
                {
                    break;
                }

                InputSource input = enumerator.Current;
                inputCount++;
                if (writer is null)
                {
                    // Created once the first input is known to be valid, so a rejected first input writes nothing.
                    writer = await io.CreateWriterAsync(output, headerVersion).ConfigureAwait(false);
                    pagesRoot = writer.Allocate();
                }

                await CopyInputAsync(input, writer, pagesRoot!).ConfigureAwait(false);
            }
        }

        if (inputCount == 0)
        {
            throw new ArgumentException("At least one input PDF is required.", nameof(inputs));
        }

        if (kids.Count == 0)
        {
            throw new ArgumentException("The input PDFs contain no pages.", nameof(inputs));
        }

        await FinishOutputAsync(writer!, pagesRoot!).ConfigureAwait(false);

        async ValueTask CopyInputAsync(InputSource input, PdfWriter writer, PdfIndirectReference pagesRoot)
        {
            PdfDocument document = input.Document ?? await io.OpenAsync(input.Stream!, options).ConfigureAwait(false);
            try
            {
                EnsureNotEncrypted(document);
                PdfDictionary? ocProperties = OptionalContentMerger.Validate(document);
                int remaining = options.MaxPages - kids.Count;
                if (!document.TryGetPages(remaining, out IReadOnlyList<PdfPage> pages))
                {
                    throw PageLimitExceeded(options);
                }

                if (pages.Count > 0 && IsValidVersion(document.Version) && IsNewerVersion(document.Version, version))
                {
                    version = document.Version;
                }

                var cloner = new DocumentCloner(document, pages, writer, pagesRoot, io);
                foreach (PdfPage page in pages)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    kids.Add(await cloner.WritePageAsync(page).ConfigureAwait(false));
                }

                if (ocProperties is not null)
                {
                    optionalContent.Add(document, ocProperties, cloner);
                }
            }
            finally
            {
                if (input.Document is null)
                {
                    document.Dispose(); // ours: release its caches and any spill file before the next input is requested
                }
            }
        }

        async ValueTask FinishOutputAsync(PdfWriter writer, PdfIndirectReference pagesRoot)
        {
            await io.WriteAsync(writer, pagesRoot, new PdfDictionary(new List<KeyValuePair<string, PdfObject>>
            {
                new("Type", new PdfName("Pages")),
                new("Kids", new PdfArray(kids)),
                new("Count", new PdfInteger(kids.Count)),
            })).ConfigureAwait(false);

            var catalog = new List<KeyValuePair<string, PdfObject>>
            {
                new("Type", new PdfName("Catalog")),
                new("Pages", pagesRoot),
            };
            if (IsNewerVersion(version, headerVersion))
            {
                catalog.Add(new("Version", new PdfName(version)));
            }

            if (optionalContent.Build() is { } ocProperties)
            {
                catalog.Add(new("OCProperties", ocProperties));
            }

            PdfIndirectReference catalogReference = writer.Allocate();
            await io.WriteAsync(writer, catalogReference, new PdfDictionary(catalog)).ConfigureAwait(false);
            PdfDictionary? info = BuildInfo(options);
            PdfIndirectReference? infoReference = null;
            if (info is not null)
            {
                infoReference = writer.Allocate();
                await io.WriteAsync(writer, infoReference, info).ConfigureAwait(false);
            }

            await io.FinishAsync(writer, catalogReference, infoReference).ConfigureAwait(false);
        }
    }

    private static PdfDictionary? BuildInfo(PdfMergeOptions options)
    {
        var entries = new List<KeyValuePair<string, PdfObject>>();
        AddText(entries, "Title", options.Title);
        AddText(entries, "Author", options.Author);
        AddText(entries, "Subject", options.Subject);
        AddText(entries, "Creator", options.Creator);
        AddText(entries, "Producer", options.Producer);
        if (options.CreationDate is { } date)
        {
            entries.Add(new("CreationDate", new PdfString(System.Text.Encoding.ASCII.GetBytes(PdfDocumentBuilder.FormatDate(date)))));
        }

        return entries.Count == 0 ? null : new PdfDictionary(entries);
    }

    private static void AddText(List<KeyValuePair<string, PdfObject>> entries, string key, string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            entries.Add(new(key, PdfDocumentBuilder.TextString(value)));
        }
    }

    private static void EnsureNotEncrypted(PdfDocument document)
    {
        // Any declared /Encrypt, even one that does not resolve, means the strings and streams may be encrypted.
        if (document.Trailer.Get("Encrypt") is { } encrypt && encrypt is not PdfNull)
        {
            throw new NotSupportedException("Encrypted PDFs cannot be merged.");
        }
    }

    private static ImageCodecException PageLimitExceeded(PdfMergeOptions options) =>
        ImageCodecException.LimitExceeded($"PDF merge: the inputs have more than the {options.MaxPages} page limit");

    /// <summary>True for a well-formed PDF version: <c>1.0</c> to <c>1.7</c>, or <c>2.0</c>.</summary>
    internal static bool IsValidVersion(string version) =>
        version is ['1', '.', >= '0' and <= '7'] or "2.0";

    private static bool IsNewerVersion(string candidate, string current) =>
        double.TryParse(candidate, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double a)
        && double.TryParse(current, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double b)
        && a > b;

    /// <summary>An input: a stream to open (and dispose) or a caller-owned document.</summary>
    private readonly record struct InputSource(Stream? Stream, PdfDocument? Document)
    {
        public static InputSource FromStream(Stream stream) => new(stream, null);

        public static InputSource FromDocument(PdfDocument document) => new(null, document);
    }

    /// <summary>
    /// Performs the merge's I/O either synchronously (<see cref="Merge(IEnumerable{Stream}, Stream, PdfMergeOptions?)"/>:
    /// the returned tasks are already complete) or with asynchronous I/O only (the <c>MergeAsync</c> overloads).
    /// </summary>
    private sealed class MergeOutput(bool useAsync, CancellationToken cancellationToken)
    {
        public ValueTask<PdfWriter> CreateWriterAsync(Stream output, string version) => useAsync
            ? PdfWriter.CreateAsync(output, version, cancellationToken: cancellationToken)
            : ValueTask.FromResult(new PdfWriter(output, version));

        public ValueTask<PdfDocument> OpenAsync(Stream input, PdfMergeOptions options) => useAsync
            ? new ValueTask<PdfDocument>(PdfDocument.OpenStreamingAsync(input, options.OpenOptions, options.MaxInputBytes, cancellationToken))
            : ValueTask.FromResult(PdfDocument.OpenStreaming(input, options.OpenOptions, options.MaxInputBytes));

        public ValueTask WriteAsync(PdfWriter writer, PdfIndirectReference reference, PdfObject value)
        {
            if (useAsync)
            {
                return writer.WriteObjectAsync(reference, value, cancellationToken);
            }

            writer.WriteObject(reference, value);
            return ValueTask.CompletedTask;
        }

        public ValueTask FinishAsync(PdfWriter writer, PdfIndirectReference root, PdfIndirectReference? info)
        {
            if (useAsync)
            {
                return writer.FinishAsync(root, info, cancellationToken);
            }

            writer.Finish(root, info);
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// Copies the pages of one source document, renumbering its objects. Each source object is written at most once
    /// (shared fonts, images and profiles are reused across the document's pages).
    /// </summary>
    private sealed class DocumentCloner
    {
        // Page-level keys that are replaced (inheritable attributes, tree links) or dropped (document-global back-pointers).
        private static readonly HashSet<string> PageKeysNotCopied = new(StringComparer.Ordinal)
        {
            "Type", "Parent", "MediaBox", "CropBox", "Rotate", "Resources", "StructParents", "B",
        };

        private readonly PdfDocument _source;
        private readonly PdfWriter _writer;
        private readonly PdfIndirectReference _pagesRoot;
        private readonly MergeOutput _io;
        // Keyed by number and generation: a stale reference (wrong generation) must not reach the live object's copy.
        private readonly Dictionary<PdfObjectId, PdfIndirectReference> _remap = [];
        private readonly HashSet<PdfDictionary> _pageDictionaries = new(ReferenceEqualityComparer.Instance);
        private PdfDictionary? _currentPage;
        private PdfIndirectReference? _currentPageReference;

        public DocumentCloner(
            PdfDocument source, IReadOnlyList<PdfPage> pages, PdfWriter writer, PdfIndirectReference pagesRoot, MergeOutput io)
        {
            _source = source;
            _writer = writer;
            _pagesRoot = pagesRoot;
            _io = io;
            foreach (PdfPage page in pages)
            {
                _pageDictionaries.Add(page.Dictionary);
            }
        }

        /// <summary>Writes <paramref name="page"/> (and every object it needs that is not written yet); returns its new reference.</summary>
        public async ValueTask<PdfIndirectReference> WritePageAsync(PdfPage page)
        {
            PdfIndirectReference pageReference = _writer.Allocate();
            _currentPage = page.Dictionary;
            _currentPageReference = pageReference;
            try
            {
                var entries = new List<KeyValuePair<string, PdfObject>>
                {
                    new("Type", new PdfName("Page")),
                    new("Parent", _pagesRoot),
                };

                PdfPageInheritance inherited = page.Inherited;
                entries.Add(new("MediaBox", PdfRectangle.TryFromArray(inherited.MediaBox, out PdfRectangle media, _source) && media.Width > 0 && media.Height > 0
                    ? await CloneAsync(inherited.MediaBox!, 1).ConfigureAwait(false)
                    : RectangleArray(page.MediaBox)));

                if (inherited.CropBox is not null && PdfRectangle.TryFromArray(inherited.CropBox, out _, _source))
                {
                    entries.Add(new("CropBox", await CloneAsync(inherited.CropBox, 1).ConfigureAwait(false)));
                }

                if (page.Rotation != 0)
                {
                    entries.Add(new("Rotate", new PdfInteger(page.Rotation)));
                }

                PdfObject resources = inherited.Resources is not null && _source.Resolve(inherited.Resources) is PdfDictionary
                    ? await CloneAsync(inherited.Resources, 1).ConfigureAwait(false)
                    : PdfNull.Instance;
                entries.Add(new("Resources", resources is PdfNull ? new PdfDictionary() : resources));

                foreach ((string key, PdfObject value) in page.Dictionary)
                {
                    if (PageKeysNotCopied.Contains(key))
                    {
                        continue;
                    }

                    PdfObject cloned = await CloneAsync(value, 1).ConfigureAwait(false);
                    if (cloned is not PdfNull)
                    {
                        entries.Add(new(key, cloned));
                    }
                }

                await WriteAsync(pageReference, new PdfDictionary(entries)).ConfigureAwait(false);
                return pageReference;
            }
            finally
            {
                _currentPage = null;
                _currentPageReference = null;
            }
        }

        private static PdfArray RectangleArray(PdfRectangle r) =>
            new(new PdfReal(r.Left), new PdfReal(r.Bottom), new PdfReal(r.Right), new PdfReal(r.Top));

        private ValueTask<PdfObject> CloneAsync(PdfObject value, int depth)
        {
            if (depth > MaxCloneDepth)
            {
                throw new PdfParseException($"The PDF object graph is nested more than {MaxCloneDepth} levels deep and cannot be merged.");
            }

            return value switch
            {
                PdfIndirectReference reference => CloneReferenceAsync(reference, depth),
                PdfArray array => CloneArrayAsync(array, depth),
                PdfDictionary dictionary => CloneDictionaryAsync(dictionary, depth),
                PdfStream => throw new PdfParseException("A stream must be an indirect object."),

                // Names, strings, numbers, booleans and null are immutable and carry no references.
                _ => ValueTask.FromResult(value),
            };
        }

        private async ValueTask<PdfObject> CloneArrayAsync(PdfArray array, int depth)
        {
            var items = new PdfObject[array.Count];
            for (int i = 0; i < items.Length; i++)
            {
                items[i] = await CloneAsync(array[i], depth + 1).ConfigureAwait(false);
            }

            return new PdfArray(items);
        }

        private async ValueTask<PdfObject> CloneDictionaryAsync(PdfDictionary dictionary, int depth, bool isStream = false)
        {
            var entries = new List<KeyValuePair<string, PdfObject>>(dictionary.Count + (isStream ? 1 : 0));
            foreach ((string key, PdfObject value) in dictionary)
            {
                if (isStream && key == "Length")
                {
                    continue; // replaced below; an indirect /Length must not drag a stray object along
                }

                if (!isStream && ((key == "Dest" && IsDroppedDestination(value)) || (key == "A" && IsDroppedGoTo(value))))
                {
                    continue; // its target page is not carried over: drop the link target as a whole, not as [null /Fit]
                }

                PdfObject cloned = await CloneAsync(value, depth + 1).ConfigureAwait(false);
                if (cloned is not PdfNull)
                {
                    entries.Add(new(key, cloned)); // a null entry is equivalent to an absent one (§7.3.7)
                }
            }

            return new PdfDictionary(entries);
        }

        private async ValueTask<PdfObject> CloneReferenceAsync(PdfIndirectReference reference, int depth)
        {
            if (_remap.TryGetValue(reference.Id, out PdfIndirectReference? existing))
            {
                return existing;
            }

            PdfObject target = _source.Resolve(reference);
            switch (target)
            {
                case PdfNull:
                    return PdfNull.Instance;
                case PdfDictionary dictionary when ReferenceEquals(dictionary, _currentPage):
                    return _currentPageReference!;
                case PdfDictionary dictionary when IsStructural(dictionary):
                    // Another page, the page tree or the catalog: pulling it in would drag (part of) the source
                    // document into this page. Not remapped, since a later page may be this one.
                    return PdfNull.Instance;
            }

            // Reserved before the children are copied, so reference cycles end here.
            PdfIndirectReference destination = _writer.Allocate();
            _remap[reference.Id] = destination;

            PdfObject copy;
            if (target is PdfStream stream)
            {
                var dictionary = (PdfDictionary)await CloneDictionaryAsync(stream.Dictionary, depth, isStream: true).ConfigureAwait(false);
                var entries = new List<KeyValuePair<string, PdfObject>>(dictionary) { new("Length", new PdfInteger(stream.RawData.Length)) };
                copy = new PdfStream(new PdfDictionary(entries), stream.RawData); // encoded bytes verbatim
            }
            else
            {
                copy = await CloneAsync(target, depth + 1).ConfigureAwait(false);
            }

            await WriteAsync(destination, copy).ConfigureAwait(false);
            return destination;
        }

        /// <summary>The copy of <paramref name="reference"/> already written for this document, if any.</summary>
        public bool TryGetRemapped(PdfIndirectReference reference, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out PdfIndirectReference? copy) =>
            _remap.TryGetValue(reference.Id, out copy);

        /// <summary>True for an explicit destination (<c>[page /Fit ...]</c>) whose page is not carried over.</summary>
        private bool IsDroppedDestination(PdfObject destination) =>
            _source.Resolve(destination) is PdfArray { Count: > 0 } array && IsDroppedPage(array[0]);

        /// <summary>True for a <c>/GoTo</c> action whose explicit destination's page is not carried over.</summary>
        private bool IsDroppedGoTo(PdfObject action) =>
            _source.Resolve(action) is PdfDictionary dictionary
            && dictionary.IsName("S", "GoTo", _source)
            && dictionary.Get("D") is { } destination
            && IsDroppedDestination(destination);

        private bool IsDroppedPage(PdfObject page)
        {
            if (page is not PdfIndirectReference reference)
            {
                return page is PdfNull;
            }

            if (_remap.ContainsKey(reference.Id))
            {
                return false;
            }

            return _source.Resolve(reference) switch
            {
                PdfNull => true,
                PdfDictionary dictionary when ReferenceEquals(dictionary, _currentPage) => false,
                PdfDictionary dictionary => IsStructural(dictionary),
                _ => false,
            };
        }

        private bool IsStructural(PdfDictionary dictionary) =>
            _pageDictionaries.Contains(dictionary)
            || (dictionary.TryGetName("Type", out PdfName type, _source) && (type.Is("Page") || type.Is("Pages") || type.Is("Catalog")));

        private ValueTask WriteAsync(PdfIndirectReference reference, PdfObject value) => _io.WriteAsync(_writer, reference, value);
    }

    /// <summary>
    /// Collects the optional content groups the copied pages use, and which of them each input hides by default, into
    /// the output catalog's <c>/OCProperties</c>.
    /// </summary>
    private sealed class OptionalContentMerger
    {
        private readonly List<PdfObject> _groups = [];
        private readonly List<PdfObject> _off = [];
        private readonly HashSet<PdfIndirectReference> _seen = [];
        private readonly HashSet<PdfIndirectReference> _seenOff = [];

        /// <summary>Returns the document's <c>/OCProperties</c> (null if it has none), rejecting settings that cannot be merged.</summary>
        /// <exception cref="NotSupportedException">The default configuration's base state is not <c>/ON</c>, or it has <c>/AS</c> rules.</exception>
        public static PdfDictionary? Validate(PdfDocument document)
        {
            if (document.Catalog.Get("OCProperties", document) is not PdfDictionary properties)
            {
                return null;
            }

            if (properties.TryGetDictionary("D", out PdfDictionary config, document))
            {
                if (config.TryGetName("BaseState", out PdfName baseState, document) && !baseState.Is("ON"))
                {
                    throw new NotSupportedException(
                        $"PDFs whose default optional content configuration has /BaseState /{baseState.Value} cannot be merged.");
                }

                if (config.TryGetArray("AS", out PdfArray autoState, document) && autoState.Count > 0)
                {
                    throw new NotSupportedException("PDFs with optional content auto-state (/AS) rules cannot be merged.");
                }
            }

            return properties;
        }

        /// <summary>Adds the groups of <paramref name="document"/> that <paramref name="cloner"/> copied.</summary>
        public void Add(PdfDocument document, PdfDictionary properties, DocumentCloner cloner)
        {
            if (properties.TryGetArray("OCGs", out PdfArray groups, document))
            {
                foreach (PdfObject group in groups)
                {
                    AddGroup(group);
                }
            }

            if (properties.TryGetDictionary("D", out PdfDictionary config, document) && config.TryGetArray("OFF", out PdfArray off, document))
            {
                foreach (PdfObject group in off)
                {
                    if (AddGroup(group) is { } copy && _seenOff.Add(copy))
                    {
                        _off.Add(copy);
                    }
                }
            }

            PdfIndirectReference? AddGroup(PdfObject group)
            {
                // Groups no copied page uses were never written and are left out.
                if (group is not PdfIndirectReference reference || !cloner.TryGetRemapped(reference, out PdfIndirectReference? copy))
                {
                    return null;
                }

                if (_seen.Add(copy))
                {
                    _groups.Add(copy);
                }

                return copy;
            }
        }

        /// <summary>The merged <c>/OCProperties</c>, or null when no copied page uses optional content.</summary>
        public PdfDictionary? Build()
        {
            if (_groups.Count == 0)
            {
                return null;
            }

            var config = new List<KeyValuePair<string, PdfObject>> { new("BaseState", new PdfName("ON")) };
            if (_off.Count > 0)
            {
                config.Add(new("OFF", new PdfArray(_off)));
            }

            return new PdfDictionary(new List<KeyValuePair<string, PdfObject>>
            {
                new("OCGs", new PdfArray(_groups)),
                new("D", new PdfDictionary(config)),
            });
        }
    }
}
