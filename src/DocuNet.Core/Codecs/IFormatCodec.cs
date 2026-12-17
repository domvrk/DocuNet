using DocuNet.Core.Documents;

namespace DocuNet.Core.Codecs;

/// <summary>
/// Contract implemented by every file format codec (PDF, PNG, JPEG, TIFF, etc.).
/// Codecs are registered explicitly in <see cref="CodecRegistry"/> so everything
/// remains 100% Native AOT compatible with zero reflection.
/// </summary>
public interface IFormatCodec
{
    /// <summary>The format this codec reads and (when <see cref="CanEncode"/>) writes.</summary>
    DocumentFormat Format { get; }

    /// <summary>Canonical lowercase file extensions (including leading dot, e.g. ".pdf", ".tif", ".tiff").</summary>
    IReadOnlyList<string> FileExtensions { get; }

    /// <summary>True when <see cref="Encode"/> is supported.</summary>
    bool CanEncode { get; }

    /// <summary>
    /// Fast magic-byte signature check against the first few bytes of a file/stream.
    /// </summary>
    bool CanDecode(ReadOnlySpan<byte> header);

    /// <summary>Decodes a document from <paramref name="input"/>, starting at its current position.</summary>
    /// <param name="input">The encoded input.</param>
    /// <param name="options">The page range to decode (default all pages).</param>
    /// <returns>The decoded document; dispose it to release any resource its lazily decoded pages read from.</returns>
    Document Decode(Stream input, DecodeOptions? options = null);

    /// <summary>Encodes <paramref name="document"/> to <paramref name="output"/>.</summary>
    /// <remarks>
    /// Single-image formats (PNG, JPEG, BMP) write only the first page of a multi-page document; multi-page formats
    /// (PDF, TIFF, and GIF as an animation) write every page.
    /// </remarks>
    /// <param name="document">The document to encode.</param>
    /// <param name="output">The output stream, written from its current position.</param>
    /// <param name="options">Render DPI for vector pages and lossy quality (default <see cref="EncodeOptions.Default"/>).</param>
    void Encode(Document document, Stream output, EncodeOptions? options = null);

    /// <summary>
    /// Reads the format, page count and first page's size, resolution and pixel format from <paramref name="input"/>,
    /// starting at its current position.
    /// </summary>
    /// <remarks>
    /// The default implementation, kept for codecs written before this method was added, decodes the whole document with
    /// <see cref="Decode"/> and describes the result. The built-in codecs override it to read only the headers, without
    /// decompressing any pixel data; a file they identify may therefore still fail to decode. Where a seekable
    /// <paramref name="input"/> is left is unspecified (<see cref="CodecRegistry.Identify"/> rewinds it).
    /// </remarks>
    /// <param name="input">The encoded input.</param>
    /// <returns>The document's description.</returns>
    DocumentInfo Identify(Stream input)
    {
        using Document document = Decode(input);
        return DocumentInfo.FromDocument(document, Format);
    }

    /// <summary>
    /// Asynchronously decodes a document from <paramref name="input"/>, observing <paramref name="cancellationToken"/>.
    /// </summary>
    /// <remarks>
    /// The default implementation, kept for codecs written before asynchronous I/O was added, runs the synchronous
    /// <see cref="Decode"/> (after checking the token), so it reads <paramref name="input"/> synchronously. The built-in
    /// codecs override it to read the caller's stream with <see cref="Stream.ReadAsync(Memory{byte}, CancellationToken)"/>
    /// only, which async-only streams (such as ASP.NET Core request bodies with <c>AllowSynchronousIO = false</c>) require.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    ValueTask<Document> DecodeAsync(Stream input, DecodeOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<Document>(cancellationToken);
        }

        try
        {
            return ValueTask.FromResult(Decode(input, options));
        }
        catch (Exception ex)
        {
            return ValueTask.FromException<Document>(ex);
        }
    }

    /// <summary>
    /// Asynchronously reads the format, page count and first page's size, resolution and pixel format from
    /// <paramref name="input"/>, observing <paramref name="cancellationToken"/>.
    /// </summary>
    /// <remarks>
    /// The default implementation, kept for codecs written before this method was added, decodes the whole document with
    /// <see cref="DecodeAsync"/> and describes the result. The built-in codecs override it to read only the headers, with
    /// <see cref="Stream.ReadAsync(Memory{byte}, CancellationToken)"/> only (see <see cref="Identify"/>).
    /// </remarks>
    /// <param name="input">The encoded input.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The document's description.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    async ValueTask<DocumentInfo> IdentifyAsync(Stream input, CancellationToken cancellationToken = default)
    {
        using Document document = await DecodeAsync(input, options: null, cancellationToken).ConfigureAwait(false);
        return DocumentInfo.FromDocument(document, Format);
    }

    /// <summary>
    /// Asynchronously encodes <paramref name="document"/> to <paramref name="output"/>, observing
    /// <paramref name="cancellationToken"/>.
    /// </summary>
    /// <remarks>
    /// The default implementation, kept for codecs written before asynchronous I/O was added, runs the synchronous
    /// <see cref="Encode"/> (after checking the token), so it writes <paramref name="output"/> synchronously. The built-in
    /// codecs override it to write the caller's stream with
    /// <see cref="Stream.WriteAsync(ReadOnlyMemory{byte}, CancellationToken)"/> only.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    ValueTask EncodeAsync(Document document, Stream output, EncodeOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled(cancellationToken);
        }

        try
        {
            Encode(document, output, options);
            return ValueTask.CompletedTask;
        }
        catch (Exception ex)
        {
            return ValueTask.FromException(ex);
        }
    }
}
