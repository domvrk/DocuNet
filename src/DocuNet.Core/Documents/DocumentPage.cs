using DocuNet.Core.Imaging;
using DocuNet.Core.Internal;

namespace DocuNet.Core.Documents;

/// <summary>
/// Represents a single page or image frame within a <see cref="Document"/>.
/// Supports both raster-backed pages (PNG, JPEG, TIFF) and lazy/vector-backed pages (PDF)
/// that rasterize on demand at a requested DPI.
/// </summary>
public sealed class DocumentPage
{
    private readonly RasterImage? _rasterImage;
    private readonly Func<double, CancellationToken, RasterImage>? _rasterizer;

    /// <summary>The clockwise rotation applied to <see cref="_rasterizer"/>'s output (vector pages only).</summary>
    private readonly RotationAngle _pendingRotation;

    /// <summary>
    /// For a lazy page, the EXIF orientation its rendered image will carry when the decoder knows it up front (a TIFF
    /// page's <c>Orientation</c> tag), or null when unknown.
    /// </summary>
    private readonly ExifOrientation? _lazyOrientation;

    /// <summary>
    /// For a lazy page, true when <see cref="_lazyOrientation"/> is known from the file's headers, null included (a TIFF
    /// page without an <c>Orientation</c> tag); false when it is only known once rendered (PDF pages, transformed pages).
    /// </summary>
    private readonly bool _orientationKnown;

    /// <summary>
    /// For a lazy page, true when a <see cref="Rotate(RotationAngle)"/> other than <see cref="RotationAngle.None"/> was
    /// applied: the rendered image's EXIF orientation is then reset to 1 even when the rotations cancel out (as
    /// <c>Rotate(90).Rotate(270)</c> does on a raster image), so it matches <see cref="_lazyOrientation"/>.
    /// </summary>
    private readonly bool _orientationReset;

    /// <summary>Page width in PDF points (1 point = 1/72 inch).</summary>
    public double WidthPoints { get; }

    /// <summary>Page height in PDF points (1 point = 1/72 inch).</summary>
    public double HeightPoints { get; }

    /// <summary>True when the page already holds an in-memory raster image.</summary>
    public bool IsRaster => _rasterImage is not null;

    /// <summary>
    /// Timing and disposal of this page as an animation frame, or null for a page that is not one. Pages derived from
    /// this one (<see cref="Rotate(RotationAngle)"/>, <see cref="Transform"/>) keep it.
    /// </summary>
    public AnimationFrameMetadata? FrameMetadata { get; }

    private DocumentPage(
        double widthPoints,
        double heightPoints,
        RasterImage? rasterImage,
        Func<double, CancellationToken, RasterImage>? rasterizer,
        RotationAngle pendingRotation = RotationAngle.None,
        AnimationFrameMetadata? frameMetadata = null,
        ExifOrientation? lazyOrientation = null,
        bool orientationReset = false,
        bool orientationKnown = false,
        PageConcurrency? concurrency = null)
    {
        Guard.ThrowIfNotFinitePositive(widthPoints);
        Guard.ThrowIfNotFinitePositive(heightPoints);

        WidthPoints = widthPoints;
        HeightPoints = heightPoints;
        _rasterImage = rasterImage;
        _rasterizer = rasterizer;
        _pendingRotation = pendingRotation;
        FrameMetadata = frameMetadata;
        _lazyOrientation = lazyOrientation;
        _orientationReset = orientationReset;
        _orientationKnown = orientationKnown;
        Concurrency = concurrency;
    }

    /// <summary>
    /// For a lazy page that may be rendered at the same time as others, how; null for a raster page and for one that calls
    /// code of the application, which is only ever called for one page at a time, in order.
    /// </summary>
    internal PageConcurrency? Concurrency { get; }

    /// <summary>
    /// The EXIF orientation of the page's image when it is known without rendering: a raster page's
    /// <see cref="RasterImage.Orientation"/>, or the orientation a lazily decoded page (such as a TIFF page with an
    /// <c>Orientation</c> tag) states; null when there is none or it is unknown (vector pages).
    /// </summary>
    internal ExifOrientation? Orientation => _rasterImage is not null ? _rasterImage.Orientation : _lazyOrientation;

    /// <summary>Creates a page backed directly by an existing <see cref="RasterImage"/>.</summary>
    public static DocumentPage FromRaster(RasterImage image) => FromRaster(image, frameMetadata: null);

    /// <summary>Creates a page backed directly by an existing <see cref="RasterImage"/>, as a frame of an animation.</summary>
    /// <param name="image">The complete image to show for this frame.</param>
    /// <param name="frameMetadata">The timing and disposal of the frame, or null for a page that is not an animation frame.</param>
    /// <returns>The page.</returns>
    public static DocumentPage FromRaster(RasterImage image, AnimationFrameMetadata? frameMetadata)
    {
        ArgumentNullException.ThrowIfNull(image);
        return new DocumentPage(image.WidthPoints, image.HeightPoints, image, rasterizer: null, frameMetadata: frameMetadata);
    }

    /// <summary>Creates a vector/lazy page (such as a PDF page) that renders to a raster at a caller-chosen DPI.</summary>
    public static DocumentPage FromVector(double widthPoints, double heightPoints, Func<double, RasterImage> rasterizer)
    {
        ArgumentNullException.ThrowIfNull(rasterizer);
        return new DocumentPage(widthPoints, heightPoints, rasterImage: null, (dpi, _) => rasterizer(dpi));
    }

    /// <summary>
    /// Like <see cref="FromVector"/>, for a rasterizer that can stop early: it receives the token given to
    /// <see cref="RenderToRaster(double, CancellationToken)"/>. With <paramref name="concurrency"/> it may be called for
    /// several pages at once.
    /// </summary>
    internal static DocumentPage FromCancellableVector(
        double widthPoints, double heightPoints, Func<double, CancellationToken, RasterImage> rasterizer, PageConcurrency? concurrency = null)
    {
        ArgumentNullException.ThrowIfNull(rasterizer);
        return new DocumentPage(widthPoints, heightPoints, rasterImage: null, rasterizer, concurrency: concurrency);
    }

    /// <summary>
    /// Creates a lazy page whose rendered image carries the EXIF <paramref name="orientation"/> (known from the file's
    /// headers; null when the image has none), so that <see cref="AutoOrient"/> can give the upright page size without
    /// rendering, and adds no work at all for a page that is already upright. The rasterizer receives the token given
    /// to <see cref="RenderToRaster(double, CancellationToken)"/> so it can stop early.
    /// </summary>
    internal static DocumentPage FromOrientedVector(
        double widthPoints, double heightPoints, Func<double, CancellationToken, RasterImage> rasterizer, ExifOrientation? orientation)
    {
        ArgumentNullException.ThrowIfNull(rasterizer);
        return new DocumentPage(widthPoints, heightPoints, rasterImage: null, rasterizer, lazyOrientation: orientation, orientationKnown: true);
    }

    /// <summary>
    /// Returns this page with <paramref name="frameMetadata"/> as its <see cref="FrameMetadata"/>. The image (or, for a
    /// vector page, the rasterizer) is shared, not copied, and nothing is rendered.
    /// </summary>
    /// <param name="frameMetadata">The timing and disposal of the frame, or null to remove them.</param>
    /// <returns>The new page.</returns>
    public DocumentPage WithFrameMetadata(AnimationFrameMetadata? frameMetadata) =>
        new(WidthPoints, HeightPoints, _rasterImage, _rasterizer, _pendingRotation, frameMetadata, _lazyOrientation, _orientationReset, _orientationKnown, Concurrency);

    /// <summary>
    /// Returns the page as a <see cref="RasterImage"/>.
    /// For raster-backed pages, returns the underlying image directly;
    /// for vector pages, invokes the page rasterizer at <paramref name="dpi"/>.
    /// </summary>
    /// <param name="dpi">The resolution for vector pages (finite, greater than zero); ignored by raster pages.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="dpi"/> is not a finite number greater than zero.</exception>
    public RasterImage RenderToRaster(double dpi = 150.0) => RenderToRaster(dpi, CancellationToken.None);

    /// <summary>
    /// Returns the page as a <see cref="RasterImage"/>, as <see cref="RenderToRaster(double)"/> does, observing
    /// <paramref name="cancellationToken"/>: PDF and TIFF pages stop rendering soon after it is cancelled, other
    /// pages check it before they start.
    /// </summary>
    /// <param name="dpi">The resolution for vector pages (finite, greater than zero); ignored by raster pages.</param>
    /// <param name="cancellationToken">Cancels rendering a vector page.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="dpi"/> is not a finite number greater than zero.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public RasterImage RenderToRaster(double dpi, CancellationToken cancellationToken)
    {
        Guard.ThrowIfNotFinitePositive(dpi);
        if (_rasterImage is not null)
        {
            return _rasterImage;
        }

        cancellationToken.ThrowIfCancellationRequested();
        RasterImage rendered = _rasterizer!(dpi, cancellationToken);
        if (_pendingRotation != RotationAngle.None)
        {
            RasterImage rotated = rendered.Rotate(_pendingRotation);
            rendered.ReleaseBuffer();
            return rotated;
        }

        return _orientationReset ? rendered.WithReorientedMetadataSharingBuffer() : rendered;
    }

    /// <summary>Returns a copy of this page rotated clockwise by <paramref name="angle"/>.</summary>
    /// <remarks>
    /// <para>
    /// A raster-backed page returns a new raster-backed page over <see cref="RasterImage.Rotate(RotationAngle)"/>
    /// (a newly allocated image, also for <see cref="RotationAngle.None"/>).
    /// </para>
    /// <para>
    /// A vector page stays lazy: the result renders through the same rasterizer and rotates the rendered image.
    /// Rotations of a vector page compose, so rotating twice by 90° renders with a single 180° rotation, and rotations
    /// that add up to a multiple of 360° add no rotation at all. The rasterizer is shared, so whatever it depends on
    /// (such as the decoded document's backing resource) must stay alive while the rotated page is rendered.
    /// </para>
    /// <para>
    /// For <see cref="RotationAngle.Clockwise90"/> and <see cref="RotationAngle.Clockwise270"/>,
    /// <see cref="WidthPoints"/> and <see cref="HeightPoints"/> swap. As in <see cref="RasterImage.Rotate(RotationAngle)"/>,
    /// the stored pixels are rotated (an EXIF orientation is reset to 1, not taken into account): call
    /// <see cref="AutoOrient"/> first to rotate the page as it is displayed.
    /// </para>
    /// </remarks>
    /// <param name="angle">The clockwise rotation.</param>
    /// <returns>The rotated page.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="angle"/> is not a defined <see cref="RotationAngle"/>.</exception>
    public DocumentPage Rotate(RotationAngle angle)
    {
        RotationAngleHelpers.ThrowIfUndefined(angle);

        if (_rasterImage is not null)
        {
            return FromRaster(_rasterImage.Rotate(angle), FrameMetadata);
        }

        bool swap = angle.SwapsAxes();
        return new DocumentPage(
            swap ? HeightPoints : WidthPoints,
            swap ? WidthPoints : HeightPoints,
            rasterImage: null,
            _rasterizer,
            _pendingRotation.Then(angle),
            FrameMetadata,
            angle == RotationAngle.None ? _lazyOrientation : Reoriented(_lazyOrientation),
            _orientationReset || angle != RotationAngle.None,
            _orientationKnown,
            Concurrency);
    }

    /// <summary>Returns a copy of this page mirrored along <paramref name="mode"/>.</summary>
    /// <remarks>
    /// <para>
    /// A raster-backed page returns a new raster-backed page over <see cref="RasterImage.Flip(FlipMode)"/> (a newly
    /// allocated image).
    /// </para>
    /// <para>
    /// A vector (lazily decoded) page stays lazy: nothing is rendered now, and every <see cref="RenderToRaster(double)"/> call
    /// renders this page (including any pending rotation) and flips the result. <see cref="WidthPoints"/> and
    /// <see cref="HeightPoints"/> are unchanged. The rasterizer is shared, so whatever it depends on (such as the
    /// decoded document's backing resource) must stay alive while the flipped page is rendered.
    /// </para>
    /// </remarks>
    /// <param name="mode">The mirror axis.</param>
    /// <returns>The flipped page.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode"/> is not a defined <see cref="FlipMode"/>.</exception>
    public DocumentPage Flip(FlipMode mode)
    {
        FlipModeHelpers.ThrowIfUndefined(mode);

        if (_rasterImage is not null)
        {
            return FromRaster(_rasterImage.Flip(mode), FrameMetadata);
        }

        return new DocumentPage(
            WidthPoints,
            HeightPoints,
            rasterImage: null,
            (dpi, token) => RenderToRaster(dpi, token).Flip(mode),
            frameMetadata: FrameMetadata,
            lazyOrientation: Reoriented(_lazyOrientation),
            orientationKnown: _orientationKnown,
            concurrency: Concurrency);
    }

    /// <summary>
    /// Returns a copy of this page with its image stored upright according to its EXIF orientation, as
    /// <see cref="RasterImage.AutoOrient"/> does.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A raster-backed page returns a new raster-backed page over <see cref="RasterImage.AutoOrient"/> (a newly allocated
    /// image, also when there is nothing to do), whose size in points comes from that image.
    /// </para>
    /// <para>
    /// A vector (lazily decoded) page stays lazy: every <see cref="RenderToRaster(double)"/> call renders this page (including any
    /// pending rotation) and auto-orients the result. When the decoder knows the orientation up front (TIFF pages read
    /// it from their <c>Orientation</c> tag), <see cref="WidthPoints"/> and <see cref="HeightPoints"/> swap for
    /// orientations 5 to 8, and a page that is already upright (orientation 1, or no <c>Orientation</c> tag at all) is
    /// returned without any extra work: rendering it does not copy the pixels. Otherwise (PDF pages, which carry no
    /// orientation, and pages whose orientation is only known once rendered) the size is kept. The rasterizer is shared, so whatever it depends on must stay alive
    /// while the new page is rendered.
    /// </para>
    /// </remarks>
    /// <returns>The upright page.</returns>
    public DocumentPage AutoOrient()
    {
        if (_rasterImage is not null)
        {
            return FromRaster(_rasterImage.AutoOrient(), FrameMetadata);
        }

        if (_lazyOrientation == ExifOrientation.TopLeft || (_orientationKnown && _lazyOrientation is null))
        {
            // Already upright: RasterImage.AutoOrient would only copy the pixels.
            return new DocumentPage(
                WidthPoints, HeightPoints, rasterImage: null, _rasterizer, _pendingRotation, FrameMetadata, _lazyOrientation, _orientationReset, _orientationKnown, Concurrency);
        }

        bool swap = _lazyOrientation is { } orientation && orientation.SwapsAxes();
        return new DocumentPage(
            swap ? HeightPoints : WidthPoints,
            swap ? WidthPoints : HeightPoints,
            rasterImage: null,
            (dpi, token) => RenderToRaster(dpi, token).AutoOrient(),
            frameMetadata: FrameMetadata,
            lazyOrientation: Reoriented(_lazyOrientation),
            orientationKnown: _orientationKnown,
            concurrency: Concurrency);
    }

    /// <summary>The orientation a lazy page's image carries once its pixels were reoriented: reset to 1, or still unknown.</summary>
    private static ExifOrientation? Reoriented(ExifOrientation? orientation) => orientation is null ? null : ExifOrientation.TopLeft;

    /// <summary>
    /// Returns a page whose image is this page's image passed through <paramref name="transform"/> (for example
    /// <c>page.Transform(image =&gt; image.Trim().ResizeToFit(1024, 1024))</c>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// A raster-backed page invokes <paramref name="transform"/> now and returns a raster-backed page over its result,
    /// whose <see cref="WidthPoints"/> and <see cref="HeightPoints"/> come from that result.
    /// </para>
    /// <para>
    /// A vector page stays lazy: nothing is rendered now, and every <see cref="RenderToRaster(double)"/> call renders this page
    /// (including any pending <see cref="Rotate(RotationAngle)"/>, which is applied first) and then invokes
    /// <paramref name="transform"/> on the result, so a multi-page document is still processed one page at a time.
    /// Rotations and transforms applied afterwards run after this one, in call order. Because the transformed size is
    /// only known once rendered, the lazy page keeps this page's <see cref="WidthPoints"/> and
    /// <see cref="HeightPoints"/>. The rasterizer is shared, so whatever it depends on (such as the decoded document's
    /// backing resource) must stay alive while the transformed page is rendered.
    /// </para>
    /// <para>
    /// <paramref name="transform"/> should return a new image rather than modify its argument, which may be shared
    /// (a raster page's own image, or an image cached by the rasterizer).
    /// </para>
    /// </remarks>
    /// <param name="transform">The image transform; must not return null.</param>
    /// <returns>The transformed page.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="transform"/> is null.</exception>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="transform"/> returned null (thrown now for a raster page, and on rendering for a vector page).
    /// </exception>
    public DocumentPage Transform(Func<RasterImage, RasterImage> transform)
    {
        ArgumentNullException.ThrowIfNull(transform);

        if (_rasterImage is not null)
        {
            return FromRaster(ApplyTransform(transform, _rasterImage), FrameMetadata);
        }

        // RenderToRaster applies the pending rotation before the transform; the new page then starts unrotated.
        return new DocumentPage(
            WidthPoints,
            HeightPoints,
            rasterImage: null,
            (dpi, token) => ApplyTransform(transform, RenderToRaster(dpi, token)),
            frameMetadata: FrameMetadata);
    }

    private static RasterImage ApplyTransform(Func<RasterImage, RasterImage> transform, RasterImage image) =>
        transform(image) ?? throw new InvalidOperationException("The page transform returned null.");
}
