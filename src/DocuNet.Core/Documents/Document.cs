using DocuNet.Core.Imaging;

namespace DocuNet.Core.Documents;

/// <summary>
/// A format-agnostic, multi-page document container.
/// Single-frame formats (PNG, JPEG) are represented as a 1-page document;
/// multi-page formats (PDF, TIFF) hold 1 or more pages.
/// </summary>
public sealed class Document
{
    private readonly List<DocumentPage> _pages;

    public DocumentFormat SourceFormat { get; }
    public IReadOnlyList<DocumentPage> Pages => _pages;
    public int PageCount => _pages.Count;

    public Document(IEnumerable<DocumentPage> pages, DocumentFormat sourceFormat = DocumentFormat.Unknown)
    {
        ArgumentNullException.ThrowIfNull(pages);
        _pages = [.. pages];
        SourceFormat = sourceFormat;
    }

    public static Document FromRaster(RasterImage image, DocumentFormat sourceFormat = DocumentFormat.Unknown) =>
        new([DocumentPage.FromRaster(image)], sourceFormat);

    public DocumentPage this[int pageIndex] => _pages[pageIndex];
}
