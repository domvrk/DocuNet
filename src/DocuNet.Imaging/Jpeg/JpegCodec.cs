using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Imaging.Internal;

namespace DocuNet.Imaging.Jpeg;

/// <summary>
/// JPEG (ITU-T T.81 / JFIF) reader and writer.
/// </summary>
/// <remarks>
/// <para>
/// Decoding supports the Huffman-coded DCT processes with 8-bit samples: baseline (<c>SOF0</c>, 8-bit quantization
/// tables), extended sequential (<c>SOF1</c>, which may also use 16-bit quantization tables and up to four Huffman
/// tables per class) and progressive (<c>SOF2</c>, spectral selection and successive approximation). Files have 1
/// (grayscale → <c>Gray8</c>), 3 (YCbCr, or Adobe RGB → <c>Rgb24</c>) or 4 (CMYK, or Adobe YCCK → <c>Rgb24</c>)
/// components, any sampling factors (4:4:4, 4:2:2, 4:2:0, ...), restart markers and JFIF density. 12-bit, lossless,
/// hierarchical and arithmetic-coded files are rejected with an <see cref="ImageCodecException"/>.
/// </para>
/// <para>
/// CMYK is converted to RGB with a simple device-independent formula, <c>R = (1 - C)(1 - K)</c>; an embedded CMYK ICC
/// profile is neither applied nor attached. Files with an Adobe <c>APP14</c> marker store the inks inverted, as Adobe
/// applications write them; files without one store plain ink amounts.
/// </para>
/// <para>
/// A progressive file needs its quantized coefficients in memory while it is read: 2 bytes per sample, where each
/// component's buffer must fit <see cref="ImageDecodeLimits.MaxPixelBufferBytes"/>, and the most that is in memory at
/// once (coefficients, then decoded sample planes and the output pixels) <see cref="ImageDecodeLimits.MaxTotalPixelBytes"/>.
/// </para>
/// <para>
/// Decoding is strict: truncated entropy-coded data, a missing <c>EOI</c> marker, wrong or missing restart
/// markers, components that no scan decodes, out-of-order scans of a progressive file, zero quantization entries
/// and invalid Huffman tables or symbols are all rejected rather than decoded as zeros.
/// </para>
/// <para>
/// Encoding writes the first page as a baseline JFIF file using the Annex K Huffman tables, or as a progressive one
/// with optimized tables (<see cref="JpegEncoderOptions.Progressive"/>), with IJG quality scaling of the Annex K
/// quantization tables (<see cref="EncodeOptions.Quality"/>, default 90). <c>Gray8</c> pages become single-component files;
/// everything else is converted to YCbCr, with alpha composited onto white.
/// </para>
/// <para>
/// Metadata: the first <c>APP1 "Exif\0\0"</c> segment (raw EXIF, whose <c>Orientation</c> becomes
/// <see cref="Core.Imaging.RasterImage.Orientation"/>) and the first <c>APP1 "http://ns.adobe.com/xap/1.0/\0"</c>
/// segment (XMP) are decoded within <see cref="ImageDecodeLimits.MaxExifProfileBytes"/> and
/// <see cref="ImageDecodeLimits.MaxXmpProfileBytes"/>, and written back when the page carries them. One segment holds at
/// most 65533 bytes, so a larger EXIF profile (over 65527 bytes) or XMP packet (over 65504 bytes) is left out when
/// encoding. <see cref="Identify"/> reports the EXIF orientation without decoding pixels.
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
        return Document.FromRaster(JpegDecoder.Decode(data, _limits, cancellationToken), DocumentFormat.Jpeg);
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
        return ImageIO.EncodeBufferedAsync(output, buffer => JpegEncoder.Encode(ImageIO.RenderFirstPage(document, options.RenderDpi, "JPEG", cancellationToken), buffer, options.Quality ?? JpegEncoder.DefaultQuality, _encoderOptions, cancellationToken), cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Reads the marker segments up to the frame header; the tables and scans after it are neither read nor validated. An
    /// EXIF segment after the frame header, which decoding does honor, is therefore not seen: its orientation and resolution
    /// are not reported.
    /// The dimension and input size limits apply; the pixel buffer limits do not, as no pixels are decoded.
    /// </remarks>
    /// <exception cref="ImageCodecException">The headers are not those of a supported JPEG, or exceed the decode limits.</exception>
    public DocumentInfo Identify(Stream input)
    {
        using HeaderReader reader = HeaderReader.ForSync(input, _limits, "JPEG");
        return HeaderReader.Run(JpegDecoder.IdentifyAsync(reader, _limits));
    }

    /// <inheritdoc />
    /// <remarks>Reads the same headers as <see cref="Identify"/>, with asynchronous reads only.</remarks>
    /// <exception cref="ImageCodecException">The headers are not those of a supported JPEG, or exceed the decode limits.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public ValueTask<DocumentInfo> IdentifyAsync(Stream input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        cancellationToken.ThrowIfCancellationRequested();
        HeaderReader reader = HeaderReader.ForAsync(input, _limits, "JPEG", cancellationToken);
        return HeaderReader.RunAsync(reader, JpegDecoder.IdentifyAsync(reader, _limits));
    }
}
