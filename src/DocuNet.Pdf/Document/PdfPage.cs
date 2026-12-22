using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Rendering;

namespace DocuNet.Pdf;

/// <summary>
/// One page of a <see cref="PdfDocument"/> (§7.7.3.3): its geometry, resources and content streams.
/// </summary>
/// <remarks>
/// <para>
/// Pages live in a tree of <c>/Pages</c> nodes. <c>/Resources</c>, <c>/MediaBox</c>, <c>/CropBox</c> and
/// <c>/Rotate</c> are <em>inheritable</em>: if a page does not define one, the value of the nearest ancestor is
/// used. The properties of this class already include inherited values.
/// </para>
/// <para>
/// A page's drawing instructions are its content stream(s) (<c>/Contents</c>): a stream or an array of streams
/// that together form one sequence of operators such as <c>0.15 0.45 0.85 rg 72 580 200 120 re f</c>.
/// </para>
/// </remarks>
public sealed class PdfPage
{
    private readonly PdfDocument _document;

    internal PdfPage(PdfDocument document, int index, PdfDictionary dictionary, PdfPageInheritance inherited)
    {
        _document = document;
        Index = index;
        Dictionary = dictionary;
        Inherited = inherited;

        MediaBox = PdfRectangle.TryFromArray(inherited.MediaBox, out PdfRectangle media, document) && media.Width > 0 && media.Height > 0
            ? media
            : PdfRectangle.Letter;

        // The crop box defaults to the media box and is clipped to it.
        CropBox = PdfRectangle.TryFromArray(inherited.CropBox, out PdfRectangle crop, document)
            ? crop.Intersect(MediaBox)
            : MediaBox;

        Rotation = NormalizeRotation(inherited.Rotate, document);
        Resources = document.Resolve(inherited.Resources) as PdfDictionary ?? PdfDictionary.Empty;
        UserUnit = ReadUserUnit();
    }

    /// <summary>The raw (unresolved) inheritable attributes in effect for this page, collected from its ancestors.</summary>
    internal PdfPageInheritance Inherited { get; }

    /// <summary>The zero-based page index.</summary>
    public int Index { get; }

    /// <summary>The page dictionary itself (<c>/Type /Page</c>), without inherited entries.</summary>
    public PdfDictionary Dictionary { get; }

    /// <summary>The physical page boundaries (<c>/MediaBox</c>, inherited; US Letter if absent or invalid).</summary>
    public PdfRectangle MediaBox { get; }

    /// <summary>The visible region (<c>/CropBox</c>, inherited; defaults to <see cref="MediaBox"/>).</summary>
    public PdfRectangle CropBox { get; }

    /// <summary>Clockwise display rotation in degrees: 0, 90, 180 or 270 (<c>/Rotate</c>, inherited).</summary>
    public int Rotation { get; }

    /// <summary>
    /// The size of one user space unit in points (<c>/UserUnit</c>, PDF 1.6; not inherited): 1 unless the page states
    /// another positive, finite number. <see cref="MediaBox"/> and <see cref="CropBox"/> are in user space units, so a
    /// page's physical size in points is their size times this factor; rendering applies it.
    /// </summary>
    public double UserUnit { get; }

    /// <summary>The page's resource dictionary (<c>/Font</c>, <c>/XObject</c>, <c>/ExtGState</c>, ...), inherited.</summary>
    public PdfDictionary Resources { get; }

    /// <summary>The content streams in drawing order (empty for a blank page).</summary>
    public IReadOnlyList<PdfStream> GetContentStreams()
    {
        switch (Dictionary.Get("Contents", _document))
        {
            case PdfStream single:
                return [single];
            case PdfArray array:
                var streams = new List<PdfStream>(array.Count);
                for (int i = 0; i < array.Count; i++)
                {
                    if (array.TryGetStream(i, out PdfStream stream, _document))
                    {
                        streams.Add(stream);
                    }
                }

                return streams;
            default:
                return [];
        }
    }

    /// <summary>
    /// Decodes and concatenates all content streams. Streams are joined with a newline because the specification
    /// treats them as if separated by whitespace (an operator may never be split across two streams).
    /// </summary>
    /// <remarks>
    /// The combined output is bounded by the document's per-stream decode budget
    /// (<see cref="Filters.PdfFilterPipeline.MaxDecodedStreamBytes"/>), so a <c>/Contents</c> array that repeats a
    /// reference to one highly compressed stream cannot expand into unbounded memory.
    /// </remarks>
    /// <exception cref="Filters.PdfFilterException">A stream cannot be decoded or the combined content exceeds the budget.</exception>
    public byte[] GetDecodedContentBytes() => GetDecodedContentBytes(_document.MaxDecodedStreamBytes);

    /// <summary>Like <see cref="GetDecodedContentBytes()"/>, with an explicit bound on the combined decoded size.</summary>
    internal byte[] GetDecodedContentBytes(long maxTotalBytes) => GetDecodedContentBytes(maxTotalBytes, PdfWarnings.Strict);

    /// <summary>
    /// Like <see cref="GetDecodedContentBytes(long)"/>. In lenient mode (<paramref name="warnings"/>) a content stream
    /// that cannot be decoded (unsupported filter, corrupt data) is skipped, and one whose compressed data is damaged
    /// contributes what was recovered before the damage; both are recorded as warnings. Exceeding the decode budget
    /// still throws.
    /// </summary>
    internal byte[] GetDecodedContentBytes(long maxTotalBytes, PdfWarnings warnings)
    {
        List<byte[]> parts = GetDecodedContentSegments(maxTotalBytes, warnings);
        if (parts.Count == 1)
        {
            return parts[0];
        }

        long total = parts.Sum(p => (long)p.Length) + Math.Max(0, parts.Count - 1);
        byte[] output = new byte[total];
        int offset = 0;
        for (int i = 0; i < parts.Count; i++)
        {
            if (i > 0)
            {
                output[offset++] = (byte)'\n';
            }

            parts[i].CopyTo(output, offset);
            offset += parts[i].Length;
        }

        return output;
    }

    /// <summary>
    /// Decodes each content stream separately (see <see cref="GetDecodedContentBytes(long, PdfWarnings)"/> for the
    /// budget and lenient recovery). A lenient renderer lexes each part on its own, so a stream that ends mid-token
    /// (an unterminated string or array) cannot swallow the operators of the next one.
    /// </summary>
    internal List<byte[]> GetDecodedContentSegments(long maxTotalBytes, PdfWarnings warnings)
    {
        long limit = Math.Min(maxTotalBytes, Array.MaxLength);
        int maxStep = (int)Math.Clamp(limit, 1, int.MaxValue);

        // Each stream is resolved only when its turn comes, after the budget check of the parts before it, so a
        // /Contents array repeating a reference many times cannot load (or, in a stream-backed document, re-read) the
        // stream many times before the limit is hit. A stream referenced several times is decoded once, keyed by its
        // object number (and by instance for direct streams); its bytes still count every time it is used.
        var decodedById = new Dictionary<PdfObjectId, byte[]>();
        var decoded = new Dictionary<PdfStream, byte[]>(ReferenceEqualityComparer.Instance);
        long total = 0;
        var parts = new List<byte[]>();
        foreach (PdfObject entry in GetContentEntries())
        {
            warnings.CancellationToken.ThrowIfCancellationRequested();
            PdfIndirectReference? reference = entry as PdfIndirectReference;
            if (reference is null || !decodedById.TryGetValue(reference.Id, out byte[]? bytes))
            {
                if (_document.Resolve(entry) is not PdfStream stream)
                {
                    continue;
                }

                if (reference is not null)
                {
                    bytes = warnings.Lenient ? DecodeContentLeniently(stream, parts.Count, maxStep, warnings) : _document.DecodeStreamDetailed(stream, maxStep, warnings.CancellationToken).Data;
                    decodedById[reference.Id] = bytes;
                }
                else if (!decoded.TryGetValue(stream, out bytes))
                {
                    bytes = warnings.Lenient ? DecodeContentLeniently(stream, parts.Count, maxStep, warnings) : _document.DecodeStreamDetailed(stream, maxStep, warnings.CancellationToken).Data;
                    decoded[stream] = bytes;
                }
            }

            total += bytes.Length + (parts.Count > 0 ? 1 : 0);
            if (total > limit)
            {
                throw new Filters.PdfFilterException(
                    $"Page {Index + 1}: the combined content streams exceed the limit of {limit} decoded bytes")
                {
                    IsLimitExceeded = true,
                };
            }

            parts.Add(bytes);
        }

        return parts;
    }

    /// <summary>The unresolved entries of <c>/Contents</c>: the elements of an array, or the single value.</summary>
    private IEnumerable<PdfObject> GetContentEntries()
    {
        PdfObject? contents = Dictionary.Get("Contents");
        if (_document.Resolve(contents) is PdfArray array)
        {
            for (int i = 0; i < array.Count; i++)
            {
                yield return array[i];
            }
        }
        else if (contents is not null)
        {
            yield return contents;
        }
    }

    /// <summary>
    /// Decodes one content stream in lenient mode. The stream is first decoded strictly; only when that fails is it
    /// decoded again keeping a partial result, so intact streams cost one decode and damage is always reported.
    /// </summary>
    private byte[] DecodeContentLeniently(PdfStream stream, int index, int maxStep, PdfWarnings warnings)
    {
        try
        {
            return _document.DecodeStreamStrictly(stream, maxStep, warnings.CancellationToken);
        }
        catch (Filters.PdfFilterException ex) when (!ex.IsLimitExceeded)
        {
            try
            {
                byte[] partial = _document.DecodeStreamDetailed(stream, maxStep, warnings.CancellationToken).Data;
                warnings.Add($"Page {Index + 1}: content stream {index + 1} is damaged ({ex.Message}); {partial.Length} decoded bytes were recovered");
                return partial;
            }
            catch (Filters.PdfFilterException inner) when (!inner.IsLimitExceeded)
            {
                warnings.Add($"Page {Index + 1}: content stream {index + 1} was skipped ({inner.Message})");
                return [];
            }
        }
    }

    /// <summary>
    /// Returns the image XObjects named in this page's <c>/Resources /XObject</c> dictionary (form XObjects and
    /// images nested inside forms are not included).
    /// </summary>
    /// <exception cref="Parsing.PdfParseException">An image's <c>/Filter</c> is neither a name nor an array of names.</exception>
    public IReadOnlyList<PdfImageXObject> GetImageXObjects()
    {
        if (!Resources.TryGetDictionary("XObject", out PdfDictionary xobjects, _document))
        {
            return [];
        }

        var images = new List<PdfImageXObject>();
        foreach (string name in xobjects.Keys)
        {
            if (xobjects.TryGetStream(name, out PdfStream stream, _document) && stream.Dictionary.IsName("Subtype", "Image", _document))
            {
                try
                {
                    images.Add(new PdfImageXObject(_document, name, stream));
                }
                catch (Filters.PdfFilterException ex) when (!ex.IsLimitExceeded)
                {
                    throw new Parsing.PdfParseException($"Image /{name} has a malformed /Filter: {ex.Message}", ex);
                }
            }
        }

        return images;
    }

    /// <summary>
    /// Decodes every image XObject of <see cref="GetImageXObjects"/> into a <see cref="RasterImage"/>, in the same order.
    /// </summary>
    /// <exception cref="Parsing.PdfParseException">An image is malformed or unsupported.</exception>
    /// <exception cref="ImageCodecException">An image exceeds <paramref name="limits"/> or its JPEG data is corrupt.</exception>
    /// <remarks>In a lenient document (<see cref="PdfDocument.IsLenient"/>) damaged image data is repaired where possible.</remarks>
    public IReadOnlyList<RasterImage> ExtractImages(ImageDecodeLimits? limits = null) =>
        PdfImageExtractor.ExtractImages(this, limits, _document.IsLenient ? new PdfWarnings(lenient: true, maxWarnings: 0) : PdfWarnings.Strict);

    /// <summary>
    /// Renders the page to an image at <paramref name="dpi"/>: vector paths (fills, strokes with caps, joins and dashes,
    /// clipping), text (drawn with a built-in vector font), image and form XObjects and inline images, with
    /// anti-aliasing, constant opacity and <c>/Rotate</c>.
    /// </summary>
    /// <remarks>
    /// The result is an RGB image of the visible box at <paramref name="dpi"/>, except for pages that consist of one
    /// full-page opaque image, which are returned at the image's native resolution and pixel format (lossless).
    /// Crafted content cannot exceed <paramref name="limits"/> or the renderer's internal work budgets: rendering
    /// stops with an <see cref="ImageCodecException"/> instead.
    /// </remarks>
    /// <param name="dpi">The output resolution in dots per inch (default 150).</param>
    /// <param name="limits">Size and work limits (default <see cref="ImageDecodeLimits.Default"/>).</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="dpi"/> is not a positive finite number.</exception>
    /// <exception cref="ImageCodecException">The page exceeds a limit or contains corrupt JPEG data.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    /// <param name="cancellationToken">
    /// Cancels the render. It is checked for every content operator, while drawing and while decoding streams and
    /// samples; decoding one JPEG or fax image is not interrupted.
    /// </param>
    /// <remarks>In a lenient document (<see cref="PdfDocument.IsLenient"/>) broken elements are skipped, see <see cref="RenderWithDiagnostics(PdfRenderOptions?)"/>.</remarks>
#pragma warning disable S3427 // Render(double, ImageDecodeLimits?) is kept for binary compatibility and behaves the same.
    public RasterImage Render(double dpi = 150.0, ImageDecodeLimits? limits = null, CancellationToken cancellationToken = default) =>
        Render(new PdfRenderOptions { Dpi = dpi, Limits = limits }, cancellationToken);
#pragma warning restore S3427

    /// <summary>Renders the page (see <see cref="Render(double, ImageDecodeLimits?, CancellationToken)"/>).</summary>
    /// <param name="dpi">The output resolution in dots per inch.</param>
    /// <param name="limits">Size and work limits, or null for <see cref="ImageDecodeLimits.Default"/>.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="dpi"/> is not a positive finite number.</exception>
    /// <exception cref="ImageCodecException">The page exceeds a limit or contains corrupt JPEG data.</exception>
    [System.Runtime.CompilerServices.OverloadResolutionPriority(1)] // keeps calls such as Render(default, default) unambiguous
    public RasterImage Render(double dpi, ImageDecodeLimits? limits) => Render(dpi, limits, CancellationToken.None);

    /// <summary>Renders the page with explicit <paramref name="options"/> (see <see cref="Render(double, ImageDecodeLimits?, CancellationToken)"/>).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The DPI is not a positive finite number, or <see cref="PdfRenderOptions.MaxWarnings"/> is negative.</exception>
    /// <exception cref="ImageCodecException">The page exceeds a limit (in any mode), or, in strict mode, contains corrupt JPEG data.</exception>
    public RasterImage Render(PdfRenderOptions options) => RenderWithDiagnostics(options).Image;

    /// <summary>Renders the page with explicit <paramref name="options"/>, observing <paramref name="cancellationToken"/>.</summary>
    /// <inheritdoc cref="Render(PdfRenderOptions)"/>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public RasterImage Render(PdfRenderOptions options, CancellationToken cancellationToken) =>
        RenderWithDiagnostics(options, cancellationToken).Image;

    /// <summary>
    /// Renders the page and reports what was recovered from. In lenient mode (<see cref="PdfRenderOptions.Lenient"/>,
    /// by default the document's <see cref="PdfDocument.IsLenient"/>) an image, inline image, form XObject or content
    /// stream that is corrupt is skipped or partially recovered, and the rest of the page is still drawn; each such
    /// element adds a warning, as does each kind of content this renderer does not support (shadings, patterns, blend
    /// modes, soft masks of the graphics state). Resource limits are never relaxed: exceeding one throws in every mode.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The DPI is not a positive finite number, or <see cref="PdfRenderOptions.MaxWarnings"/> is negative.</exception>
    /// <exception cref="ImageCodecException">The page exceeds a limit (in any mode), or, in strict mode, contains corrupt JPEG data.</exception>
    public PdfRenderResult RenderWithDiagnostics(PdfRenderOptions? options = null) => RenderWithDiagnostics(options, CancellationToken.None);

    /// <inheritdoc cref="RenderWithDiagnostics(PdfRenderOptions?)"/>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public PdfRenderResult RenderWithDiagnostics(PdfRenderOptions? options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        options ??= PdfRenderOptions.Default;

        // A retained page of a disposed (or closed) stream-backed document fails even when drawing it would read
        // nothing (a blank page whose objects are all cached).
        _document.EnsureReadable();
        if (options.MaxWarnings < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MaxWarnings, "MaxWarnings must not be negative.");
        }
        var warnings = new PdfWarnings(options.Lenient ?? _document.IsLenient, options.MaxWarnings) { CancellationToken = cancellationToken };
        AddDocumentWarnings(warnings);
        using PdfDocument.CancellationScope scope = PdfDocument.ObserveCancellation(cancellationToken);
        RasterImage image = PdfPageRenderer.Render(this, options.Dpi, options.Limits ?? ImageDecodeLimits.Default, warnings);
        AddDocumentWarnings(warnings); // again: rendering may have loaded a damaged object stream
        return new PdfRenderResult(image, warnings.Messages);
    }

    private void AddDocumentWarnings(PdfWarnings warnings)
    {
        if (warnings.Lenient && _document.HasObjectStreamChecksumMismatch)
        {
            warnings.Add("The Adler-32 checksum of an object stream is wrong or missing; its data was complete and has been used");
        }
    }

    /// <summary>The owning document.</summary>
    internal PdfDocument Document => _document;

    /// <inheritdoc />
    public override string ToString() => $"Page {Index + 1} {MediaBox} rotate {Rotation}";

    /// <summary>The page's <c>/UserUnit</c>, or 1 when it is absent, invalid or gives the page no representable size.</summary>
    private double ReadUserUnit()
    {
        if (!Dictionary.TryGetNumber("UserUnit", out double unit, _document) || !double.IsFinite(unit) || unit <= 0)
        {
            return 1;
        }

        PdfRectangle box = PdfPageRenderer.VisibleBox(this);
        double width = box.Width * unit;
        double height = box.Height * unit;
        return double.IsFinite(width) && double.IsFinite(height) && width > 0 && height > 0 ? unit : 1;
    }

    private static int NormalizeRotation(PdfObject? rotate, IPdfObjectResolver resolver)
    {
        if (rotate is null || !PdfObjectConversions.TryGetNumber(rotate, resolver, out double degrees))
        {
            return 0;
        }

        // /Rotate must be a multiple of 90; round anything else and bring it into [0, 360).
        int quarterTurns = (int)Math.Round(degrees / 90.0) % 4;
        return (quarterTurns + 4) % 4 * 90;
    }
}

/// <summary>The inheritable page attributes collected while walking down the page tree.</summary>
internal readonly record struct PdfPageInheritance(PdfObject? Resources, PdfObject? MediaBox, PdfObject? CropBox, PdfObject? Rotate)
{
    /// <summary>
    /// Returns a copy in which entries defined by <paramref name="node"/> override the inherited ones. An entry whose
    /// value is <c>null</c> (directly, or through a reference that resolves to null) counts as absent, so the
    /// ancestor's value is kept.
    /// </summary>
    public PdfPageInheritance Apply(PdfDictionary node, IPdfObjectResolver resolver) => new(
        Own(node, "Resources", resolver) ?? Resources,
        Own(node, "MediaBox", resolver) ?? MediaBox,
        Own(node, "CropBox", resolver) ?? CropBox,
        Own(node, "Rotate", resolver) ?? Rotate);

    private static PdfObject? Own(PdfDictionary node, string key, IPdfObjectResolver resolver) =>
        node.Get(key) is { } value && resolver.Resolve(value) is not PdfNull ? value : null;
}
