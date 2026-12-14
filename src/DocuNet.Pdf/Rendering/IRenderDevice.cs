namespace DocuNet.Pdf.Rendering;

/// <summary>
/// The output of <see cref="ContentInterpreter"/>: the interpreter tracks the graphics state and resources and hands
/// every painting operation, in user space with its graphics state, to a device.
/// </summary>
internal interface IRenderDevice
{
    /// <summary>Fills the inside of <paramref name="path"/> with the fill color.</summary>
    void FillPath(PdfPath path, GraphicsState state, FillRule rule);

    /// <summary>Strokes <paramref name="path"/> with the stroke color and line parameters.</summary>
    void StrokePath(PdfPath path, GraphicsState state);

    /// <summary>Returns the clip region of <paramref name="state"/> intersected with <paramref name="path"/>.</summary>
    ClipRegion? IntersectClip(PdfPath path, GraphicsState state, FillRule rule);

    /// <summary>
    /// Returns the clip region of <paramref name="state"/> intersected with the union of <paramref name="polygons"/>
    /// (in page space, filled with the non-zero rule): the glyph outlines of a text object shown in a clipping text
    /// rendering mode (§9.3.6). An empty list clips everything away.
    /// </summary>
    ClipRegion? IntersectClipPolygons(List<Polyline> polygons, GraphicsState state);

    /// <summary>Paints an image into the unit square of user space (an inline image when <paramref name="isInline"/>).</summary>
    void DrawImage(PdfImageXObject image, GraphicsState state, bool isInline);

    /// <summary>
    /// Fills a glyph outline. <paramref name="glyphToUser"/> maps glyph space (1000 units per em) to user space.
    /// </summary>
    void FillGlyph(GlyphOutline glyph, PdfMatrix glyphToUser, GraphicsState state, bool useStrokeColor);
}
