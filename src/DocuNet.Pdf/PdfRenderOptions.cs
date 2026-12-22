using DocuNet.Core.Imaging;
using DocuNet.Imaging;

namespace DocuNet.Pdf;

/// <summary>Settings of one page render (see <see cref="PdfPage.Render(PdfRenderOptions)"/>).</summary>
public sealed record PdfRenderOptions
{
    /// <summary>The default options: 150 DPI, default limits, leniency inherited from the document.</summary>
    public static PdfRenderOptions Default { get; } = new();

    /// <summary>The output resolution in dots per inch (default 150).</summary>
    public double Dpi { get; init; } = 150.0;

    /// <summary>Size and work limits (default <see cref="ImageDecodeLimits.Default"/>). Enforced in lenient mode too.</summary>
    public ImageDecodeLimits? Limits { get; init; }

    /// <summary>
    /// True to skip broken images, forms and content streams (recording a warning) instead of failing the page; false
    /// for strict rendering; null (the default) to follow <see cref="PdfDocument.IsLenient"/>.
    /// </summary>
    public bool? Lenient { get; init; }

    /// <summary>The most warnings collected per render (default 100); further warnings are dropped, so the list stays bounded.</summary>
    public int MaxWarnings { get; init; } = 100;
}

/// <summary>A rendered page and the problems recovered from while rendering it.</summary>
/// <param name="Image">The rendered page.</param>
/// <param name="Warnings">
/// One concise message per damaged element that was skipped or repaired, and per kind of unsupported content that was
/// not drawn as intended (empty for an intact, fully supported page, and in strict mode for damaged elements that are
/// skipped silently). At most <see cref="PdfRenderOptions.MaxWarnings"/> entries.
/// </param>
public sealed record PdfRenderResult(RasterImage Image, IReadOnlyList<string> Warnings);
