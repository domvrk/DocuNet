namespace DocuNet.Pdf.Rendering;

/// <summary>
/// A device that paints nothing and only records what a page paints. The renderer runs it first to detect pages
/// that are a single full-page image, which are returned losslessly at the image's native resolution.
/// </summary>
/// <remarks>
/// Passthrough requires the page to end with the image; any marks painted before it are hidden when the image is
/// opaque. The probe always runs to the end of the content, because a later full-page image can cover any number of
/// earlier marks. Pages without a <c>/XObject</c> resource dictionary cannot paint an image XObject at all, so the
/// renderer skips the probe pass for them.
/// </remarks>
internal sealed class ProbeDevice : IRenderDevice
{
    /// <summary>The number of painting operations that could leave marks.</summary>
    public int PaintCount { get; private set; }

    /// <summary>The last painting operation when it was an image XObject; otherwise null.</summary>
    public ImageDraw? LastImage { get; private set; }

    /// <inheritdoc />
    public void FillPath(PdfPath path, GraphicsState state, FillRule rule)
    {
        if (!path.IsEmpty)
        {
            MarkPaint();
        }
    }

    /// <inheritdoc />
    public void StrokePath(PdfPath path, GraphicsState state)
    {
        if (!path.IsEmpty)
        {
            MarkPaint();
        }
    }

    /// <inheritdoc />
    public ClipRegion? IntersectClip(PdfPath path, GraphicsState state, FillRule rule) => null;

    /// <inheritdoc />
    public ClipRegion? IntersectClipPolygons(List<Polyline> polygons, GraphicsState state) => null;

    /// <inheritdoc />
    public void DrawImage(PdfImageXObject image, GraphicsState state, bool isInline)
    {
        PaintCount++;
        LastImage = isInline
            ? null
            : new ImageDraw(image, state.Ctm, state.IsClipped, state.FillAlpha, state.HasNonDefaultBlendMode, state.HasSoftMask);
    }

    /// <inheritdoc />
    public void FillGlyph(GlyphOutline glyph, PdfMatrix glyphToUser, GraphicsState state, bool useStrokeColor)
    {
        if (!glyph.IsEmpty)
        {
            MarkPaint();
        }
    }

    private void MarkPaint()
    {
        PaintCount++;
        LastImage = null;
    }

    /// <summary>
    /// An image draw: the image, the CTM it was drawn with, and whether a clip, opacity, blend mode or soft mask of
    /// the graphics state applied.
    /// </summary>
    internal sealed record ImageDraw(
        PdfImageXObject Image,
        PdfMatrix Matrix,
        bool IsClipped,
        double FillAlpha,
        bool HasNonDefaultBlendMode,
        bool HasSoftMask);
}
