using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Imaging.Internal;

namespace DocuNet.Imaging.Png;

/// <summary>
/// Portable Network Graphics (PNG, ISO/IEC 15948) reader and writer.
/// </summary>
/// <remarks>
/// <para>
/// Decoding supports every standard color type and bit depth (grayscale 1/2/4/8/16, RGB 8/16, indexed 1/2/4/8
/// with optional <c>tRNS</c> transparency, grayscale+alpha 8/16, RGBA 8/16), all five scanline filters, Adam7
/// interlacing and <c>pHYs</c> resolution. Results map to <c>Mono1</c> (1-bit gray), <c>Gray8</c>, <c>Rgb24</c>
/// or <c>Rgba32</c> (whenever the image carries alpha or <c>tRNS</c>); 16-bit samples keep their high byte.
/// </para>
/// <para>
/// Encoding writes the first page of a document losslessly in its native pixel format, with adaptive
/// per-row filtering and the page DPI stored in <c>pHYs</c>.
/// </para>
/// <para>
/// Metadata: an <c>eXIf</c> chunk (raw EXIF, whose <c>Orientation</c> becomes <see cref="Core.Imaging.RasterImage.Orientation"/>)
/// and an <c>iTXt</c> chunk with the keyword <c>XML:com.adobe.xmp</c> (XMP, compressed or not) are decoded within
/// <see cref="ImageDecodeLimits.MaxExifProfileBytes"/> and <see cref="ImageDecodeLimits.MaxXmpProfileBytes"/>, and
/// written back (<c>eXIf</c> and an uncompressed <c>iTXt</c>, both before the image data) when the page carries them.
/// <see cref="Identify"/> reports the orientation of an <c>eXIf</c> chunk that precedes the image data.
/// </para>
/// </remarks>
public sealed class PngCodec : IFormatCodec
{
    private static readonly string[] Extensions = [".png"];

    private readonly ImageDecodeLimits _limits;

    /// <summary>Creates a PNG codec with the given decode limits (or <see cref="ImageDecodeLimits.Default"/>).</summary>
    public PngCodec(ImageDecodeLimits? limits = null) => _limits = limits ?? ImageDecodeLimits.Default;

    /// <inheritdoc />
    public DocumentFormat Format => DocumentFormat.Png;

    /// <inheritdoc />
    public IReadOnlyList<string> FileExtensions => Extensions;

    /// <inheritdoc />
    public bool CanEncode => true;

    /// <inheritdoc />
    public bool CanDecode(ReadOnlySpan<byte> header) => header.StartsWith(PngDecoder.Signature);

    /// <inheritdoc />
    /// <exception cref="ImageCodecException">The data is not a valid PNG, or exceeds the decode limits.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="DecodeOptions.StartPage"/> or <see cref="DecodeOptions.PageCount"/> is negative, or the start is past the only page.
    /// </exception>
    /// <remarks>With <see cref="DecodeOptions.PageCount"/> = 0 an empty document is returned without reading <paramref name="input"/>.</remarks>
    public Document Decode(Stream input, DecodeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!ImageIO.IsSinglePageRequested(options))
        {
            return new Document([], DocumentFormat.Png);
        }

        byte[] data = ImageIO.ReadAll(input, _limits, "PNG");
        return Document.FromRaster(PngDecoder.Decode(data, _limits), DocumentFormat.Png);
    }

    /// <inheritdoc />
    public void Encode(Document document, Stream output, EncodeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        options ??= EncodeOptions.Default;
        PngEncoder.Encode(ImageIO.RenderFirstPage(document, options.RenderDpi, "PNG"), output);
    }

    /// <inheritdoc />
    /// <remarks>The input is read with asynchronous reads only (it is read whole into memory, as by <see cref="Decode"/>); with <see cref="DecodeOptions.PageCount"/> = 0 an empty document is returned without reading it.</remarks>
    /// <exception cref="ImageCodecException">The data is not a valid PNG, or exceeds the decode limits.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="DecodeOptions.StartPage"/> or <see cref="DecodeOptions.PageCount"/> is negative, or the start is past the only page.
    /// </exception>
    public async ValueTask<Document> DecodeAsync(Stream input, DecodeOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!ImageIO.IsSinglePageRequested(options))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new Document([], DocumentFormat.Png);
        }

        byte[] data = await ImageIO.ReadAllAsync(input, _limits, "PNG", cancellationToken).ConfigureAwait(false);
        return Document.FromRaster(PngDecoder.Decode(data, _limits), DocumentFormat.Png);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The image is encoded into memory and then written to <paramref name="output"/> with one asynchronous write; the
    /// output never sees a synchronous write or flush.
    /// </remarks>
    public ValueTask EncodeAsync(Document document, Stream output, EncodeOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(output);
        options ??= EncodeOptions.Default;
        return ImageIO.EncodeBufferedAsync(output, buffer => PngEncoder.Encode(ImageIO.RenderFirstPage(document, options.RenderDpi, "PNG"), buffer), cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Reads the chunks before the first <c>IDAT</c> chunk, whose image data is neither read nor validated.
    /// The dimension and input size limits apply; the pixel buffer limits do not, as no pixels are decoded.
    /// </remarks>
    /// <exception cref="ImageCodecException">The headers are not those of a supported PNG, or exceed the decode limits.</exception>
    public DocumentInfo Identify(Stream input) =>
        HeaderReader.Run(PngDecoder.IdentifyAsync(HeaderReader.ForSync(input, _limits, "PNG"), _limits));

    /// <inheritdoc />
    /// <remarks>Reads the same headers as <see cref="Identify"/>, with asynchronous reads only.</remarks>
    /// <exception cref="ImageCodecException">The headers are not those of a supported PNG, or exceed the decode limits.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public ValueTask<DocumentInfo> IdentifyAsync(Stream input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        cancellationToken.ThrowIfCancellationRequested();
        return PngDecoder.IdentifyAsync(HeaderReader.ForAsync(input, _limits, "PNG", cancellationToken), _limits);
    }
}
