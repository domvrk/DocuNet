using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Color;
using DocuNet.Imaging.Jpeg;
using DocuNet.Pdf.Html;
using DocuNet.Pdf.Objects;

namespace DocuNet.Pdf.Writing;

/// <summary>
/// Builds multi-page PDF documents from text (<see cref="AddTextPage"/>), drawn content (<see cref="AddPage"/>) and
/// images shown at their physical size (<see cref="AddImagePage"/>, <see cref="AddJpegPage"/>), in any mix.
/// </summary>
/// <remarks>
/// <para>
/// Text pages and drawn pages use the <see cref="PdfStandardFont"/> fonts (Helvetica by default), which every PDF
/// viewer provides, so no font is embedded and no OS font is needed on Linux, Windows or macOS. Their content streams
/// are Flate-compressed, and each font, transparency state (<c>/ExtGState</c>) and ICC profile is written once per
/// document and shared by all pages that use it.
/// </para>
/// <para>
/// Each image page's <c>/MediaBox</c> is the image size in points (<c>pixels × 72 / DPI</c>), and its content stream simply
/// paints the image over the whole page: <c>q w 0 0 h 0 0 cm /Im0 Do Q</c>.
/// Image pages are shown upright: the pixels of a <see cref="RasterImage"/> with an EXIF orientation are turned
/// (<see cref="RasterImage.AutoOrient"/>) before they are encoded, while a JPEG file is turned by the page's placement
/// matrix alone, so its bytes stay untouched. Orientations 5–8 swap the page's width and height.
/// </para>
/// <para>Pixel formats are mapped losslessly:</para>
/// <list type="bullet">
///   <item><c>Rgb24</c> → <c>/DeviceRGB</c>, 8 bits per component.</item>
///   <item><c>Rgba32</c> → <c>/DeviceRGB</c> plus an <c>/SMask</c> soft-mask image holding the alpha channel.</item>
///   <item><c>Gray8</c> → <c>/DeviceGray</c>, 8 bits per component.</item>
///   <item><c>Mono1</c> → <c>/DeviceGray</c>, 1 bit per component (1 = white, as in <see cref="PixelFormat.Mono1"/>).</item>
/// </list>
/// <para>
/// An image carrying an ICC profile that matches its color family (RGB or gray) is written with an
/// <c>[/ICCBased stream]</c> color space instead (<c>/N</c> 3 or 1, device <c>/Alternate</c>). Identical profiles are
/// embedded once per document and shared by every page that uses them.
/// </para>
/// <para>
/// Images are encoded when added, so later changes to a <see cref="RasterImage"/> do not affect the document. Images
/// that would be stored alike (same pixels, format, ICC profile and encoding options) are encoded and embedded once,
/// whether they are added with <see cref="AddImagePage"/> or <see cref="PdfPageBuilder.DrawImage"/>, and whether or not
/// they are the same <see cref="RasterImage"/>. With JPEG compression, their resolution, EXIF and XMP must match too.
/// <see cref="AddJpegPage"/> embeds existing JPEG files verbatim (no recompression).
/// </para>
/// </remarks>
public sealed class PdfDocumentBuilder
{
    /// <summary>The largest JPEG <c>APP2</c> ICC profile carried into an <c>/ICCBased</c> space (255 full chunks).</summary>
    private const int MaxJpegIccProfileBytes = 255 * JpegEncoder.MaxIccChunkBytes;

    private readonly List<IPageEntry> _pages = [];
    private readonly ImageEntryCache _images = new();

    /// <summary>The last file of each length added with <see cref="AddJpegPage"/>.</summary>
    private readonly Dictionary<int, ImageEntry> _jpegFiles = [];

    /// <summary>The document title (<c>/Title</c> in the <c>/Info</c> dictionary).</summary>
    public string? Title { get; set; }

    /// <summary>The author (<c>/Author</c>).</summary>
    public string? Author { get; set; }

    /// <summary>The subject (<c>/Subject</c>).</summary>
    public string? Subject { get; set; }

    /// <summary>The creating application (<c>/Creator</c>).</summary>
    public string? Creator { get; set; }

    /// <summary>The producing library (<c>/Producer</c>); defaults to <c>DocuNet</c>.</summary>
    public string? Producer { get; set; } = "DocuNet";

    /// <summary>An optional creation date (<c>/CreationDate</c>). Left unset by default so output is deterministic.</summary>
    public DateTimeOffset? CreationDate { get; set; }

    /// <summary>The number of pages added so far.</summary>
    public int PageCount => _pages.Count;

    /// <summary>Adds a page showing <paramref name="image"/> at its physical size (from its DPI).</summary>
    /// <remarks>
    /// An image with an <see cref="RasterImage.Orientation"/> other than <see cref="ExifOrientation.TopLeft"/> is shown
    /// upright, as <see cref="RasterImage.AutoOrient"/> turns it.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The JPEG quality is outside 1..100.</exception>
    public PdfDocumentBuilder AddImagePage(RasterImage image, PdfImageEncodingOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        image = Upright(image);
        ImageEntry entry = _images.GetOrEncode(image, options);
        _pages.Add(new ImagePage(PageSize(image.WidthPoints), PageSize(image.HeightPoints), entry));
        return this;
    }

    /// <summary>A PDF image has no EXIF orientation, so the pixels of an image page are stored as they are to be shown.</summary>
    private static RasterImage Upright(RasterImage image) =>
        image.Orientation is { } orientation && orientation != ExifOrientation.TopLeft ? image.AutoOrient() : image;

    /// <summary>
    /// Adds a page of <paramref name="size"/> (default <see cref="PdfPageSize.Letter"/>) and lets
    /// <paramref name="draw"/> put text, lines, rectangles and images on it.
    /// </summary>
    /// <example>
    /// <code>
    /// builder.AddPage(page => page
    ///     .DrawText("Invoice", 72, page.Height - 72, fontSize: 24, font: PdfStandardFont.HelveticaBold)
    ///     .DrawLine(72, page.Height - 80, page.Width - 72, page.Height - 80)
    ///     .DrawRectangle(72, 72, 200, 100, fillColor: new RgbaColor(230, 240, 255)));
    /// </code>
    /// </example>
    /// <param name="draw">
    /// Draws the page content; the page builder cannot be used after it returns. If it throws, the exception propagates,
    /// no page is added and the page builder is closed all the same.
    /// </param>
    /// <param name="size">The page size (default US Letter, 612 × 792 pt).</param>
    /// <exception cref="ArgumentException"><paramref name="size"/> is <c>default(PdfPageSize)</c>.</exception>
    public PdfDocumentBuilder AddPage(Action<PdfPageBuilder> draw, PdfPageSize? size = null)
    {
        ArgumentNullException.ThrowIfNull(draw);

        // The size is validated before the callback runs, so it never draws on a page that cannot be saved.
        var page = new PdfPageBuilder(ResolveSize(size, nameof(size)), _images);
        try
        {
            draw(page);
        }
        finally
        {
            page.Close();
        }

        _pages.Add(page.Complete());
        return this;
    }

    /// <summary>
    /// Adds <paramref name="text"/> as a simple text page: word-wrapped between the margins and flowing from the top
    /// margin downwards. Text that does not fit continues on further pages of the same size.
    /// </summary>
    /// <example>
    /// <code>
    /// byte[] pdf = new PdfDocumentBuilder()
    ///     .AddTextPage("Test PDF Page 1")
    ///     .AddTextPage("Test PDF Page 2")
    ///     .ToArray();
    /// </code>
    /// </example>
    /// <param name="text">The text; line breaks start new lines and blank lines are kept.</param>
    /// <param name="size">The page size (default US Letter, 612 × 792 pt).</param>
    /// <param name="fontSize">The font size in points (default 12).</param>
    /// <param name="font">The font (default Helvetica, built into every PDF viewer).</param>
    /// <param name="color">The text color (default opaque black).</param>
    /// <param name="margin">The margin on all four sides, in points (default 72 = 1 inch).</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The font size or margin is invalid, or the page height between the margins cannot fit one line of text
    /// (<paramref name="fontSize"/>).
    /// </exception>
    public PdfDocumentBuilder AddTextPage(
        string text,
        PdfPageSize? size = null,
        double fontSize = 12,
        PdfStandardFont font = PdfStandardFont.Helvetica,
        RgbaColor? color = null,
        double margin = 72)
    {
        ArgumentNullException.ThrowIfNull(text);
        PdfPageSize pageSize = ResolveSize(size, nameof(size));
        PdfStandardFontMetrics.ValidateFontSize(fontSize, nameof(fontSize));
        PdfStandardFontMetrics.EnsureDefined(font);
        if (!double.IsFinite(margin) || margin < 0 || margin * 2 >= pageSize.Width || margin * 2 >= pageSize.Height)
        {
            throw new ArgumentOutOfRangeException(nameof(margin), margin, "The margin must be non-negative and leave room for text on the page.");
        }

        double maxWidth = pageSize.Width - (2 * margin);
        double usableHeight = pageSize.Height - (2 * margin);
        double descent = Math.Max(0, -PdfStandardFontMetrics.GetDescriptor(font).Descent) * fontSize / 1000.0;
        double minLineHeight = fontSize + descent;
        if (usableHeight < minLineHeight)
        {
            // The first line (including its descenders below the baseline) would extend past the bottom margin.
            throw new ArgumentOutOfRangeException(
                nameof(fontSize), fontSize, "The page height between the margins is too small for one line of text at this font size.");
        }

        double top = pageSize.Height - margin;
        double lineHeight = fontSize * PdfPageBuilder.DefaultParagraphLineHeight;
        List<string> lines = PdfPageBuilder.WrapText(text, maxWidth, fontSize, font);

        // Capped in double first: a tiny font on a huge page fits more lines than an int holds.
        double capacity = Math.Floor((usableHeight - minLineHeight) / lineHeight) + 1;
        int linesPerPage = (int)Math.Clamp(capacity, 1, lines.Count);

        // All pages are built before any is added, so a failure never leaves part of the text in the document.
        var pages = new List<IPageEntry>((lines.Count + linesPerPage - 1) / linesPerPage);
        for (int start = 0; start < lines.Count; start += linesPerPage)
        {
            var page = new PdfPageBuilder(pageSize);
            List<string> chunk = lines.GetRange(start, Math.Min(linesPerPage, lines.Count - start));
            page.WriteTextLines(chunk, margin, top - fontSize, fontSize, lineHeight, font, color ?? RgbaColor.Black);
            pages.Add(page.Complete());
        }

        _pages.AddRange(pages);
        return this;
    }

    /// <summary>
    /// Adds a page showing an existing JPEG file, embedded byte-for-byte with <c>/Filter /DCTDecode</c>.
    /// </summary>
    /// <remarks>
    /// When the JPEG carries a valid ICC profile in its <c>APP2 "ICC_PROFILE"</c> markers whose color space matches its
    /// components (gray for one, RGB for three), the image's color space is <c>[/ICCBased stream]</c> with that profile
    /// (embedded once per distinct profile) instead of <c>/DeviceGray</c> or <c>/DeviceRGB</c>. Four-component files are
    /// always <c>/DeviceCMYK</c>; when an Adobe <c>APP14</c> marker says that their inks are stored inverted, the image gets
    /// an inverting <c>/Decode</c> array. When the file has an EXIF orientation, the image is placed with the matching
    /// rotation or reflection so that the page shows it upright; orientations 5–8 swap the page's width and height. The
    /// JPEG data itself is never changed. Adding the same file again embeds it only once.
    /// </remarks>
    /// <param name="jpegBytes">
    /// A complete baseline, extended sequential or progressive JPEG file (8-bit; 1, 3 or 4 components; the formats
    /// <see cref="JpegCodec"/> decodes, so the page can be read back by this library).
    /// </param>
    /// <param name="dpiX">Horizontal resolution of the stored image (before any EXIF orientation); defaults to the JFIF density, else the EXIF resolution, or 72 DPI.</param>
    /// <param name="dpiY">Vertical resolution of the stored image (before any EXIF orientation); defaults to the JFIF density, else the EXIF resolution, or 72 DPI.</param>
    /// <exception cref="DocuNet.Imaging.ImageCodecException">
    /// The data is not a supported JPEG file, or its header states more pixels than any <see cref="DocuNet.Imaging.ImageDecodeLimits"/>
    /// allow to decode (over <see cref="Array.MaxLength"/> bytes).
    /// </exception>
    public PdfDocumentBuilder AddJpegPage(ReadOnlyMemory<byte> jpegBytes, double? dpiX = null, double? dpiY = null)
    {
        JpegHeaderInfo info = JpegHeaderInfo.Read(jpegBytes.Span);
        double resolvedX = dpiX ?? info.DpiX ?? 72.0;
        double resolvedY = dpiY ?? info.DpiY ?? 72.0;
        ValidateDpi(resolvedX, nameof(dpiX));
        ValidateDpi(resolvedY, nameof(dpiY));

        // Everything is validated before the file is remembered, so a rejected one neither stays in memory nor replaces
        // the accepted file of the same length.
        double width = PageSize(info.Width * 72.0 / resolvedX);
        double height = PageSize(info.Height * 72.0 / resolvedY);

        // The stored data is the file itself, so files are compared directly. Only the last file of the same length is
        // looked at: that finds repeated files without comparing every file to every other one.
        ReadOnlySpan<byte> file = jpegBytes.Span;
        if (!_jpegFiles.TryGetValue(file.Length, out ImageEntry? entry) || !file.SequenceEqual(entry.Data))
        {
            byte[]? profile = info.Components == 4 ? null : JpegDecoder.ReadIccProfile(file, MaxJpegIccProfileBytes);
            entry = JpegEntry(
                info.Width, info.Height, info.Components, file.ToArray(), profile, invertedInks: info is { Components: 4, AdobeTransform: not null });
            _jpegFiles[file.Length] = entry;
        }

        _pages.Add(info.Orientation.SwapsAxes()
            ? new ImagePage(height, width, entry, info.Orientation)
            : new ImagePage(width, height, entry, info.Orientation));
        return this;
    }

    /// <summary>
    /// Adds the pages of an HTML document, laid out and paginated with the options' page size and margins (or the
    /// document's CSS <c>@page</c> rule). The pages can be mixed freely with <see cref="AddPage"/>,
    /// <see cref="AddTextPage"/>, <see cref="AddImagePage"/> and <see cref="AddJpegPage"/> pages.
    /// </summary>
    /// <remarks>
    /// The document metadata comes from this builder (<see cref="Title"/>, <see cref="Author"/>, ...); the metadata
    /// properties of <paramref name="options"/> are only used by <see cref="HtmlToPdfConverter"/>. All pages are laid
    /// out before any is added, so a failure leaves the builder unchanged. See <see cref="HtmlToPdfConverter"/> for
    /// the supported HTML and CSS.
    /// </remarks>
    /// <example>
    /// <code>
    /// byte[] pdf = new PdfDocumentBuilder { Title = "Report" }
    ///     .AddHtml("&lt;h1&gt;Report&lt;/h1&gt;&lt;p&gt;Generated from &lt;b&gt;HTML&lt;/b&gt;.&lt;/p&gt;")
    ///     .AddImagePage(chart)
    ///     .ToArray();
    /// </code>
    /// </example>
    /// <param name="html">The HTML document or fragment.</param>
    /// <param name="options">Page geometry, typography, image and resource-limit options (default <see cref="HtmlToPdfOptions"/>).</param>
    /// <exception cref="ArgumentOutOfRangeException">An option is out of range.</exception>
    /// <exception cref="HtmlToPdfException">The HTML exceeds a resource limit of <paramref name="options"/>.</exception>
    public PdfDocumentBuilder AddHtml(string html, HtmlToPdfOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(html);
        options ??= new HtmlToPdfOptions();
        options.Validate(nameof(options));
        AddRenderedPages(HtmlRenderer.Render(html, options).Pages);
        return this;
    }

    /// <summary>Adds pages laid out by the HTML renderer.</summary>
    internal void AddRenderedPages(IEnumerable<DrawnPage> pages) => _pages.AddRange(pages);

    /// <summary>
    /// Writes the document to <paramref name="output"/> (which need not be seekable). Small writes are collected into
    /// blocks of about 64 KB; a save that fails leaves an incomplete PDF (or nothing yet) on the output.
    /// </summary>
    /// <exception cref="InvalidOperationException">No pages were added.</exception>
    public void Save(Stream output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (_pages.Count == 0)
        {
            throw new InvalidOperationException("A PDF document needs at least one page.");
        }

        var stream = new PageStream(PdfWriter.CreateBuffered(output));
        foreach (IPageEntry page in _pages)
        {
            WritePage(stream, page);
        }

        Finish(stream, BuildInfo());
    }

    /// <summary>
    /// Writes image pages straight to <paramref name="output"/> as they are produced, holding only the encoded images of
    /// the pages <see cref="PagesAhead{T}"/> prepares ahead: the forward-only counterpart of <see cref="AddImagePage"/>
    /// followed by <see cref="Save"/>, with identical output (same objects, image and ICC profile deduplication, and this
    /// builder's <c>/Info</c> metadata). Only the keys and references of written images are kept to find repeated ones, not
    /// their data. Small writes are collected into blocks of about 64 KB, so a failure part-way leaves an incomplete PDF
    /// (or nothing yet) on the output.
    /// </summary>
    /// <param name="output">The destination; it need not be seekable.</param>
    /// <param name="pages">The pages, written in order; the raster of each is dropped as soon as it is encoded.</param>
    /// <param name="dpi">The resolution vector pages are rendered at.</param>
    /// <param name="options">How the images are compressed.</param>
    /// <returns>The number of pages written.</returns>
    /// <exception cref="InvalidOperationException">There are no pages (nothing has been written then).</exception>
    internal int StreamImagePages(Stream output, IReadOnlyList<DocumentPage> pages, double dpi, PdfImageEncodingOptions? options)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(pages);
        if (pages.Count == 0)
        {
            throw new InvalidOperationException("A PDF document needs at least one page.");
        }

        var stream = new PageStream(PdfWriter.CreateBuffered(output));
        using PagesAhead<StreamedImagePage> imagePages = EncodeAhead(stream, pages, dpi, options, asynchronous: false, CancellationToken.None);
        for (int i = 0; i < pages.Count; i++)
        {
            WriteStreamedPage(stream, imagePages.GetNext());
        }

        Finish(stream, BuildInfo());
        return stream.Kids.Count;
    }

    /// <summary>
    /// Asynchronously writes the document to <paramref name="output"/> (which need not be seekable), with the same bytes
    /// as <see cref="Save"/> but only asynchronous writes and flushes, so async-only streams (ASP.NET Core response bodies
    /// with <c>AllowSynchronousIO = false</c>, blob upload streams) work. Small writes are collected into blocks of about
    /// 64 KB. Cancellation is checked between pages; a cancelled or failed save leaves an incomplete
    /// PDF (or nothing yet) on the output.
    /// </summary>
    /// <exception cref="InvalidOperationException">No pages were added.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public Task SaveAsync(Stream output, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (_pages.Count == 0)
        {
            throw new InvalidOperationException("A PDF document needs at least one page.");
        }

        return SaveCoreAsync(output, cancellationToken);
    }

    private async Task SaveCoreAsync(Stream output, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var stream = new PageStream(PdfWriter.CreateBuffered(output, deferOutput: true));
        await stream.Writer.WritePendingAsync(cancellationToken).ConfigureAwait(false);
        foreach (IPageEntry page in _pages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            WritePage(stream, page);
            await stream.Writer.WritePendingAsync(cancellationToken).ConfigureAwait(false);
        }

        Finish(stream, BuildInfo());
        await stream.Writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asynchronous counterpart of <see cref="StreamImagePages"/>, with identical output written through the buffered
    /// writer with asynchronous writes only. Cancellation is checked between pages and while they are rendered. The output
    /// is flushed asynchronously at the end.
    /// </summary>
    /// <returns>The number of pages written.</returns>
    /// <exception cref="InvalidOperationException">There are no pages (nothing has been written then).</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    internal Task<int> StreamImagePagesAsync(
        Stream output, IReadOnlyList<DocumentPage> pages, double dpi, PdfImageEncodingOptions? options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(pages);
        if (pages.Count == 0)
        {
            throw new InvalidOperationException("A PDF document needs at least one page.");
        }

        return StreamImagePagesCoreAsync(output, pages, dpi, options, cancellationToken);
    }

    private async Task<int> StreamImagePagesCoreAsync(
        Stream output, IReadOnlyList<DocumentPage> pages, double dpi, PdfImageEncodingOptions? options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var stream = new PageStream(PdfWriter.CreateBuffered(output, deferOutput: true));
        await stream.Writer.WritePendingAsync(cancellationToken).ConfigureAwait(false);
        PagesAhead<StreamedImagePage> imagePages = EncodeAhead(stream, pages, dpi, options, asynchronous: true, cancellationToken);
        await using (imagePages.ConfigureAwait(false))
        {
            for (int i = 0; i < pages.Count; i++)
            {
                WriteStreamedPage(stream, await imagePages.GetNextAsync().ConfigureAwait(false));
                await stream.Writer.WritePendingAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        Finish(stream, BuildInfo());
        await stream.Writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        return stream.Kids.Count;
    }

    /// <summary>The rendered <paramref name="pages"/> with encoded images, ready to be written.</summary>
    private static PagesAhead<StreamedImagePage> EncodeAhead(
        PageStream stream, IReadOnlyList<DocumentPage> pages, double dpi, PdfImageEncodingOptions? options, bool asynchronous, CancellationToken cancellationToken) =>
        new(
            pages,
            dpi,
            (image, _, _) => EncodeImagePage(stream, image, options),
            page => (page.UnwrittenImage?.Data.Length ?? 0L) + (page.UnwrittenImage?.SoftMask?.Data.Length ?? 0L),
            asynchronous,
            cancellationToken);

    /// <summary>Encodes a rendered page unless the same image is already written. Called on several threads at once.</summary>
    private static StreamedImagePage EncodeImagePage(PageStream stream, RasterImage image, PdfImageEncodingOptions? options)
    {
        image = Upright(image);
        ImageContentKey key = stream.ImageHasher.GetKey(image, options ?? PdfImageEncodingOptions.Default);
        ImageEntry? unwritten = stream.StreamedImages.ContainsKey(key) ? null : EncodeImage(image, options);
        return new StreamedImagePage(PageSize(image.WidthPoints), PageSize(image.HeightPoints), key, unwritten);
    }

    /// <summary>Writes one page of <see cref="StreamImagePages"/>, with its image if that is not written yet.</summary>
    private static void WriteStreamedPage(PageStream stream, StreamedImagePage page)
    {
        // Pages prepared at the same time may all hold the same image, so the first one written decides.
        if (!stream.StreamedImages.TryGetValue(page.Key, out PdfIndirectReference? image))
        {
            image = WriteImage(stream.Writer, page.UnwrittenImage!, stream.Resources.IccStreams);
            stream.StreamedImages[page.Key] = image;
        }

        stream.Kids.Add(WriteImagePage(stream.Writer, page.Width, page.Height, ExifOrientation.TopLeft, image, stream.PagesRoot));
    }

    /// <summary>Writes one page (and the resources it needs that are not written yet) and records it in the page tree.</summary>
    private static void WritePage(PageStream stream, IPageEntry page) => stream.Kids.Add(page switch
    {
        ImagePage image => WriteImagePage(
            stream.Writer, image.Width, image.Height, image.Orientation, WriteSharedImage(stream.Writer, image.Image, stream.Resources), stream.PagesRoot),
        DrawnPage drawn => WriteDrawnPage(stream.Writer, drawn, stream.PagesRoot, stream.Resources),
        _ => throw new InvalidOperationException("Unknown page kind."),
    });

    /// <summary>Writes the page tree, the catalog, the optional <c>/Info</c> dictionary and the trailer.</summary>
    private static void Finish(PageStream stream, PdfDictionary? info)
    {
        PdfWriter writer = stream.Writer;
        writer.WriteObject(stream.PagesRoot, Dict(
            ("Type", new PdfName("Pages")),
            ("Kids", new PdfArray(stream.Kids)),
            ("Count", new PdfInteger(stream.Kids.Count))));

        writer.WriteObject(stream.Catalog, Dict(("Type", new PdfName("Catalog")), ("Pages", stream.PagesRoot)));

        PdfIndirectReference? infoReference = info is not null ? writer.WriteObject(info) : null;
        writer.Finish(stream.Catalog, infoReference);
    }

    /// <summary>Returns the document as a byte array.</summary>
    public byte[] ToArray()
    {
        using var buffer = new MemoryStream();
        Save(buffer);
        return buffer.ToArray();
    }

    /// <summary>
    /// Encodes <paramref name="image"/> as an image XObject (with <c>/SMask</c> for alpha and an ICC profile when it
    /// matches the pixel format).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The JPEG quality is outside 1..100.</exception>
    internal static ImageEntry EncodeImage(RasterImage image, PdfImageEncodingOptions? options)
    {
        options ??= PdfImageEncodingOptions.Default;
        if (options.Compression == PdfImageCompression.Jpeg && options.JpegQuality is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.JpegQuality, "JpegQuality must be between 1 and 100.");
        }

        // PDF image samples are written at 8 bits: BGR is swapped to RGB and 16-bit channels are rounded to 8 bits
        // (ConvertTo keeps the ICC profile within a color family). Gray + alpha keeps a DeviceGray color image.
        image = image.Format switch
        {
            PixelFormat.Bgra32 or PixelFormat.Rgba64 => image.ConvertTo(PixelFormat.Rgba32),
            PixelFormat.Bgr24 or PixelFormat.Rgb48 => image.ConvertTo(PixelFormat.Rgb24),
            PixelFormat.Gray16 => image.ConvertTo(PixelFormat.Gray8),
            _ => image,
        };

        ImageEntry entry = image.Format switch
        {
            PixelFormat.GrayAlpha16 => EncodeGrayAlpha(image, options),
            PixelFormat.Rgb24 => EncodeColor(image, options),
            PixelFormat.Gray8 => EncodeColor(image, options),
            PixelFormat.Mono1 => EncodeFlate(image, image, "DeviceGray", bitsPerComponent: 1, colors: 1, options),
            PixelFormat.Rgba32 => EncodeRgba(image, options),
            _ => throw new ArgumentException($"Unsupported pixel format {image.Format}.", nameof(image)),
        };

        if (image.HasIccProfile && IccProfile.IsCompatible(image.IccProfile, image.Format))
        {
            entry = entry with { IccProfile = image.GetIccProfileBytes() };
        }

        return entry;
    }

    /// <summary>An image XObject holding a complete JPEG file as it is (<c>/DCTDecode</c>).</summary>
    /// <param name="width">Width in pixels.</param>
    /// <param name="height">Height in pixels.</param>
    /// <param name="components">Number of color components: 1 (gray), 3 (shown as RGB) or 4 (CMYK).</param>
    /// <param name="jpeg">The JPEG file.</param>
    /// <param name="profile">An ICC profile for the image, ignored when it does not fit the one or three components, or null.</param>
    /// <param name="invertedInks">True to undo an inverted storage of the inks with <c>/Decode</c> (CMYK only).</param>
    internal static ImageEntry JpegEntry(int width, int height, int components, byte[] jpeg, byte[]? profile, bool invertedInks = false)
    {
        string colorSpace = components switch
        {
            1 => "DeviceGray",
            3 => "DeviceRGB",
            _ => "DeviceCMYK",
        };
        var entries = ImageHeader(width, height, colorSpace, bitsPerComponent: 8);
        entries.Add(new("Filter", new PdfName("DCTDecode")));
        if (invertedInks)
        {
            PdfObject zero = new PdfInteger(0);
            PdfObject one = new PdfInteger(1);
            entries.Add(new("Decode", new PdfArray(one, zero, one, zero, one, zero, one, zero)));
        }

        PixelFormat format = components == 1 ? PixelFormat.Gray8 : PixelFormat.Rgb24;
        return new ImageEntry(entries, jpeg, SoftMask: null, profile is not null && IccProfile.IsCompatible(profile, format) ? profile : null);
    }

    /// <summary>Writes a page showing the already written <paramref name="image"/> over its whole area.</summary>
    private static PdfIndirectReference WriteImagePage(
        PdfWriter writer, double width, double height, ExifOrientation orientation, PdfIndirectReference image, PdfIndirectReference parent)
    {
        string matrix = PlacementMatrix(orientation, PdfWriter.FormatReal(width), PdfWriter.FormatReal(height));
        byte[] content = Encoding.ASCII.GetBytes($"q {matrix} cm /Im0 Do Q\n");
        PdfIndirectReference contents = writer.WriteObject(new PdfStream(PdfDictionary.Empty, content));

        PdfDictionary resources = Dict(
            ("XObject", Dict(("Im0", image))),
            ("ProcSet", new PdfArray(new PdfName("PDF"), new PdfName("ImageB"), new PdfName("ImageC"))));

        return writer.WriteObject(Dict(
            ("Type", new PdfName("Page")),
            ("Parent", parent),
            ("MediaBox", new PdfArray(new PdfInteger(0), new PdfInteger(0), Number(width), Number(height))),
            ("Resources", resources),
            ("Contents", contents)));
    }

    /// <summary>
    /// The matrix that maps the unit square of an image stored with <paramref name="orientation"/> onto a page of the
    /// displayed <paramref name="width"/> and <paramref name="height"/>, so that the image is upright.
    /// </summary>
    private static string PlacementMatrix(ExifOrientation orientation, string width, string height) => orientation switch
    {
        ExifOrientation.TopRight => $"-{width} 0 0 {height} {width} 0",
        ExifOrientation.BottomRight => $"-{width} 0 0 -{height} {width} {height}",
        ExifOrientation.BottomLeft => $"{width} 0 0 -{height} 0 {height}",
        ExifOrientation.LeftTop => $"0 -{height} -{width} 0 {width} {height}",
        ExifOrientation.RightTop => $"0 -{height} {width} 0 0 {height}",
        ExifOrientation.RightBottom => $"0 {height} {width} 0 0 0",
        ExifOrientation.LeftBottom => $"0 {height} -{width} 0 {width} 0",
        _ => $"{width} 0 0 {height} 0 0",
    };

    /// <summary>
    /// Writes a page drawn with <see cref="PdfPageBuilder"/>: a Flate-compressed content stream and resources whose
    /// fonts and transparency states are shared document-wide.
    /// </summary>
    private static PdfIndirectReference WriteDrawnPage(PdfWriter writer, DrawnPage page, PdfIndirectReference parent, SharedResources shared)
    {
        var resources = new List<KeyValuePair<string, PdfObject>>();
        if (page.Fonts.Count > 0)
        {
            var fonts = new List<KeyValuePair<string, PdfObject>>(page.Fonts.Count);
            foreach (PdfStandardFont font in page.Fonts)
            {
                fonts.Add(new(PdfPageBuilder.FontResourceName(font), WriteFont(writer, font, shared.Fonts)));
            }

            resources.Add(new("Font", new PdfDictionary(fonts)));
        }

        if (page.ExtGStates.Count > 0)
        {
            var states = new List<KeyValuePair<string, PdfObject>>(page.ExtGStates.Count);
            foreach ((string name, PdfPageBuilder.AlphaState state) in page.ExtGStates)
            {
                states.Add(new(name, WriteExtGState(writer, state, shared.ExtGStates)));
            }

            resources.Add(new("ExtGState", new PdfDictionary(states)));
        }

        if (page.Images.Count > 0)
        {
            var images = new List<KeyValuePair<string, PdfObject>>(page.Images.Count);
            foreach ((string name, ImageEntry image) in page.Images)
            {
                images.Add(new(name, WriteSharedImage(writer, image, shared)));
            }

            resources.Add(new("XObject", new PdfDictionary(images)));
        }

        resources.Add(new("ProcSet", new PdfArray(new PdfName("PDF"), new PdfName("Text"), new PdfName("ImageB"), new PdfName("ImageC"))));

        PdfIndirectReference contents = writer.WriteObject(new PdfStream(
            Dict(("Filter", new PdfName("FlateDecode"))),
            ZlibCompress(page.Content, CompressionLevel.Optimal)));

        double width = PageSize(page.Size.Width);
        double height = PageSize(page.Size.Height);
        return writer.WriteObject(Dict(
            ("Type", new PdfName("Page")),
            ("Parent", parent),
            ("MediaBox", new PdfArray(new PdfInteger(0), new PdfInteger(0), Number(width), Number(height))),
            ("Resources", new PdfDictionary(resources)),
            ("Contents", contents)));
    }

    /// <summary>
    /// Writes a Standard 14 font dictionary (<c>/Type1</c>, no embedded program) and its <c>/FontDescriptor</c> once per
    /// document. Text fonts get <c>/WinAnsiEncoding</c>; every font gets its built-in <c>/Widths</c>, so all readers lay
    /// text out identically. Because <c>/FirstChar</c>, <c>/LastChar</c> and <c>/Widths</c> are present, ISO 32000-1
    /// Table 111 requires the <c>/FontDescriptor</c> too; it carries the Adobe AFM font-wide metrics.
    /// </summary>
    private static PdfIndirectReference WriteFont(PdfWriter writer, PdfStandardFont font, Dictionary<PdfStandardFont, PdfIndirectReference> written)
    {
        if (written.TryGetValue(font, out PdfIndirectReference? existing))
        {
            return existing;
        }

        bool winAnsi = PdfStandardFontMetrics.UsesWinAnsiEncoding(font);
        int first = PdfStandardFontMetrics.FirstCode;
        int last = winAnsi ? PdfStandardFontMetrics.LastCode : 0x7E;
        ReadOnlySpan<short> table = PdfStandardFontMetrics.WidthTable(font);
        var widths = new List<PdfObject>(last - first + 1);
        for (int code = first; code <= last; code++)
        {
            widths.Add(new PdfInteger(table[code - first]));
        }

        string baseFont = PdfStandardFontMetrics.GetBaseFontName(font);
        PdfIndirectReference descriptor = writer.WriteObject(FontDescriptor(baseFont, PdfStandardFontMetrics.GetDescriptor(font)));

        var entries = new List<KeyValuePair<string, PdfObject>>
        {
            new("Type", new PdfName("Font")),
            new("Subtype", new PdfName("Type1")),
            new("BaseFont", new PdfName(baseFont)),
        };
        if (winAnsi)
        {
            entries.Add(new("Encoding", new PdfName("WinAnsiEncoding")));
        }

        entries.Add(new("FirstChar", new PdfInteger(first)));
        entries.Add(new("LastChar", new PdfInteger(last)));
        entries.Add(new("Widths", new PdfArray(widths)));
        entries.Add(new("FontDescriptor", descriptor));

        PdfIndirectReference reference = writer.WriteObject(new PdfDictionary(entries));
        written[font] = reference;
        return reference;
    }

    /// <summary>A <c>/FontDescriptor</c> dictionary (ISO 32000-1 Table 122) for a non-embedded Standard 14 font.</summary>
    private static PdfDictionary FontDescriptor(string baseFont, FontDescriptorMetrics metrics) => Dict(
        ("Type", new PdfName("FontDescriptor")),
        ("FontName", new PdfName(baseFont)),
        ("Flags", new PdfInteger(metrics.Flags)),
        ("FontBBox", new PdfArray(
            new PdfInteger(metrics.BBoxLeft), new PdfInteger(metrics.BBoxBottom), new PdfInteger(metrics.BBoxRight), new PdfInteger(metrics.BBoxTop))),
        ("ItalicAngle", Number(metrics.ItalicAngle)),
        ("Ascent", new PdfInteger(metrics.Ascent)),
        ("Descent", new PdfInteger(metrics.Descent)),
        ("CapHeight", new PdfInteger(metrics.CapHeight)),
        ("StemV", new PdfInteger(metrics.StemV)));

    /// <summary>Writes a constant-alpha <c>/ExtGState</c> once per distinct fill/stroke alpha pair.</summary>
    private static PdfIndirectReference WriteExtGState(
        PdfWriter writer, PdfPageBuilder.AlphaState state, Dictionary<PdfPageBuilder.AlphaState, PdfIndirectReference> written)
    {
        if (written.TryGetValue(state, out PdfIndirectReference? existing))
        {
            return existing;
        }

        var entries = new List<KeyValuePair<string, PdfObject>> { new("Type", new PdfName("ExtGState")) };
        if (state.Fill is { } fill)
        {
            entries.Add(new("ca", Alpha(fill)));
        }

        if (state.Stroke is { } stroke)
        {
            entries.Add(new("CA", Alpha(stroke)));
        }

        PdfIndirectReference reference = writer.WriteObject(new PdfDictionary(entries));
        written[state] = reference;
        return reference;

        static PdfObject Alpha(byte value) => new PdfReal(Math.Round(value / 255.0, 4));
    }

    /// <summary>Writes an image once per document: pages showing the same entry reference one object.</summary>
    private static PdfIndirectReference WriteSharedImage(PdfWriter writer, ImageEntry image, SharedResources shared)
    {
        if (!shared.Images.TryGetValue(image, out PdfIndirectReference? reference))
        {
            reference = WriteImage(writer, image, shared.IccStreams);
            shared.Images[image] = reference;
        }

        return reference;
    }

    private static PdfIndirectReference WriteImage(PdfWriter writer, ImageEntry image, Dictionary<string, PdfIndirectReference> iccStreams)
    {
        var entries = new List<KeyValuePair<string, PdfObject>>(image.Entries);
        if (image.SoftMask is { } mask)
        {
            entries.Add(new("SMask", WriteImage(writer, mask, iccStreams)));
        }

        if (image.IccProfile is { } profile)
        {
            int index = entries.FindIndex(e => e.Key == "ColorSpace");
            entries[index] = new("ColorSpace", new PdfArray(new PdfName("ICCBased"), WriteIccProfile(writer, profile, iccStreams)));
        }

        return writer.WriteObject(new PdfStream(new PdfDictionary(entries), image.Data));
    }

    /// <summary>
    /// Writes an ICC profile as a Flate-compressed <c>/ICCBased</c> stream (§8.6.5.5) with <c>/N</c> and a device
    /// <c>/Alternate</c>, once per distinct profile (keyed by SHA-256): pages sharing a profile reference one stream.
    /// </summary>
    private static PdfIndirectReference WriteIccProfile(PdfWriter writer, byte[] profile, Dictionary<string, PdfIndirectReference> iccStreams)
    {
        string key = Convert.ToHexString(SHA256.HashData(profile));
        if (iccStreams.TryGetValue(key, out PdfIndirectReference? existing))
        {
            return existing;
        }

        bool gray = IccProfile.ReadColorSpace(profile) == IccColorSpace.Gray;
        PdfDictionary dictionary = Dict(
            ("N", new PdfInteger(gray ? 1 : 3)),
            ("Alternate", new PdfName(gray ? "DeviceGray" : "DeviceRGB")),
            ("Filter", new PdfName("FlateDecode")));

        PdfIndirectReference reference = writer.WriteObject(new PdfStream(dictionary, ZlibCompress(profile, CompressionLevel.Optimal)));
        iccStreams[key] = reference;
        return reference;
    }

    private PdfDictionary? BuildInfo() =>
        BuildInfo(Title, Author, Subject, Creator, Producer, CreationDate);

    internal static PdfDictionary? BuildInfo(
        string? title,
        string? author,
        string? subject,
        string? creator,
        string? producer,
        DateTimeOffset? creationDate)
    {
        var entries = new List<KeyValuePair<string, PdfObject>>();
        AddText(entries, "Title", title);
        AddText(entries, "Author", author);
        AddText(entries, "Subject", subject);
        AddText(entries, "Creator", creator);
        AddText(entries, "Producer", producer);
        if (creationDate is { } date)
        {
            entries.Add(new("CreationDate", new PdfString(Encoding.ASCII.GetBytes(FormatDate(date)))));
        }

        return entries.Count == 0 ? null : new PdfDictionary(entries);
    }

    /// <summary>Formats a PDF date string (§7.9.4), e.g. <c>D:20240131235959+01'00'</c>.</summary>
    internal static string FormatDate(DateTimeOffset date)
    {
        TimeSpan offset = date.Offset;
        string zone = "Z";
        if (offset != TimeSpan.Zero)
        {
            char sign = offset < TimeSpan.Zero ? '-' : '+';
            zone = string.Create(CultureInfo.InvariantCulture, $"{sign}{Math.Abs(offset.Hours):D2}'{Math.Abs(offset.Minutes):D2}'");
        }

        return "D:" + date.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + zone;
    }

    /// <summary>
    /// Encodes a PDF "text string" (§7.9.2.2): printable ASCII as-is, anything else as UTF-16BE with a byte-order mark.
    /// </summary>
    internal static PdfString TextString(string text)
    {
        bool ascii = text.All(c => c is >= ' ' and <= '~');
        if (ascii)
        {
            return new PdfString(Encoding.ASCII.GetBytes(text));
        }

        byte[] utf16 = Encoding.BigEndianUnicode.GetBytes(text);
        byte[] bytes = new byte[utf16.Length + 2];
        bytes[0] = 0xFE;
        bytes[1] = 0xFF;
        utf16.CopyTo(bytes, 2);
        return new PdfString(bytes);
    }

    private static void AddText(List<KeyValuePair<string, PdfObject>> entries, string key, string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            entries.Add(new(key, TextString(value)));
        }
    }

    private static ImageEntry EncodeColor(RasterImage colorImage, PdfImageEncodingOptions options)
    {
        bool gray = colorImage.Format == PixelFormat.Gray8;
        string colorSpace = gray ? "DeviceGray" : "DeviceRGB";
        if (options.Compression == PdfImageCompression.Jpeg)
        {
            using var jpeg = new MemoryStream();
            // The profile goes into an /ICCBased color space, so it is not duplicated in APP2 markers of the JPEG data.
            new JpegCodec().Encode(
                Document.FromRaster(colorImage.WithIccProfileSharingBuffer(null)),
                jpeg,
                new EncodeOptions { Quality = options.JpegQuality });

            var entries = ImageHeader(colorImage.Width, colorImage.Height, colorSpace, bitsPerComponent: 8);
            entries.Add(new("Filter", new PdfName("DCTDecode")));
            return new ImageEntry(entries, jpeg.ToArray(), SoftMask: null);
        }

        return EncodeFlate(colorImage, colorImage, colorSpace, bitsPerComponent: 8, colors: gray ? 1 : 3, options);
    }

    private static ImageEntry EncodeRgba(RasterImage image, PdfImageEncodingOptions options)
    {
        int pixels = image.Width * image.Height;
        byte[] rgb = new byte[checked(pixels * 3)];
        byte[] alpha = new byte[pixels];
        ReadOnlySpan<byte> source = image.ReadOnlyData;
        for (int i = 0; i < pixels; i++)
        {
            int s = i * 4;
            int d = i * 3;
            rgb[d] = source[s];
            rgb[d + 1] = source[s + 1];
            rgb[d + 2] = source[s + 2];
            alpha[i] = source[s + 3];
        }

        var colorImage = new RasterImage(image.Width, image.Height, PixelFormat.Rgb24, rgb, image.DpiX, image.DpiY);
        ImageEntry color = EncodeColor(colorImage, options);

        // The alpha channel is always lossless: JPEG artefacts in a mask would show as halos.
        var alphaImage = new RasterImage(image.Width, image.Height, PixelFormat.Gray8, alpha, image.DpiX, image.DpiY);
        ImageEntry softMask = EncodeFlate(image, alphaImage, "DeviceGray", bitsPerComponent: 8, colors: 1, options);
        return color with { SoftMask = softMask };
    }

    private static ImageEntry EncodeGrayAlpha(RasterImage image, PdfImageEncodingOptions options)
    {
        int pixels = image.Width * image.Height;
        byte[] gray = new byte[pixels];
        byte[] alpha = new byte[pixels];
        ReadOnlySpan<byte> source = image.ReadOnlyData;
        for (int i = 0; i < pixels; i++)
        {
            gray[i] = source[i * 2];
            alpha[i] = source[(i * 2) + 1];
        }

        var colorImage = new RasterImage(image.Width, image.Height, PixelFormat.Gray8, gray, image.DpiX, image.DpiY);
        ImageEntry color = EncodeColor(colorImage, options);

        // The alpha channel is always lossless: JPEG artefacts in a mask would show as halos.
        var alphaImage = new RasterImage(image.Width, image.Height, PixelFormat.Gray8, alpha, image.DpiX, image.DpiY);
        ImageEntry softMask = EncodeFlate(image, alphaImage, "DeviceGray", bitsPerComponent: 8, colors: 1, options);
        return color with { SoftMask = softMask };
    }

    private static ImageEntry EncodeFlate(
        RasterImage image,
        RasterImage samples,
        string colorSpace,
        int bitsPerComponent,
        int colors,
        PdfImageEncodingOptions options)
    {
        var entries = ImageHeader(image.Width, image.Height, colorSpace, bitsPerComponent);
        entries.Add(new("Filter", new PdfName("FlateDecode")));

        if (!ParallelImageDeflate.TryCompress(samples, options.UsePngPredictor, options.FlateLevel, Environment.ProcessorCount, out byte[] data))
        {
            data = options.UsePngPredictor
                ? ZlibCompressUpPredicted(Pixels(samples), samples.Stride, samples.Height, options.FlateLevel)
                : ZlibCompress(Pixels(samples), options.FlateLevel);
        }

        if (options.UsePngPredictor)
        {
            entries.Add(new("DecodeParms", Dict(
                ("Predictor", new PdfInteger(12)),
                ("Colors", new PdfInteger(colors)),
                ("BitsPerComponent", new PdfInteger(bitsPerComponent)),
                ("Columns", new PdfInteger(image.Width)))));
        }

        return new ImageEntry(entries, data, SoftMask: null);
    }

    /// <summary>
    /// Zlib-compresses the samples with every row prefixed by PNG filter type 2 ("Up") and stored as the difference to
    /// the row above. Rows are filtered one at a time straight into the compressor, so no filtered copy of the whole
    /// image is ever allocated.
    /// </summary>
    private static byte[] ZlibCompressUpPredicted(ReadOnlySpan<byte> samples, int rowBytes, int height, CompressionLevel level)
    {
        // Filtered rows are batched into a buffer of about 1 MiB so the compressor sees large writes.
        int filteredRowBytes = rowBytes + 1;
        int rowsPerBatch = Math.Clamp((1024 * 1024) / filteredRowBytes, 1, height);
        byte[] batch = new byte[filteredRowBytes * rowsPerBatch];

        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, level, leaveOpen: true))
        {
            int used = 0;
            for (int y = 0; y < height; y++)
            {
                Span<byte> filtered = batch.AsSpan(used, filteredRowBytes);
                filtered[0] = 2;
                FilterUp(samples, rowBytes, y, 0, filtered[1..]);
                used += filteredRowBytes;
                if (used == batch.Length || y == height - 1)
                {
                    zlib.Write(batch, 0, used);
                    used = 0;
                }
            }
        }

        return output.ToArray();
    }

    /// <summary>
    /// Fills <paramref name="target"/> with the bytes of row <paramref name="y"/> from byte <paramref name="start"/> on, as
    /// the bytewise difference to the row above (the first row as is).
    /// </summary>
    /// <remarks>
    /// Fully optimized from the first call: with tiered compilation, this loop could stay slow enough to add a third to the
    /// time of a text page on one core.
    /// </remarks>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    internal static void FilterUp(ReadOnlySpan<byte> samples, int rowBytes, int y, int start, Span<byte> target)
    {
        ReadOnlySpan<byte> row = samples.Slice((y * rowBytes) + start, target.Length);
        if (y == 0)
        {
            row.CopyTo(target);
            return;
        }

        ReadOnlySpan<byte> above = samples.Slice(((y - 1) * rowBytes) + start, target.Length);
        int x = 0;
        if (Vector.IsHardwareAccelerated)
        {
            for (; x <= target.Length - Vector<byte>.Count; x += Vector<byte>.Count)
            {
                (new Vector<byte>(row[x..]) - new Vector<byte>(above[x..])).CopyTo(target[x..]);
            }
        }

        for (; x < target.Length; x++)
        {
            target[x] = (byte)(row[x] - above[x]);
        }
    }

    private static byte[] ZlibCompress(ReadOnlySpan<byte> data, CompressionLevel level)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, level, leaveOpen: true))
        {
            zlib.Write(data);
        }

        return output.ToArray();
    }

    private static ReadOnlySpan<byte> Pixels(RasterImage image) => image.ReadOnlyData[..(image.Stride * image.Height)];

    private static List<KeyValuePair<string, PdfObject>> ImageHeader(int width, int height, string colorSpace, int bitsPerComponent) =>
    [
        new("Type", new PdfName("XObject")),
        new("Subtype", new PdfName("Image")),
        new("Width", new PdfInteger(width)),
        new("Height", new PdfInteger(height)),
        new("ColorSpace", new PdfName(colorSpace)),
        new("BitsPerComponent", new PdfInteger(bitsPerComponent)),
    ];

    /// <summary>
    /// Validates a page dimension: it must be finite and positive, and still positive once written with
    /// <see cref="PdfWriter.FormatReal"/> (an extreme DPI can make it round to a zero-area <c>/MediaBox</c>).
    /// </summary>
    private static double PageSize(double points)
    {
        if (!double.IsFinite(points) || points <= 0)
        {
            throw new ArgumentException($"Invalid page dimension {points} points.");
        }

        string written;
        try
        {
            written = PdfWriter.FormatReal(points);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            throw new ArgumentException($"Invalid page dimension {points} points.", ex);
        }

        if (double.Parse(written, CultureInfo.InvariantCulture) <= 0)
        {
            throw new ArgumentException($"The page dimension {points} points is too small to be written (check the image DPI).");
        }

        return points;
    }

    private static void ValidateDpi(double dpi, string paramName)
    {
        if (!double.IsFinite(dpi) || dpi <= 0)
        {
            throw new ArgumentOutOfRangeException(paramName, dpi, "DPI must be a positive, finite number.");
        }
    }

    /// <summary>An integer object for whole numbers, a real otherwise.</summary>
    private static PdfObject Number(double value) =>
        double.IsInteger(value) && Math.Abs(value) < int.MaxValue ? new PdfInteger((long)value) : new PdfReal(value);

    private static PdfDictionary Dict(params ReadOnlySpan<(string Key, PdfObject Value)> entries)
    {
        var list = new List<KeyValuePair<string, PdfObject>>(entries.Length);
        foreach ((string key, PdfObject value) in entries)
        {
            list.Add(new(key, value));
        }

        return new PdfDictionary(list);
    }

    private static PdfPageSize ResolveSize(PdfPageSize? size, string paramName)
    {
        PdfPageSize resolved = size ?? PdfPageSize.Letter;
        resolved.EnsureValid(paramName);
        return resolved;
    }

    /// <param name="Entries">The image dictionary entries (with a device <c>/ColorSpace</c>).</param>
    /// <param name="Data">The encoded samples.</param>
    /// <param name="SoftMask">The alpha channel as a soft-mask image, or null.</param>
    /// <param name="IccProfile">An ICC profile replacing the device color space with <c>/ICCBased</c>, or null.</param>
    internal sealed record ImageEntry(
        IReadOnlyList<KeyValuePair<string, PdfObject>> Entries, byte[] Data, ImageEntry? SoftMask, byte[]? IccProfile = null);

    /// <summary>A page of the document, written by <see cref="Save"/>.</summary>
    internal interface IPageEntry;

    /// <summary>A page showing one image over its whole area (<see cref="AddImagePage"/>, <see cref="AddJpegPage"/>).</summary>
    /// <param name="Width">The page width in points, as displayed.</param>
    /// <param name="Height">The page height in points, as displayed.</param>
    /// <param name="Image">The image.</param>
    /// <param name="Orientation">How the stored image must be turned to be upright.</param>
    private sealed record ImagePage(
        double Width, double Height, ImageEntry Image, ExifOrientation Orientation = ExifOrientation.TopLeft) : IPageEntry;

    /// <summary>A page of <see cref="StreamImagePages"/>.</summary>
    /// <param name="Width">The page width in points.</param>
    /// <param name="Height">The page height in points.</param>
    /// <param name="Key">Identifies the image.</param>
    /// <param name="UnwrittenImage">The image, or null when an earlier page had already written the same one.</param>
    private sealed record StreamedImagePage(double Width, double Height, ImageContentKey Key, ImageEntry? UnwrittenImage);

    /// <summary>
    /// The images of one document, so that adding or drawing an image again reuses its encoded entry (which the document
    /// writes once), also when it is another <see cref="RasterImage"/> with the same content.
    /// </summary>
    /// <remarks>
    /// Images are matched by <see cref="ImageContentKey"/>, computed anew each time because pixels may be changed between
    /// two drawings. No pixels are kept, and the entries are held weakly: the pages showing them keep them alive, so those
    /// of a page that was never added (its drawing threw) are released.
    /// </remarks>
    internal sealed class ImageEntryCache
    {
        private readonly ImageContentHasher _hasher = new();
        private readonly Dictionary<ImageContentKey, WeakReference<ImageEntry>> _entries = [];

        /// <summary><see cref="EncodeImage"/>, or its earlier result for the same content and options.</summary>
        public ImageEntry GetOrEncode(RasterImage image, PdfImageEncodingOptions? options)
        {
            ImageContentKey key = _hasher.GetKey(image, options ?? PdfImageEncodingOptions.Default);
            if (_entries.TryGetValue(key, out WeakReference<ImageEntry>? known) && known.TryGetTarget(out ImageEntry? entry))
            {
                return entry;
            }

            entry = EncodeImage(image, options);
            _entries[key] = new WeakReference<ImageEntry>(entry);
            return entry;
        }
    }

    /// <summary>A page drawn with <see cref="PdfPageBuilder"/>.</summary>
    /// <param name="Size">The page size.</param>
    /// <param name="Content">The uncompressed content stream.</param>
    /// <param name="Fonts">The fonts the content selects (resource names from <see cref="PdfPageBuilder.FontResourceName"/>).</param>
    /// <param name="ExtGStates">The transparency states, by resource name.</param>
    /// <param name="Images">The image XObjects, by resource name.</param>
    internal sealed record DrawnPage(
        PdfPageSize Size,
        byte[] Content,
        IReadOnlyList<PdfStandardFont> Fonts,
        IReadOnlyList<(string Name, PdfPageBuilder.AlphaState State)> ExtGStates,
        IReadOnlyList<(string Name, ImageEntry Image)> Images) : IPageEntry;

    /// <summary>
    /// The state of a document being written page by page through a forward-only <see cref="PdfWriter"/>: the catalog
    /// and page tree root are allocated up front, pages are written as they arrive, and only their references are kept
    /// until <see cref="Finish"/> writes the page tree.
    /// </summary>
    private sealed class PageStream
    {
        public PageStream(PdfWriter writer)
        {
            Writer = writer;
            Catalog = Writer.Allocate();
            PagesRoot = Writer.Allocate();
        }

        public PdfWriter Writer { get; }

        public PdfIndirectReference Catalog { get; }

        public PdfIndirectReference PagesRoot { get; }

        public List<PdfObject> Kids { get; } = [];

        public SharedResources Resources { get; } = new();

        /// <summary>Computes the keys of <see cref="StreamedImages"/>.</summary>
        public ImageContentHasher ImageHasher { get; } = new();

        /// <summary>The images written by <see cref="StreamImagePages"/>; looked up on other threads by the pages prepared ahead.</summary>
        public ConcurrentDictionary<ImageContentKey, PdfIndirectReference> StreamedImages { get; } = [];
    }

    /// <summary>Objects written once per document and shared by every page that uses them.</summary>
    private sealed class SharedResources
    {
        public Dictionary<string, PdfIndirectReference> IccStreams { get; } = new(StringComparer.Ordinal);

        public Dictionary<PdfStandardFont, PdfIndirectReference> Fonts { get; } = [];

        public Dictionary<PdfPageBuilder.AlphaState, PdfIndirectReference> ExtGStates { get; } = [];

        /// <summary>Image XObjects by entry identity (entries are records, so value equality must not be used).</summary>
        public Dictionary<ImageEntry, PdfIndirectReference> Images { get; } = new(ReferenceEqualityComparer.Instance);
    }
}
