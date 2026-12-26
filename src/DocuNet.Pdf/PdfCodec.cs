using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Imaging.Internal;
using DocuNet.Pdf.Filters;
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
/// (scaled by <c>/UserUnit</c>; width and height swapped for <c>/Rotate 90</c> and <c>270</c>), rendered on demand by <see cref="PdfPage.Render(double, ImageDecodeLimits?, CancellationToken)"/>:
/// vector paths, text (with a built-in font) and images are rasterized onto a white canvas at the requested DPI,
/// and a page that is one full-page image renders losslessly at the image's native resolution.
/// </para>
/// <para>
/// The input is not loaded whole: a seekable stream is read in place on demand (keep it open until the returned
/// <see cref="Document"/> is disposed), and a non-seekable stream is copied to memory up to 4 MiB and beyond that to
/// a temporary file. The document owns that copy: dispose it to release (and delete) it. Rendering a page after the
/// document is disposed, or after a seekable input is closed, throws <see cref="ObjectDisposedException"/>. Large
/// streams such as page images are not cached between pages, so memory use stays bounded by the page being rendered.
/// </para>
/// <para>
/// Encoding: raster pages are embedded as they are; vector pages are rendered at
/// <see cref="EncodeOptions.RenderDpi"/> first. Each page keeps its physical size. Pages are written one at a time through
/// a forward-only writer, so the output stream need not be seekable. Pages of a decoded PDF are rendered and encoded on up
/// to four threads when there are free cores, all others one at a time; pixels and encoded images are dropped as soon as
/// they are encoded and written, so memory use does not grow with the number of pages. Small writes are collected in a
/// buffer of about 64 KB, which goes to the output when it is full and at the end (larger writes, and all writes to a
/// plain <see cref="MemoryStream"/>, are passed on at once), so a finished page may reach the output only after later
/// pages are rendered. If encoding fails or is cancelled, what is still in the buffer is dropped: the output holds an
/// incomplete PDF, or nothing at all.
/// </para>
/// </remarks>
public sealed class PdfCodec : IFormatCodec, ILeadingSignatureCodec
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

    bool ILeadingSignatureCodec.CanDecodeLeading(ReadOnlySpan<byte> header) => header.StartsWith("%PDF-"u8);

    /// <inheritdoc />
    /// <exception cref="ImageCodecException">The input exceeds <see cref="ImageDecodeLimits.MaxInputBytes"/>.</exception>
    /// <exception cref="PdfParseException">The input is not a readable PDF.</exception>
    /// <exception cref="NotSupportedException">The input is an encrypted PDF (in strict and lenient mode alike).</exception>
    /// <exception cref="ArgumentOutOfRangeException">The requested page range is invalid.</exception>
    public Document Decode(Stream input, DecodeOptions? options = null)
    {
        (int start, int? pageCount) = ValidateDecodeArguments(input, options);

        PdfDocument pdf = PdfDocument.OpenStreaming(input, _openOptions, _limits.MaxInputBytes);
        try
        {
            return CreateDocument(pdf, start, pageCount);
        }
        catch
        {
            pdf.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Any <paramref name="input"/> other than a <see cref="MemoryStream"/> or <see cref="FileStream"/> (seekable or not)
    /// is copied with asynchronous reads only (see <see cref="PdfDocument.OpenStreamingAsync"/>): into memory up to
    /// 4 MiB, beyond that into a temporary file written asynchronously and deleted when the returned document is
    /// disposed, or straight away on failure or cancellation. A memory or file stream is read in place with synchronous
    /// positioned reads, as by <see cref="Decode"/>.
    /// </remarks>
    /// <exception cref="ImageCodecException">The input exceeds <see cref="ImageDecodeLimits.MaxInputBytes"/>.</exception>
    /// <exception cref="PdfParseException">The input is not a readable PDF.</exception>
    /// <exception cref="NotSupportedException">The input is an encrypted PDF (in strict and lenient mode alike).</exception>
    /// <exception cref="ArgumentOutOfRangeException">The requested page range is invalid.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public ValueTask<Document> DecodeAsync(Stream input, DecodeOptions? options = null, CancellationToken cancellationToken = default)
    {
        (int start, int? pageCount) = ValidateDecodeArguments(input, options);
        return DecodeCoreAsync(input, start, pageCount, cancellationToken);
    }

    private static (int Start, int? PageCount) ValidateDecodeArguments(Stream input, DecodeOptions? options)
    {
        ArgumentNullException.ThrowIfNull(input);
        options ??= DecodeOptions.Default;

        int start = options.StartPage ?? 0;
        if (start < 0 || options.PageCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "StartPage and PageCount must not be negative.");
        }

        return (start, options.PageCount);
    }

    private async ValueTask<Document> DecodeCoreAsync(Stream input, int start, int? pageCount, CancellationToken cancellationToken)
    {
        PdfDocument pdf = await PdfDocument.OpenStreamingAsync(input, _openOptions, _limits.MaxInputBytes, cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return CreateDocument(pdf, start, pageCount, cancellationToken);
        }
        catch
        {
            pdf.Dispose();
            throw;
        }
    }

    /// <summary>Wraps the requested pages of <paramref name="pdf"/> in a document that owns (and disposes) it.</summary>
    private Document CreateDocument(PdfDocument pdf, int start, int? requestedCount, CancellationToken cancellationToken = default)
    {
        // The whole document must fit MaxPages, whatever range is requested.
        IReadOnlyList<PdfPage> allPages = LoadPages(pdf, cancellationToken);
        int pageTotal = allPages.Count;

        // StartPage 0 of an empty document is an empty range; any later start is out of range, pages or not.
        if (start > 0 && start >= pageTotal)
        {
#pragma warning disable S3928 // The parameter is the caller's DecodeOptions, as in Decode.
            throw new ArgumentOutOfRangeException("options", $"StartPage {start} is beyond the last page ({pageTotal} pages).");
#pragma warning restore S3928
        }

        int count = Math.Min(requestedCount ?? int.MaxValue, pageTotal - start);
        var pages = new List<DocumentPage>(count);
        for (int i = start; i < start + count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            pages.Add(CreatePage(pdf, allPages[i]));
        }

        return new Document(pages, DocumentFormat.Pdf, backingResource: pdf);
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException">The document has no pages.</exception>
    public void Encode(Document document, Stream output, EncodeOptions? options = null)
    {
        (EncodeOptions encodeOptions, PdfImageEncodingOptions imageOptions) = ValidateEncodeArguments(document, output, options);

        // Pages are written to the buffered writer as they are encoded, and only a few prepared ahead (see PagesAhead),
        // so memory use does not grow with their number; the output need not be seekable.
        new PdfDocumentBuilder().StreamImagePages(output, document.Pages, encodeOptions.RenderDpi, imageOptions);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Produces the same bytes as <see cref="Encode"/>, written with asynchronous writes and flushes only, so async-only
    /// outputs work. Small writes are collected in a buffer of about 64 KB that goes to the output when it is full and at
    /// the end, so a finished page may not have reached the output yet when later pages are rendered. Cancellation is
    /// checked between pages and while rendering a PDF page. A cancelled or failed encode leaves an incomplete PDF on the
    /// output, or nothing at all if the buffer had not filled yet.
    /// </remarks>
    /// <exception cref="ArgumentException">The document has no pages.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public ValueTask EncodeAsync(Document document, Stream output, EncodeOptions? options = null, CancellationToken cancellationToken = default)
    {
        (EncodeOptions encodeOptions, PdfImageEncodingOptions imageOptions) = ValidateEncodeArguments(document, output, options);
        return new ValueTask(new PdfDocumentBuilder().StreamImagePagesAsync(output, document.Pages, encodeOptions.RenderDpi, imageOptions, cancellationToken));
    }

    private (EncodeOptions Options, PdfImageEncodingOptions ImageOptions) ValidateEncodeArguments(
        Document document, Stream output, EncodeOptions? options)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(output);
        options ??= EncodeOptions.Default;
        if (document.PageCount == 0)
        {
            throw new ArgumentException("Cannot encode a document with no pages as PDF.", nameof(document));
        }

        // An explicit EncodeOptions.Quality overrides the codec's configured JpegQuality; null keeps it.
        PdfImageEncodingOptions imageOptions = _imageOptions.Compression == PdfImageCompression.Jpeg
            && options.Quality is { } quality
            ? _imageOptions with { JpegQuality = quality }
            : _imageOptions;

        return (options, imageOptions);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Reads the cross-reference data and walks the page tree to count the pages; no page content is read or rendered. The
    /// size is the first page's visible size in points, also reported in pixels at 72 DPI, and there is no pixel format. A
    /// seekable <paramref name="input"/> is read in place; a non-seekable one is copied first, as by <see cref="Decode"/>,
    /// and the copy released before returning.
    /// </remarks>
    /// <exception cref="ImageCodecException">The input exceeds <see cref="ImageDecodeLimits.MaxInputBytes"/> or <see cref="ImageDecodeLimits.MaxPages"/>.</exception>
    /// <exception cref="PdfParseException">The input is not a readable PDF, or has no pages.</exception>
    /// <exception cref="NotSupportedException">The input is an encrypted PDF (in strict and lenient mode alike).</exception>
    public DocumentInfo Identify(Stream input)
    {
        ArgumentNullException.ThrowIfNull(input);
        using PdfDocument pdf = PdfDocument.OpenStreaming(input, _openOptions, _limits.MaxInputBytes);
        return Describe(pdf);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Like <see cref="Identify"/>, but reads only a <see cref="MemoryStream"/> or <see cref="FileStream"/> in place; any
    /// other input is copied first with asynchronous reads only, as by <see cref="DecodeAsync"/>. Of a seekable one of 128 MiB
    /// or more the end and the start are read before that, and it is not copied when the cross-reference data and the page tree are there.
    /// </remarks>
    /// <exception cref="ImageCodecException">The input exceeds <see cref="ImageDecodeLimits.MaxInputBytes"/> or <see cref="ImageDecodeLimits.MaxPages"/>.</exception>
    /// <exception cref="PdfParseException">The input is not a readable PDF, or has no pages.</exception>
    /// <exception cref="NotSupportedException">The input is an encrypted PDF (in strict and lenient mode alike).</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public ValueTask<DocumentInfo> IdentifyAsync(Stream input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        return IdentifyCoreAsync(input, cancellationToken);
    }

    private async ValueTask<DocumentInfo> IdentifyCoreAsync(Stream input, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SparseReadStream? sparse = await SparseReadStream.OpenAsync(
            input, Math.Min(_limits.MaxInputBytes, Array.MaxLength), cancellationToken).ConfigureAwait(false);
        PdfDecodeMemo? memo = sparse is null ? null : new PdfDecodeMemo(); // otherwise the document is opened once
        PdfDocument? pdf = null;
        try
        {
            if (sparse?.TryParse(IdentifyHeld) is { } info)
            {
                return info;
            }

            // The start and the end were not enough. What was read of them is not read again: the document goes on with the
            // copy where it was, or is opened again without running the caller's filters again when it was not open yet.
            PdfStreamBackend copy = await PdfStreamBackend.OpenAsync(sparse ?? input, _limits.MaxInputBytes, cancellationToken).ConfigureAwait(false);
            if (!TryContinueOn(copy))
            {
                pdf?.Dispose();
                pdf = null;
                pdf = PdfDocument.OpenBackend(copy, _openOptions, memo, cancellationToken);
            }

            return Describe(pdf!, cancellationToken);
        }
        finally
        {
            pdf?.Dispose();
        }

        DocumentInfo IdentifyHeld(Stream held)
        {
            pdf = PdfDocument.OpenBackend(PdfStreamBackend.Open(held, _limits.MaxInputBytes), _openOptions, memo, cancellationToken);
            return Describe(pdf, cancellationToken);
        }

        bool TryContinueOn(PdfStreamBackend copy)
        {
            try
            {
                if (pdf is null || !sparse!.EndsLike(copy.Length, PdfByteSource.FromBackend(copy).GetBytes))
                {
                    return false;
                }

                pdf.ContinueOn(copy);
                return true;
            }
            catch
            {
                copy.Dispose();
                throw;
            }
        }
    }

    private DocumentInfo Describe(PdfDocument pdf, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<PdfPage> pages = LoadPages(pdf, cancellationToken);
        if (pages.Count == 0)
        {
            throw new PdfParseException("The PDF has no pages to identify.");
        }

        (double width, double height) = VisibleSize(pages[0]);
        return DocumentInfo.FromVector(DocumentFormat.Pdf, width, height, pages.Count);
    }

    /// <summary>All pages; a document over <see cref="ImageDecodeLimits.MaxPages"/> is rejected, the page tree walk stopping at the limit.</summary>
    private IReadOnlyList<PdfPage> LoadPages(PdfDocument pdf, CancellationToken cancellationToken = default) =>
        pdf.TryGetPages(_limits.MaxPages, out IReadOnlyList<PdfPage> pages, cancellationToken)
            ? pages
            : throw ImageCodecException.LimitExceeded($"PDF: the document has more than {_limits.MaxPages} pages (the page limit)");

    /// <summary>The page's visible size in points (<c>/UserUnit</c> applied), as rotated by its <c>/Rotate</c> entry.</summary>
    private static (double Width, double Height) VisibleSize(PdfPage page)
    {
        PdfRectangle box = PdfPageRenderer.VisibleBox(page);
        double width = box.Width * page.UserUnit;
        double height = box.Height * page.UserUnit;
        return page.Rotation is 90 or 270 ? (height, width) : (width, height);
    }

    private DocumentPage CreatePage(PdfDocument pdf, PdfPage page)
    {
        (double width, double height) = VisibleSize(page);
        ImageDecodeLimits limits = _limits;

        // Only a page with an XObject can be a single image, which is returned at its own size (see PdfPageRenderer).
        // Without the mark the page counts as one that calls code of the application, which stays on the caller's thread.
        PageConcurrency? concurrency = pdf.RendersWithoutApplicationCode
            ? new PageConcurrency(pdf, RasterMayBeLarger: page.Resources.ContainsKey("XObject"))
            : null;
        return DocumentPage.FromCancellableVector(
            width,
            height,
            (dpi, cancellationToken) =>
            {
                // Fail clearly (rather than render from cached objects only) once the document or its input is closed.
                pdf.EnsureReadable();
                return page.Render(new PdfRenderOptions { Dpi = dpi, Limits = limits }, cancellationToken);
            },
            concurrency);
    }
}
