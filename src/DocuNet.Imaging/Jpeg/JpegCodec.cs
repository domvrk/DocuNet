using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Imaging.Internal;

namespace DocuNet.Imaging.Jpeg;

/// <summary>
/// JPEG (ITU-T T.81 / JFIF) reader and writer.
/// </summary>
/// <remarks>
/// <para>
/// Decoding supports two Huffman-coded sequential processes, both with 8-bit samples only:
/// 8-bit baseline (<c>SOF0</c>, 8-bit quantization tables) and 8-bit extended sequential (<c>SOF1</c>, which may
/// also use 16-bit quantization tables and up to four Huffman tables per class). Files have 1 (grayscale →
/// <c>Gray8</c>) or 3 (YCbCr, or Adobe RGB → <c>Rgb24</c>) components, any sampling factors (4:4:4, 4:2:2,
/// 4:2:0, ...), restart markers and JFIF density. 12-bit <c>SOF1</c> files, progressive, lossless,
/// arithmetic-coded and CMYK files are rejected with an <see cref="ImageCodecException"/>.
/// </para>
/// <para>
/// Decoding is strict: truncated entropy-coded data, a missing <c>EOI</c> marker, wrong or missing restart
/// markers, components that no scan decodes, zero quantization entries and invalid Huffman tables or
/// symbols are all rejected rather than decoded as zeros.
/// </para>
/// <para>
/// Encoding writes the first page as a baseline JFIF file using the Annex K Huffman tables and IJG quality
/// scaling of the Annex K quantization tables (<see cref="EncodeOptions.Quality"/>, default 90). <c>Gray8</c> pages become
/// single-component files; everything else is converted to YCbCr, with alpha composited onto white.
/// </para>
/// </remarks>
public sealed class JpegCodec : IFormatCodec
{
    private static readonly string[] Extensions = [".jpg", ".jpeg"];

    private readonly ImageDecodeLimits _limits;
    private readonly JpegEncoderOptions _encoderOptions;

    /// <summary>Creates a JPEG codec.</summary>
    /// <param name="limits">Decode limits (default <see cref="ImageDecodeLimits.Default"/>).</param>
    /// <param name="encoderOptions">Encoder settings (default <see cref="JpegEncoderOptions.Default"/>).</param>
    public JpegCodec(ImageDecodeLimits? limits = null, JpegEncoderOptions? encoderOptions = null)
    {
        _limits = limits ?? ImageDecodeLimits.Default;
        _encoderOptions = encoderOptions ?? JpegEncoderOptions.Default;
        if (_encoderOptions.RestartInterval is < 0 or > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(encoderOptions), "RestartInterval must be between 0 and 65535.");
        }
    }

    /// <inheritdoc />
    public DocumentFormat Format => DocumentFormat.Jpeg;

    /// <inheritdoc />
    public IReadOnlyList<string> FileExtensions => Extensions;

    /// <inheritdoc />
    public bool CanEncode => true;

    /// <inheritdoc />
    public bool CanDecode(ReadOnlySpan<byte> header) => header.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]);

    /// <inheritdoc />
    /// <exception cref="ImageCodecException">The data is not a supported JPEG, or exceeds the decode limits.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="DecodeOptions.StartPage"/> or <see cref="DecodeOptions.PageCount"/> is negative, or the start is past the only page.
    /// </exception>
    /// <remarks>With <see cref="DecodeOptions.PageCount"/> = 0 an empty document is returned without reading <paramref name="input"/>.</remarks>
    public Document Decode(Stream input, DecodeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!ImageIO.IsSinglePageRequested(options))
        {
            return new Document([], DocumentFormat.Jpeg);
        }

        byte[] data = ImageIO.ReadAll(input, _limits, "JPEG");
        return Document.FromRaster(JpegDecoder.Decode(data, _limits), DocumentFormat.Jpeg);
    }

    /// <inheritdoc />
    public void Encode(Document document, Stream output, EncodeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        options ??= EncodeOptions.Default;
        JpegEncoder.Encode(ImageIO.RenderFirstPage(document, options.RenderDpi, "JPEG"), output, options.Quality ?? JpegEncoder.DefaultQuality, _encoderOptions);
    }

    /// <inheritdoc />
    /// <remarks>The input is read with asynchronous reads only (it is read whole into memory, as by <see cref="Decode"/>); with <see cref="DecodeOptions.PageCount"/> = 0 an empty document is returned without reading it.</remarks>
    /// <exception cref="ImageCodecException">The data is not a valid JPEG, or exceeds the decode limits.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="DecodeOptions.StartPage"/> or <see cref="DecodeOptions.PageCount"/> is negative, or the start is past the only page.
    /// </exception>
    public async ValueTask<Document> DecodeAsync(Stream input, DecodeOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!ImageIO.IsSinglePageRequested(options))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new Document([], DocumentFormat.Jpeg);
        }

        byte[] data = await ImageIO.ReadAllAsync(input, _limits, "JPEG", cancellationToken).ConfigureAwait(false);
        return Document.FromRaster(JpegDecoder.Decode(data, _limits), DocumentFormat.Jpeg);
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
        return ImageIO.EncodeBufferedAsync(output, buffer => JpegEncoder.Encode(ImageIO.RenderFirstPage(document, options.RenderDpi, "JPEG"), buffer, options.Quality ?? JpegEncoder.DefaultQuality, _encoderOptions), cancellationToken);
    }
}
