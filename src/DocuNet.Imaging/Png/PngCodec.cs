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
    public Document Decode(Stream input, DecodeOptions? options = null)
    {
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
}
