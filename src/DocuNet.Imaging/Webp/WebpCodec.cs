using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Imaging.Internal;

namespace DocuNet.Imaging.Webp;

/// <summary>
/// WebP (RFC 9649) reader and lossless writer, for still and animated images.
/// </summary>
/// <remarks>
/// <para>
/// Decoding supports the whole format: lossless VP8L (every transform, prefix code, LZ77 and color cache feature), lossy
/// VP8 key frames (RFC 6386) with or without an <c>ALPH</c> alpha chunk (raw or VP8L-compressed, every filter), and the
/// extended <c>VP8X</c> container. Lossy images are converted to RGB with libwebp's "fancy" chroma upsampling, so they
/// decode to the same pixels as libwebp. A still image decodes to <c>Rgba32</c> when it has alpha (the <c>VP8X</c> alpha
/// flag, an <c>ALPH</c> chunk, or the alpha hint of a VP8L header) and to <c>Rgb24</c> otherwise; as the VP8L hint is
/// only a hint (RFC 9649 §3.4), a lossless image whose decoded pixels are not all opaque decodes to <c>Rgba32</c> even
/// without it (<see cref="Identify"/>, which decodes no pixels, reports what the headers say). An animation
/// (<c>ANIM</c>/<c>ANMF</c>) decodes to one <c>Rgba32</c> page per frame, each the whole canvas after its frame was
/// drawn (blended or not, and disposed of, as the frame says; the canvas starts out and is cleared to transparent, as
/// libwebp does), with <see cref="DocumentPage.FrameMetadata"/> holding the duration and disposal of each frame and
/// <see cref="Document.Animation"/> the loop count (null for an animation that plays once). WebP has no resolution;
/// pages are 72 DPI.
/// </para>
/// <para>
/// Metadata: an <c>ICCP</c> profile is attached as the image's ICC profile (see
/// <see cref="Color.IccColorConverter.AttachSourceProfile"/>), an <c>EXIF</c> chunk becomes its EXIF profile (whose
/// <c>Orientation</c> is reported by <see cref="Identify"/>) and an <c>XMP </c> chunk its XMP packet, each within its
/// limit in <see cref="ImageDecodeLimits"/>; larger ones are ignored.
/// </para>
/// <para>
/// Encoding is lossless (VP8L) and exact for 8-bit images in every pixel format: alpha is stored when the page's format
/// has an alpha channel that is not fully opaque (the VP8L alpha hint is set accordingly), 16-bit samples are rounded to
/// 8 bits (<c>(v + 128) / 257</c>, not truncated to their high byte), and grayscale is stored as RGB. A page with an ICC
/// profile (RGB), EXIF or XMP is written in the extended format with those chunks. A document of several pages is written
/// as an animation: each page is a full frame that replaces the previous one, with the delay and disposal of
/// <see cref="DocumentPage.FrameMetadata"/>, on a canvas as large as the largest page (a smaller page is padded with
/// transparent pixels to the canvas size, so nothing of an earlier frame shows through); the <c>VP8X</c> alpha flag is
/// set only when a frame has alpha. It loops as <see cref="Document.Animation"/> says, or forever without it (except a document
/// decoded from a GIF or WebP, which plays once as its source did). <see cref="EncodeOptions.Quality"/> is not used.
/// </para>
/// <para>
/// A lazy page is rendered once, or twice when a later page of an animation turns out to be larger than those before it
/// (its frame is then encoded again for the larger canvas), so its renderer should be repeatable: return the same image
/// each time. If it does not, the last rendering is stored; the ICC, EXIF and XMP metadata of the file always come from
/// the same rendering of the first page as its pixels. A page that is larger than the canvas the second time fails the
/// encoding with an <see cref="ImageCodecException"/>.
/// </para>
/// </remarks>
public sealed class WebpCodec : IFormatCodec
{
    private static readonly string[] Extensions = [".webp"];

    private readonly ImageDecodeLimits _limits;

    /// <summary>Creates a WebP codec with the given decode limits (or <see cref="ImageDecodeLimits.Default"/>).</summary>
    public WebpCodec(ImageDecodeLimits? limits = null) => _limits = limits ?? ImageDecodeLimits.Default;

    /// <summary>The MIME type of WebP images.</summary>
    public const string MimeType = "image/webp";

    /// <inheritdoc />
    public DocumentFormat Format => DocumentFormat.WebP;

    /// <inheritdoc />
    public IReadOnlyList<string> FileExtensions => Extensions;

    /// <inheritdoc />
    public bool CanEncode => true;

    /// <inheritdoc />
    public bool CanDecode(ReadOnlySpan<byte> header) => WebpContainer.HasSignature(header);

    /// <inheritdoc />
    /// <remarks>
    /// The input is read whole and the requested pages decoded now. Frames of an animation before
    /// <see cref="DecodeOptions.StartPage"/> are drawn as well, as later ones build on them, but not kept; all returned
    /// pages are in memory, so together their pixels are bounded by <see cref="ImageDecodeLimits.MaxTotalPixelBytes"/>.
    /// </remarks>
    /// <exception cref="ImageCodecException">The data is not a valid WebP, or exceeds the decode limits.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="DecodeOptions.StartPage"/> or <see cref="DecodeOptions.PageCount"/> is negative, or the start is past the last page.
    /// </exception>
    public Document Decode(Stream input, DecodeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        byte[] data = ImageIO.ReadAll(input, _limits, WebpContainer.Fmt);
        return WebpDecoder.Decode(data, options ?? DecodeOptions.Default, _limits, CancellationToken.None);
    }

    /// <inheritdoc />
    /// <remarks>The encoded file is assembled in memory and then written; nothing is written when encoding fails.</remarks>
    /// <exception cref="ArgumentException">The document has no pages.</exception>
    /// <exception cref="ImageCodecException">A page is larger than the 16384 x 16384 pixels of a VP8L image.</exception>
    public void Encode(Document document, Stream output, EncodeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(output);
        options ??= EncodeOptions.Default;
        using var buffer = new MemoryStream();
        WebpEncoder.Encode(document, options.RenderDpi, buffer, CancellationToken.None);
        output.Write(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    /// <inheritdoc />
    /// <remarks>The input is read with asynchronous reads only, then decoded as by <see cref="Decode"/>; cancellation is checked regularly during both.</remarks>
    /// <exception cref="ImageCodecException">The data is not a valid WebP, or exceeds the decode limits.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="DecodeOptions.StartPage"/> or <see cref="DecodeOptions.PageCount"/> is negative, or the start is past the last page.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async ValueTask<Document> DecodeAsync(Stream input, DecodeOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        byte[] data = await ImageIO.ReadAllAsync(input, _limits, WebpContainer.Fmt, cancellationToken).ConfigureAwait(false);
        return WebpDecoder.Decode(data, options ?? DecodeOptions.Default, _limits, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Produces the same bytes as <see cref="Encode"/>, written with one asynchronous write and flush; cancellation is
    /// checked while encoding, though not while a lazy page is being rendered.
    /// </remarks>
    /// <exception cref="ArgumentException">The document has no pages.</exception>
    /// <exception cref="ImageCodecException">A page is larger than the 16384 x 16384 pixels of a VP8L image.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public ValueTask EncodeAsync(Document document, Stream output, EncodeOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(output);
        options ??= EncodeOptions.Default;
        return ImageIO.EncodeBufferedAsync(output, buffer => WebpEncoder.Encode(document, options.RenderDpi, buffer, cancellationToken), cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Walks the chunk headers: image data and animation frames are skipped (seeked over when the stream allows it), and
    /// only an <c>EXIF</c> chunk within <see cref="ImageDecodeLimits.MaxExifProfileBytes"/> is read, for its orientation.
    /// The dimension, page count and input size limits apply; the pixel buffer limits do not, as no pixels are decoded.
    /// </remarks>
    /// <exception cref="ImageCodecException">The headers are not those of a valid WebP, or exceed the decode limits.</exception>
    public DocumentInfo Identify(Stream input)
    {
        using HeaderReader reader = HeaderReader.ForSync(input, _limits, WebpContainer.Fmt);
        return HeaderReader.Run(WebpContainer.IdentifyAsync(reader, _limits));
    }

    /// <inheritdoc />
    /// <remarks>Walks the same headers as <see cref="Identify"/>, with asynchronous reads only.</remarks>
    /// <exception cref="ImageCodecException">The headers are not those of a valid WebP, or exceed the decode limits.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public ValueTask<DocumentInfo> IdentifyAsync(Stream input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        cancellationToken.ThrowIfCancellationRequested();
        HeaderReader reader = HeaderReader.ForAsync(input, _limits, WebpContainer.Fmt, cancellationToken);
        return HeaderReader.RunAsync(reader, WebpContainer.IdentifyAsync(reader, _limits));
    }
}
