using DocuNet.Imaging.Color;
using DocuNet.Pdf.Filters;
using DocuNet.Pdf.Objects;

namespace DocuNet.Pdf.Rendering;

/// <summary>
/// Parsed resources of one page render: fonts and decoded form XObject contents. They depend only on the document, so
/// the probe pass and the composite pass of a page share one cache and parse each resource once.
/// </summary>
internal sealed class RenderCache(PdfDocument document, PdfWarnings warnings, DocuNet.Imaging.ImageDecodeLimits limits)
{
    private const int MaxFontsPerPage = 256;

    /// <summary>The most named color spaces remembered; further ones are resolved (and charged) every time.</summary>
    private const int MaxColorSpaces = 4096;

    private readonly Dictionary<PdfDictionary, PdfFont> _fonts = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<PdfStream, byte[]?> _formContents = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<PdfStream, IccTransform?> _iccTransforms = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<PdfDictionary, Dictionary<string, PdfColorSpace?>> _colorSpaces = new(ReferenceEqualityComparer.Instance);
    private int _colorSpaceCount;
    private long _formBytes;

    public PdfDocument Document { get; } = document;

    /// <summary>
    /// The ICC profiles decoded by this render (for <c>/ICCBased</c> images and colors alike), shared by PDF object and
    /// bounded in total by <see cref="DocuNet.Imaging.ImageDecodeLimits.MaxTotalIccProfileBytes"/>.
    /// </summary>
    public PdfIccProfileCache IccProfiles { get; } = new(document, limits);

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

    /// <summary>
    /// The color space <paramref name="name"/> means with <paramref name="resources"/> (null when unknown or malformed),
    /// resolved once per resource dictionary and render; resolving it is charged to <paramref name="budget"/>.
    /// </summary>
    public PdfColorSpace? GetColorSpace(string name, PdfDictionary resources, RenderBudget budget)
    {
        if (!_colorSpaces.TryGetValue(resources, out Dictionary<string, PdfColorSpace?>? spaces))
        {
            spaces = new Dictionary<string, PdfColorSpace?>(StringComparer.Ordinal);
            if (_colorSpaceCount < MaxColorSpaces)
            {
                _colorSpaces[resources] = spaces;
            }
        }

        if (!spaces.TryGetValue(name, out PdfColorSpace? space))
        {
            space = PdfColorSpace.Resolve(new PdfName(name), resources, Document, GetIccTransform, budget);
            if (_colorSpaceCount < MaxColorSpaces)
            {
                spaces[name] = space;
                _colorSpaceCount++;
            }
        }

        return space;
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
            content = Document.DecodeStreamDetailed(form, (int)Math.Min(remaining, int.MaxValue), Warnings.CancellationToken).Data;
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

    /// <summary>
    /// The sRGB transform of an <c>ICCBased</c> profile stream, parsed once per render; null when the profile is
    /// unusable (see <see cref="PdfIccProfileCache"/>) or not a Matrix/TRC RGB or gray TRC profile.
    /// </summary>
    /// <remarks>
    /// The profile bytes come from <see cref="IccProfiles"/> (so they count against its total budget), and a transform
    /// retains only compact fixed-size tables (<see cref="IccTransform.RetainedBytes"/>), never the profile's own
    /// curves; at most <see cref="PdfIccProfileCache.MaxEntries"/> transforms are cached.
    /// </remarks>
    public IccTransform? GetIccTransform(PdfStream profileStream)
    {
        if (_iccTransforms.TryGetValue(profileStream, out IccTransform? transform))
        {
            return transform;
        }

        transform = IccProfiles.Get(profileStream) is { } bytes && IccProfile.TryParse(bytes, out IccProfile? profile)
            ? IccTransform.TryCreate(profile)
            : null;
        if (_iccTransforms.Count < PdfIccProfileCache.MaxEntries)
        {
            _iccTransforms[profileStream] = transform;
        }

        return transform;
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

    /// <summary>The color space a name selects (see <see cref="RenderCache.GetColorSpace"/>).</summary>
    public PdfColorSpace? GetColorSpace(string name, PdfDictionary resources) => cache.GetColorSpace(name, resources, Budget);

    /// <summary>The decoded content of a form XObject (see <see cref="RenderCache.GetFormContent"/>).</summary>
    public byte[]? GetFormContent(PdfStream form) => cache.GetFormContent(form);

    /// <summary>The sRGB transform of an <c>ICCBased</c> profile stream (see <see cref="RenderCache.GetIccTransform"/>).</summary>
    public IccTransform? GetIccTransform(PdfStream profileStream) => cache.GetIccTransform(profileStream);

    /// <summary>The recovery mode and warnings of this render.</summary>
    public PdfWarnings Warnings => cache.Warnings;
}
