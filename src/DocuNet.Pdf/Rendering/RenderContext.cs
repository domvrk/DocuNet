using DocuNet.Pdf.Filters;
using DocuNet.Pdf.Objects;

namespace DocuNet.Pdf.Rendering;

/// <summary>
/// Parsed resources of one page render: fonts and decoded form XObject contents. They depend only on the document, so
/// the probe pass and the composite pass of a page share one cache and parse each resource once.
/// </summary>
internal sealed class RenderCache(PdfDocument document, PdfWarnings warnings)
{
    private const int MaxFontsPerPage = 256;

    private readonly Dictionary<PdfDictionary, PdfFont> _fonts = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<PdfStream, byte[]?> _formContents = new(ReferenceEqualityComparer.Instance);
    private long _formBytes;

    public PdfDocument Document { get; } = document;

    /// <summary>The recovery mode and warnings of this render.</summary>
    public PdfWarnings Warnings { get; } = warnings;

    /// <summary>The font for a font dictionary, read once per render.</summary>
    public PdfFont GetFont(PdfDictionary dictionary)
    {
        if (!_fonts.TryGetValue(dictionary, out PdfFont? font))
        {
            if (_fonts.Count >= MaxFontsPerPage)
            {
                throw DocuNet.Imaging.ImageCodecException.LimitExceeded($"PDF: page exceeds the {MaxFontsPerPage} distinct font limit");
            }

            font = PdfFont.FromDictionary(dictionary, Document);
            _fonts[dictionary] = font;
        }

        return font;
    }

    /// <summary>The decoded content of a form XObject, decoded once per render; null when it cannot be decoded.</summary>
    /// <exception cref="DocuNet.Imaging.ImageCodecException">
    /// The distinct forms of the page together exceed the document's per-stream decode budget (a limit violation).
    /// </exception>
    public byte[]? GetFormContent(PdfStream form)
    {
        if (_formContents.TryGetValue(form, out byte[]? content))
        {
            return content;
        }

        long remaining = Document.MaxDecodedStreamBytes - _formBytes;
        if (remaining <= 0)
        {
            throw DocuNet.Imaging.ImageCodecException.LimitExceeded(
                $"PDF: the form XObjects of the page exceed the {Document.MaxDecodedStreamBytes} byte decode budget");
        }

        try
        {
            content = Document.DecodeStreamDetailed(form, (int)Math.Min(remaining, int.MaxValue)).Data;
            _formBytes += content.Length;
        }
        catch (PdfFilterException ex) when (ex.IsLimitExceeded)
        {
            throw ex.ToLimitException($"the form XObjects of the page exceed the {Document.MaxDecodedStreamBytes} byte decode budget");
        }
        catch (PdfFilterException ex)
        {
            Warnings.Add($"A form XObject was skipped ({ex.Message})");
            content = null;
        }

        _formContents[form] = content;
        return content;
    }
}

/// <summary>State shared by the interpreters of a page and of the form XObjects it draws.</summary>
internal sealed class RenderContext(RenderCache cache, IRenderDevice device, RenderBudget budget)
{
    public PdfDocument Document => cache.Document;

    public IRenderDevice Device { get; } = device;

    public RenderBudget Budget { get; } = budget;

    /// <summary>The form XObjects currently being executed (a form that draws itself is skipped).</summary>
    public HashSet<PdfStream> ActiveForms { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>The font for a font dictionary, read once per render.</summary>
    public PdfFont GetFont(PdfDictionary dictionary) => cache.GetFont(dictionary);

    /// <summary>The decoded content of a form XObject (see <see cref="RenderCache.GetFormContent"/>).</summary>
    public byte[]? GetFormContent(PdfStream form) => cache.GetFormContent(form);

    /// <summary>The recovery mode and warnings of this render.</summary>
    public PdfWarnings Warnings => cache.Warnings;
}
