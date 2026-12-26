using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Imaging.Internal;

namespace DocuNet.Imaging.Bmp;

/// <summary>
/// Windows bitmap (BMP / DIB) reader and writer.
/// </summary>
/// <remarks>
/// <para>
/// Decoding supports <c>BITMAPCOREHEADER</c> (12 bytes), <c>BITMAPINFOHEADER</c> (40 bytes) and its V2..V5
/// extensions; bottom-up and top-down rows; uncompressed (<c>BI_RGB</c>) 1, 4 and 8-bit palette images and 16, 24
/// and 32-bit direct color; <c>BI_BITFIELDS</c> / <c>BI_ALPHABITFIELDS</c> masks for 16 and 32 bits; and the
/// <c>XPelsPerMeter</c>/<c>YPelsPerMeter</c> resolution. Palette images become <c>Mono1</c> (exact black and white
/// palettes), <c>Gray8</c> (gray palettes) or <c>Rgb24</c>; direct color becomes <c>Rgb24</c>, or <c>Rgba32</c>
/// when an alpha channel is declared by a <c>BI_BITFIELDS</c> / <c>BI_ALPHABITFIELDS</c> mask (32-bit <c>BI_RGB</c>
/// is decoded as opaque <c>Rgb24</c> per the Windows DIB specification).
/// Run-length (RLE4/RLE8), JPEG and PNG compressed bitmaps are rejected with an <see cref="ImageCodecException"/>.
/// </para>
/// <para>
/// Encoding writes the first page of a document bottom-up, losslessly in the page's own format: <c>Rgb24</c> as
/// 24-bit BGR, <c>Rgba32</c> as 32-bit BGRA using a 108-byte <c>BITMAPV4HEADER</c> with explicit <c>BI_BITFIELDS</c>
/// channel masks, <c>Gray8</c> as 8 bits with a gray palette and <c>Mono1</c> as 1 bit with a black/white palette,
/// plus the page DPI.
/// </para>
/// </remarks>
public sealed class BmpCodec : IFormatCodec
{
    private static readonly string[] Extensions = [".bmp", ".dib"];

    private readonly ImageDecodeLimits _limits;

    /// <summary>Creates a BMP codec with the given decode limits (or <see cref="ImageDecodeLimits.Default"/>).</summary>
    public BmpCodec(ImageDecodeLimits? limits = null) => _limits = limits ?? ImageDecodeLimits.Default;

    /// <inheritdoc />
    public DocumentFormat Format => DocumentFormat.Bmp;

    /// <inheritdoc />
    public IReadOnlyList<string> FileExtensions => Extensions;

    /// <inheritdoc />
    public bool CanEncode => true;

    /// <inheritdoc />
    public bool CanDecode(ReadOnlySpan<byte> header) => header.StartsWith("BM"u8);

    /// <inheritdoc />
    /// <exception cref="ImageCodecException">The data is not a supported BMP, or exceeds the decode limits.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="DecodeOptions.StartPage"/> or <see cref="DecodeOptions.PageCount"/> is negative, or the start is past the only page.
    /// </exception>
    /// <remarks>With <see cref="DecodeOptions.PageCount"/> = 0 an empty document is returned without reading <paramref name="input"/>.</remarks>
    public Document Decode(Stream input, DecodeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!ImageIO.IsSinglePageRequested(options))
        {
            return new Document([], DocumentFormat.Bmp);
        }

        byte[] data = ImageIO.ReadAll(input, _limits, "BMP");
        return Document.FromRaster(BmpDecoder.Decode(data, _limits), DocumentFormat.Bmp);
    }

    /// <inheritdoc />
    public void Encode(Document document, Stream output, EncodeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        options ??= EncodeOptions.Default;
        BmpEncoder.Encode(ImageIO.RenderFirstPage(document, options.RenderDpi, "BMP"), output);
    }

    /// <inheritdoc />
    /// <remarks>The input is read with asynchronous reads only (it is read whole into memory, as by <see cref="Decode"/>); with <see cref="DecodeOptions.PageCount"/> = 0 an empty document is returned without reading it.</remarks>
    /// <exception cref="ImageCodecException">The data is not a valid BMP, or exceeds the decode limits.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="DecodeOptions.StartPage"/> or <see cref="DecodeOptions.PageCount"/> is negative, or the start is past the only page.
    /// </exception>
    public async ValueTask<Document> DecodeAsync(Stream input, DecodeOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!ImageIO.IsSinglePageRequested(options))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new Document([], DocumentFormat.Bmp);
        }

        byte[] data = await ImageIO.ReadAllAsync(input, _limits, "BMP", cancellationToken).ConfigureAwait(false);
        return Document.FromRaster(BmpDecoder.Decode(data, _limits, cancellationToken), DocumentFormat.Bmp);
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
        return ImageIO.EncodeBufferedAsync(output, buffer => BmpEncoder.Encode(ImageIO.RenderFirstPage(document, options.RenderDpi, "BMP", cancellationToken), buffer, cancellationToken), cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Reads the file and DIB headers, channel masks and color table; the pixel array is neither read nor validated.
    /// The dimension and input size limits apply; the pixel buffer limits do not, as no pixels are decoded.
    /// </remarks>
    /// <exception cref="ImageCodecException">The headers are not those of a supported BMP, or exceed the decode limits.</exception>
    public DocumentInfo Identify(Stream input)
    {
        using HeaderReader reader = HeaderReader.ForSync(input, _limits, "BMP");
        return HeaderReader.Run(BmpDecoder.IdentifyAsync(reader, _limits));
    }

    /// <inheritdoc />
    /// <remarks>Reads the same headers as <see cref="Identify"/>, with asynchronous reads only.</remarks>
    /// <exception cref="ImageCodecException">The headers are not those of a supported BMP, or exceed the decode limits.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public ValueTask<DocumentInfo> IdentifyAsync(Stream input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        cancellationToken.ThrowIfCancellationRequested();
        HeaderReader reader = HeaderReader.ForAsync(input, _limits, "BMP", cancellationToken);
        return HeaderReader.RunAsync(reader, BmpDecoder.IdentifyAsync(reader, _limits));
    }
}
