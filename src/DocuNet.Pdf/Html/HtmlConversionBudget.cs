using System.Globalization;

namespace DocuNet.Pdf.Html;

/// <summary>
/// The conversion-wide work budgets of one HTML conversion (CSS work and decoded image memory), its cancellation token
/// and the sibling walks that selector matching remembers to save work. One instance is shared by every stage of a conversion.
/// </summary>
internal sealed class HtmlConversionBudget(HtmlToPdfOptions options, CancellationToken cancellationToken = default)
{
    private long _cssWork;
    private long _imageBytes;
    private Dictionary<(CssSelector Selector, int Index), SiblingWalk>? _siblingWalks;

    public HtmlToPdfOptions Options { get; } = options;

    public CancellationToken CancellationToken { get; } = cancellationToken;

    /// <summary>The CSS work charged so far.</summary>
    public long CssWork => _cssWork;

    /// <summary>The last long sibling walk of each <c>~</c>, by selector and combinator position (see <see cref="CssSelector"/>).</summary>
    public Dictionary<(CssSelector Selector, int Index), SiblingWalk> SiblingWalks => _siblingWalks ??= [];

    /// <summary>Throws <see cref="OperationCanceledException"/> if the conversion was cancelled.</summary>
    public void ThrowIfCancellationRequested() => CancellationToken.ThrowIfCancellationRequested();

    /// <summary>Charges <paramref name="units"/> of CSS work (accepted selectors and declarations, selector-matching steps, cascaded declarations).</summary>
    /// <exception cref="HtmlToPdfException">The total exceeds <see cref="HtmlToPdfOptions.MaxCssWork"/>.</exception>
    public void ChargeCss(long units)
    {
        _cssWork += units;
        if (_cssWork > Options.MaxCssWork)
        {
            throw new HtmlToPdfException(string.Create(
                CultureInfo.InvariantCulture, $"The CSS requires more work than the limit of {Options.MaxCssWork} units (HtmlToPdfOptions.MaxCssWork)."));
        }
    }

    /// <summary>The decoded image pixel bytes still allowed by <see cref="DocuNet.Imaging.ImageDecodeLimits.MaxTotalPixelBytes"/> (zero when spent).</summary>
    public long RemainingImageBytes => Math.Max(0, Options.ImageDecodeLimits.MaxTotalPixelBytes - _imageBytes);

    /// <summary>Charges the pixel buffer of a decoded image against <see cref="DocuNet.Imaging.ImageDecodeLimits.MaxTotalPixelBytes"/>.</summary>
    /// <exception cref="HtmlToPdfException">The decoded images of the conversion exceed the budget.</exception>
    public void ChargeImageBytes(long bytes)
    {
        _imageBytes += bytes;
        if (_imageBytes > Options.ImageDecodeLimits.MaxTotalPixelBytes)
        {
            throw ImageBytesExceeded();
        }
    }

    /// <summary>The exception for decoded images that exceed <see cref="DocuNet.Imaging.ImageDecodeLimits.MaxTotalPixelBytes"/>.</summary>
    public HtmlToPdfException ImageBytesExceeded() => new(string.Create(
        CultureInfo.InvariantCulture,
        $"The decoded images of the HTML exceed the limit of {Options.ImageDecodeLimits.MaxTotalPixelBytes} pixel bytes (HtmlToPdfOptions.ImageDecodeLimits.MaxTotalPixelBytes)."));
}
