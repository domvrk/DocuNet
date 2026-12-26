using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Pdf.Filters;
using DocuNet.Pdf.Objects;

namespace DocuNet.Pdf;

/// <summary>
/// An image XObject (§8.9.5): a stream with <c>/Type /XObject /Subtype /Image</c>, drawn by the <c>Do</c> operator.
/// </summary>
/// <remarks>
/// <para>
/// Decoded image data is a packed raster: <see cref="Height"/> rows, each
/// <c>ceil(Width × components × BitsPerComponent / 8)</c> bytes. A 16 × 16 <c>/DeviceRGB</c> 8-bit image therefore
/// decodes to 768 bytes and a 16 × 16 1-bit image to 32 bytes.
/// </para>
/// <para>
/// Images compressed with an image codec (<c>/DCTDecode</c> = JPEG, <c>/JPXDecode</c> = JPEG 2000, ...) are not
/// decoded to pixels here: <see cref="Decode()"/> returns the codec's input (e.g. a complete JPEG file) and reports
/// the codec in <see cref="ImageCodecFilter"/>.
/// </para>
/// </remarks>
public sealed class PdfImageXObject
{
    private readonly PdfDocument _document;

    internal PdfImageXObject(PdfDocument document, string name, PdfStream stream)
    {
        _document = document;
        Name = name;
        Stream = stream;

        PdfDictionary dict = stream.Dictionary;
        Width = dict.TryGetInt("Width", out int width, document) ? width : 0;
        Height = dict.TryGetInt("Height", out int height, document) ? height : 0;
        IsImageMask = dict.TryGetBoolean("ImageMask", out bool mask, document) && mask;

        // Image masks are always 1 bit per component; JPX images may omit the entry.
        if (IsImageMask)
        {
            BitsPerComponent = 1;
        }
        else if (dict.TryGetInt("BitsPerComponent", out int bpc, document))
        {
            BitsPerComponent = bpc;
        }
        else
        {
            BitsPerComponent = 0;
        }
        ColorSpace = dict.Get("ColorSpace", document);
        Filters = PdfFilterPipeline.GetFilters(dict, document);
        ImageCodecFilter = Filters.FirstOrDefault(f => PdfFilterPipeline.ImageCodecFilters.Contains(f.Name))?.Name;
    }

    /// <summary>The document that owns the image (used to resolve references such as <c>/SMask</c>).</summary>
    internal PdfDocument Document => _document;

    /// <summary>The resource name the page uses for this image (e.g. <c>ImRgb</c> for <c>/ImRgb Do</c>).</summary>
    public string Name { get; }

    /// <summary>The underlying image stream.</summary>
    public PdfStream Stream { get; }

    /// <summary>The image width in samples (<c>/Width</c>).</summary>
    public int Width { get; }

    /// <summary>The image height in samples (<c>/Height</c>).</summary>
    public int Height { get; }

    /// <summary>Bits per color component (<c>/BitsPerComponent</c>): 1, 2, 4, 8 or 16; 0 if unspecified.</summary>
    public int BitsPerComponent { get; }

    /// <summary>The resolved <c>/ColorSpace</c> (usually a name such as <c>/DeviceRGB</c>, or an array), or null.</summary>
    public PdfObject? ColorSpace { get; }

    /// <summary>True for stencil masks (<c>/ImageMask true</c>), which paint the current color through 1-bit samples.</summary>
    public bool IsImageMask { get; }

    /// <summary>The stream's filter chain.</summary>
    public IReadOnlyList<PdfFilterStep> Filters { get; }

    /// <summary>The image codec (e.g. <c>DCTDecode</c>) that must decode the data into pixels, or null if none.</summary>
    public string? ImageCodecFilter { get; }

    /// <summary>The stream bytes exactly as stored in the file.</summary>
    public ReadOnlyMemory<byte> RawData => Stream.RawData;

    /// <summary>Applies all general-purpose filters, stopping in front of an image codec.</summary>
    public PdfDecodedStream Decode() => _document.DecodeStreamDetailed(Stream);

    /// <summary>Like <see cref="Decode()"/>, but no filter step may output more than <paramref name="maxDecodedBytes"/>;
    /// buffers are sized for <paramref name="expectedDecodedBytes"/> of decoded data when that is known (not 0).</summary>
    internal PdfDecodedStream Decode(int maxDecodedBytes, CancellationToken cancellationToken = default, long expectedDecodedBytes = 0) =>
        _document.DecodeStreamDetailed(Stream, maxDecodedBytes, cancellationToken, expectedDecodedBytes);

    /// <summary>The decoded sample bytes, or for codec images the encoded image file (e.g. JPEG bytes).</summary>
    public byte[] GetDecodedBytes() => Decode().Data;

    /// <summary>
    /// Decodes the image into a <see cref="RasterImage"/> (see <see cref="PdfImageExtractor.ToRasterImage"/>).
    /// </summary>
    /// <exception cref="Parsing.PdfParseException">The image is malformed or uses an unsupported color space or codec.</exception>
    /// <exception cref="ImageCodecException">The image exceeds <paramref name="limits"/> or its JPEG data is corrupt.</exception>
    public RasterImage ToRasterImage(ImageDecodeLimits? limits = null) => PdfImageExtractor.ToRasterImage(this, limits);

    /// <inheritdoc />
    public override string ToString() => $"/{Name} {Width}x{Height} {ColorSpace} {BitsPerComponent}bpc";
}
