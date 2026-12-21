namespace DocuNet.Core.Imaging;

/// <summary>
/// Anti-aliased 2D drawing on one image, obtained from <see cref="RasterImage.Draw"/>: shapes, strokes, gradients,
/// built-in vector text and image compositing. Every method draws immediately and returns this canvas, so calls chain.
/// </summary>
/// <remarks>
/// <para>
/// <b>Coordinates</b> are in pixels with y down; pixel (x, y) is the square <c>[x, x + 1) × [y, y + 1)</c>, so its center
/// is (x + 0.5, y + 0.5). A rectangle from (2, 3) of size 4 x 5 covers exactly the pixels 2..5 x 3..7, and a 1-pixel
/// line along y = 10.5 covers row 10 exactly. Shapes may extend beyond the image or lie entirely outside it: they are
/// clipped and never throw. Coordinates, sizes and radii must be finite.
/// </para>
/// <para>
/// <b>Anti-aliasing:</b> each pixel's coverage by the shape (computed with 16 sample rows per pixel and exact horizontal
/// spans) multiplies the paint's alpha, and the result is composited with the given <see cref="BlendMode"/> and
/// <see cref="AlphaCompositionMode.SrcOver"/>, as in
/// <see cref="RasterImage.DrawImage(RasterImage, int, int, double, BlendMode, AlphaCompositionMode)"/> (including the
/// handling of formats without alpha, gray reduction and the <see cref="PixelFormat.Mono1"/> threshold at 128, which
/// makes edges on 1-bit images hard). Each call paints the union of its shape once, so a stroke's overlapping segments
/// or a text's overlapping glyph strokes never double a translucent color.
/// </para>
/// <para>
/// <b>Strokes</b> are centered on the outline. Lines, polylines, polygon outlines and text use a round pen (round caps
/// and joins); rectangle outlines have mitered (square) corners; ellipse and rounded-rectangle outlines are the region
/// between the shape grown and shrunk by half the stroke width.
/// </para>
/// <para>
/// Ellipses, circles and rounded rectangles are rasterized analytically (their exact span is solved on every sample
/// row), so they are exact at any radius. Work and memory depend only on the visible part of a shape: anything
/// outside the image, including text glyphs and stroke segments, is discarded before it is built.
/// </para>
/// <para>
/// A canvas is only valid while the callback passed to <see cref="RasterImage.Draw"/> runs: afterwards every method
/// throws <see cref="ObjectDisposedException"/>. A canvas is single-threaded: it must only be used on the thread that
/// runs that callback, and any other thread gets <see cref="InvalidOperationException"/> (it must never be used
/// concurrently).
/// </para>
/// </remarks>
public sealed class RasterCanvas
{
    private readonly int _ownerThreadId = Environment.CurrentManagedThreadId;
    private RasterImage? _image;

    internal RasterCanvas(RasterImage image)
    {
        _image = image;
        Width = image.Width;
        Height = image.Height;
        Format = image.Format;
    }

    /// <summary>The width of the image being drawn, in pixels.</summary>
    public int Width { get; }

    /// <summary>The height of the image being drawn, in pixels.</summary>
    public int Height { get; }

    /// <summary>The pixel format of the image being drawn.</summary>
    public PixelFormat Format { get; }

    private RasterImage Target
    {
        get
        {
            RasterImage image = _image ?? throw new ObjectDisposedException(
                nameof(RasterCanvas), "The canvas can only be used inside the RasterImage.Draw callback that created it.");
            if (Environment.CurrentManagedThreadId != _ownerThreadId)
            {
                throw new InvalidOperationException("RasterCanvas can only be used on the thread that created it.");
            }

            return image;
        }
    }

    /// <summary>Invalidates the canvas (called when <see cref="RasterImage.Draw"/> finishes).</summary>
    internal void Seal() => _image = null;

    // ------------------------------------------------------------------ Compositing

    /// <summary>
    /// Composites <paramref name="overlay"/> onto the canvas with its top-left pixel at (<paramref name="x"/>,
    /// <paramref name="y"/>); see <see cref="RasterImage.DrawImage(RasterImage, int, int, double, BlendMode, AlphaCompositionMode)"/>
    /// for the compositing math, clipping and bounded operators.
    /// </summary>
    /// <param name="overlay">The image to composite (any format).</param>
    /// <param name="x">The column of the overlay's left edge (any value).</param>
    /// <param name="y">The row of the overlay's top edge (any value).</param>
    /// <param name="opacity">The overlay's opacity, from 0 to 1.</param>
    /// <param name="blendMode">How colors mix.</param>
    /// <param name="alphaMode">The Porter–Duff operator.</param>
    /// <returns>This canvas.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="overlay"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="opacity"/> is not a finite number from 0 to 1, or a mode is not a defined value.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The canvas is used after its <see cref="RasterImage.Draw"/> call returned.</exception>
    /// <exception cref="InvalidOperationException">The canvas is used on another thread than the one that created it.</exception>
    public RasterCanvas DrawImage(
        RasterImage overlay,
        int x = 0,
        int y = 0,
        double opacity = 1.0,
        BlendMode blendMode = BlendMode.Normal,
        AlphaCompositionMode alphaMode = AlphaCompositionMode.SrcOver)
    {
        RasterImage target = Target;
        RasterImage.ValidateDrawImage(overlay, opacity, blendMode, alphaMode);
        RasterImage.CompositeImage(target, overlay, x, y, opacity, blendMode, alphaMode);
        return this;
    }

    /// <summary>
    /// Composites <paramref name="overlay"/> onto the canvas at <paramref name="anchor"/>; see
    /// <see cref="RasterImage.DrawImage(RasterImage, AnchorPosition, double, BlendMode, AlphaCompositionMode)"/>.
    /// </summary>
    /// <param name="overlay">The image to composite (any format).</param>
    /// <param name="anchor">Where the overlay sits on the canvas.</param>
    /// <param name="opacity">The overlay's opacity, from 0 to 1.</param>
    /// <param name="blendMode">How colors mix.</param>
    /// <param name="alphaMode">The Porter–Duff operator.</param>
    /// <returns>This canvas.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="overlay"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="opacity"/> is not a finite number from 0 to 1, or the anchor or a mode is not a defined value.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The canvas is used after its <see cref="RasterImage.Draw"/> call returned.</exception>
    /// <exception cref="InvalidOperationException">The canvas is used on another thread than the one that created it.</exception>
    public RasterCanvas DrawImage(
        RasterImage overlay,
        AnchorPosition anchor,
        double opacity = 1.0,
        BlendMode blendMode = BlendMode.Normal,
        AlphaCompositionMode alphaMode = AlphaCompositionMode.SrcOver)
    {
        RasterImage target = Target;
        RasterImage.ValidateDrawImage(overlay, opacity, blendMode, alphaMode);
        ThrowIfUndefined(anchor, nameof(anchor));
        (int x, int y) = target.AnchorOffset(overlay, anchor);
        RasterImage.CompositeImage(target, overlay, x, y, opacity, blendMode, alphaMode);
        return this;
    }

    // ------------------------------------------------------------------ Clear

    /// <summary>
    /// Replaces every pixel with <paramref name="color"/> (no blending), converted as <see cref="RasterImage.SetPixel"/>
    /// converts it; on <see cref="PixelFormat.Rgba32"/> a color with zero alpha is stored as transparent black.
    /// </summary>
    /// <param name="color">The new color of every pixel.</param>
    /// <returns>This canvas.</returns>
    /// <exception cref="ObjectDisposedException">The canvas is used after its <see cref="RasterImage.Draw"/> call returned.</exception>
    /// <exception cref="InvalidOperationException">The canvas is used on another thread than the one that created it.</exception>
    public RasterCanvas Clear(RgbaColor color)
    {
        Target.FillInPlace(color);
        return this;
    }

    // ------------------------------------------------------------------ Rectangles

    /// <summary>Fills the rectangle with its top-left corner at (<paramref name="x"/>, <paramref name="y"/>).</summary>
    /// <param name="x">The left edge.</param>
    /// <param name="y">The top edge.</param>
    /// <param name="width">The width (0 or more; 0 draws nothing).</param>
    /// <param name="height">The height (0 or more; 0 draws nothing).</param>
    /// <param name="color">The fill color.</param>
    /// <param name="blendMode">How colors mix.</param>
    /// <returns>This canvas.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A value is not finite, a size is negative, or the blend mode is not defined.</exception>
    /// <exception cref="ObjectDisposedException">The canvas is used after its <see cref="RasterImage.Draw"/> call returned.</exception>
    /// <exception cref="InvalidOperationException">The canvas is used on another thread than the one that created it.</exception>
    public RasterCanvas FillRectangle(double x, double y, double width, double height, RgbaColor color, BlendMode blendMode = BlendMode.Normal)
    {
        RasterImage target = Target;
        ThrowIfNotFinite(x);
        ThrowIfNotFinite(y);
        ThrowIfNegativeOrNotFinite(width);
        ThrowIfNegativeOrNotFinite(height);
        ThrowIfUndefined(blendMode, nameof(blendMode));

        var path = new RasterPath(target.Width, target.Height);
        path.AddRectangle(x, y, width, height);
        Fill(target, path, FillRule.NonZero, new SolidPaint(color), blendMode);
        return this;
    }

    /// <summary>Strokes the outline of a rectangle, centered on its edges, with mitered corners.</summary>
    /// <param name="x">The left edge.</param>
    /// <param name="y">The top edge.</param>
    /// <param name="width">The width (0 or more).</param>
    /// <param name="height">The height (0 or more).</param>
    /// <param name="color">The stroke color.</param>
    /// <param name="strokeWidth">The stroke width (greater than 0).</param>
    /// <param name="blendMode">How colors mix.</param>
    /// <returns>This canvas.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A value is not finite, a size is negative, the stroke width is not positive, or the blend mode is not defined.</exception>
    /// <exception cref="ObjectDisposedException">The canvas is used after its <see cref="RasterImage.Draw"/> call returned.</exception>
    /// <exception cref="InvalidOperationException">The canvas is used on another thread than the one that created it.</exception>
    public RasterCanvas DrawRectangle(
        double x, double y, double width, double height, RgbaColor color, double strokeWidth = 1.0, BlendMode blendMode = BlendMode.Normal)
    {
        RasterImage target = Target;
        ThrowIfNotFinite(x);
        ThrowIfNotFinite(y);
        ThrowIfNegativeOrNotFinite(width);
        ThrowIfNegativeOrNotFinite(height);
        ThrowIfNotPositive(strokeWidth);
        ThrowIfUndefined(blendMode, nameof(blendMode));

        double half = strokeWidth / 2;
        var path = new RasterPath(target.Width, target.Height);
        path.AddRectangle(x - half, y - half, width + strokeWidth, height + strokeWidth);
        if (width > strokeWidth && height > strokeWidth)
        {
            path.AddRectangle(x + half, y + half, width - strokeWidth, height - strokeWidth);
        }

        Fill(target, path, FillRule.EvenOdd, new SolidPaint(color), blendMode);
        return this;
    }

    /// <summary>Fills a rectangle whose corners are quarter circles of <paramref name="cornerRadius"/>.</summary>
    /// <param name="x">The left edge.</param>
    /// <param name="y">The top edge.</param>
    /// <param name="width">The width (0 or more; 0 draws nothing).</param>
    /// <param name="height">The height (0 or more; 0 draws nothing).</param>
    /// <param name="cornerRadius">The corner radius (0 or more; clamped to half the shorter side).</param>
    /// <param name="color">The fill color.</param>
    /// <param name="blendMode">How colors mix.</param>
    /// <returns>This canvas.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A value is not finite, a size or the radius is negative, or the blend mode is not defined.</exception>
    /// <exception cref="ObjectDisposedException">The canvas is used after its <see cref="RasterImage.Draw"/> call returned.</exception>
    /// <exception cref="InvalidOperationException">The canvas is used on another thread than the one that created it.</exception>
    public RasterCanvas FillRoundedRectangle(
        double x, double y, double width, double height, double cornerRadius, RgbaColor color, BlendMode blendMode = BlendMode.Normal)
    {
        RasterImage target = Target;
        ThrowIfNotFinite(x);
        ThrowIfNotFinite(y);
        ThrowIfNegativeOrNotFinite(width);
        ThrowIfNegativeOrNotFinite(height);
        ThrowIfNegativeOrNotFinite(cornerRadius);
        ThrowIfUndefined(blendMode, nameof(blendMode));

        var path = new RasterPath(target.Width, target.Height);
        path.AddRoundedRectangle(x, y, width, height, cornerRadius);
        Fill(target, path, FillRule.NonZero, new SolidPaint(color), blendMode);
        return this;
    }

    /// <summary>
    /// Strokes the outline of a rounded rectangle: the region between the shape grown by half the stroke width (corner
    /// radius + half) and shrunk by it (corner radius − half, at least 0).
    /// </summary>
    /// <param name="x">The left edge.</param>
    /// <param name="y">The top edge.</param>
    /// <param name="width">The width (0 or more).</param>
    /// <param name="height">The height (0 or more).</param>
    /// <param name="cornerRadius">The corner radius (0 or more; clamped to half the shorter side).</param>
    /// <param name="color">The stroke color.</param>
    /// <param name="strokeWidth">The stroke width (greater than 0).</param>
    /// <param name="blendMode">How colors mix.</param>
    /// <returns>This canvas.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A value is not finite, a size or the radius is negative, the stroke width is not positive, or the blend mode is not defined.</exception>
    /// <exception cref="ObjectDisposedException">The canvas is used after its <see cref="RasterImage.Draw"/> call returned.</exception>
    /// <exception cref="InvalidOperationException">The canvas is used on another thread than the one that created it.</exception>
    public RasterCanvas DrawRoundedRectangle(
        double x, double y, double width, double height, double cornerRadius, RgbaColor color, double strokeWidth = 1.0, BlendMode blendMode = BlendMode.Normal)
    {
        RasterImage target = Target;
        ThrowIfNotFinite(x);
        ThrowIfNotFinite(y);
        ThrowIfNegativeOrNotFinite(width);
        ThrowIfNegativeOrNotFinite(height);
        ThrowIfNegativeOrNotFinite(cornerRadius);
        ThrowIfNotPositive(strokeWidth);
        ThrowIfUndefined(blendMode, nameof(blendMode));

        double half = strokeWidth / 2;
        double radius = Math.Min(cornerRadius, Math.Min(width, height) / 2);
        var path = new RasterPath(target.Width, target.Height);
        path.AddRoundedRectangle(x - half, y - half, width + strokeWidth, height + strokeWidth, radius + half);
        if (width > strokeWidth && height > strokeWidth)
        {
            path.AddRoundedRectangle(x + half, y + half, width - strokeWidth, height - strokeWidth, Math.Max(0, radius - half));
        }

        Fill(target, path, FillRule.EvenOdd, new SolidPaint(color), blendMode);
        return this;
    }

    // ------------------------------------------------------------------ Lines

    /// <summary>Draws the segment from (<paramref name="x0"/>, <paramref name="y0"/>) to (<paramref name="x1"/>, <paramref name="y1"/>) with round caps (a dot when both ends are equal).</summary>
    /// <param name="x0">The start x.</param>
    /// <param name="y0">The start y.</param>
    /// <param name="x1">The end x.</param>
    /// <param name="y1">The end y.</param>
    /// <param name="color">The stroke color.</param>
    /// <param name="strokeWidth">The stroke width (greater than 0).</param>
    /// <param name="blendMode">How colors mix.</param>
    /// <returns>This canvas.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A value is not finite, the stroke width is not positive, or the blend mode is not defined.</exception>
    /// <exception cref="ObjectDisposedException">The canvas is used after its <see cref="RasterImage.Draw"/> call returned.</exception>
    /// <exception cref="InvalidOperationException">The canvas is used on another thread than the one that created it.</exception>
    public RasterCanvas DrawLine(
        double x0, double y0, double x1, double y1, RgbaColor color, double strokeWidth = 1.0, BlendMode blendMode = BlendMode.Normal)
    {
        RasterImage target = Target;
        ThrowIfNotFinite(x0);
        ThrowIfNotFinite(y0);
        ThrowIfNotFinite(x1);
        ThrowIfNotFinite(y1);
        ThrowIfNotPositive(strokeWidth);
        ThrowIfUndefined(blendMode, nameof(blendMode));

        var path = new RasterPath(target.Width, target.Height);
        path.AddCapsule(x0, y0, x1, y1, strokeWidth / 2);
        Fill(target, path, FillRule.NonZero, new SolidPaint(color), blendMode);
        return this;
    }

    /// <summary>
    /// Draws connected segments through <paramref name="points"/> with round caps and joins (a dot for a single point,
    /// nothing for none).
    /// </summary>
    /// <param name="points">The vertices.</param>
    /// <param name="color">The stroke color.</param>
    /// <param name="strokeWidth">The stroke width (greater than 0).</param>
    /// <param name="blendMode">How colors mix.</param>
    /// <returns>This canvas.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A coordinate is not finite, the stroke width is not positive, or the blend mode is not defined.</exception>
    /// <exception cref="ObjectDisposedException">The canvas is used after its <see cref="RasterImage.Draw"/> call returned.</exception>
    /// <exception cref="InvalidOperationException">The canvas is used on another thread than the one that created it.</exception>
    public RasterCanvas DrawPolyline(
        ReadOnlySpan<(double X, double Y)> points, RgbaColor color, double strokeWidth = 1.0, BlendMode blendMode = BlendMode.Normal)
    {
        RasterImage target = Target;
        ThrowIfNotFinite(points);
        ThrowIfNotPositive(strokeWidth);
        ThrowIfUndefined(blendMode, nameof(blendMode));

        var path = new RasterPath(target.Width, target.Height);
        path.AddStroke(points, strokeWidth / 2, closed: false);
        Fill(target, path, FillRule.NonZero, new SolidPaint(color), blendMode);
        return this;
    }

    // ------------------------------------------------------------------ Ellipses

    /// <summary>Fills the ellipse centered at (<paramref name="centerX"/>, <paramref name="centerY"/>).</summary>
    /// <param name="centerX">The center x.</param>
    /// <param name="centerY">The center y.</param>
    /// <param name="radiusX">The horizontal radius (0 or more; 0 draws nothing).</param>
    /// <param name="radiusY">The vertical radius (0 or more; 0 draws nothing).</param>
    /// <param name="color">The fill color.</param>
    /// <param name="blendMode">How colors mix.</param>
    /// <returns>This canvas.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A value is not finite, a radius is negative, or the blend mode is not defined.</exception>
    /// <exception cref="ObjectDisposedException">The canvas is used after its <see cref="RasterImage.Draw"/> call returned.</exception>
    /// <exception cref="InvalidOperationException">The canvas is used on another thread than the one that created it.</exception>
    public RasterCanvas FillEllipse(
        double centerX, double centerY, double radiusX, double radiusY, RgbaColor color, BlendMode blendMode = BlendMode.Normal)
    {
        RasterImage target = Target;
        ThrowIfNotFinite(centerX);
        ThrowIfNotFinite(centerY);
        ThrowIfNegativeOrNotFinite(radiusX);
        ThrowIfNegativeOrNotFinite(radiusY);
        ThrowIfUndefined(blendMode, nameof(blendMode));

        var path = new RasterPath(target.Width, target.Height);
        path.AddEllipse(centerX, centerY, radiusX, radiusY);
        Fill(target, path, FillRule.NonZero, new SolidPaint(color), blendMode);
        return this;
    }

    /// <summary>
    /// Strokes the outline of an ellipse: the region between the ellipses with radii grown and shrunk by half the stroke
    /// width (the inner one omitted when a shrunk radius is not positive).
    /// </summary>
    /// <param name="centerX">The center x.</param>
    /// <param name="centerY">The center y.</param>
    /// <param name="radiusX">The horizontal radius (0 or more).</param>
    /// <param name="radiusY">The vertical radius (0 or more).</param>
    /// <param name="color">The stroke color.</param>
    /// <param name="strokeWidth">The stroke width (greater than 0).</param>
    /// <param name="blendMode">How colors mix.</param>
    /// <returns>This canvas.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A value is not finite, a radius is negative, the stroke width is not positive, or the blend mode is not defined.</exception>
    /// <exception cref="ObjectDisposedException">The canvas is used after its <see cref="RasterImage.Draw"/> call returned.</exception>
    /// <exception cref="InvalidOperationException">The canvas is used on another thread than the one that created it.</exception>
    public RasterCanvas DrawEllipse(
        double centerX, double centerY, double radiusX, double radiusY, RgbaColor color, double strokeWidth = 1.0, BlendMode blendMode = BlendMode.Normal)
    {
        RasterImage target = Target;
        ThrowIfNotFinite(centerX);
        ThrowIfNotFinite(centerY);
        ThrowIfNegativeOrNotFinite(radiusX);
        ThrowIfNegativeOrNotFinite(radiusY);
        ThrowIfNotPositive(strokeWidth);
        ThrowIfUndefined(blendMode, nameof(blendMode));

        double half = strokeWidth / 2;
        var path = new RasterPath(target.Width, target.Height);
        path.AddEllipse(centerX, centerY, radiusX + half, radiusY + half);
        path.AddEllipse(centerX, centerY, radiusX - half, radiusY - half); // skipped when a radius is not positive
        Fill(target, path, FillRule.EvenOdd, new SolidPaint(color), blendMode);
        return this;
    }

    /// <summary>Fills the circle centered at (<paramref name="centerX"/>, <paramref name="centerY"/>); see <see cref="FillEllipse"/>.</summary>
    /// <param name="centerX">The center x.</param>
    /// <param name="centerY">The center y.</param>
    /// <param name="radius">The radius (0 or more).</param>
    /// <param name="color">The fill color.</param>
    /// <param name="blendMode">How colors mix.</param>
    /// <returns>This canvas.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A value is not finite, the radius is negative, or the blend mode is not defined.</exception>
    /// <exception cref="ObjectDisposedException">The canvas is used after its <see cref="RasterImage.Draw"/> call returned.</exception>
    /// <exception cref="InvalidOperationException">The canvas is used on another thread than the one that created it.</exception>
    public RasterCanvas FillCircle(double centerX, double centerY, double radius, RgbaColor color, BlendMode blendMode = BlendMode.Normal) =>
        FillEllipse(centerX, centerY, radius, radius, color, blendMode);

    /// <summary>Strokes the outline of a circle; see <see cref="DrawEllipse"/>.</summary>
    /// <param name="centerX">The center x.</param>
    /// <param name="centerY">The center y.</param>
    /// <param name="radius">The radius (0 or more).</param>
    /// <param name="color">The stroke color.</param>
    /// <param name="strokeWidth">The stroke width (greater than 0).</param>
    /// <param name="blendMode">How colors mix.</param>
    /// <returns>This canvas.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A value is not finite, the radius is negative, the stroke width is not positive, or the blend mode is not defined.</exception>
    /// <exception cref="ObjectDisposedException">The canvas is used after its <see cref="RasterImage.Draw"/> call returned.</exception>
    /// <exception cref="InvalidOperationException">The canvas is used on another thread than the one that created it.</exception>
    public RasterCanvas DrawCircle(
        double centerX, double centerY, double radius, RgbaColor color, double strokeWidth = 1.0, BlendMode blendMode = BlendMode.Normal) =>
        DrawEllipse(centerX, centerY, radius, radius, color, strokeWidth, blendMode);

    // ------------------------------------------------------------------ Polygons

    /// <summary>
    /// Fills the closed polygon through <paramref name="points"/> (the last vertex connects back to the first) with
    /// <paramref name="fillRule"/>; fewer than 3 points draw nothing.
    /// </summary>
    /// <param name="points">The vertices.</param>
    /// <param name="color">The fill color.</param>
    /// <param name="fillRule">Which parts of a self-intersecting polygon are inside.</param>
    /// <param name="blendMode">How colors mix.</param>
    /// <returns>This canvas.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A coordinate is not finite, or the fill rule or blend mode is not defined.</exception>
    /// <exception cref="ObjectDisposedException">The canvas is used after its <see cref="RasterImage.Draw"/> call returned.</exception>
    /// <exception cref="InvalidOperationException">The canvas is used on another thread than the one that created it.</exception>
    public RasterCanvas FillPolygon(
        ReadOnlySpan<(double X, double Y)> points, RgbaColor color, FillRule fillRule = FillRule.EvenOdd, BlendMode blendMode = BlendMode.Normal)
    {
        RasterImage target = Target;
        ThrowIfNotFinite(points);
        ThrowIfUndefined(fillRule, nameof(fillRule));
        ThrowIfUndefined(blendMode, nameof(blendMode));
        if (points.Length < 3)
        {
            return this;
        }

        var path = new RasterPath(target.Width, target.Height);
        path.AddPolygon(points);
        Fill(target, path, fillRule, new SolidPaint(color), blendMode);
        return this;
    }

    /// <summary>
    /// Strokes the closed outline through <paramref name="points"/> with round joins (two points draw a segment, one a
    /// dot, none nothing).
    /// </summary>
    /// <param name="points">The vertices.</param>
    /// <param name="color">The stroke color.</param>
    /// <param name="strokeWidth">The stroke width (greater than 0).</param>
    /// <param name="blendMode">How colors mix.</param>
    /// <returns>This canvas.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A coordinate is not finite, the stroke width is not positive, or the blend mode is not defined.</exception>
    /// <exception cref="ObjectDisposedException">The canvas is used after its <see cref="RasterImage.Draw"/> call returned.</exception>
    /// <exception cref="InvalidOperationException">The canvas is used on another thread than the one that created it.</exception>
    public RasterCanvas DrawPolygon(
        ReadOnlySpan<(double X, double Y)> points, RgbaColor color, double strokeWidth = 1.0, BlendMode blendMode = BlendMode.Normal)
    {
        RasterImage target = Target;
        ThrowIfNotFinite(points);
        ThrowIfNotPositive(strokeWidth);
        ThrowIfUndefined(blendMode, nameof(blendMode));

        var path = new RasterPath(target.Width, target.Height);
        path.AddStroke(points, strokeWidth / 2, closed: true);
        Fill(target, path, FillRule.NonZero, new SolidPaint(color), blendMode);
        return this;
    }

    // ------------------------------------------------------------------ Gradients

    /// <summary>
    /// Fills the whole canvas with a linear gradient from (<paramref name="x0"/>, <paramref name="y0"/>) (offset 0) to
    /// (<paramref name="x1"/>, <paramref name="y1"/>) (offset 1); see
    /// <see cref="FillLinearGradient(double, double, double, double, ReadOnlySpan{GradientStop}, double, double, double, double, BlendMode)"/>.
    /// </summary>
    /// <param name="x0">The start x (offset 0).</param>
    /// <param name="y0">The start y.</param>
    /// <param name="x1">The end x (offset 1).</param>
    /// <param name="y1">The end y.</param>
    /// <param name="stops">The colors (at least one, in any order).</param>
    /// <param name="blendMode">How colors mix.</param>
    /// <returns>This canvas.</returns>
    /// <exception cref="ArgumentException"><paramref name="stops"/> is empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A value is not finite, or the blend mode is not defined.</exception>
    /// <exception cref="ObjectDisposedException">The canvas is used after its <see cref="RasterImage.Draw"/> call returned.</exception>
    /// <exception cref="InvalidOperationException">The canvas is used on another thread than the one that created it.</exception>
    public RasterCanvas FillLinearGradient(
        double x0, double y0, double x1, double y1, ReadOnlySpan<GradientStop> stops, BlendMode blendMode = BlendMode.Normal)
    {
        RasterImage target = Target;
        return FillLinearGradient(x0, y0, x1, y1, stops, 0, 0, target.Width, target.Height, blendMode);
    }

    /// <summary>
    /// Fills the rectangle (<paramref name="rectX"/>, <paramref name="rectY"/>, <paramref name="rectWidth"/>,
    /// <paramref name="rectHeight"/>) with a linear gradient from (<paramref name="x0"/>, <paramref name="y0"/>) (offset 0)
    /// to (<paramref name="x1"/>, <paramref name="y1"/>) (offset 1).
    /// </summary>
    /// <remarks>
    /// Each pixel center is projected onto the gradient line; beyond either end the end color continues (pad). Stops may
    /// be given in any order: they are sorted by offset, stops with equal offsets keep their order and make a hard edge
    /// (exactly at that offset the later stop wins). Colors between stops are interpolated in premultiplied alpha. A
    /// single stop is a solid fill, and a gradient whose two points coincide paints its last stop. The projection is
    /// computed without overflow or underflow, so any finite points work, however close or far apart.
    /// </remarks>
    /// <param name="x0">The start x (offset 0).</param>
    /// <param name="y0">The start y.</param>
    /// <param name="x1">The end x (offset 1).</param>
    /// <param name="y1">The end y.</param>
    /// <param name="stops">The colors (at least one, in any order).</param>
    /// <param name="rectX">The left edge of the filled rectangle.</param>
    /// <param name="rectY">The top edge of the filled rectangle.</param>
    /// <param name="rectWidth">The width of the filled rectangle (0 or more).</param>
    /// <param name="rectHeight">The height of the filled rectangle (0 or more).</param>
    /// <param name="blendMode">How colors mix.</param>
    /// <returns>This canvas.</returns>
    /// <exception cref="ArgumentException"><paramref name="stops"/> is empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A value is not finite, a size is negative, or the blend mode is not defined.</exception>
    /// <exception cref="ObjectDisposedException">The canvas is used after its <see cref="RasterImage.Draw"/> call returned.</exception>
    /// <exception cref="InvalidOperationException">The canvas is used on another thread than the one that created it.</exception>
    public RasterCanvas FillLinearGradient(
        double x0, double y0, double x1, double y1, ReadOnlySpan<GradientStop> stops,
        double rectX, double rectY, double rectWidth, double rectHeight, BlendMode blendMode = BlendMode.Normal)
    {
        RasterImage target = Target;
        ThrowIfNotFinite(x0);
        ThrowIfNotFinite(y0);
        ThrowIfNotFinite(x1);
        ThrowIfNotFinite(y1);
        ThrowIfInvalidStops(stops);
        ValidateRect(rectX, rectY, rectWidth, rectHeight);
        ThrowIfUndefined(blendMode, nameof(blendMode));

        var path = new RasterPath(target.Width, target.Height);
        path.AddRectangle(rectX, rectY, rectWidth, rectHeight);
        Fill(target, path, FillRule.NonZero, new LinearGradientPaint(x0, y0, x1, y1, stops), blendMode);
        return this;
    }

    /// <summary>
    /// Fills the whole canvas with a radial gradient centered at (<paramref name="centerX"/>, <paramref name="centerY"/>);
    /// see <see cref="FillRadialGradient(double, double, double, ReadOnlySpan{GradientStop}, double, double, double, double, BlendMode)"/>.
    /// </summary>
    /// <param name="centerX">The center x (offset 0).</param>
    /// <param name="centerY">The center y.</param>
    /// <param name="radius">The distance at which offset 1 is reached (0 or more).</param>
    /// <param name="stops">The colors (at least one, in any order).</param>
    /// <param name="blendMode">How colors mix.</param>
    /// <returns>This canvas.</returns>
    /// <exception cref="ArgumentException"><paramref name="stops"/> is empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A value is not finite, the radius is negative, or the blend mode is not defined.</exception>
    /// <exception cref="ObjectDisposedException">The canvas is used after its <see cref="RasterImage.Draw"/> call returned.</exception>
    /// <exception cref="InvalidOperationException">The canvas is used on another thread than the one that created it.</exception>
    public RasterCanvas FillRadialGradient(
        double centerX, double centerY, double radius, ReadOnlySpan<GradientStop> stops, BlendMode blendMode = BlendMode.Normal)
    {
        RasterImage target = Target;
        return FillRadialGradient(centerX, centerY, radius, stops, 0, 0, target.Width, target.Height, blendMode);
    }

    /// <summary>
    /// Fills the rectangle (<paramref name="rectX"/>, <paramref name="rectY"/>, <paramref name="rectWidth"/>,
    /// <paramref name="rectHeight"/>) with a radial gradient: offset 0 at (<paramref name="centerX"/>,
    /// <paramref name="centerY"/>) and offset 1 at distance <paramref name="radius"/>, with the last color beyond (pad).
    /// </summary>
    /// <remarks>
    /// Stops are sorted and interpolated as in
    /// <see cref="FillLinearGradient(double, double, double, double, ReadOnlySpan{GradientStop}, double, double, double, double, BlendMode)"/>.
    /// A zero radius paints the last stop.
    /// </remarks>
    /// <param name="centerX">The center x (offset 0).</param>
    /// <param name="centerY">The center y.</param>
    /// <param name="radius">The distance at which offset 1 is reached (0 or more).</param>
    /// <param name="stops">The colors (at least one, in any order).</param>
    /// <param name="rectX">The left edge of the filled rectangle.</param>
    /// <param name="rectY">The top edge of the filled rectangle.</param>
    /// <param name="rectWidth">The width of the filled rectangle (0 or more).</param>
    /// <param name="rectHeight">The height of the filled rectangle (0 or more).</param>
    /// <param name="blendMode">How colors mix.</param>
    /// <returns>This canvas.</returns>
    /// <exception cref="ArgumentException"><paramref name="stops"/> is empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A value is not finite, a size or the radius is negative, or the blend mode is not defined.</exception>
    /// <exception cref="ObjectDisposedException">The canvas is used after its <see cref="RasterImage.Draw"/> call returned.</exception>
    /// <exception cref="InvalidOperationException">The canvas is used on another thread than the one that created it.</exception>
    public RasterCanvas FillRadialGradient(
        double centerX, double centerY, double radius, ReadOnlySpan<GradientStop> stops,
        double rectX, double rectY, double rectWidth, double rectHeight, BlendMode blendMode = BlendMode.Normal)
    {
        RasterImage target = Target;
        ThrowIfNotFinite(centerX);
        ThrowIfNotFinite(centerY);
        ThrowIfNegativeOrNotFinite(radius);
        ThrowIfInvalidStops(stops);
        ValidateRect(rectX, rectY, rectWidth, rectHeight);
        ThrowIfUndefined(blendMode, nameof(blendMode));

        var path = new RasterPath(target.Width, target.Height);
        path.AddRectangle(rectX, rectY, rectWidth, rectHeight);
        Fill(target, path, FillRule.NonZero, new RadialGradientPaint(centerX, centerY, radius, stops), blendMode);
        return this;
    }

    // ------------------------------------------------------------------ Text

    /// <summary>
    /// Draws <paramref name="text"/> in the built-in vector stroke font, the top-left corner of its first line at
    /// (<paramref name="x"/>, <paramref name="y"/>).
    /// </summary>
    /// <remarks>
    /// The font is a monoline sans-serif with Helvetica advance widths that covers printable ASCII
    /// (<c>' '</c> to <c>'~'</c>); any other character is drawn as a hollow box. It is built into the library, so the
    /// output is identical on every platform with no OS fonts. <c>'\n'</c> starts a new line 1.2 × <paramref name="fontSize"/>
    /// lower and <c>'\r'</c> is ignored. The baseline of each line sits 0.93 × <paramref name="fontSize"/> below its top;
    /// capitals are 0.7 × <paramref name="fontSize"/> tall. See <see cref="MeasureText"/> for the size of the text box.
    /// Custom TrueType or OpenType fonts are not supported.
    /// </remarks>
    /// <param name="text">The text (empty draws nothing).</param>
    /// <param name="x">The left edge of the text.</param>
    /// <param name="y">The top of the first line.</param>
    /// <param name="fontSize">The font size (em) in pixels, greater than 0.</param>
    /// <param name="color">The text color.</param>
    /// <param name="strokeWidth">The pen width in pixels (greater than 0), or null for the regular weight (0.084 × <paramref name="fontSize"/>).</param>
    /// <param name="blendMode">How colors mix.</param>
    /// <returns>This canvas.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="text"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A value is not finite, the font size or stroke width is not positive, or the blend mode is not defined.</exception>
    /// <exception cref="ObjectDisposedException">The canvas is used after its <see cref="RasterImage.Draw"/> call returned.</exception>
    /// <exception cref="InvalidOperationException">The canvas is used on another thread than the one that created it.</exception>
    public RasterCanvas DrawText(
        string text, double x, double y, double fontSize, RgbaColor color, double? strokeWidth = null, BlendMode blendMode = BlendMode.Normal)
    {
        RasterImage target = Target;
        ArgumentNullException.ThrowIfNull(text);
        ThrowIfNotFinite(x);
        ThrowIfNotFinite(y);
        ThrowIfNotPositive(fontSize);
        if (strokeWidth is { } width && (!double.IsFinite(width) || width <= 0))
        {
            throw new ArgumentOutOfRangeException(nameof(strokeWidth), width, "The value must be a finite number greater than 0.");
        }

        ThrowIfUndefined(blendMode, nameof(blendMode));

        double pen = strokeWidth ?? (RasterVectorFont.DefaultStrokeWidth * fontSize);
        var path = new RasterPath(target.Width, target.Height);
        RasterVectorFont.AddText(path, text, x, y, fontSize, pen / 2);
        Fill(target, path, FillRule.NonZero, new SolidPaint(color), blendMode);
        return this;
    }

    /// <summary>
    /// The size of the box <see cref="DrawText"/> lays <paramref name="text"/> out in: the advance width of the widest
    /// line, and 1.2 × <paramref name="fontSize"/> per line (lines split at <c>'\n'</c>). Empty text measures (0, 0).
    /// </summary>
    /// <param name="text">The text.</param>
    /// <param name="fontSize">The font size (em) in pixels, greater than 0.</param>
    /// <returns>The width and height in pixels.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="text"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="fontSize"/> is not a finite number greater than 0, or the measured width or height overflows.
    /// </exception>
    public static (double Width, double Height) MeasureText(string text, double fontSize)
    {
        ArgumentNullException.ThrowIfNull(text);
        ThrowIfNotPositive(fontSize);
        return RasterVectorFont.Measure(text, fontSize);
    }

    // ------------------------------------------------------------------ Helpers

    /// <summary>Rasterizes <paramref name="path"/> and composites <paramref name="paint"/> through its coverage.</summary>
    private static void Fill(RasterImage target, RasterPath path, FillRule rule, IRasterPaint paint, BlendMode blendMode)
    {
        PixelFormat format = target.Format;
        path.Fill(rule, (y, x0, coverage) =>
        {
            Span<byte> row = target.GetRowSpan(y);
            double centerY = y + 0.5;
            for (int i = 0; i < coverage.Length; i++)
            {
                double c = coverage[i];
                if (c < 1e-6)
                {
                    continue;
                }

                int x = x0 + i;
                paint.Sample(x + 0.5, centerY, out double r, out double g, out double b, out double a);
                RasterCompositor.CompositePixel(row, format, x, r, g, b, a * Math.Min(c, 1), blendMode, AlphaCompositionMode.SrcOver);
            }
        });
    }

    private static void ThrowIfNotFinite(double value, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(value))] string? paramName = null)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(paramName, value, "The value must be a finite number.");
        }
    }

    private static void ThrowIfNotFinite(ReadOnlySpan<(double X, double Y)> points, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(points))] string? paramName = null)
    {
        foreach ((double x, double y) in points)
        {
            if (!double.IsFinite(x) || !double.IsFinite(y))
            {
                throw new ArgumentOutOfRangeException(paramName, "Every point coordinate must be a finite number.");
            }
        }
    }

    private static void ThrowIfNegativeOrNotFinite(double value, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(value))] string? paramName = null)
    {
        if (!double.IsFinite(value) || value < 0)
        {
            throw new ArgumentOutOfRangeException(paramName, value, "The value must be a finite number, 0 or more.");
        }
    }

    private static void ThrowIfNotPositive(double value, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(value))] string? paramName = null)
    {
        if (!double.IsFinite(value) || value <= 0)
        {
            throw new ArgumentOutOfRangeException(paramName, value, "The value must be a finite number greater than 0.");
        }
    }

    private static void ValidateRect(double rectX, double rectY, double rectWidth, double rectHeight)
    {
        ThrowIfNotFinite(rectX);
        ThrowIfNotFinite(rectY);
        ThrowIfNegativeOrNotFinite(rectWidth);
        ThrowIfNegativeOrNotFinite(rectHeight);
    }

    private static void ThrowIfInvalidStops(ReadOnlySpan<GradientStop> stops)
    {
        if (stops.IsEmpty)
        {
            throw new ArgumentException("A gradient needs at least one stop.", nameof(stops));
        }
    }

    private static void ThrowIfUndefined<TEnum>(TEnum value, string paramName)
        where TEnum : struct, Enum
    {
        if (!Enum.IsDefined(value))
        {
            throw new ArgumentOutOfRangeException(paramName, value, $"The value is not a defined {typeof(TEnum).Name}.");
        }
    }
}
