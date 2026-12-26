using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Imaging.Internal;

namespace DocuNet.Imaging.Gif;

/// <summary>
/// Graphics Interchange Format (GIF87a and GIF89a) reader and writer, for still and animated images.
/// </summary>
/// <remarks>
/// <para>
/// Decoding returns one <c>Rgba32</c> page per frame, each the complete image shown for that frame: sub-frame rectangles,
/// interlacing, local and global color tables, transparency and all disposal methods are applied.
/// <see cref="DocumentPage.FrameMetadata"/> holds the delay and disposal method of every frame of an animation and
/// <see cref="Document.Animation"/> the repeat count of the <c>NETSCAPE2.0</c> (or <c>ANIMEXTS1.0</c>) extension; it is
/// null for a file without one, which plays once. Comments and plain text extensions are skipped. GIF has no resolution;
/// pages are 72 DPI.
/// </para>
/// <para>
/// Encoding writes every page of a document as a frame. Pages with at most 256 colors (including a transparent one) are
/// stored exactly; others are reduced to a palette of their own, dithered by default (see <see cref="GifEncoderOptions"/>).
/// Transparency is binary: pixels with an alpha below 128 become transparent, all others opaque. Delays are stored in
/// hundredths of a second. The disposal method of <see cref="DocumentPage.FrameMetadata"/> is written as given; where it
/// is unspecified, <see cref="FrameDisposalMethod.RestoreToBackground"/> is written if a page would otherwise shine
/// through transparent parts of the next one. Resolution, ICC profiles and <see cref="EncodeOptions.Quality"/> are not used.
/// </para>
/// <para>
/// An explicit disposal method is never changed: <see cref="FrameDisposalMethod.None"/> keeps a page on the canvas, so
/// it shows through transparent parts of later pages (as a decoded GIF's pages do when re-encoded with their own
/// metadata); <see cref="FrameDisposalMethod.RestoreToBackground"/> clears the page's rectangle to transparent; and
/// <see cref="FrameDisposalMethod.RestoreToPrevious"/> puts back what was under it. Pages of different sizes are all
/// placed at the top left corner of a logical screen as wide as the widest and as high as the highest page, which must
/// itself be at most 65535 x 65535 pixels and fit in one buffer of <see cref="Array.MaxLength"/> pixels.
/// </para>
/// <para>
/// A document of several pages without <see cref="Document.Animation"/> is written to loop indefinitely, except one decoded
/// from a GIF, which plays once as its source did. <see cref="GifEncoderOptions.PlayOnce"/> and
/// <see cref="GifEncoderOptions.RepeatCount"/> override that.
/// </para>
/// </remarks>
public sealed class GifCodec : IFormatCodec
{
    private static readonly string[] Extensions = [".gif"];

    private readonly ImageDecodeLimits _limits;
    private readonly GifEncoderOptions _encoderOptions;

    /// <summary>Creates a GIF codec.</summary>
    /// <param name="limits">Decode limits (default <see cref="ImageDecodeLimits.Default"/>).</param>
    /// <param name="encoderOptions">Encoder settings (default <see cref="GifEncoderOptions.Default"/>).</param>
    public GifCodec(ImageDecodeLimits? limits = null, GifEncoderOptions? encoderOptions = null)
    {
        _limits = limits ?? ImageDecodeLimits.Default;
        _encoderOptions = encoderOptions ?? GifEncoderOptions.Default;
    }

    /// <inheritdoc />
    public DocumentFormat Format => DocumentFormat.Gif;

    /// <inheritdoc />
    public IReadOnlyList<string> FileExtensions => Extensions;

    /// <inheritdoc />
    public bool CanEncode => true;

    /// <inheritdoc />
    public bool CanDecode(ReadOnlySpan<byte> header) => GifFile.HasSignature(header);

    /// <inheritdoc />
    /// <remarks>
    /// The input is read whole, the structure of the whole file checked, and the requested pages decoded now; frames before
    /// <see cref="DecodeOptions.StartPage"/> are drawn as well, as later ones build on them, but not kept. All returned
    /// pages are in memory, so together their pixels are bounded by <see cref="ImageDecodeLimits.MaxTotalPixelBytes"/>.
    /// </remarks>
    /// <exception cref="ImageCodecException">The data is not a valid GIF, or exceeds the decode limits.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="DecodeOptions.StartPage"/> or <see cref="DecodeOptions.PageCount"/> is negative, or the start is past the last frame.
    /// </exception>
    public Document Decode(Stream input, DecodeOptions? options = null)
    {
        byte[] data = ImageIO.ReadAll(input, _limits, GifFile.Fmt);
        return GifDecoder.Decode(data, options ?? DecodeOptions.Default, _limits, CancellationToken.None);
    }

    /// <inheritdoc />
    /// <remarks>The encoded file is assembled in memory and then written; nothing is written when encoding fails.</remarks>
    /// <exception cref="ArgumentException">The document has no pages.</exception>
    /// <exception cref="ImageCodecException">A page is wider or taller than the 65535 pixels a GIF can describe.</exception>
    public void Encode(Document document, Stream output, EncodeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        options ??= EncodeOptions.Default;
        using MemoryStream encoded = GifEncoder.Encode(document, options.RenderDpi, _encoderOptions, CancellationToken.None);
        output.Write(encoded.GetBuffer(), 0, (int)encoded.Length);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The input is read with asynchronous reads only, then decoded as by <see cref="Decode"/>; cancellation is checked
    /// regularly during both.
    /// </remarks>
    /// <exception cref="ImageCodecException">The data is not a valid GIF, or exceeds the decode limits.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="DecodeOptions.StartPage"/> or <see cref="DecodeOptions.PageCount"/> is negative, or the start is past the last frame.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async ValueTask<Document> DecodeAsync(Stream input, DecodeOptions? options = null, CancellationToken cancellationToken = default)
    {
        byte[] data = await ImageIO.ReadAllAsync(input, _limits, GifFile.Fmt, cancellationToken).ConfigureAwait(false);
        return GifDecoder.Decode(data, options ?? DecodeOptions.Default, _limits, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Produces the same bytes as <see cref="Encode"/>, written with one asynchronous write; cancellation is checked
    /// regularly while encoding, though not while a lazy page is being rendered.
    /// </remarks>
    /// <exception cref="ArgumentException">The document has no pages.</exception>
    /// <exception cref="ImageCodecException">A page is wider or taller than the 65535 pixels a GIF can describe.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async ValueTask EncodeAsync(Document document, Stream output, EncodeOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        options ??= EncodeOptions.Default;
        using MemoryStream encoded = GifEncoder.Encode(document, options.RenderDpi, _encoderOptions, cancellationToken);
        await output.WriteAsync(encoded.GetBuffer().AsMemory(0, (int)encoded.Length), cancellationToken).ConfigureAwait(false);
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The frames have to be counted, so the whole file is walked, but image data is only skipped: nothing is decompressed
    /// and no pixel buffer allocated. The dimension, page count and input size limits apply; the pixel buffer limits do not.
    /// </remarks>
    /// <exception cref="ImageCodecException">The data does not have the structure of a GIF, or exceeds the decode limits.</exception>
    public DocumentInfo Identify(Stream input)
    {
        using HeaderReader reader = HeaderReader.ForSync(input, _limits, GifFile.Fmt);
        return HeaderReader.Run(GifDecoder.IdentifyAsync(reader, _limits));
    }

    /// <inheritdoc />
    /// <remarks>Walks the file as <see cref="Identify"/> does, with asynchronous reads only.</remarks>
    /// <exception cref="ImageCodecException">The data does not have the structure of a GIF, or exceeds the decode limits.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public ValueTask<DocumentInfo> IdentifyAsync(Stream input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        cancellationToken.ThrowIfCancellationRequested();
        HeaderReader reader = HeaderReader.ForAsync(input, _limits, GifFile.Fmt, cancellationToken);
        return HeaderReader.RunAsync(reader, GifDecoder.IdentifyAsync(reader, _limits));
    }
}
