using System.Diagnostics.CodeAnalysis;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;

namespace DocuNet.Core.Codecs;

/// <summary>
/// Explicit, Native-AOT-safe registry of format codecs supporting magic-byte format detection,
/// decoding, encoding, and format-to-format conversion.
/// </summary>
/// <remarks>
/// <para>
/// A registry is meant to be configured once, at startup, and then shared: after the last <see cref="Register"/> call,
/// any number of threads may concurrently call the lookup, <see cref="DetectFormat"/>, decode, encode and convert
/// methods (the built-in codecs are stateless and thread-safe). <see cref="Register"/> itself is not thread-safe and
/// must not run concurrently with any other call on the same registry; to change the codec set of a registry in use,
/// build a new registry and swap the reference.
/// </para>
/// <para>
/// Format detection on a stream reads up to the first 1 KiB, so a PDF whose <c>%PDF-</c> header follows some leading
/// junk within the first kilobyte (as ISO 32000 allows) is still recognized.
/// </para>
/// </remarks>
public sealed class CodecRegistry
{
    /// <summary>
    /// How many leading bytes are read to sniff a stream's format: enough for every magic number, and for a PDF header
    /// anywhere in the first kilobyte, where the specification allows it (and where strict PDF reading looks for it).
    /// </summary>
    private const int HeaderSniffLength = 1024;

    /// <summary>
    /// How many leading bytes the first sniffing pass offers each codec: enough for every fixed-offset magic number, so
    /// a signature at the start of the input takes precedence over a later match anywhere in the sniffed header.
    /// </summary>
    private const int LeadingSignatureLength = 16;

    private readonly List<IFormatCodec> _codecs = [];
    private readonly Dictionary<DocumentFormat, IFormatCodec> _byFormat = [];
    private readonly Dictionary<string, IFormatCodec> _byExtension = new(StringComparer.OrdinalIgnoreCase);

    // The registered codecs, least recently registered first: extension lookups resolve to the latest claimant.
    private readonly List<IFormatCodec> _registrationOrder = [];

    /// <summary>The registered codecs, at most one per <see cref="DocumentFormat"/>, in registration order (the order format sniffing tries them in).</summary>
    public IReadOnlyList<IFormatCodec> Codecs => _codecs;

    /// <summary>
    /// Registers <paramref name="codec"/> for its <see cref="IFormatCodec.Format"/> and file extensions.
    /// </summary>
    /// <remarks>
    /// Registering a codec for a format that already has one replaces the earlier codec everywhere: it keeps the
    /// earlier codec's position in <see cref="Codecs"/> (and so in format sniffing), and is used for decoding, encoding
    /// and extension lookups alike. An extension the replaced codec claimed falls back to the most recently registered
    /// other codec that claims it, or is removed when none does.
    /// </remarks>
    /// <param name="codec">The codec to register.</param>
    /// <returns>This registry, for chaining.</returns>
    public CodecRegistry Register(IFormatCodec codec)
    {
        ArgumentNullException.ThrowIfNull(codec);

        if (_byFormat.TryGetValue(codec.Format, out IFormatCodec? previous))
        {
            // By reference: a codec's own Equals must not make the lookup hit another registered codec.
            _codecs[_codecs.FindIndex(c => ReferenceEquals(c, previous))] = codec;
            _registrationOrder.RemoveAt(_registrationOrder.FindIndex(c => ReferenceEquals(c, previous)));
            _registrationOrder.Add(codec);
            _byFormat[codec.Format] = codec;

            // Rebuilt from scratch, so an extension the replaced codec had taken over falls back to the most recently
            // registered remaining codec that claims it.
            _byExtension.Clear();
            foreach (IFormatCodec registered in _registrationOrder)
            {
                AddExtensions(registered);
            }

            return this;
        }

        _codecs.Add(codec);
        _registrationOrder.Add(codec);
        _byFormat[codec.Format] = codec;
        AddExtensions(codec);
        return this;
    }

    private void AddExtensions(IFormatCodec codec)
    {
        foreach (string ext in codec.FileExtensions)
        {
            string normalized = ext.StartsWith('.') ? ext : "." + ext;
            _byExtension[normalized] = codec;
        }
    }

    /// <summary>Looks up the codec registered for <paramref name="format"/>.</summary>
    /// <param name="format">The format.</param>
    /// <param name="codec">The codec, when one is registered.</param>
    /// <returns>True when a codec is registered for <paramref name="format"/>.</returns>
    public bool TryGetCodec(DocumentFormat format, out IFormatCodec codec) =>
        _byFormat.TryGetValue(format, out codec!);

    /// <summary>Looks up a codec by file extension (case-insensitive), given a path or an extension with or without its dot.</summary>
    /// <param name="filePathOrExtension">A file path (<c>scan.tif</c>) or extension (<c>.tif</c> or <c>tif</c>).</param>
    /// <param name="codec">The codec, when one is registered for the extension.</param>
    /// <returns>True when a codec is registered for the extension.</returns>
    public bool TryGetCodecByExtension(string filePathOrExtension, out IFormatCodec codec)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePathOrExtension);
        string ext = Path.GetExtension(filePathOrExtension);
        if (string.IsNullOrEmpty(ext))
        {
            ext = filePathOrExtension.StartsWith('.') ? filePathOrExtension : "." + filePathOrExtension;
        }

        return _byExtension.TryGetValue(ext, out codec!);
    }

    /// <summary>Sniffs the format from leading file bytes using registered codecs.</summary>
    /// <remarks>
    /// Leading magic numbers win: every codec is first offered only the first <see cref="LeadingSignatureLength"/>
    /// bytes, in registration order, and only when none matches is the whole header offered (so a PDF header after
    /// leading junk is still found, but a PNG whose text chunk happens to contain <c>%PDF-</c> is still a PNG).
    /// </remarks>
    public DocumentFormat DetectFormat(ReadOnlySpan<byte> header) =>
        TryFindDecoder(header, out IFormatCodec? codec) ? codec.Format : DocumentFormat.Unknown;

    /// <summary>
    /// Decodes a document from <paramref name="input"/> by sniffing its magic bytes.
    /// </summary>
    /// <remarks>
    /// Only the first header bytes (up to 1 KiB) are read to select a codec. A seekable stream is rewound to where it
    /// started; a non-seekable stream is handed to the codec wrapped so that the sniffed bytes are replayed
    /// first. The stream is never buffered here, so each codec's own input limits apply to the whole input.
    /// </remarks>
    public Document Decode(Stream input, DecodeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(input);

        long startPos = input.CanSeek ? input.Position : 0;
        byte[] header = new byte[HeaderSniffLength];
        int bytesRead;
        try
        {
            bytesRead = ReadUpTo(input, header);
        }
        catch
        {
            TryRewind(input, startPos);
            throw;
        }

        if (input.CanSeek)
        {
            input.Position = startPos;
        }

        IFormatCodec codec = FindDecoder(header.AsSpan(0, bytesRead));
        if (input.CanSeek)
        {
            return codec.Decode(input, options ?? DecodeOptions.Default);
        }

        using var replay = new PrefixedReadStream(header.AsMemory(0, bytesRead), input);
        return codec.Decode(replay, options ?? DecodeOptions.Default);
    }

    /// <summary>
    /// Asynchronously decodes a document from <paramref name="input"/> by sniffing its magic bytes, reading the stream
    /// with asynchronous I/O only.
    /// </summary>
    /// <remarks>
    /// <para>
    /// As with <see cref="Decode"/>, a seekable stream is rewound after sniffing and a non-seekable one is replayed
    /// through a wrapper; then the selected codec's <see cref="IFormatCodec.DecodeAsync"/> runs. With the built-in
    /// codecs a non-seekable <paramref name="input"/> (an ASP.NET Core request body, a network or pipe stream) is read
    /// with <see cref="Stream.ReadAsync(Memory{byte}, CancellationToken)"/> only, so it works with
    /// <c>AllowSynchronousIO = false</c>.
    /// </para>
    /// <para>
    /// A seekable input is read asynchronously while it is sniffed (and, for the single-image formats, read whole).
    /// The lazily decoded TIFF and PDF codecs read only a <see cref="MemoryStream"/> or <see cref="FileStream"/>
    /// <em>in place</em> (with synchronous positioned reads, when pages are rendered); any other stream, seekable or not
    /// (a cloud blob stream, a seekable async-only stream), is copied asynchronously first, so it is never read
    /// synchronously.
    /// </para>
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async Task<Document> DecodeAsync(Stream input, DecodeOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        cancellationToken.ThrowIfCancellationRequested();

        long startPos = input.CanSeek ? input.Position : 0;
        byte[] header = new byte[HeaderSniffLength];
        int bytesRead;
        try
        {
            bytesRead = await ReadUpToAsync(input, header, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            TryRewind(input, startPos);
            throw;
        }

        if (input.CanSeek)
        {
            input.Position = startPos;
        }

        IFormatCodec codec = FindDecoder(header.AsSpan(0, bytesRead));
        if (input.CanSeek)
        {
            return await codec.DecodeAsync(input, options ?? DecodeOptions.Default, cancellationToken).ConfigureAwait(false);
        }

        // The wrapper only replays the sniffed bytes and forwards reads; it holds no resources, so it need not outlive
        // the decode even when the codec keeps reading the input later (it does not: non-seekable inputs are copied).
        using var replay = new PrefixedReadStream(header.AsMemory(0, bytesRead), input);
        return await codec.DecodeAsync(replay, options ?? DecodeOptions.Default, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the format, page count and first page's size, resolution and pixel format of <paramref name="input"/>
    /// without decoding its pixels.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The format is sniffed as by <see cref="Decode"/>, then the codec's <see cref="IFormatCodec.Identify"/> reads the
    /// headers. Being cheap, this only checks the headers: a file that is identified may still fail to decode.
    /// </para>
    /// <para>
    /// Only the leading signature bytes are read when a codec recognizes them, and up to 1 KiB when none does, so a live
    /// stream that delivers an image's headers and then pauses is not waited on for more.
    /// </para>
    /// <para>
    /// A seekable stream is put back where it started (also on failure), so it can be passed to <see cref="Decode"/>
    /// next. The bytes read from a non-seekable stream are gone.
    /// </para>
    /// </remarks>
    /// <param name="input">The encoded input, read from its current position.</param>
    /// <returns>The document's description.</returns>
    /// <exception cref="NotSupportedException">No registered codec recognizes the input.</exception>
    public DocumentInfo Identify(Stream input)
    {
        ArgumentNullException.ThrowIfNull(input);

        long startPos = input.CanSeek ? input.Position : 0;
        try
        {
            byte[] header = new byte[HeaderSniffLength];
            int bytesRead = ReadUpTo(input, header.AsSpan(0, LeadingSignatureLength));
            if (!TryFindLeadingDecoder(header.AsSpan(0, bytesRead), out IFormatCodec? codec))
            {
                bytesRead += ReadUpTo(input, header.AsSpan(bytesRead));
                codec = FindDecoder(header.AsSpan(0, bytesRead));
            }

            if (input.CanSeek)
            {
                input.Position = startPos;
                return codec.Identify(input);
            }

            using var replay = new PrefixedReadStream(header.AsMemory(0, bytesRead), input);
            return codec.Identify(replay);
        }
        finally
        {
            TryRewind(input, startPos);
        }
    }

    /// <summary>
    /// Asynchronous counterpart of <see cref="Identify"/>: reads the format, page count and first page's size, resolution
    /// and pixel format of <paramref name="input"/> without decoding its pixels, with asynchronous I/O only.
    /// </summary>
    /// <remarks>
    /// The single-image formats read just the headers of any stream; a GIF is walked to its end to count the frames. TIFF and PDF need random access, so they read only a
    /// <see cref="MemoryStream"/> or <see cref="FileStream"/> in place and copy any other stream first, as described for
    /// <see cref="DecodeAsync"/>; nothing is decoded from that copy, and it is deleted before this method returns. A
    /// seekable stream is put back where it started (also on failure or cancellation).
    /// </remarks>
    /// <param name="input">The encoded input, read from its current position.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The document's description.</returns>
    /// <exception cref="NotSupportedException">No registered codec recognizes the input.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async Task<DocumentInfo> IdentifyAsync(Stream input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        cancellationToken.ThrowIfCancellationRequested();

        long startPos = input.CanSeek ? input.Position : 0;
        try
        {
            byte[] header = new byte[HeaderSniffLength];
            int bytesRead = await ReadUpToAsync(input, header.AsMemory(0, LeadingSignatureLength), cancellationToken).ConfigureAwait(false);
            if (!TryFindLeadingDecoder(header.AsSpan(0, bytesRead), out IFormatCodec? codec))
            {
                bytesRead += await ReadUpToAsync(input, header.AsMemory(bytesRead), cancellationToken).ConfigureAwait(false);
                codec = FindDecoder(header.AsSpan(0, bytesRead));
            }

            if (input.CanSeek)
            {
                input.Position = startPos;
                return await codec.IdentifyAsync(input, cancellationToken).ConfigureAwait(false);
            }

            using var replay = new PrefixedReadStream(header.AsMemory(0, bytesRead), input);
            return await codec.IdentifyAsync(replay, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            TryRewind(input, startPos);
        }
    }

    /// <summary>
    /// Asynchronously encodes a <see cref="Document"/> into the requested <paramref name="targetFormat"/>, writing
    /// <paramref name="output"/> with asynchronous I/O only (for the built-in codecs).
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async Task EncodeAsync(
        Document document,
        DocumentFormat targetFormat,
        Stream output,
        EncodeOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(output);
        IFormatCodec codec = FindEncoder(targetFormat);
        cancellationToken.ThrowIfCancellationRequested();
        await codec.EncodeAsync(document, output, options ?? EncodeOptions.Default, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asynchronous one-step conversion from any registered readable format to any registered writable format: the
    /// counterpart of <see cref="Convert"/> for streams that only allow asynchronous I/O.
    /// </summary>
    /// <remarks>
    /// The intermediate document is disposed when the conversion ends (successfully, faulted or cancelled), which also
    /// deletes any temporary copy of a non-seekable input. See <see cref="DecodeAsync"/> for how inputs are read.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="input"/> and <paramref name="output"/> are the same stream.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async Task ConvertAsync(
        Stream input,
        Stream output,
        DocumentFormat targetFormat,
        DecodeOptions? decodeOptions = null,
        EncodeOptions? encodeOptions = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        if (ReferenceEquals(input, output))
        {
            throw new ArgumentException("Input and output streams must be distinct.", nameof(output));
        }

        using Document doc = await DecodeAsync(input, decodeOptions, cancellationToken).ConfigureAwait(false);
        await EncodeAsync(doc, targetFormat, output, encodeOptions, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Encodes a <see cref="Document"/> into the requested <paramref name="targetFormat"/>.</summary>
    public void Encode(Document document, DocumentFormat targetFormat, Stream output, EncodeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(output);

        FindEncoder(targetFormat).Encode(document, output, options ?? EncodeOptions.Default);
    }

    /// <summary>One-step conversion from any registered readable format to any registered writable format.</summary>
    public void Convert(
        Stream input,
        Stream output,
        DocumentFormat targetFormat,
        DecodeOptions? decodeOptions = null,
        EncodeOptions? encodeOptions = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        if (ReferenceEquals(input, output))
        {
            throw new ArgumentException("Input and output streams must be distinct.", nameof(output));
        }

        using Document doc = Decode(input, decodeOptions);
        Encode(doc, targetFormat, output, encodeOptions);
    }

    /// <summary>
    /// Encodes every page of <paramref name="document"/> as a separate single-page document in
    /// <paramref name="targetFormat"/>, one output stream per page: the way to turn a multi-page TIFF or PDF into one
    /// PNG (or any other single-image format) per page without losing pages 2..N.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Pages are encoded in order. For page <c>i</c> (0-based), <paramref name="pageOutputFactory"/> is called with
    /// <c>i</c> to open its output; the page is wrapped in a single-page <see cref="Document"/> (keeping
    /// <see cref="Document.SourceFormat"/> and <see cref="Document.Animation"/>) and encoded by the target codec. Lazily
    /// decoded pages are rendered one at a time, so memory stays bounded by one page.
    /// </para>
    /// <para>
    /// Unless <paramref name="leaveOpen"/> is true, each stream the factory returned is disposed as soon as its page is
    /// written, also when encoding that page fails. A failure stops at the failing page; the pages before it are
    /// already written.
    /// </para>
    /// </remarks>
    /// <param name="document">The document whose pages are encoded. It is not disposed.</param>
    /// <param name="targetFormat">The format of every page output.</param>
    /// <param name="pageOutputFactory">Opens the output stream of the page with the given 0-based index.</param>
    /// <param name="options">Encoder options applied to every page.</param>
    /// <param name="leaveOpen">True to leave the page streams open; false (the default) to dispose each after its page.</param>
    /// <returns>The number of pages encoded.</returns>
    /// <exception cref="NotSupportedException">No codec that can encode <paramref name="targetFormat"/> is registered.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="pageOutputFactory"/> returned null.</exception>
    public int EncodePages(
        Document document,
        DocumentFormat targetFormat,
        Func<int, Stream> pageOutputFactory,
        EncodeOptions? options = null,
        bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(pageOutputFactory);
        IFormatCodec codec = FindEncoder(targetFormat);
        options ??= EncodeOptions.Default;

        int pageCount = document.PageCount;
        for (int i = 0; i < pageCount; i++)
        {
            Stream output = OpenPageOutput(pageOutputFactory, i);
            try
            {
                codec.Encode(SinglePage(document, i), output, options);
            }
            finally
            {
                if (!leaveOpen)
                {
                    output.Dispose();
                }
            }
        }

        return pageCount;
    }

    /// <summary>
    /// Asynchronous counterpart of <see cref="EncodePages"/>: every page is written with the target codec's
    /// <see cref="IFormatCodec.EncodeAsync"/> (asynchronous writes only, for the built-in codecs) and, unless
    /// <paramref name="leaveOpen"/>, each page stream is disposed with <see cref="Stream.DisposeAsync"/> as soon as its
    /// page is written, also on failure or cancellation. Cancellation is checked before each page.
    /// </summary>
    /// <param name="document">The document whose pages are encoded. It is not disposed.</param>
    /// <param name="targetFormat">The format of every page output.</param>
    /// <param name="pageOutputFactory">Opens the output stream of the page with the given 0-based index.</param>
    /// <param name="options">Encoder options applied to every page.</param>
    /// <param name="leaveOpen">True to leave the page streams open; false (the default) to dispose each after its page.</param>
    /// <param name="cancellationToken">Cancels the remaining pages.</param>
    /// <returns>The number of pages encoded.</returns>
    /// <exception cref="NotSupportedException">No codec that can encode <paramref name="targetFormat"/> is registered.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="pageOutputFactory"/> returned null.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async Task<int> EncodePagesAsync(
        Document document,
        DocumentFormat targetFormat,
        Func<int, Stream> pageOutputFactory,
        EncodeOptions? options = null,
        bool leaveOpen = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(pageOutputFactory);
        IFormatCodec codec = FindEncoder(targetFormat);
        options ??= EncodeOptions.Default;

        int pageCount = document.PageCount;
        for (int i = 0; i < pageCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Stream output = OpenPageOutput(pageOutputFactory, i);
            try
            {
                await codec.EncodeAsync(SinglePage(document, i), output, options, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (!leaveOpen)
                {
                    await output.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        return pageCount;
    }

    /// <summary>
    /// One-step page-by-page conversion: decodes <paramref name="input"/> (sniffing its format) and encodes each page
    /// into its own output in <paramref name="targetFormat"/>, as <see cref="EncodePages"/> does. For example, a
    /// multi-page TIFF becomes one PNG per page.
    /// </summary>
    /// <remarks>
    /// The target codec is checked before <paramref name="input"/> is read. The intermediate document is disposed when
    /// the conversion ends, also on failure. Use <see cref="DecodeOptions.StartPage"/> and
    /// <see cref="DecodeOptions.PageCount"/> to convert a range of pages; the factory then receives indices relative to
    /// the first decoded page.
    /// </remarks>
    /// <param name="input">The document to convert.</param>
    /// <param name="targetFormat">The format of every page output.</param>
    /// <param name="pageOutputFactory">Opens the output stream of the page with the given 0-based index.</param>
    /// <param name="decodeOptions">Decoder options.</param>
    /// <param name="encodeOptions">Encoder options applied to every page.</param>
    /// <param name="leaveOpen">True to leave the page streams open; false (the default) to dispose each after its page.</param>
    /// <returns>The number of pages converted.</returns>
    /// <exception cref="NotSupportedException">The input format is not recognised, or no codec can encode <paramref name="targetFormat"/>.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="pageOutputFactory"/> returned null.</exception>
    /// <exception cref="ArgumentException"><paramref name="pageOutputFactory"/> returned <paramref name="input"/> (which is then neither written nor disposed).</exception>
    public int ConvertPages(
        Stream input,
        DocumentFormat targetFormat,
        Func<int, Stream> pageOutputFactory,
        DecodeOptions? decodeOptions = null,
        EncodeOptions? encodeOptions = null,
        bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(pageOutputFactory);
        FindEncoder(targetFormat);

        using Document doc = Decode(input, decodeOptions);
        return EncodePages(doc, targetFormat, DistinctPageOutputs(input, pageOutputFactory), encodeOptions, leaveOpen);
    }

    /// <summary>
    /// Asynchronous counterpart of <see cref="ConvertPages"/>: the input is decoded as by <see cref="DecodeAsync"/> and
    /// the pages written as by <see cref="EncodePagesAsync"/>, with asynchronous I/O only on caller streams (for the
    /// built-in codecs).
    /// </summary>
    /// <param name="input">The document to convert.</param>
    /// <param name="targetFormat">The format of every page output.</param>
    /// <param name="pageOutputFactory">Opens the output stream of the page with the given 0-based index.</param>
    /// <param name="decodeOptions">Decoder options.</param>
    /// <param name="encodeOptions">Encoder options applied to every page.</param>
    /// <param name="leaveOpen">True to leave the page streams open; false (the default) to dispose each after its page.</param>
    /// <param name="cancellationToken">Cancels the conversion.</param>
    /// <returns>The number of pages converted.</returns>
    /// <exception cref="NotSupportedException">The input format is not recognised, or no codec can encode <paramref name="targetFormat"/>.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="pageOutputFactory"/> returned null.</exception>
    /// <exception cref="ArgumentException"><paramref name="pageOutputFactory"/> returned <paramref name="input"/> (which is then neither written nor disposed).</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async Task<int> ConvertPagesAsync(
        Stream input,
        DocumentFormat targetFormat,
        Func<int, Stream> pageOutputFactory,
        DecodeOptions? decodeOptions = null,
        EncodeOptions? encodeOptions = null,
        bool leaveOpen = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(pageOutputFactory);
        FindEncoder(targetFormat);

        using Document doc = await DecodeAsync(input, decodeOptions, cancellationToken).ConfigureAwait(false);
        return await EncodePagesAsync(doc, targetFormat, DistinctPageOutputs(input, pageOutputFactory), encodeOptions, leaveOpen, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Rotates every page of a document clockwise by <paramref name="angle"/> and writes it back in the
    /// <em>same</em> format it was read in (a TIFF stays a TIFF, a PNG a PNG), without going through another format.
    /// </summary>
    /// <remarks>
    /// The input format is sniffed as by <see cref="Decode"/>; the pages are rotated with
    /// <see cref="Document.Rotate(RotationAngle)"/> and encoded by the codec registered for
    /// <see cref="Document.SourceFormat"/> (with its own encoder settings, such as a <c>TiffCodec</c>'s compression).
    /// Raster pages are re-encoded losslessly by the lossless formats (PNG, TIFF, BMP); JPEG is re-encoded. Lazily
    /// decoded pages (TIFF, PDF) are rendered and rotated one at a time while the decoded document stays open.
    /// </remarks>
    /// <param name="input">The document to rotate.</param>
    /// <param name="output">Receives the rotated document. Must not be <paramref name="input"/>.</param>
    /// <param name="angle">The clockwise rotation.</param>
    /// <param name="decodeOptions">Decoder options (a page range keeps only those pages).</param>
    /// <param name="encodeOptions">Encoder options.</param>
    /// <exception cref="ArgumentException"><paramref name="input"/> and <paramref name="output"/> are the same stream, or <paramref name="output"/> is not writable.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="angle"/> is not a defined <see cref="RotationAngle"/>.</exception>
    /// <exception cref="NotSupportedException">The input format is not recognised, or its codec cannot encode.</exception>
    public void Rotate(
        Stream input,
        Stream output,
        RotationAngle angle,
        DecodeOptions? decodeOptions = null,
        EncodeOptions? encodeOptions = null)
    {
        CheckRotateArguments(input, output, angle);

        // The source document owns the backing resource the rotated document's lazy pages read from: it stays open
        // until the rotated document is fully encoded.
        using Document doc = Decode(input, decodeOptions);
        IFormatCodec codec = FindEncoder(doc.SourceFormat);
        using Document rotated = doc.Rotate(angle);
        codec.Encode(rotated, output, encodeOptions ?? EncodeOptions.Default);
    }

    /// <summary>
    /// Asynchronous counterpart of <see cref="Rotate"/>: decodes as by <see cref="DecodeAsync"/> and encodes with the
    /// source format codec's <see cref="IFormatCodec.EncodeAsync"/>, with asynchronous I/O only on caller streams (for
    /// the built-in codecs).
    /// </summary>
    /// <param name="input">The document to rotate.</param>
    /// <param name="output">Receives the rotated document. Must not be <paramref name="input"/>.</param>
    /// <param name="angle">The clockwise rotation.</param>
    /// <param name="decodeOptions">Decoder options.</param>
    /// <param name="encodeOptions">Encoder options.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <exception cref="ArgumentException"><paramref name="input"/> and <paramref name="output"/> are the same stream, or <paramref name="output"/> is not writable.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="angle"/> is not a defined <see cref="RotationAngle"/>.</exception>
    /// <exception cref="NotSupportedException">The input format is not recognised, or its codec cannot encode.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async Task RotateAsync(
        Stream input,
        Stream output,
        RotationAngle angle,
        DecodeOptions? decodeOptions = null,
        EncodeOptions? encodeOptions = null,
        CancellationToken cancellationToken = default)
    {
        CheckRotateArguments(input, output, angle);

        using Document doc = await DecodeAsync(input, decodeOptions, cancellationToken).ConfigureAwait(false);
        IFormatCodec codec = FindEncoder(doc.SourceFormat);
        using Document rotated = doc.Rotate(angle);
        cancellationToken.ThrowIfCancellationRequested();
        await codec.EncodeAsync(rotated, output, encodeOptions ?? EncodeOptions.Default, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Rotates only the page at <paramref name="pageIndex"/> clockwise by <paramref name="angle"/> and writes the whole
    /// document back in the same format it was read in, as <see cref="Rotate"/> does; the other pages are re-encoded
    /// unrotated.
    /// </summary>
    /// <param name="input">The document.</param>
    /// <param name="output">Receives the document with the page rotated. Must not be <paramref name="input"/>.</param>
    /// <param name="pageIndex">The 0-based index of the page to rotate, among the decoded pages.</param>
    /// <param name="angle">The clockwise rotation.</param>
    /// <param name="decodeOptions">Decoder options.</param>
    /// <param name="encodeOptions">Encoder options.</param>
    /// <exception cref="ArgumentException"><paramref name="input"/> and <paramref name="output"/> are the same stream, or <paramref name="output"/> is not writable.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="pageIndex"/> is negative or not below the decoded page count, or <paramref name="angle"/> is
    /// not a defined <see cref="RotationAngle"/>.
    /// </exception>
    /// <exception cref="NotSupportedException">The input format is not recognised, or its codec cannot encode.</exception>
    public void RotatePage(
        Stream input,
        Stream output,
        int pageIndex,
        RotationAngle angle,
        DecodeOptions? decodeOptions = null,
        EncodeOptions? encodeOptions = null)
    {
        CheckRotateArguments(input, output, angle);
        ArgumentOutOfRangeException.ThrowIfNegative(pageIndex);

        using Document doc = Decode(input, decodeOptions);
        IFormatCodec codec = FindEncoder(doc.SourceFormat);
        using Document rotated = doc.RotatePage(pageIndex, angle);
        codec.Encode(rotated, output, encodeOptions ?? EncodeOptions.Default);
    }

    /// <summary>Asynchronous counterpart of <see cref="RotatePage"/> (see <see cref="RotateAsync"/>).</summary>
    /// <param name="input">The document.</param>
    /// <param name="output">Receives the document with the page rotated. Must not be <paramref name="input"/>.</param>
    /// <param name="pageIndex">The 0-based index of the page to rotate, among the decoded pages.</param>
    /// <param name="angle">The clockwise rotation.</param>
    /// <param name="decodeOptions">Decoder options.</param>
    /// <param name="encodeOptions">Encoder options.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <exception cref="ArgumentException"><paramref name="input"/> and <paramref name="output"/> are the same stream, or <paramref name="output"/> is not writable.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="pageIndex"/> is negative or not below the decoded page count, or <paramref name="angle"/> is
    /// not a defined <see cref="RotationAngle"/>.
    /// </exception>
    /// <exception cref="NotSupportedException">The input format is not recognised, or its codec cannot encode.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async Task RotatePageAsync(
        Stream input,
        Stream output,
        int pageIndex,
        RotationAngle angle,
        DecodeOptions? decodeOptions = null,
        EncodeOptions? encodeOptions = null,
        CancellationToken cancellationToken = default)
    {
        CheckRotateArguments(input, output, angle);
        ArgumentOutOfRangeException.ThrowIfNegative(pageIndex);

        using Document doc = await DecodeAsync(input, decodeOptions, cancellationToken).ConfigureAwait(false);
        IFormatCodec codec = FindEncoder(doc.SourceFormat);
        using Document rotated = doc.RotatePage(pageIndex, angle);
        cancellationToken.ThrowIfCancellationRequested();
        await codec.EncodeAsync(rotated, output, encodeOptions ?? EncodeOptions.Default, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Mirrors every page of a document along <paramref name="mode"/> and writes it back in the same format it was read
    /// in, as <see cref="Rotate"/> does for rotations.
    /// </summary>
    /// <remarks>
    /// The pages are flipped with <see cref="Document.Flip(FlipMode)"/> and encoded by the codec registered for
    /// <see cref="Document.SourceFormat"/>; lazily decoded pages are rendered and flipped one at a time.
    /// </remarks>
    /// <param name="input">The document to flip.</param>
    /// <param name="output">Receives the flipped document. Must not be <paramref name="input"/>.</param>
    /// <param name="mode">The mirror axis.</param>
    /// <param name="decodeOptions">Decoder options (a page range keeps only those pages).</param>
    /// <param name="encodeOptions">Encoder options.</param>
    /// <exception cref="ArgumentException"><paramref name="input"/> and <paramref name="output"/> are the same stream, or <paramref name="output"/> is not writable.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode"/> is not a defined <see cref="FlipMode"/>.</exception>
    /// <exception cref="NotSupportedException">The input format is not recognised, or its codec cannot encode.</exception>
    public void Flip(
        Stream input,
        Stream output,
        FlipMode mode,
        DecodeOptions? decodeOptions = null,
        EncodeOptions? encodeOptions = null)
    {
        CheckRotateArguments(input, output, RotationAngle.None);
        FlipModeHelpers.ThrowIfUndefined(mode);
        Reencode(input, output, doc => doc.Flip(mode), decodeOptions, encodeOptions);
    }

    /// <summary>Asynchronous counterpart of <see cref="Flip"/> (see <see cref="RotateAsync"/>).</summary>
    /// <param name="input">The document to flip.</param>
    /// <param name="output">Receives the flipped document. Must not be <paramref name="input"/>.</param>
    /// <param name="mode">The mirror axis.</param>
    /// <param name="decodeOptions">Decoder options.</param>
    /// <param name="encodeOptions">Encoder options.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <exception cref="ArgumentException"><paramref name="input"/> and <paramref name="output"/> are the same stream, or <paramref name="output"/> is not writable.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode"/> is not a defined <see cref="FlipMode"/>.</exception>
    /// <exception cref="NotSupportedException">The input format is not recognised, or its codec cannot encode.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public Task FlipAsync(
        Stream input,
        Stream output,
        FlipMode mode,
        DecodeOptions? decodeOptions = null,
        EncodeOptions? encodeOptions = null,
        CancellationToken cancellationToken = default)
    {
        CheckRotateArguments(input, output, RotationAngle.None);
        FlipModeHelpers.ThrowIfUndefined(mode);
        return ReencodeAsync(input, output, doc => doc.Flip(mode), decodeOptions, encodeOptions, cancellationToken);
    }

    /// <summary>
    /// Stores every page of a document upright according to its EXIF orientation (see <see cref="Document.AutoOrient"/>)
    /// and writes it back in the same format it was read in, with the orientation reset to 1, so that the output
    /// displays the same in viewers that honor the orientation and in those that ignore it.
    /// </summary>
    /// <remarks>
    /// The orientation comes from a JPEG <c>APP1</c> EXIF segment, a PNG <c>eXIf</c> chunk or a TIFF
    /// <c>Orientation</c> tag; pages without one are re-encoded unchanged. Lazily decoded pages are rendered and
    /// reoriented one at a time.
    /// </remarks>
    /// <param name="input">The document to reorient.</param>
    /// <param name="output">Receives the upright document. Must not be <paramref name="input"/>.</param>
    /// <param name="decodeOptions">Decoder options (a page range keeps only those pages).</param>
    /// <param name="encodeOptions">Encoder options.</param>
    /// <exception cref="ArgumentException"><paramref name="input"/> and <paramref name="output"/> are the same stream, or <paramref name="output"/> is not writable.</exception>
    /// <exception cref="NotSupportedException">The input format is not recognised, or its codec cannot encode.</exception>
    public void AutoOrient(
        Stream input,
        Stream output,
        DecodeOptions? decodeOptions = null,
        EncodeOptions? encodeOptions = null)
    {
        CheckRotateArguments(input, output, RotationAngle.None);
        Reencode(input, output, doc => doc.AutoOrient(), decodeOptions, encodeOptions);
    }

    /// <summary>Asynchronous counterpart of <see cref="AutoOrient"/> (see <see cref="RotateAsync"/>).</summary>
    /// <param name="input">The document to reorient.</param>
    /// <param name="output">Receives the upright document. Must not be <paramref name="input"/>.</param>
    /// <param name="decodeOptions">Decoder options.</param>
    /// <param name="encodeOptions">Encoder options.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <exception cref="ArgumentException"><paramref name="input"/> and <paramref name="output"/> are the same stream, or <paramref name="output"/> is not writable.</exception>
    /// <exception cref="NotSupportedException">The input format is not recognised, or its codec cannot encode.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public Task AutoOrientAsync(
        Stream input,
        Stream output,
        DecodeOptions? decodeOptions = null,
        EncodeOptions? encodeOptions = null,
        CancellationToken cancellationToken = default)
    {
        CheckRotateArguments(input, output, RotationAngle.None);
        return ReencodeAsync(input, output, doc => doc.AutoOrient(), decodeOptions, encodeOptions, cancellationToken);
    }

    /// <summary>Decodes <paramref name="input"/>, maps the document and encodes it in its source format.</summary>
    private void Reencode(
        Stream input, Stream output, Func<Document, Document> map, DecodeOptions? decodeOptions, EncodeOptions? encodeOptions)
    {
        // The source document owns the backing resource the mapped document's lazy pages read from: it stays open
        // until the mapped document is fully encoded.
        using Document doc = Decode(input, decodeOptions);
        IFormatCodec codec = FindEncoder(doc.SourceFormat);
        using Document mapped = map(doc);
        codec.Encode(mapped, output, encodeOptions ?? EncodeOptions.Default);
    }

    private async Task ReencodeAsync(
        Stream input,
        Stream output,
        Func<Document, Document> map,
        DecodeOptions? decodeOptions,
        EncodeOptions? encodeOptions,
        CancellationToken cancellationToken)
    {
        using Document doc = await DecodeAsync(input, decodeOptions, cancellationToken).ConfigureAwait(false);
        IFormatCodec codec = FindEncoder(doc.SourceFormat);
        using Document mapped = map(doc);
        cancellationToken.ThrowIfCancellationRequested();
        await codec.EncodeAsync(mapped, output, encodeOptions ?? EncodeOptions.Default, cancellationToken).ConfigureAwait(false);
    }

    private static void CheckRotateArguments(Stream input, Stream output, RotationAngle angle)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        if (ReferenceEquals(input, output))
        {
            throw new ArgumentException("Input and output streams must be distinct.", nameof(output));
        }

        if (!output.CanWrite)
        {
            throw new ArgumentException("Output stream must be writable.", nameof(output));
        }

        RotationAngleHelpers.ThrowIfUndefined(angle);
    }

    /// <summary>
    /// Wraps a conversion's page output factory so that a page stream that is the conversion's own input is rejected
    /// before anything is written to it or it is disposed.
    /// </summary>
    private static Func<int, Stream> DistinctPageOutputs(Stream input, Func<int, Stream> pageOutputFactory) =>
        pageIndex => OpenDistinctPageOutput(input, pageOutputFactory, pageIndex);

    private static Stream OpenDistinctPageOutput(Stream input, Func<int, Stream> pageOutputFactory, int pageIndex)
    {
        Stream output = OpenPageOutput(pageOutputFactory, pageIndex);
        return ReferenceEquals(output, input)
            ? throw new ArgumentException("Input and output streams must be distinct.", nameof(pageOutputFactory))
            : output;
    }

    private static Stream OpenPageOutput(Func<int, Stream> pageOutputFactory, int pageIndex) =>
        pageOutputFactory(pageIndex)
        ?? throw new InvalidOperationException($"The page output factory returned null for page {pageIndex}.");

    /// <summary>A document holding only page <paramref name="pageIndex"/> of <paramref name="document"/> (no backing resource of its own).</summary>
    private static Document SinglePage(Document document, int pageIndex) =>
        new([document.Pages[pageIndex]], document.SourceFormat, backingResource: null, document.Animation);

    private IFormatCodec FindDecoder(ReadOnlySpan<byte> header) =>
        TryFindDecoder(header, out IFormatCodec? codec)
            ? codec
            : throw new NotSupportedException("Unable to detect a registered codec for the provided input stream.");

    /// <summary>
    /// Two-pass sniffing: first the leading signature bytes only (so a magic number at offset 0 always wins, whatever
    /// the registration order), then, when no codec claimed those, the whole header (for formats such as PDF whose
    /// header may follow leading junk).
    /// </summary>
    private bool TryFindDecoder(ReadOnlySpan<byte> header, [NotNullWhen(true)] out IFormatCodec? codec)
    {
        if (TryFindLeadingDecoder(header, out codec))
        {
            return true;
        }

        foreach (IFormatCodec candidate in _codecs)
        {
            if ((header.Length > LeadingSignatureLength || candidate is ILeadingSignatureCodec)
                && candidate.CanDecode(header))
            {
                codec = candidate;
                return true;
            }
        }

        codec = null;
        return false;
    }

    /// <summary>The first sniffing pass: finds the codec that claims the first <see cref="LeadingSignatureLength"/> bytes.</summary>
    private bool TryFindLeadingDecoder(ReadOnlySpan<byte> header, [NotNullWhen(true)] out IFormatCodec? codec)
    {
        ReadOnlySpan<byte> leading = header[..Math.Min(LeadingSignatureLength, header.Length)];
        foreach (IFormatCodec candidate in _codecs)
        {
            bool matched = candidate is ILeadingSignatureCodec leadingCodec
                ? leadingCodec.CanDecodeLeading(leading)
                : candidate.CanDecode(leading);
            if (matched)
            {
                codec = candidate;
                return true;
            }
        }

        codec = null;
        return false;
    }

    private IFormatCodec FindEncoder(DocumentFormat targetFormat)
    {
        if (!_byFormat.TryGetValue(targetFormat, out IFormatCodec? codec))
        {
            throw new NotSupportedException($"No codec is registered for format '{targetFormat}'.");
        }

        if (!codec.CanEncode)
        {
            throw new NotSupportedException($"The registered codec for '{targetFormat}' does not support encoding.");
        }

        return codec;
    }

    /// <summary>
    /// Puts a seekable <paramref name="input"/> back where it started, so the caller can retry or read it otherwise, after a
    /// sniff that failed or was cancelled, or after identifying it. Best effort: a stream that cannot be repositioned (it was closed, say) is
    /// left alone, so the original exception is the one that propagates.
    /// </summary>
    private static void TryRewind(Stream input, long startPos)
    {
        try
        {
            if (input.CanSeek)
            {
                input.Position = startPos;
            }
        }
#pragma warning disable CA1031 // the sniff's own exception is rethrown by the caller; this one must not replace it
        catch (Exception)
#pragma warning restore CA1031
        {
            // Ignored: see the summary.
        }
    }

    private static async ValueTask<int> ReadUpToAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        int totalRead = 0;
        while (totalRead < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer[totalRead..], cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
        }

        return totalRead;
    }

    private static int ReadUpTo(Stream stream, Span<byte> buffer)
    {
        int totalRead = 0;
        while (totalRead < buffer.Length)
        {
            int read = stream.Read(buffer[totalRead..]);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
        }

        return totalRead;
    }
}
