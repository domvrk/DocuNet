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

        MediaBox = PdfRectangle.TryFromArray(inherited.MediaBox, out PdfRectangle media, document) && media.Width > 0 && media.Height > 0
            ? media
            : PdfRectangle.Letter;

        // The crop box defaults to the media box and is clipped to it.
        CropBox = PdfRectangle.TryFromArray(inherited.CropBox, out PdfRectangle crop, document)
            ? crop.Intersect(MediaBox)
            : MediaBox;

        Rotation = NormalizeRotation(inherited.Rotate, document);
        Resources = document.Resolve(inherited.Resources) as PdfDictionary ?? PdfDictionary.Empty;
    }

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
    internal byte[] GetDecodedContentBytes(long maxTotalBytes)
    {
        IReadOnlyList<PdfStream> streams = GetContentStreams();
        long limit = Math.Min(maxTotalBytes, Array.MaxLength);
        int maxStep = (int)Math.Clamp(limit, 1, int.MaxValue);

        // A stream referenced several times is decoded once (its bytes still count every time it is used).
        var decoded = new Dictionary<PdfStream, byte[]>(ReferenceEqualityComparer.Instance);
        long total = 0;
        var parts = new List<byte[]>(streams.Count);
        foreach (PdfStream stream in streams)
        {
            if (!decoded.TryGetValue(stream, out byte[]? bytes))
            {
                bytes = _document.DecodeStreamDetailed(stream, maxStep).Data;
                decoded[stream] = bytes;
            }

            total += bytes.Length + (parts.Count > 0 ? 1 : 0);
            if (total > limit)
            {
                throw new Filters.PdfFilterException(
                    $"Page {Index + 1}: the combined content streams exceed the limit of {limit} decoded bytes");
            }

            parts.Add(bytes);
        }

        if (parts.Count == 1)
        {
            return parts[0];
        }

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
    /// Returns the image XObjects named in this page's <c>/Resources /XObject</c> dictionary (form XObjects and
    /// images nested inside forms are not included).
    /// </summary>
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
                images.Add(new PdfImageXObject(_document, name, stream));
            }
        }

        return images;
    }

    /// <summary>
    /// Decodes every image XObject of <see cref="GetImageXObjects"/> into a <see cref="RasterImage"/>, in the same order.
    /// </summary>
    /// <exception cref="PdfParseException">An image is malformed or unsupported.</exception>
    /// <exception cref="ImageCodecException">An image exceeds <paramref name="limits"/> or its JPEG data is corrupt.</exception>
    public IReadOnlyList<RasterImage> ExtractImages(ImageDecodeLimits? limits = null) => PdfImageExtractor.ExtractImages(this, limits);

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
    public RasterImage Render(double dpi = 150.0, ImageDecodeLimits? limits = null) =>
        PdfPageRenderer.Render(this, dpi, limits ?? ImageDecodeLimits.Default);

    /// <summary>The owning document.</summary>
    internal PdfDocument Document => _document;

    /// <inheritdoc />
    public override string ToString() => $"Page {Index + 1} {MediaBox} rotate {Rotation}";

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
