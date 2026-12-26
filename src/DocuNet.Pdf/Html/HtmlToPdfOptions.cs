using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Pdf.Writing;

namespace DocuNet.Pdf.Html;

/// <summary>
/// Options for <see cref="HtmlToPdfConverter"/> and <see cref="PdfDocumentBuilder.AddHtml"/>: the default page
/// geometry and typography, document metadata, image resolution and resource limits.
/// </summary>
/// <remarks>
/// <para>
/// An <c>@page</c> rule in the document's CSS (<c>size</c> and <c>margin</c>) overrides <see cref="PageSize"/> and the
/// margin properties, as it would when printing from a browser.
/// </para>
/// <para>
/// Images are only loaded from <c>data:</c> URIs unless an <see cref="ImageResolver"/> is supplied: the converter never
/// touches the file system or the network on its own.
/// </para>
/// </remarks>
public sealed class HtmlToPdfOptions
{
    /// <summary>
    /// The largest <see cref="MaxDomDepth"/> accepted. Nesting this deep can need more stack than a typical 1 MiB thread
    /// stack holds; see <see cref="MaxDomDepth"/>.
    /// </summary>
    public const int MaxSupportedDomDepth = 1024;

    /// <summary>The page size (default US Letter, 612 × 792 pt). A CSS <c>@page { size: ... }</c> rule overrides it.</summary>
    public PdfPageSize PageSize { get; set; } = PdfPageSize.Letter;

    /// <summary>The top page margin in points (default 72 = 1 inch).</summary>
    public double MarginTop { get; set; } = 72;

    /// <summary>The right page margin in points (default 72 = 1 inch).</summary>
    public double MarginRight { get; set; } = 72;

    /// <summary>The bottom page margin in points (default 72 = 1 inch).</summary>
    public double MarginBottom { get; set; } = 72;

    /// <summary>The left page margin in points (default 72 = 1 inch).</summary>
    public double MarginLeft { get; set; } = 72;

    /// <summary>
    /// The font of the root element (default Helvetica). Its family, weight and style are the starting point that
    /// CSS <c>font-family</c>, <c>font-weight</c> and <c>font-style</c> declarations change.
    /// </summary>
    public PdfStandardFont DefaultFont { get; set; } = PdfStandardFont.Helvetica;

    /// <summary>The font size of the root element in points (default 12); <c>em</c> and <c>rem</c> are relative to it.</summary>
    public double DefaultFontSize { get; set; } = 12;

    /// <summary>The text color of the root element (default opaque black).</summary>
    public RgbaColor DefaultTextColor { get; set; } = RgbaColor.Black;

    /// <summary>The line height used for <c>line-height: normal</c>, as a multiple of the font size (default 1.3).</summary>
    public double DefaultLineHeight { get; set; } = 1.3;

    /// <summary>The document title (<c>/Title</c>). When null, the text of the HTML <c>&lt;title&gt;</c> element is used.</summary>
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

    /// <summary>
    /// Resolves an <c>&lt;img src&gt;</c> value that is not a <c>data:</c> URI (a relative path, a URL, a content id, ...)
    /// to an image, or returns null to skip the image (its <c>alt</c> text is shown instead). The default (null) loads
    /// no external images, so the converter never reads files or makes network requests on behalf of the HTML.
    /// </summary>
    /// <remarks>Exceptions thrown by the resolver propagate to the caller of the conversion.</remarks>
    public Func<string, RasterImage?>? ImageResolver { get; set; }

    /// <summary>
    /// The largest HTML input accepted, in bytes (default 16 MiB): the UTF-8 size of string input, or the raw (undecoded)
    /// size of stream input, which is never read further than one byte past the limit.
    /// </summary>
    public int MaxHtmlBytes { get; set; } = 16 * 1024 * 1024;

    /// <summary>
    /// The deepest element nesting accepted (default 256, at most <see cref="MaxSupportedDomDepth"/>). Deeper input is
    /// rejected with an <see cref="HtmlToPdfException"/>.
    /// </summary>
    /// <remarks>
    /// Layout recurses for each nesting level, so input nested more deeply than the stack of the calling thread can lay
    /// out is also rejected with an <see cref="HtmlToPdfException"/> (never a stack overflow). The default suits a
    /// typical 1 MiB thread stack; to convert nesting close to <see cref="MaxSupportedDomDepth"/>, convert on a thread
    /// created with a larger maximum stack size.
    /// </remarks>
    public int MaxDomDepth { get; set; } = 256;

    /// <summary>
    /// The most elements, text nodes and attributes accepted (default 100,000); more is rejected with an
    /// <see cref="HtmlToPdfException"/>.
    /// </summary>
    public int MaxDomNodes { get; set; } = 100_000;

    /// <summary>The most pages produced (default 1,000); longer output is rejected with an <see cref="HtmlToPdfException"/>.</summary>
    public int MaxPages { get; set; } = 1_000;

    /// <summary>
    /// The most CSS work a conversion may do (default 100,000,000 units). Each accepted selector and declaration of the
    /// document's style sheets, each selector-matching step and each declaration cascaded onto an element costs one
    /// unit; more is rejected with an <see cref="HtmlToPdfException"/>. It bounds the time spent on style sheets with
    /// huge numbers of rules that match every element.
    /// </summary>
    public int MaxCssWork { get; set; } = 100_000_000;

    /// <summary>
    /// The limits applied when decoding <c>data:</c> URI images (default <see cref="ImageDecodeLimits.Default"/>). The
    /// per-image limits make an image that exceeds them fall back to its <c>alt</c> text, while
    /// <see cref="ImageDecodeLimits.MaxTotalPixelBytes"/> bounds the decoded pixel bytes of all <c>data:</c> URI images
    /// of one conversion together: exceeding it throws an <see cref="HtmlToPdfException"/>.
    /// </summary>
    public ImageDecodeLimits ImageDecodeLimits { get; set; } = ImageDecodeLimits.Default;

    /// <summary>
    /// How images are compressed in the PDF. The default (null) is lossless: Flate, except that an intact, upright gray or YCbCr JPEG
    /// of at most 65500 pixels a side from a <c>data:</c> URI is embedded as it is, without its metadata, instead of being decoded and compressed again.
    /// Setting any options, even the default ones, compresses every image as they say.
    /// </summary>
    public PdfImageEncodingOptions? ImageEncodingOptions { get; set; }

    /// <summary>Throws if any option is out of range; <paramref name="paramName"/> names the options argument.</summary>
    internal void Validate(string paramName)
    {
        if (PageSize.Width < PdfPageSize.MinimumDimension || PageSize.Height < PdfPageSize.MinimumDimension)
        {
            throw new ArgumentOutOfRangeException(paramName, PageSize, "HtmlToPdfOptions.PageSize is not a valid page size.");
        }

        ValidateMargin(MarginTop, paramName);
        ValidateMargin(MarginRight, paramName);
        ValidateMargin(MarginBottom, paramName);
        ValidateMargin(MarginLeft, paramName);
        if (MarginLeft + MarginRight >= PageSize.Width - 1 || MarginTop + MarginBottom >= PageSize.Height - 1)
        {
            throw new ArgumentOutOfRangeException(paramName, PageSize, "The page margins of HtmlToPdfOptions leave no room for content.");
        }

        if (DefaultFont is < PdfStandardFont.Helvetica or > PdfStandardFont.ZapfDingbats)
        {
            throw new ArgumentOutOfRangeException(paramName, DefaultFont, "HtmlToPdfOptions.DefaultFont is not a standard font.");
        }

        if (!double.IsFinite(DefaultFontSize) || DefaultFontSize < 0.01 || DefaultFontSize > 1000)
        {
            throw new ArgumentOutOfRangeException(paramName, DefaultFontSize, "HtmlToPdfOptions.DefaultFontSize must be between 0.01 and 1000 points.");
        }

        if (!double.IsFinite(DefaultLineHeight) || DefaultLineHeight <= 0 || DefaultLineHeight > 100)
        {
            throw new ArgumentOutOfRangeException(paramName, DefaultLineHeight, "HtmlToPdfOptions.DefaultLineHeight must be a positive multiple of at most 100.");
        }

        ValidatePositive(MaxHtmlBytes, paramName);
        ValidatePositive(MaxDomNodes, paramName);
        ValidatePositive(MaxPages, paramName);
        ValidatePositive(MaxCssWork, paramName);
        if (MaxDomDepth < 1 || MaxDomDepth > MaxSupportedDomDepth)
        {
            throw new ArgumentOutOfRangeException(paramName, MaxDomDepth, "HtmlToPdfOptions.MaxDomDepth must be between 1 and 1024.");
        }

        if (ImageDecodeLimits is null)
        {
            throw new ArgumentException("HtmlToPdfOptions.ImageDecodeLimits must not be null.", paramName);
        }

        if (ImageEncodingOptions is { JpegQuality: < 1 or > 100 })
        {
            throw new ArgumentOutOfRangeException(paramName, ImageEncodingOptions.JpegQuality, "The JPEG quality of HtmlToPdfOptions.ImageEncodingOptions must be between 1 and 100.");
        }
    }

    private static void ValidateMargin(double value, string paramName)
    {
        if (!double.IsFinite(value) || value < 0)
        {
            throw new ArgumentOutOfRangeException(paramName, value, "The page margins of HtmlToPdfOptions must be non-negative, finite numbers of points.");
        }
    }

    private static void ValidatePositive(int value, string paramName)
    {
        if (value < 1)
        {
            throw new ArgumentOutOfRangeException(paramName, value, "The resource limits of HtmlToPdfOptions must be positive.");
        }
    }
}
