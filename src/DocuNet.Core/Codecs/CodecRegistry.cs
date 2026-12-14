using System.Diagnostics.CodeAnalysis;
using DocuNet.Core.Documents;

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
        ReadOnlySpan<byte> leading = header[..Math.Min(LeadingSignatureLength, header.Length)];
        foreach (IFormatCodec candidate in _codecs)
        {
            bool matched = candidate is ILeadingSignatureCodec leadingCodec
                ? leadingCodec.CanDecodeLeading(header)
                : candidate.CanDecode(leading);
            if (matched)
            {
                codec = candidate;
                return true;
            }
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
    /// After a sniff that failed or was cancelled, puts a seekable <paramref name="input"/> back where it started, so the
    /// caller can retry or read it otherwise. Best effort: a stream that cannot be repositioned (it was closed, say) is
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
