using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Pdf.Parsing;
using DocuNet.Pdf.Rendering;
using DocuNet.Pdf.Writing;

namespace DocuNet.Pdf;

/// <summary>
/// The PDF <see cref="IFormatCodec"/>: decodes PDF files into lazily rendered <see cref="DocumentPage"/>s and
/// encodes any <see cref="Document"/> as a PDF with one image page per document page.
/// </summary>
/// <remarks>
/// <para>
/// Decoding: every page becomes <see cref="DocumentPage.FromVector"/> with the page's visible size in points
/// (width and height swapped for <c>/Rotate 90</c> and <c>270</c>), rendered on demand by <see cref="PdfPage.Render(double, ImageDecodeLimits?)"/>:
/// vector paths, text (with a built-in font) and images are rasterized onto a white canvas at the requested DPI,
/// and a page that is one full-page image renders losslessly at the image's native resolution.
/// </para>
/// <para>
/// Encoding: raster pages are embedded as they are; vector pages are rendered at
/// <see cref="EncodeOptions.RenderDpi"/> first. Each page keeps its physical size. Pages are rendered, encoded and
/// written one at a time through a forward-only writer, so the output stream need not be seekable and memory use is
/// bounded by one page; if a page fails to render, the output holds an incomplete PDF.
/// </para>
/// </remarks>
public sealed class PdfCodec : IFormatCodec
{
    private static readonly string[] Extensions = [".pdf"];

    private readonly ImageDecodeLimits _limits;
    private readonly PdfImageEncodingOptions _imageOptions;
    private readonly PdfOpenOptions _openOptions;

    /// <summary>Creates a PDF codec.</summary>
    /// <param name="limits">Budgets for the input size and every decoded or rendered image (default <see cref="ImageDecodeLimits.Default"/>).</param>
    /// <param name="imageOptions">How images are compressed when encoding (default lossless Flate).</param>
    public PdfCodec(ImageDecodeLimits? limits = null, PdfImageEncodingOptions? imageOptions = null)
        : this(limits, imageOptions, PdfOpenOptions.Strict)
    {
    }

    /// <summary>Creates a PDF codec that reads files with explicit <paramref name="openOptions"/>.</summary>
    /// <param name="limits">Budgets for the input size and every decoded or rendered image (default <see cref="ImageDecodeLimits.Default"/>).</param>
    /// <param name="imageOptions">How images are compressed when encoding (default lossless Flate).</param>
    /// <param name="openOptions">
    /// How PDF files are read. With <see cref="PdfOpenOptions.Lenient"/> damaged files are recovered and their pages
    /// render with broken elements skipped; <paramref name="limits"/> are enforced either way.
    /// </param>
    public PdfCodec(ImageDecodeLimits? limits, PdfImageEncodingOptions? imageOptions, PdfOpenOptions openOptions)
    {
        _limits = limits ?? ImageDecodeLimits.Default;
        _imageOptions = imageOptions ?? PdfImageEncodingOptions.Default;
        _openOptions = openOptions;
    }

    /// <summary>Creates a PDF codec that reads strictly or, when <paramref name="lenient"/>, recovers damaged files.</summary>
    /// <param name="lenient">True to read with <see cref="PdfOpenOptions.LenientMode"/>.</param>
    /// <param name="limits">Budgets for the input size and every decoded or rendered image, enforced in both modes.</param>
    public PdfCodec(bool lenient, ImageDecodeLimits? limits = null)
        : this(limits, imageOptions: null, lenient ? PdfOpenOptions.LenientMode : PdfOpenOptions.Strict)
    {
    }

    /// <summary>True when this codec reads PDF files in lenient (error-recovering) mode.</summary>
    public bool IsLenient => _openOptions.Lenient;

    /// <inheritdoc />
    public DocumentFormat Format => DocumentFormat.Pdf;

    /// <inheritdoc />
    public IReadOnlyList<string> FileExtensions => Extensions;

    /// <inheritdoc />
    public bool CanEncode => true;

    /// <inheritdoc />
    /// <remarks>Accepts <c>%PDF-</c> anywhere in the sniffed header (some files have leading junk bytes).</remarks>
    public bool CanDecode(ReadOnlySpan<byte> header) => header.IndexOf("%PDF-"u8) >= 0;

    /// <inheritdoc />
    /// <exception cref="ImageCodecException">The input exceeds <see cref="ImageDecodeLimits.MaxInputBytes"/>.</exception>
    /// <exception cref="PdfParseException">The input is not a readable PDF.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The requested page range is invalid.</exception>
    public Document Decode(Stream input, DecodeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        options ??= DecodeOptions.Default;

        int start = options.StartPage ?? 0;
        if (start < 0 || options.PageCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "StartPage and PageCount must not be negative.");
        }

        byte[] data = ReadBounded(input, _limits.MaxInputBytes);
        PdfDocument pdf = PdfDocument.Open(data, _openOptions);

        // The whole document must fit MaxPages, whatever range is requested; the page tree walk stops at the limit.
        if (!pdf.TryGetPages(_limits.MaxPages, out IReadOnlyList<PdfPage> allPages))
        {
            throw ImageCodecException.LimitExceeded($"PDF: the document has more than {_limits.MaxPages} pages (the page limit)");
        }

        int pageTotal = allPages.Count;

        if (start >= pageTotal && pageTotal > 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), $"StartPage {start} is beyond the last page ({pageTotal} pages).");
        }

        int count = Math.Min(options.PageCount ?? int.MaxValue, pageTotal - start);
        var pages = new List<DocumentPage>(Math.Max(count, 0));
        for (int i = start; i < start + count; i++)
        {
            pages.Add(CreatePage(allPages[i]));
        }

        return new Document(pages, DocumentFormat.Pdf);
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException">The document has no pages.</exception>
    public void Encode(Document document, Stream output, EncodeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(output);
        options ??= EncodeOptions.Default;
        if (document.PageCount == 0)
        {
            throw new ArgumentException("Cannot encode a document with no pages as PDF.", nameof(document));
        }

        PdfImageEncodingOptions imageOptions = _imageOptions.Compression == PdfImageCompression.Jpeg
            ? _imageOptions with { JpegQuality = options.Quality }
            : _imageOptions;

        // Pages are rendered, encoded and written one at a time, so only one page's pixels and encoded image are alive
        // at once (lazily decoded sources such as TIFF never hold more than that); the output need not be seekable.
        double dpi = options.RenderDpi;
        new PdfDocumentBuilder().StreamImagePages(output, document.Pages, dpi, imageOptions);
    }

    private DocumentPage CreatePage(PdfPage page)
    {
        PdfRectangle box = PdfPageRenderer.VisibleBox(page);
        bool swap = page.Rotation is 90 or 270;
        double width = swap ? box.Height : box.Width;
        double height = swap ? box.Width : box.Height;
        ImageDecodeLimits limits = _limits;
        return DocumentPage.FromVector(width, height, dpi => page.Render(new PdfRenderOptions { Dpi = dpi, Limits = limits }));
    }

    /// <summary>
    /// Reads the rest of <paramref name="input"/>, refusing more than <paramref name="maxBytes"/> (capped at
    /// <see cref="Array.MaxLength"/>). Works on non-seekable streams, from which at most one byte beyond the limit is
    /// read (to detect that the input is longer).
    /// </summary>
    private static byte[] ReadBounded(Stream input, long maxBytes)
    {
        maxBytes = Math.Min(maxBytes, Array.MaxLength);
        if (input.CanSeek)
        {
            long remaining = input.Length - input.Position;
            if (remaining > maxBytes)
            {
                throw ImageCodecException.LimitExceeded($"PDF: input of {remaining} bytes exceeds the {maxBytes} byte limit");
            }
        }

        using var buffer = new MemoryStream();
        byte[] chunk = new byte[81920];
        int read;
        while ((read = input.Read(chunk, 0, (int)Math.Min(chunk.Length, maxBytes - buffer.Length + 1))) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                throw ImageCodecException.LimitExceeded($"PDF: input exceeds the {maxBytes} byte limit");
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}
