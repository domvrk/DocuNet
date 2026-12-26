using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;

namespace DocuNet.Imaging.Tiff;

/// <summary>
/// Multi-page TIFF 6.0 (baseline + common extensions) reader and writer.
/// </summary>
/// <remarks>
/// <para>
/// Decoding reads every IFD in the chain (loops are detected), honouring <see cref="DecodeOptions.StartPage"/>
/// and <see cref="DecodeOptions.PageCount"/>. Supported: little- and big-endian files; strips; chunky and planar
/// configuration; WhiteIsZero, BlackIsZero, RGB and palette images at 1/2/4/8/16 bits; extra alpha samples
/// (associated or unassociated); horizontal predictor; FillOrder 1 and 2; uncompressed, LZW, Deflate (8 and 32946),
/// PackBits and the CCITT fax schemes for 1-bit WhiteIsZero or BlackIsZero images: Modified Huffman RLE
/// (<c>Compression</c> 2), Group 3 (<c>Compression</c> 3, T.4 one- or two-dimensional per <c>T4Options</c>, with or
/// without fill bits) and Group 4 (<c>Compression</c> 4, T.6). Tiled, BigTIFF, CCITT uncompressed mode, JPEG-in-TIFF,
/// CMYK and YCbCr files are rejected with an <see cref="ImageCodecException"/>.
/// </para>
/// <para>
/// Encoding writes all pages of the document (vector pages rendered at <see cref="EncodeOptions.RenderDpi"/>)
/// into one little-endian file, each page in its native pixel format with its DPI, using the configured
/// compression (Deflate with the horizontal predictor by default for 8-bit samples). <c>Rgb48</c>, <c>Rgba64</c> and
/// <c>Gray16</c> are written with 16-bit samples, <c>GrayAlpha16</c> as BlackIsZero gray with an unassociated alpha
/// sample, and <c>Bgra32</c>/<c>Bgr24</c> as RGB (decoding returns 8-bit pixels, 16-bit samples keeping their high byte). With <see cref="TiffCompression.CcittGroup4"/>,
/// <see cref="TiffCompression.CcittGroup3"/> or <see cref="TiffCompression.CcittRle"/> every page is thresholded to
/// 1 bit and written as a WhiteIsZero fax page in one strip.
/// </para>
/// <para>
/// Metadata: the <c>Orientation</c> tag (274) of each page is exposed as a minimal EXIF profile (so
/// <see cref="Core.Imaging.RasterImage.Orientation"/>, <see cref="Core.Imaging.RasterImage.AutoOrient"/> and
/// <see cref="Core.Documents.DocumentInfo.Orientation"/> work as for JPEG and PNG), and the <c>XMP</c> tag (700) is
/// kept within <see cref="ImageDecodeLimits.MaxXmpProfileBytes"/>, read only when the page is rendered. Encoding writes
/// the page's EXIF orientation as tag 274 (1 after an auto-orientation or rotation) and its XMP packet as tag 700; other
/// EXIF tags are not written to TIFF.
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
    /// <remarks>
    /// <para>
    /// The header, the IFD chain and the structure of every requested page are validated (and the pixel budgets
    /// charged) here; each page's strips are read and decompressed only when the page is rendered, so a conversion
    /// holds one page's pixels at a time. Corrupt compressed strip data is therefore reported by
    /// <see cref="DocumentPage.RenderToRaster(double)"/>, not by this method.
    /// </para>
    /// <para>
    /// A seekable <paramref name="input"/> is read in place, starting at its current position: it must stay open
    /// until the returned document is disposed, and it is not disposed with the document. A non-seekable input is
    /// copied first, into memory up to 4 MiB and into a temporary file (deleted on close) beyond that; that copy is
    /// owned by the document. Dispose the document to release it; rendering a page afterwards throws
    /// <see cref="ObjectDisposedException"/>.
    /// </para>
    /// <para>
    /// The pages of the returned document may be rendered on several threads at the same time, for example with
    /// <c>Parallel.ForEach</c>. The decoder reads <paramref name="input"/> on one thread at a time, but nothing else may
    /// use that stream meanwhile. Each running render holds the memory of its own page (the pixel limits apply to each),
    /// so limit the number of threads for large pages. Disposing the document waits for the running renders.
    /// If <paramref name="input"/> itself disposes it while being read, that call does not wait; the running renders then
    /// fail with <see cref="ObjectDisposedException"/> as soon as they need another read.
    /// </para>
    /// </remarks>
    /// <exception cref="ImageCodecException">The data is not a supported TIFF, or exceeds the decode limits.</exception>
    public Document Decode(Stream input, DecodeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        return TiffDecoder.Decode(input, options ?? DecodeOptions.Default, _limits);
    }

    /// <inheritdoc />
    public void Encode(Document document, Stream output, EncodeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        options ??= EncodeOptions.Default;
        TiffEncoder.Encode(document, output, options.RenderDpi, _compression);
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// Any <paramref name="input"/> other than a <see cref="MemoryStream"/> or <see cref="FileStream"/>, seekable or not
    /// (an ASP.NET Core request body, a network stream, a cloud blob stream such as Azure's <c>OpenReadAsync</c>
    /// result), is copied with asynchronous reads only, into memory up to 4 MiB and beyond that into a temporary file
    /// written asynchronously; the copy is owned by the returned document and deleted when it is disposed, or straight
    /// away if the copy fails or is cancelled. The structure of the file is then read from that copy, so the caller's
    /// stream is never read synchronously.
    /// </para>
    /// <para>
    /// A <see cref="MemoryStream"/> or <see cref="FileStream"/> is read in place exactly as by <see cref="Decode"/>,
    /// with synchronous positioned reads while decoding and when pages are rendered; keep it open until the document is
    /// disposed.
    /// </para>
    /// </remarks>
    /// <exception cref="ImageCodecException">The data is not a supported TIFF, or exceeds the decode limits.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public ValueTask<Document> DecodeAsync(Stream input, DecodeOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        return TiffDecoder.DecodeAsync(input, options ?? DecodeOptions.Default, _limits, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Produces the same bytes as <see cref="Encode"/>, written with asynchronous writes only. Cancellation is checked
    /// between pages and while a page is decoded and compressed.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public ValueTask EncodeAsync(Document document, Stream output, EncodeOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        options ??= EncodeOptions.Default;
        return TiffEncoder.EncodeAsync(document, output, options.RenderDpi, _compression, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Walks the IFD chain to count the pages and reads the tags of the first one; strips are neither read nor validated.
    /// A seekable <paramref name="input"/> is read in place. The directories may be anywhere in the file, so a non-seekable
    /// one is copied first (to memory, then to a temporary file, as by <see cref="Decode"/>), and the copy released before
    /// returning. The dimension, page count and input size limits apply; the pixel buffer limits do not.
    /// </remarks>
    /// <exception cref="ImageCodecException">The headers are not those of a supported TIFF, or exceed the decode limits.</exception>
    public DocumentInfo Identify(Stream input)
    {
        ArgumentNullException.ThrowIfNull(input);
        return TiffDecoder.Identify(input, _limits);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Like <see cref="Identify"/>, but reads only a <see cref="MemoryStream"/> or <see cref="FileStream"/> in place; any
    /// other input is copied first with asynchronous reads only, as by <see cref="DecodeAsync"/>. Of a seekable one of 128 MiB
    /// or more the end and the start are read before that, and it is not copied when all directories are there.
    /// </remarks>
    /// <exception cref="ImageCodecException">The headers are not those of a supported TIFF, or exceed the decode limits.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public ValueTask<DocumentInfo> IdentifyAsync(Stream input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        return TiffDecoder.IdentifyAsync(input, _limits, cancellationToken);
    }
}
