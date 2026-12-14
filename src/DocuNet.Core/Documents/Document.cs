using DocuNet.Core.Imaging;

namespace DocuNet.Core.Documents;

/// <summary>
/// A format-agnostic, multi-page document container.
/// Single-frame formats (PNG, JPEG) are represented as a 1-page document;
/// multi-page formats (PDF, TIFF) hold 1 or more pages.
/// </summary>
/// <remarks>
/// A document may own a backing resource that its lazily decoded pages read from (for example the TIFF or PDF
/// decoder's spill buffer or temporary file, or its reader over a caller's seekable stream). <see cref="Dispose"/>
/// releases it; pages that need it then throw <see cref="ObjectDisposedException"/> when rendered. Documents without
/// a backing resource (in-memory rasters) are unaffected by disposal, so disposing is always safe and recommended.
/// </remarks>
public sealed class Document : IDisposable
{
    private readonly List<DocumentPage> _pages;
    private readonly Lock _disposeLock = new();
    private IDisposable? _backingResource;

    public DocumentFormat SourceFormat { get; }
    public IReadOnlyList<DocumentPage> Pages => _pages;
    public int PageCount => _pages.Count;

    public Document(IEnumerable<DocumentPage> pages, DocumentFormat sourceFormat = DocumentFormat.Unknown)
        : this(pages, sourceFormat, backingResource: null)
    {
    }

    /// <summary>Creates a document whose pages depend on <paramref name="backingResource"/>, which it takes ownership of.</summary>
    /// <param name="pages">The pages.</param>
    /// <param name="sourceFormat">The format the document was decoded from.</param>
    /// <param name="backingResource">A resource disposed with the document (once), or null.</param>
    public Document(IEnumerable<DocumentPage> pages, DocumentFormat sourceFormat, IDisposable? backingResource)
    {
        ArgumentNullException.ThrowIfNull(pages);
        _pages = [.. pages];
        SourceFormat = sourceFormat;
        _backingResource = backingResource;
    }

    public static Document FromRaster(RasterImage image, DocumentFormat sourceFormat = DocumentFormat.Unknown) =>
        new([DocumentPage.FromRaster(image)], sourceFormat);

    public DocumentPage this[int pageIndex] => _pages[pageIndex];

    /// <summary>Releases the owned backing resource, if any. Safe to call more than once and from several threads.</summary>
    /// <remarks>
    /// Concurrent callers are serialised: every call returns only once the resource has been released (which may wait
    /// for a page being rendered), never early while another call is still releasing it.
    /// </remarks>
    public void Dispose()
    {
        lock (_disposeLock)
        {
            IDisposable? resource = _backingResource;
            _backingResource = null;
            resource?.Dispose();
        }
    }
}
