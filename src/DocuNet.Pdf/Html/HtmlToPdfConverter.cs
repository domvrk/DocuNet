using System.Text;
using DocuNet.Pdf.Writing;

namespace DocuNet.Pdf.Html;

/// <summary>
/// Converts HTML with CSS to paginated PDF, in pure managed code with no browser, no external dependencies and no
/// reflection (Native AOT and trimming safe). Text uses the PDF Standard 14 fonts, so output is identical on every
/// platform.
/// </summary>
/// <remarks>
/// <para>Supported HTML and CSS:</para>
/// <list type="bullet">
///   <item>A lenient HTML parser: implicit <c>html</c>/<c>head</c>/<c>body</c>, void and raw-text elements, implicit end
///   tags (<c>p</c>, <c>li</c>, <c>dt</c>/<c>dd</c>, table parts), comments, named and numeric character references.
///   Scripts are never run.</item>
///   <item><c>&lt;style&gt;</c> sheets (including <c>@media print</c> and <c>@page</c> <c>size</c>/<c>margin</c>) and
///   <c>style</c> attributes over a default style sheet, with selectors by type, class, id, attribute, <c>*</c>,
///   descendant/child/sibling combinators and <c>:first-child</c>/<c>:last-child</c>, and the standard cascade
///   (origin, <c>!important</c>, specificity, source order) and inheritance.</item>
///   <item>Block layout with margin collapsing, padding, per-side borders, backgrounds, <c>width</c>/<c>min-width</c>/
///   <c>max-width</c>/<c>height</c>, <c>box-sizing</c> and <c>margin: auto</c> centring; inline layout with mixed fonts,
///   word wrapping, <c>text-align</c> (including <c>justify</c>), <c>white-space</c>, decorations, sub/superscripts and
///   inline images and inline-blocks; lists; tables with <c>colspan</c>/<c>rowspan</c>, automatic column widths and
///   repeated header rows; <c>data:</c> URI images (PNG, JPEG, BMP, TIFF, GIF).</item>
///   <item>Pagination with automatic breaks between lines, rows and images, and <c>page-break-before</c>/<c>-after</c>/
///   <c>-inside</c> (and <c>break-*</c>).</item>
/// </list>
/// <para>
/// Not supported: JavaScript, external style sheets and fonts, floats and positioning (content stays in normal flow),
/// flexbox and grid (laid out as blocks), background images, rounded corners, dashed/dotted borders (drawn solid),
/// and characters outside Windows-1252 (drawn as <c>?</c>).
/// </para>
/// <para>
/// Untrusted HTML is bounded by <see cref="HtmlToPdfOptions.MaxHtmlBytes"/>, <see cref="HtmlToPdfOptions.MaxDomDepth"/>,
/// <see cref="HtmlToPdfOptions.MaxDomNodes"/>, <see cref="HtmlToPdfOptions.MaxPages"/>,
/// <see cref="HtmlToPdfOptions.MaxCssWork"/> and <see cref="HtmlToPdfOptions.ImageDecodeLimits"/> (whose
/// <c>MaxTotalPixelBytes</c> bounds all decoded <c>data:</c> URI images together); no file or network access happens unless an
/// <see cref="HtmlToPdfOptions.ImageResolver"/> is supplied.
/// </para>
/// <para>
/// The overloads taking an output stream lay out the whole document before writing any of it, then collect small writes
/// into blocks of about 64 KB. A conversion that fails or is cancelled while writing leaves an incomplete PDF (or
/// nothing yet) on the output.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// byte[] pdf = HtmlToPdfConverter.Convert(
///     "&lt;h1&gt;Invoice&lt;/h1&gt;&lt;table border=1&gt;&lt;tr&gt;&lt;th&gt;Item&lt;/th&gt;&lt;th&gt;Price&lt;/th&gt;&lt;/tr&gt;&lt;/table&gt;",
///     new HtmlToPdfOptions { PageSize = PdfPageSize.A4 });
/// </code>
/// </example>
public static class HtmlToPdfConverter
{
    private const int ReadChunkSize = 81920;

    /// <summary>Converts <paramref name="html"/> to a PDF document.</summary>
    /// <param name="html">The HTML document or fragment.</param>
    /// <param name="options">Conversion options (default <see cref="HtmlToPdfOptions"/>).</param>
    /// <returns>The PDF file.</returns>
    /// <exception cref="ArgumentOutOfRangeException">An option is out of range.</exception>
    /// <exception cref="HtmlToPdfException">The HTML exceeds a resource limit of <paramref name="options"/>.</exception>
    public static byte[] Convert(string html, HtmlToPdfOptions? options = null)
    {
        using var output = new MemoryStream();
        Convert(html, output, options);
        return output.ToArray();
    }

    /// <summary>Converts <paramref name="html"/> to a PDF document written to <paramref name="output"/> (which need not be seekable).</summary>
    /// <param name="html">The HTML document or fragment.</param>
    /// <param name="output">The stream the PDF is written to; it is left open.</param>
    /// <param name="options">Conversion options (default <see cref="HtmlToPdfOptions"/>).</param>
    /// <exception cref="ArgumentOutOfRangeException">An option is out of range.</exception>
    /// <exception cref="HtmlToPdfException">The HTML exceeds a resource limit of <paramref name="options"/>.</exception>
    public static void Convert(string html, Stream output, HtmlToPdfOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(html);
        ArgumentNullException.ThrowIfNull(output);
        options = Validated(options);
        CreateBuilder(html, options, fromStream: false, CancellationToken.None).Save(output);
    }

    /// <summary>
    /// Reads HTML from <paramref name="htmlStream"/> (at most <see cref="HtmlToPdfOptions.MaxHtmlBytes"/> bytes) and
    /// writes the PDF to <paramref name="output"/>.
    /// </summary>
    /// <param name="htmlStream">The HTML input; read to its end and left open.</param>
    /// <param name="output">The stream the PDF is written to; it is left open.</param>
    /// <param name="options">Conversion options (default <see cref="HtmlToPdfOptions"/>).</param>
    /// <param name="encoding">
    /// The text encoding of the input; when null it is detected from a byte order mark or a <c>&lt;meta charset&gt;</c>
    /// declaration (UTF-8, UTF-16, ISO-8859-1/Windows-1252), defaulting to UTF-8. Like a browser, decoding never fails:
    /// an encoding created to throw on invalid bytes decodes them to U+FFFD instead.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">An option is out of range.</exception>
    /// <exception cref="HtmlToPdfException">The HTML exceeds a resource limit of <paramref name="options"/>.</exception>
    public static void Convert(Stream htmlStream, Stream output, HtmlToPdfOptions? options = null, Encoding? encoding = null)
    {
        ArgumentNullException.ThrowIfNull(htmlStream);
        ArgumentNullException.ThrowIfNull(output);
        options = Validated(options);
        string html = ReadHtml(htmlStream, options.MaxHtmlBytes, encoding);
        CreateBuilder(html, options, fromStream: true, CancellationToken.None).Save(output);
    }

    /// <summary>
    /// Converts <paramref name="html"/> and writes the PDF to <paramref name="output"/> with asynchronous writes only
    /// (layout itself is synchronous, CPU-bound work, which checks <paramref name="cancellationToken"/> as it goes).
    /// </summary>
    /// <param name="html">The HTML document or fragment.</param>
    /// <param name="output">The stream the PDF is written to; it is left open.</param>
    /// <param name="options">Conversion options (default <see cref="HtmlToPdfOptions"/>).</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <exception cref="ArgumentOutOfRangeException">An option is out of range.</exception>
    /// <exception cref="HtmlToPdfException">The HTML exceeds a resource limit of <paramref name="options"/> (thrown by the returned task).</exception>
    public static Task ConvertAsync(string html, Stream output, HtmlToPdfOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(html);
        ArgumentNullException.ThrowIfNull(output);
        options = Validated(options);
        return ConvertCoreAsync(html, output, options, cancellationToken);
    }

    /// <summary>
    /// Reads HTML from <paramref name="htmlStream"/> and writes the PDF to <paramref name="output"/>, using
    /// asynchronous reads and writes only.
    /// </summary>
    /// <param name="htmlStream">The HTML input; read to its end (at most <see cref="HtmlToPdfOptions.MaxHtmlBytes"/> bytes) and left open.</param>
    /// <param name="output">The stream the PDF is written to; it is left open.</param>
    /// <param name="options">Conversion options (default <see cref="HtmlToPdfOptions"/>).</param>
    /// <param name="encoding">The text encoding of the input, or null to detect it (see <see cref="Convert(Stream, Stream, HtmlToPdfOptions?, Encoding?)"/>).</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <exception cref="ArgumentOutOfRangeException">An option is out of range.</exception>
    /// <exception cref="HtmlToPdfException">The HTML exceeds a resource limit of <paramref name="options"/> (thrown by the returned task).</exception>
    public static Task ConvertAsync(
        Stream htmlStream, Stream output, HtmlToPdfOptions? options = null, Encoding? encoding = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(htmlStream);
        ArgumentNullException.ThrowIfNull(output);
        options = Validated(options);
        return ConvertStreamCoreAsync(htmlStream, output, options, encoding, cancellationToken);
    }

    private static async Task ConvertCoreAsync(string html, Stream output, HtmlToPdfOptions options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PdfDocumentBuilder builder = CreateBuilder(html, options, fromStream: false, cancellationToken);
        await builder.SaveAsync(output, cancellationToken).ConfigureAwait(false);
    }

    private static async Task ConvertStreamCoreAsync(Stream htmlStream, Stream output, HtmlToPdfOptions options, Encoding? encoding, CancellationToken cancellationToken)
    {
        string html = await ReadHtmlAsync(htmlStream, options.MaxHtmlBytes, encoding, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        PdfDocumentBuilder builder = CreateBuilder(html, options, fromStream: true, cancellationToken);
        await builder.SaveAsync(output, cancellationToken).ConfigureAwait(false);
    }

    private static HtmlToPdfOptions Validated(HtmlToPdfOptions? options)
    {
        options ??= new HtmlToPdfOptions();
        options.Validate(nameof(options));
        return options;
    }

    /// <param name="html">The HTML text.</param>
    /// <param name="options">The validated options.</param>
    /// <param name="fromStream">
    /// The HTML was read from a stream, whose raw byte count was already held to <see cref="HtmlToPdfOptions.MaxHtmlBytes"/>
    /// (its decoded text may take more UTF-8 bytes, as Latin-1 input does, and is not measured again).
    /// </param>
    /// <param name="cancellationToken">Checked throughout the conversion.</param>
    private static PdfDocumentBuilder CreateBuilder(string html, HtmlToPdfOptions options, bool fromStream, CancellationToken cancellationToken)
    {
        HtmlRenderResult result = HtmlRenderer.Render(html, options, cancellationToken, checkUtf8Size: !fromStream);
        var builder = new PdfDocumentBuilder
        {
            Title = result.Title,
            Author = options.Author,
            Subject = options.Subject,
            Creator = options.Creator,
            Producer = options.Producer,
            CreationDate = options.CreationDate,
        };
        builder.AddRenderedPages(result.Pages);
        return builder;
    }

    private static string ReadHtml(Stream input, int maxBytes, Encoding? encoding)
    {
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[ChunkSize(maxBytes)];
        int read;
        while ((read = input.Read(chunk, 0, ReadCount(chunk, buffer, maxBytes))) > 0)
        {
            Append(buffer, chunk, read, maxBytes);
        }

        return HtmlTextDecoder.Decode(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), encoding);
    }

    private static async Task<string> ReadHtmlAsync(Stream input, int maxBytes, Encoding? encoding, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[ChunkSize(maxBytes)];
        int read;
        while ((read = await input.ReadAsync(chunk.AsMemory(0, ReadCount(chunk, buffer, maxBytes)), cancellationToken).ConfigureAwait(false)) > 0)
        {
            Append(buffer, chunk, read, maxBytes);
        }

        return HtmlTextDecoder.Decode(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), encoding);
    }

    /// <summary>The read buffer size: one more byte than the limit at most (enough to detect input over the limit).</summary>
    private static int ChunkSize(int maxBytes) => (int)Math.Min(ReadChunkSize, maxBytes + 1L);

    /// <summary>
    /// How many bytes to request next: at most one byte more than the limit still allows, so input is never read
    /// further than the first byte past <see cref="HtmlToPdfOptions.MaxHtmlBytes"/>.
    /// </summary>
    private static int ReadCount(byte[] chunk, MemoryStream buffer, int maxBytes) =>
        (int)Math.Min(chunk.Length, maxBytes - buffer.Length + 1);

    private static void Append(MemoryStream buffer, byte[] chunk, int count, int maxBytes)
    {
        if (buffer.Length + count > maxBytes)
        {
            throw HtmlRenderer.TooLarge(maxBytes);
        }

        buffer.Write(chunk, 0, count);
    }
}
