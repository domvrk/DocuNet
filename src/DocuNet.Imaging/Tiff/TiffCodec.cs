using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Imaging.Internal;

namespace DocuNet.Imaging.Tiff;

/// <summary>
/// Multi-page TIFF 6.0 (baseline + common extensions) reader and writer.
/// </summary>
/// <remarks>
/// <para>
/// Decoding reads every IFD in the chain (loops are detected), honouring <see cref="DecodeOptions.StartPage"/>
/// and <see cref="DecodeOptions.PageCount"/>. Supported: little- and big-endian files; strips; chunky and planar
/// configuration; WhiteIsZero, BlackIsZero, RGB and palette images at 1/2/4/8/16 bits; extra alpha samples
/// (associated or unassociated); horizontal predictor; uncompressed, LZW, Deflate (8 and 32946) and PackBits.
/// Tiled, BigTIFF, CCITT, JPEG-in-TIFF, CMYK and YCbCr files are rejected with an <see cref="ImageCodecException"/>.
/// </para>
/// <para>
/// Encoding writes all pages of the document (vector pages rendered at <see cref="EncodeOptions.RenderDpi"/>)
/// into one little-endian file, each page in its native pixel format with its DPI, using the configured
/// compression (Deflate with the horizontal predictor by default).
/// </para>
/// </remarks>
public sealed class TiffCodec : IFormatCodec
{
    private static readonly string[] Extensions = [".tif", ".tiff"];

    private readonly ImageDecodeLimits _limits;
    private readonly TiffCompression _compression;

    /// <summary>Creates a TIFF codec.</summary>
    /// <param name="limits">Decode limits (default <see cref="ImageDecodeLimits.Default"/>).</param>
    /// <param name="compression">Compression used when encoding (default <see cref="TiffCompression.Deflate"/>).</param>
    public TiffCodec(ImageDecodeLimits? limits = null, TiffCompression compression = TiffCompression.Deflate)
    {
        if (!Enum.IsDefined(compression))
        {
            throw new ArgumentOutOfRangeException(nameof(compression), compression, "Unsupported TIFF compression.");
        }

        _limits = limits ?? ImageDecodeLimits.Default;
        _compression = compression;
    }

    /// <inheritdoc />
    public DocumentFormat Format => DocumentFormat.Tiff;

    /// <inheritdoc />
    public IReadOnlyList<string> FileExtensions => Extensions;

    /// <inheritdoc />
    public bool CanEncode => true;

    /// <inheritdoc />
    public bool CanDecode(ReadOnlySpan<byte> header) =>
        header.StartsWith("II*\0"u8) || header.StartsWith("MM\0*"u8);

    /// <inheritdoc />
    /// <exception cref="ImageCodecException">The data is not a supported TIFF, or exceeds the decode limits.</exception>
    public Document Decode(Stream input, DecodeOptions? options = null)
    {
        byte[] data = ImageIO.ReadAll(input, _limits, "TIFF");
        return TiffDecoder.Decode(data, options ?? DecodeOptions.Default, _limits);
    }

    /// <inheritdoc />
    public void Encode(Document document, Stream output, EncodeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        options ??= EncodeOptions.Default;
        TiffEncoder.Encode(document, output, options.RenderDpi, _compression);
    }
}
