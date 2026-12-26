using DocuNet.Core.Imaging;
using DocuNet.Core.Internal;

namespace DocuNet.Core.Documents;

/// <summary>
/// A format-agnostic, multi-page document container.
/// Single-frame formats (PNG, JPEG) are represented as a 1-page document;
/// multi-page formats (PDF, TIFF) and animations (GIF, one page per frame) hold 1 or more pages.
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

    /// <summary>The format the document was decoded from (<see cref="DocumentFormat.Unknown"/> when built in memory).</summary>
    public DocumentFormat SourceFormat { get; }

    /// <summary>The pages in order.</summary>
    public IReadOnlyList<DocumentPage> Pages => _pages;

    /// <summary>The number of pages.</summary>
    public int PageCount => _pages.Count;

    /// <summary>
    /// Settings of the animation the pages are the frames of, or null for a document that is not animated or states none
    /// (such as a GIF without a loop extension, which plays once). Documents derived from this one keep it.
    /// </summary>
    public AnimationMetadata? Animation { get; }

    /// <summary>Creates a document from <paramref name="pages"/>, without a backing resource.</summary>
    /// <param name="pages">The pages.</param>
    /// <param name="sourceFormat">The format the document was decoded from.</param>
    public Document(IEnumerable<DocumentPage> pages, DocumentFormat sourceFormat = DocumentFormat.Unknown)
        : this(pages, sourceFormat, backingResource: null)
    {
    }

    /// <summary>Creates a document whose pages depend on <paramref name="backingResource"/>, which it takes ownership of.</summary>
    /// <param name="pages">The pages.</param>
    /// <param name="sourceFormat">The format the document was decoded from.</param>
    /// <param name="backingResource">A resource disposed with the document (once), or null.</param>
    public Document(IEnumerable<DocumentPage> pages, DocumentFormat sourceFormat, IDisposable? backingResource)
        : this(pages, sourceFormat, backingResource, animation: null)
    {
    }

    /// <summary>Creates a document whose pages are the frames of an animation.</summary>
    /// <param name="pages">The pages; see <see cref="DocumentPage.FrameMetadata"/> for the timing of each.</param>
    /// <param name="sourceFormat">The format the document was decoded from.</param>
    /// <param name="backingResource">A resource disposed with the document (once), or null.</param>
    /// <param name="animation">The animation settings, or null for a document that is not animated.</param>
    public Document(IEnumerable<DocumentPage> pages, DocumentFormat sourceFormat, IDisposable? backingResource, AnimationMetadata? animation)
    {
        ArgumentNullException.ThrowIfNull(pages);
        _pages = [.. pages];
        SourceFormat = sourceFormat;
        _backingResource = backingResource;
        Animation = animation;
    }

    /// <summary>Creates a one-page document from <paramref name="image"/>.</summary>
    /// <param name="image">The page image.</param>
    /// <param name="sourceFormat">The format the image was decoded from.</param>
    /// <returns>The document.</returns>
    public static Document FromRaster(RasterImage image, DocumentFormat sourceFormat = DocumentFormat.Unknown) =>
        new([DocumentPage.FromRaster(image)], sourceFormat);

    /// <summary>Returns the page at 0-based <paramref name="pageIndex"/>.</summary>
    /// <param name="pageIndex">The 0-based page index.</param>
    public DocumentPage this[int pageIndex] => _pages[pageIndex];

    /// <summary>Returns a new document with every page rotated clockwise by <paramref name="angle"/>.</summary>
    /// <remarks>
    /// Pages are rotated with <see cref="DocumentPage.Rotate(RotationAngle)"/>: raster pages are rotated now, lazily
    /// decoded pages stay lazy and are rotated when rendered. The result keeps <see cref="SourceFormat"/> and <see cref="Animation"/> but does not
    /// take over this document's backing resource: when this document owns one (a lazily decoded PDF or TIFF), keep
    /// this document undisposed for as long as the rotated document's lazy pages are rendered. Disposing the rotated
    /// document does not release it.
    /// </remarks>
    /// <param name="angle">The clockwise rotation.</param>
    /// <returns>The rotated document.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="angle"/> is not a defined <see cref="RotationAngle"/>.</exception>
    public Document Rotate(RotationAngle angle)
    {
        RotationAngleHelpers.ThrowIfUndefined(angle);

        var pages = new List<DocumentPage>(_pages.Count);
        foreach (DocumentPage page in _pages)
        {
            pages.Add(page.Rotate(angle));
        }

        return new Document(pages, SourceFormat, backingResource: null, Animation);
    }

    /// <summary>Returns a new document in which only the page at <paramref name="pageIndex"/> is rotated clockwise by <paramref name="angle"/>.</summary>
    /// <remarks>
    /// The other pages are kept as they are (the same <see cref="DocumentPage"/> instances). The rotated page follows
    /// <see cref="DocumentPage.Rotate(RotationAngle)"/>. The result keeps <see cref="SourceFormat"/> and <see cref="Animation"/> but does not take
    /// over this document's backing resource: when this document owns one (a lazily decoded PDF or TIFF), keep this
    /// document undisposed for as long as the new document's lazy pages are rendered. Disposing the new document does
    /// not release it.
    /// </remarks>
    /// <param name="pageIndex">The 0-based index of the page to rotate.</param>
    /// <param name="angle">The clockwise rotation.</param>
    /// <returns>The new document.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="pageIndex"/> is outside <c>0 .. PageCount - 1</c>, or <paramref name="angle"/> is not a defined
    /// <see cref="RotationAngle"/>.
    /// </exception>
    public Document RotatePage(int pageIndex, RotationAngle angle)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(pageIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(pageIndex, _pages.Count);
        RotationAngleHelpers.ThrowIfUndefined(angle);

        var pages = new List<DocumentPage>(_pages);
        pages[pageIndex] = _pages[pageIndex].Rotate(angle);
        return new Document(pages, SourceFormat, backingResource: null, Animation);
    }

    /// <summary>Returns a new document with every page mirrored along <paramref name="mode"/>.</summary>
    /// <remarks>
    /// Pages are flipped with <see cref="DocumentPage.Flip(FlipMode)"/>: raster pages are flipped now, lazily decoded
    /// pages stay lazy and are flipped when rendered. The result keeps <see cref="SourceFormat"/> and
    /// <see cref="Animation"/> but does not take over this document's backing resource: when this document owns one (a
    /// lazily decoded PDF or TIFF), keep this document undisposed for as long as the flipped document's lazy pages are
    /// rendered. Disposing the flipped document does not release it.
    /// </remarks>
    /// <param name="mode">The mirror axis.</param>
    /// <returns>The flipped document.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode"/> is not a defined <see cref="FlipMode"/>.</exception>
    public Document Flip(FlipMode mode)
    {
        FlipModeHelpers.ThrowIfUndefined(mode);
        return MapPages(page => page.Flip(mode));
    }

    /// <summary>Returns a new document in which only the page at <paramref name="pageIndex"/> is mirrored along <paramref name="mode"/>.</summary>
    /// <remarks>
    /// The other pages are kept as they are (the same <see cref="DocumentPage"/> instances). The flipped page follows
    /// <see cref="DocumentPage.Flip(FlipMode)"/>. As for <see cref="Flip(FlipMode)"/>, the result does not take over this
    /// document's backing resource.
    /// </remarks>
    /// <param name="pageIndex">The 0-based index of the page to flip.</param>
    /// <param name="mode">The mirror axis.</param>
    /// <returns>The new document.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="pageIndex"/> is outside <c>0 .. PageCount - 1</c>, or <paramref name="mode"/> is not a defined
    /// <see cref="FlipMode"/>.
    /// </exception>
    public Document FlipPage(int pageIndex, FlipMode mode)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(pageIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(pageIndex, _pages.Count);
        FlipModeHelpers.ThrowIfUndefined(mode);

        var pages = new List<DocumentPage>(_pages);
        pages[pageIndex] = _pages[pageIndex].Flip(mode);
        return new Document(pages, SourceFormat, backingResource: null, Animation);
    }

    /// <summary>
    /// Returns a new document in which every page is stored upright according to its EXIF orientation (see
    /// <see cref="DocumentPage.AutoOrient"/> and <see cref="RasterImage.AutoOrient"/>), with the orientation reset to 1
    /// so that re-encoding never rotates a page twice.
    /// </summary>
    /// <remarks>
    /// Raster pages are reoriented now, lazily decoded pages stay lazy and are reoriented when rendered. The result
    /// keeps <see cref="SourceFormat"/> and <see cref="Animation"/> but does not take over this document's backing
    /// resource: when this document owns one, keep it undisposed for as long as the result's lazy pages are rendered.
    /// </remarks>
    /// <returns>The upright document.</returns>
    public Document AutoOrient() => MapPages(page => page.AutoOrient());

    private Document MapPages(Func<DocumentPage, DocumentPage> map)
    {
        var pages = new List<DocumentPage>(_pages.Count);
        foreach (DocumentPage page in _pages)
        {
            pages.Add(map(page));
        }

        return new Document(pages, SourceFormat, backingResource: null, Animation);
    }

    /// <summary>
    /// Returns a new document in which every page's image is passed through <paramref name="transform"/>, such as
    /// <c>document.Transform(image =&gt; image.Trim().Resize(0.5))</c>.
    /// </summary>
    /// <remarks>
    /// Pages are transformed with <see cref="DocumentPage.Transform"/>: raster pages are transformed now, lazily
    /// decoded pages stay lazy and are transformed one at a time as they are rendered (for example while the result is
    /// encoded). The result keeps <see cref="SourceFormat"/> and <see cref="Animation"/> but does not take over this document's backing resource:
    /// when this document owns one (a lazily decoded PDF or TIFF), keep this document undisposed for as long as the
    /// transformed document's lazy pages are rendered. Disposing the transformed document does not release it.
    /// </remarks>
    /// <param name="transform">The image transform; must not return null.</param>
    /// <returns>The transformed document.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="transform"/> is null.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="transform"/> returned null for a raster page.</exception>
    public Document Transform(Func<RasterImage, RasterImage> transform)
    {
        ArgumentNullException.ThrowIfNull(transform);

        var pages = new List<DocumentPage>(_pages.Count);
        foreach (DocumentPage page in _pages)
        {
            pages.Add(page.Transform(transform));
        }

        return new Document(pages, SourceFormat, backingResource: null, Animation);
    }

    /// <summary>
    /// Returns a new document in which only the page at <paramref name="pageIndex"/> is passed through
    /// <paramref name="transform"/>.
    /// </summary>
    /// <remarks>
    /// The other pages are kept as they are (the same <see cref="DocumentPage"/> instances). The transformed page
    /// follows <see cref="DocumentPage.Transform"/>. The result keeps <see cref="SourceFormat"/> and <see cref="Animation"/> but does not take over
    /// this document's backing resource: when this document owns one (a lazily decoded PDF or TIFF), keep this document
    /// undisposed for as long as the new document's lazy pages are rendered. Disposing the new document does not
    /// release it.
    /// </remarks>
    /// <param name="pageIndex">The 0-based index of the page to transform.</param>
    /// <param name="transform">The image transform; must not return null.</param>
    /// <returns>The new document.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="pageIndex"/> is outside <c>0 .. PageCount - 1</c>.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="transform"/> is null.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="transform"/> returned null for a raster page.</exception>
    public Document TransformPage(int pageIndex, Func<RasterImage, RasterImage> transform)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(pageIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(pageIndex, _pages.Count);
        ArgumentNullException.ThrowIfNull(transform);

        var pages = new List<DocumentPage>(_pages);
        pages[pageIndex] = _pages[pageIndex].Transform(transform);
        return new Document(pages, SourceFormat, backingResource: null, Animation);
    }

    /// <summary>Releases the owned backing resource, if any. Safe to call more than once and from several threads.</summary>
    /// <remarks>
    /// Concurrent callers are serialised: every call returns only once the resource has been released (which may wait
    /// for a page being rendered), never early while another call is still releasing it. The exception is a call that a
    /// TIFF input stream makes from inside a read for a page being rendered: waiting for that page would never end, so
    /// the call returns at once, the input is not read again, and the render fails if it needs more of it.
    /// </remarks>
    public void Dispose()
    {
        if (_backingResource is ICoordinatedDisposable coordinated)
        {
            // Not under the lock, which a render disposing this document would wait for while the call holding it waits
            // for that render; and not forgotten, so that a later call still waits for the renders an earlier one left.
            coordinated.Dispose();
            return;
        }

        lock (_disposeLock)
        {
            IDisposable? resource = _backingResource;
            _backingResource = null;
            resource?.Dispose();
        }
    }
}
