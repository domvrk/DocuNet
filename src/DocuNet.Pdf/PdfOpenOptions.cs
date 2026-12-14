using DocuNet.Pdf.Filters;

namespace DocuNet.Pdf;

/// <summary>How <see cref="PdfDocument.Open(ReadOnlyMemory{byte}, PdfOpenOptions)"/> reads a file.</summary>
/// <remarks>
/// <para>
/// <b>Strict</b> (the default) follows the specification closely: references must match an object's generation, the
/// <c>%PDF-</c> header must be in the first kilobyte, and corrupt images or content raise errors.
/// </para>
/// <para>
/// <b>Lenient</b> behaves like a browser's PDF viewer and recovers what it can from damaged files: a header up to
/// 8 KiB into the file (or none at all, when objects can still be found), references whose generation number is
/// wrong, pages that are no longer linked from the page tree, truncated content and image streams, and broken
/// images, which are skipped with a warning (see <see cref="PdfPage.RenderWithDiagnostics"/>).
/// </para>
/// <para>
/// Leniency never relaxes a resource budget: <see cref="DocuNet.Imaging.ImageDecodeLimits"/>, the render work caps
/// and <see cref="PdfFilterPipeline.MaxDecodedStreamBytes"/> are enforced in both modes.
/// </para>
/// <para>
/// This is a value type so that <c>PdfDocument.Open(data, null)</c> keeps binding unambiguously to the
/// <see cref="PdfFilterPipeline"/> overload; <c>default(PdfOpenOptions)</c> equals <see cref="Strict"/>.
/// </para>
/// </remarks>
public readonly record struct PdfOpenOptions
{
    /// <summary>Creates strict options (see <see cref="Strict"/>).</summary>
    public PdfOpenOptions()
    {
    }

    /// <summary>Strict, specification-conforming reading (the default).</summary>
    public static PdfOpenOptions Strict { get; } = new();

    /// <summary>Lenient, error-recovering reading for damaged files.</summary>
    public static PdfOpenOptions LenientMode { get; } = new() { Lenient = true };

    /// <summary>True to recover from damaged files instead of rejecting them (default false).</summary>
    public bool Lenient { get; init; }

    /// <summary>The stream filters and decode budget to use (default <see cref="PdfFilterPipeline.Default"/>).</summary>
    public PdfFilterPipeline? Filters { get; init; }
}
