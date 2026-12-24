using System.Buffers;

namespace DocuNet.Core.Imaging;

/// <content>
/// Geometric transforms resampled through an inverse mapping: arbitrary-angle <see cref="Rotate(double, ResizeFilter, RgbaColor?, bool)"/>,
/// <see cref="Skew"/>, affine and projective <c>Transform</c>, plus automatic <see cref="Deskew"/> and <see cref="EntropyCrop"/>.
/// </content>
public sealed partial class RasterImage
{
    /// <summary>The longest side of the reduced working image <see cref="DetectSkewAngle"/> analyzes.</summary>
    private const int SkewWorkingSize = 1024;

    /// <summary>The most ink pixels <see cref="DetectSkewAngle"/> projects (more are subsampled evenly).</summary>
    private const int SkewMaxPoints = 400_000;

    /// <summary>The smallest luminance range (max − min) <see cref="DetectSkewAngle"/> treats as content rather than a blank page.</summary>
    private const int SkewMinContrast = 24;

    /// <summary>The most pixels of a row <see cref="DetectSkewAngle"/> converts to luminance at a time.</summary>
    private const int LuminanceChunk = 4096;

    /// <summary>
    /// Returns this image rotated clockwise by <paramref name="degrees"/> (any angle), resampled with
    /// <paramref name="filter"/>; uncovered areas are filled with <paramref name="backgroundColor"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// When <paramref name="degrees"/> is an exact multiple of 90 (after reduction modulo 360, so −90 is 270) and the
    /// canvas can hold the turned image (always with <paramref name="expandCanvas"/>; otherwise only for 0°, 180° or a
    /// square image), this is exactly the lossless <see cref="Rotate(RotationAngle)"/>, including its swap of
    /// <see cref="DpiX"/> and <see cref="DpiY"/>.
    /// </para>
    /// <para>
    /// Otherwise the image is rotated about its center and resampled by inverse mapping (each output pixel center is
    /// mapped back into the source and filtered there; see <see cref="Transform(AffineTransform, int, int, ResizeFilter, RgbaColor?)"/>).
    /// With <paramref name="expandCanvas"/> the output is the tight bounding box of the rotated image,
    /// <c>ceil(W·|cos θ| + H·|sin θ|)</c> x <c>ceil(W·|sin θ| + H·|cos θ|)</c>, with the image centered; without it the
    /// output keeps <see cref="Width"/> x <see cref="Height"/> and the corners that rotate out are cut off. The image
    /// edges are anti-aliased into the background. The rotation is in pixel space and the resolution is kept.
    /// </para>
    /// <para>
    /// The background is converted to this image's format as <see cref="SetPixel"/> would; null means
    /// <see cref="RgbaColor.Transparent"/> for the formats with alpha (<see cref="PixelFormatExtensions.HasAlpha"/>) and
    /// <see cref="RgbaColor.White"/> otherwise. <see cref="PixelFormat.Rgba32"/> is filtered in premultiplied alpha; <see cref="PixelFormat.Mono1"/>
    /// is filtered as gray and thresholded at 128, with zero row padding bits. The ICC, EXIF and XMP profiles are kept,
    /// except that, for any rotation other than 0°, the EXIF <c>Orientation</c> is reset to
    /// <see cref="ExifOrientation.TopLeft"/> and any XMP <c>tiff:Orientation</c> is removed, as for
    /// <see cref="Rotate(RotationAngle)"/>.
    /// </para>
    /// </remarks>
    /// <param name="degrees">The clockwise angle in degrees (finite; negative turns counter-clockwise).</param>
    /// <param name="filter">
    /// The interpolation: <see cref="ResizeFilter.NearestNeighbor"/>, <see cref="ResizeFilter.Bilinear"/>,
    /// <see cref="ResizeFilter.Bicubic"/> (Catmull-Rom) or <see cref="ResizeFilter.Lanczos3"/>.
    /// </param>
    /// <param name="backgroundColor">The fill color for uncovered areas, or null for the format's default.</param>
    /// <param name="expandCanvas">True to enlarge the canvas to hold the whole rotated image; false to keep the size.</param>
    /// <returns>The rotated image.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="degrees"/> is not finite, <paramref name="filter"/> is undefined or <see cref="ResizeFilter.Box"/>,
    /// or the result would not fit in a single buffer.
    /// </exception>
    public RasterImage Rotate(double degrees, ResizeFilter filter = ResizeFilter.Bicubic, RgbaColor? backgroundColor = null, bool expandCanvas = true)
    {
        if (!double.IsFinite(degrees))
        {
            throw new ArgumentOutOfRangeException(nameof(degrees), degrees, "The angle must be a finite number of degrees.");
        }

        ThrowIfNotWarpFilter(filter);

        double normalized = degrees % 360.0;
        if (normalized < 0)
        {
            normalized += 360.0;
        }

        if (normalized is 0.0 or 90.0 or 180.0 or 270.0 && (expandCanvas || normalized is 0.0 or 180.0 || Width == Height))
        {
            if (normalized is 90.0 or 270.0)
            {
                // The turned image swaps its sides, which for Mono1 can need a larger buffer than this one.
                ThrowIfBufferTooLarge(Height, Width, Format, nameof(degrees));
            }

            return Rotate((RotationAngle)(int)normalized);
        }

        int outWidth = Width;
        int outHeight = Height;
        if (expandCanvas)
        {
            (double sin, double cos) = AffineTransform.SinCosDegrees(normalized);
            outWidth = SizeFromExtent((Width * Math.Abs(cos)) + (Height * Math.Abs(sin)), nameof(degrees));
            outHeight = SizeFromExtent((Width * Math.Abs(sin)) + (Height * Math.Abs(cos)), nameof(degrees));
        }

        ThrowIfBufferTooLarge(outWidth, outHeight, Format, nameof(degrees));
        AffineTransform forward = AffineTransform.CreateTranslation(-Width / 2.0, -Height / 2.0)
            .Then(AffineTransform.CreateRotation(normalized))
            .Then(AffineTransform.CreateTranslation(outWidth / 2.0, outHeight / 2.0));

        byte[] pixels = WarpAffine(forward, outWidth, outHeight, filter, backgroundColor);
        return new RasterImage(outWidth, outHeight, Format, pixels, DpiX, DpiY)
        {
            IccProfileData = IccProfileData,
            ExifProfileData = ReorientedExifProfile(),
            XmpProfileData = ReorientedXmpProfile(),
        };
    }

    /// <summary>
    /// Returns this image sheared by <paramref name="degreesX"/> horizontally and <paramref name="degreesY"/> vertically
    /// (see <see cref="AffineTransform.CreateSkew"/>), on a canvas expanded to the tight bounding box of the sheared
    /// image (centered), with uncovered areas filled with <paramref name="backgroundColor"/>.
    /// </summary>
    /// <remarks>
    /// A positive <paramref name="degreesX"/> leans vertical lines so their bottom moves right; a positive
    /// <paramref name="degreesY"/> leans horizontal lines so their right end moves down. Resampling, background
    /// defaults and format handling are as in <see cref="Rotate(double, ResizeFilter, RgbaColor?, bool)"/>. The
    /// resolution and the ICC, EXIF and XMP profiles are kept unchanged.
    /// </remarks>
    /// <param name="degreesX">The horizontal shear angle, strictly between −90 and 90.</param>
    /// <param name="degreesY">The vertical shear angle, strictly between −90 and 90.</param>
    /// <param name="filter">The interpolation (any <see cref="ResizeFilter"/> but <see cref="ResizeFilter.Box"/>).</param>
    /// <param name="backgroundColor">The fill color, or null for the format's default.</param>
    /// <returns>The sheared image.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// An angle is not strictly between −90 and 90, <paramref name="filter"/> is undefined or
    /// <see cref="ResizeFilter.Box"/>, or the result would not fit in a single buffer.
    /// </exception>
    /// <exception cref="ArgumentException">The two angles together collapse the image onto a line (not invertible).</exception>
    public RasterImage Skew(double degreesX, double degreesY, ResizeFilter filter = ResizeFilter.Bicubic, RgbaColor? backgroundColor = null)
    {
        ThrowIfNotSkewAngle(degreesX, nameof(degreesX));
        ThrowIfNotSkewAngle(degreesY, nameof(degreesY));
        ThrowIfNotWarpFilter(filter);

        AffineTransform skew = AffineTransform.CreateSkew(degreesX, degreesY);
        if (!skew.TryInvert(out _))
        {
            throw new ArgumentException("The skew angles collapse the image onto a line (tan(x) · tan(y) = 1).", nameof(degreesY));
        }

        // Bounding box of the four sheared corners.
        double minX = double.MaxValue;
        double minY = double.MaxValue;
        double maxX = double.MinValue;
        double maxY = double.MinValue;
        for (int corner = 0; corner < 4; corner++)
        {
            (double x, double y) = skew.TransformPoint((corner & 1) != 0 ? Width : 0.0, (corner & 2) != 0 ? Height : 0.0);
            minX = Math.Min(minX, x);
            minY = Math.Min(minY, y);
            maxX = Math.Max(maxX, x);
            maxY = Math.Max(maxY, y);
        }

        int outWidth = SizeFromExtent(maxX - minX, nameof(degreesX));
        int outHeight = SizeFromExtent(maxY - minY, nameof(degreesY));
        ThrowIfBufferTooLarge(outWidth, outHeight, Format, nameof(degreesX));

        AffineTransform forward = skew.Then(AffineTransform.CreateTranslation(
            -minX + ((outWidth - (maxX - minX)) / 2.0),
            -minY + ((outHeight - (maxY - minY)) / 2.0)));
        if (IsIdentityOnSameCanvas(ProjectiveTransform.FromAffine(forward), outWidth, outHeight))
        {
            return CopyImageWithZeroPadding();
        }

        byte[] pixels = WarpAffine(forward, outWidth, outHeight, filter, backgroundColor);
        return new RasterImage(outWidth, outHeight, Format, pixels, DpiX, DpiY) { IccProfileData = IccProfileData, ExifProfileData = ExifProfileData, XmpProfileData = XmpProfileData };
    }

    /// <summary>
    /// Returns an <paramref name="outputWidth"/> x <paramref name="outputHeight"/> image showing this image mapped by
    /// <paramref name="transform"/>: the source point p appears at <c>transform(p)</c> in the output.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Coordinates are continuous image coordinates (see <see cref="AffineTransform"/>): the source spans
    /// <c>[0, Width] × [0, Height]</c>, and pixel (i, j) is centered at (<c>i + 0.5</c>, <c>j + 0.5</c>). Each output
    /// pixel center is mapped back through the inverse transform and the source is sampled there:
    /// <see cref="ResizeFilter.NearestNeighbor"/> takes the pixel containing the point; <see cref="ResizeFilter.Bilinear"/>,
    /// <see cref="ResizeFilter.Bicubic"/> and <see cref="ResizeFilter.Lanczos3"/> interpolate with separable kernels,
    /// widened (up to 8×) where the transform shrinks so the result is anti-aliased. Kernel taps outside the source
    /// read <paramref name="backgroundColor"/>, so the image edges blend into it. The identity transform with an output
    /// of the same size returns an exact copy of the image with every filter, without resampling (so, for example,
    /// the color bytes of fully transparent <see cref="PixelFormat.Rgba32"/> pixels are kept).
    /// </para>
    /// <para>
    /// Background defaults and format handling are as in <see cref="Rotate(double, ResizeFilter, RgbaColor?, bool)"/>.
    /// The resolution and the ICC, EXIF and XMP profiles are kept unchanged.
    /// </para>
    /// </remarks>
    /// <param name="transform">The source-to-output mapping (finite and invertible).</param>
    /// <param name="outputWidth">The output width in pixels (greater than zero).</param>
    /// <param name="outputHeight">The output height in pixels (greater than zero).</param>
    /// <param name="filter">The interpolation (any <see cref="ResizeFilter"/> but <see cref="ResizeFilter.Box"/>).</param>
    /// <param name="backgroundColor">The fill color for output areas the source does not cover, or null for the format's default.</param>
    /// <returns>The transformed image.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// An output side is not positive, <paramref name="filter"/> is undefined or <see cref="ResizeFilter.Box"/>, or the
    /// result would not fit in a single buffer.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="transform"/> is not finite or not invertible.</exception>
    public RasterImage Transform(AffineTransform transform, int outputWidth, int outputHeight, ResizeFilter filter = ResizeFilter.Bicubic, RgbaColor? backgroundColor = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(outputWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(outputHeight);
        ThrowIfNotWarpFilter(filter);
        if (IsIdentityOnSameCanvas(ProjectiveTransform.FromAffine(transform), outputWidth, outputHeight))
        {
            return CopyImageWithZeroPadding();
        }

        if (!transform.TryInvert(out _))
        {
            throw new ArgumentException("The transform must be finite and invertible.", nameof(transform));
        }

        ThrowIfBufferTooLarge(outputWidth, outputHeight, Format, nameof(outputWidth));

        byte[] pixels = WarpAffine(transform, outputWidth, outputHeight, filter, backgroundColor);
        return new RasterImage(outputWidth, outputHeight, Format, pixels, DpiX, DpiY) { IccProfileData = IccProfileData, ExifProfileData = ExifProfileData, XmpProfileData = XmpProfileData };
    }

    /// <summary>
    /// Returns an <paramref name="outputWidth"/> x <paramref name="outputHeight"/> image showing this image mapped by
    /// the perspective <paramref name="transform"/>: the source point p appears at <c>transform(p)</c> in the output.
    /// Use <see cref="ProjectiveTransform.FromQuad"/> to rectify a photographed page.
    /// </summary>
    /// <remarks>
    /// As <see cref="Transform(AffineTransform, int, int, ResizeFilter, RgbaColor?)"/>, with the kernel widening
    /// estimated per pixel from the local scale of the perspective mapping. A homography and any nonzero multiple of
    /// it (including its negation) describe the same mapping; the matrix is normalized to a canonical scale, so they
    /// give the same results. When the whole source rectangle lies on one side of the horizon (the transform's W has
    /// the same nonzero sign at its four corners), exactly the output points that are images of source points are
    /// visible. Otherwise the visible side is the one through which more of the output sees the source (judged on a
    /// grid of sampled output pixels; on a tie, the side holding the preimage of the output center, then of the first
    /// output corner off the horizon). Output points whose preimage lies on the other side are background. A multiple
    /// of the identity with an output of the same size returns an exact copy of the image.
    /// </remarks>
    /// <param name="transform">The source-to-output mapping (finite and invertible).</param>
    /// <param name="outputWidth">The output width in pixels (greater than zero).</param>
    /// <param name="outputHeight">The output height in pixels (greater than zero).</param>
    /// <param name="filter">The interpolation (any <see cref="ResizeFilter"/> but <see cref="ResizeFilter.Box"/>).</param>
    /// <param name="backgroundColor">The fill color for output areas the source does not cover, or null for the format's default.</param>
    /// <returns>The transformed image.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// An output side is not positive, <paramref name="filter"/> is undefined or <see cref="ResizeFilter.Box"/>, or the
    /// result would not fit in a single buffer.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="transform"/> is not finite or not invertible.</exception>
    public RasterImage Transform(ProjectiveTransform transform, int outputWidth, int outputHeight, ResizeFilter filter = ResizeFilter.Bicubic, RgbaColor? backgroundColor = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(outputWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(outputHeight);
        ThrowIfNotWarpFilter(filter);

        // Checked first: a multiple of the identity is exactly the identity mapping even when its scale is too
        // tiny (such as double.Epsilon) for the inverse to be representable.
        if (IsIdentityOnSameCanvas(transform, outputWidth, outputHeight))
        {
            return CopyImageWithZeroPadding();
        }

        // Both the transform and its inverse are brought to a canonical scale (largest component magnitude 1), so
        // every positive multiple of a homography renders the same pixels.
        double scale = transform.IsFinite ? transform.MaxAbs() : 0;
        ProjectiveTransform normalized = scale > 0 ? transform.Normalized(scale) : transform;
        if (!normalized.IsFinite || !normalized.TryInvert(out ProjectiveTransform inverse))
        {
            throw new ArgumentException("The transform must be finite and invertible.", nameof(transform));
        }

        inverse = inverse.Normalized(inverse.MaxAbs());
        ThrowIfBufferTooLarge(outputWidth, outputHeight, Format, nameof(outputWidth));
        inverse = VisibleBranch(normalized, inverse, outputWidth, outputHeight);
        byte[] pixels = RasterWarper.Warp(this, inverse, outputWidth, outputHeight, filter, backgroundColor ?? DefaultBackground());
        return new RasterImage(outputWidth, outputHeight, Format, pixels, DpiX, DpiY) { IccProfileData = IccProfileData, ExifProfileData = ExifProfileData, XmpProfileData = XmpProfileData };
    }

    /// <summary>
    /// Estimates how far the content of this image (typically a scanned page of text) is rotated, and returns the
    /// clockwise angle in degrees that straightens it: pass it to <see cref="Rotate(double, ResizeFilter, RgbaColor?, bool)"/>
    /// (as <see cref="Deskew"/> does). Content tilted clockwise by 3° returns about −3.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The image is reduced to luminance (<see cref="PixelFormat.Rgba32"/> composited over white), box-downscaled so its
    /// longer side is at most 1024 pixels, and binarized with Otsu's threshold; the minority class (normally dark ink
    /// on a light page, or light ink on a dark one) is projected onto the vertical axis for candidate angles, and the
    /// angle whose horizontal projection profile has the greatest variance (sharpest text lines) wins. The search runs
    /// coarse to fine over <c>[−maxAngleDegrees, maxAngleDegrees]</c> (0.25° steps, refined to 0.01°).
    /// </para>
    /// <para>
    /// A blank or nearly uniform image (luminance range below 24 levels) returns 0, as does content with no preferred
    /// direction. Angles are in pixel space (anisotropic resolution is not compensated).
    /// </para>
    /// </remarks>
    /// <param name="maxAngleDegrees">The largest skew considered, greater than 0 and at most 45.</param>
    /// <returns>The clockwise correction in degrees, within ±<paramref name="maxAngleDegrees"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxAngleDegrees"/> is not in (0, 45].</exception>
    public double DetectSkewAngle(double maxAngleDegrees = 15.0) => DetectSkewAngleCore(maxAngleDegrees, workers: null);

    /// <summary>
    /// <see cref="DetectSkewAngle"/> with a fixed number of scoring workers (1 is fully sequential), or null to
    /// choose by the amount of work. The result does not depend on <paramref name="workers"/>.
    /// </summary>
    internal double DetectSkewAngleCore(double maxAngleDegrees, int? workers)
    {
        ThrowIfNotMaxSkew(maxAngleDegrees);

        // The result is rounded to 0.01° and kept within ±maxAngleDegrees, so a range below 0.005° can only give 0
        // (and a subnormal range would make the search step underflow to 0).
        if (maxAngleDegrees < 0.005)
        {
            return 0.0;
        }

        byte[] luminance = WorkingLuminance(SkewWorkingSize, out int width, out int height);
        int[] histogram = new int[256];
        foreach (byte value in luminance)
        {
            histogram[value]++;
        }

        int min = Array.FindIndex(histogram, count => count > 0);
        int max = Array.FindLastIndex(histogram, count => count > 0);
        if (max - min < SkewMinContrast)
        {
            return 0.0;
        }

        int threshold = OtsuThreshold(histogram, luminance.Length);
        long dark = 0;
        for (int i = 0; i <= threshold; i++)
        {
            dark += histogram[i];
        }

        bool inkIsDark = dark <= luminance.Length - dark;
        long inkCount = inkIsDark ? dark : luminance.Length - dark;
        if (inkCount < 2)
        {
            return 0.0;
        }

        // Ink pixel centers relative to the image center, evenly subsampled when there are very many.
        int step = (int)Math.Max(1, (inkCount + SkewMaxPoints - 1) / SkewMaxPoints);
        int capacity = (int)((inkCount + step - 1) / step);
        float[] xs = new float[capacity];
        float[] ys = new float[capacity];
        int points = 0;
        long seen = 0;
        double cx = width / 2.0;
        double cy = height / 2.0;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if ((luminance[(y * width) + x] <= threshold) == inkIsDark && seen++ % step == 0 && points < capacity)
                {
                    xs[points] = (float)(x + 0.5 - cx);
                    ys[points] = (float)(y + 0.5 - cy);
                    points++;
                }
            }
        }

        var profile = new SkewProfile(xs, ys, points, width, height);

        // maxAngleDegrees is in [0.005, 45] here, so coarse is at least 0.00125 and there are at most 180 steps a side.
        double coarse = Math.Min(0.25, maxAngleDegrees / 4.0);
        int coarseSteps = (int)Math.Min(180.0, Math.Floor(maxAngleDegrees / coarse));
        int coarseCount = (2 * coarseSteps) + 1;

        // The unrotated image comes first, so on a tie it wins; other ties go to the earliest candidate.
        double[] candidates = new double[coarseCount + 3];
        candidates[0] = 0.0;
        for (int i = 0; i < coarseCount; i++)
        {
            candidates[i + 1] = (i - coarseSteps) * coarse;
        }

        candidates[^2] = -maxAngleDegrees;
        candidates[^1] = maxAngleDegrees;

        double best = 0.0;
        double bestScore = double.NegativeInfinity;
        double[] scores = new double[candidates.Length];
        Consider(candidates.Length);

        // Two refinement passes, each searching ±one previous step at a fifth of it (0.25° → 0.05° → 0.01°).
        double fine = coarse;
        for (int pass = 0; pass < 2; pass++)
        {
            fine /= 5.0;
            double center = best;
            int count = 0;
            for (int i = -5; i <= 5; i++)
            {
                double angle = center + (i * fine);
                if (Math.Abs(angle) <= maxAngleDegrees)
                {
                    candidates[count++] = angle;
                }
            }

            Consider(count);
        }

        // Rounding can step past the search range (30.006 → 30.01), so clamp; adding +0.0 turns -0.0 into +0.0.
        return Math.Clamp(Math.Round(best, 2), -maxAngleDegrees, maxAngleDegrees) + 0.0;

        // Scores may be computed in any order, but are compared in candidate order, so the choice is deterministic.
        void Consider(int candidateCount)
        {
            profile.ScoreAll(candidates, scores, candidateCount, workers);
            for (int i = 0; i < candidateCount; i++)
            {
                if (scores[i] > bestScore)
                {
                    bestScore = scores[i];
                    best = candidates[i];
                }
            }
        }
    }

    /// <summary>
    /// Returns this image straightened: the skew is measured with <see cref="DetectSkewAngle"/> and, when its magnitude
    /// is at least <paramref name="minAngleThreshold"/>, corrected with
    /// <see cref="Rotate(double, ResizeFilter, RgbaColor?, bool)"/> on an expanded canvas.
    /// </summary>
    /// <remarks>
    /// When the detected skew is below the threshold (including a blank page), a copy of the image is returned
    /// unchanged (pixels copied, <see cref="PixelFormat.Mono1"/> row padding zeroed, resolution and all profiles
    /// kept). Otherwise the result is that of the rotation, which grows the canvas to the rotated bounding box, fills
    /// the new corners with <paramref name="backgroundColor"/> and normalizes the EXIF/XMP orientation.
    /// </remarks>
    /// <param name="maxAngleDegrees">The largest skew considered, greater than 0 and at most 45.</param>
    /// <param name="minAngleThreshold">The smallest skew (in degrees, 0 or more) worth correcting.</param>
    /// <param name="filter">The interpolation (any <see cref="ResizeFilter"/> but <see cref="ResizeFilter.Box"/>).</param>
    /// <param name="backgroundColor">The fill color for the corners, or null for the format's default.</param>
    /// <returns>The straightened image (or a copy).</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="maxAngleDegrees"/> is not in (0, 45], <paramref name="minAngleThreshold"/> is negative or not
    /// finite, or <paramref name="filter"/> is undefined or <see cref="ResizeFilter.Box"/>.
    /// </exception>
    public RasterImage Deskew(double maxAngleDegrees = 15.0, double minAngleThreshold = 0.1, ResizeFilter filter = ResizeFilter.Bicubic, RgbaColor? backgroundColor = null)
    {
        ThrowIfNotMaxSkew(maxAngleDegrees);
        if (!double.IsFinite(minAngleThreshold) || minAngleThreshold < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minAngleThreshold), minAngleThreshold, "The threshold must be a finite number of degrees, 0 or more.");
        }

        ThrowIfNotWarpFilter(filter);

        double angle = DetectSkewAngle(maxAngleDegrees);
        return Math.Abs(angle) < minAngleThreshold
            ? CopyImageWithZeroPadding()
            : Rotate(angle, filter, backgroundColor, expandCanvas: true);
    }

    /// <summary>
    /// Returns this image cropped to its region of high edge energy: the outer rows and columns whose gradient
    /// magnitude stays below <paramref name="threshold"/> (relative to the strongest edge) are trimmed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The image is reduced to luminance (<see cref="PixelFormat.Rgba32"/> composited over white) and the Sobel gradient
    /// magnitude of every pixel is computed (edges replicate the border pixels). A pixel is energetic when its
    /// magnitude is nonzero and at least <c>threshold × </c> the largest magnitude in the image; the result is the
    /// smallest rectangle holding every energetic pixel (cropped as <see cref="Crop"/> does). Low-contrast texture
    /// such as scanner noise, paper grain or a soft vignette falls below the threshold and is removed, while
    /// high-contrast content is kept. Because the Sobel operator responds on both sides of an edge, the rectangle may
    /// include one pixel of background around the content.
    /// </para>
    /// <para>
    /// A threshold of 0 keeps everything with any gradient (like <see cref="Trim"/> without fuzz); 1 keeps only the
    /// bounding box of the very strongest edges. When the image has no gradient at all (a uniform image), a copy of
    /// the whole image is returned rather than an empty one, matching <see cref="Trim"/>. The result keeps
    /// <see cref="Format"/>, <see cref="DpiX"/>, <see cref="DpiY"/> and the ICC, EXIF and XMP profiles, with zero
    /// <see cref="PixelFormat.Mono1"/> row padding bits.
    /// </para>
    /// </remarks>
    /// <param name="threshold">The relative edge energy, from 0 to 1, below which border rows and columns are trimmed.</param>
    /// <returns>The cropped image (or a copy).</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="threshold"/> is not a finite number from 0 to 1.</exception>
    public RasterImage EntropyCrop(double threshold = 0.5)
    {
        if (!double.IsFinite(threshold) || threshold < 0 || threshold > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(threshold), threshold, "The threshold must be a finite number from 0 to 1.");
        }

        long maxSquared = ScanEdgeEnergy(long.MaxValue, out _);
        if (maxSquared == 0)
        {
            return CopyImageWithZeroPadding();
        }

        // Energetic: squared magnitude >= threshold² · max (with a hair of slack for rounding), and nonzero.
        long minSquared = Math.Max(1, (long)Math.Ceiling((threshold * threshold * maxSquared) - 1e-6));
        ScanEdgeEnergy(minSquared, out (int Left, int Top, int Right, int Bottom) bounds);
        if (bounds.Right < bounds.Left)
        {
            return CopyImageWithZeroPadding();
        }

        return Crop(bounds.Left, bounds.Top, bounds.Right - bounds.Left + 1, bounds.Bottom - bounds.Top + 1);
    }

    /// <summary>True when <paramref name="transform"/> is exactly the identity mapping and the output is this image's size.</summary>
    private bool IsIdentityOnSameCanvas(ProjectiveTransform transform, int outputWidth, int outputHeight) =>
        outputWidth == Width && outputHeight == Height && transform.IsScaledIdentity;

    /// <summary>
    /// <paramref name="inverse"/> (output to source) with its sign chosen so that the visible branch (homogeneous
    /// W &gt; 0) is the one holding the image of the source.
    /// </summary>
    /// <remarks>
    /// For a source point p with forward homogeneous weight W(p) under <paramref name="forward"/>, the inverse maps
    /// its image back with weight 1 / W(p). W is affine in p, so when it has the same nonzero sign at the four corners
    /// of the source rectangle it has that sign over the whole source, and that sign selects the branch directly,
    /// whatever part of the source the output canvas shows. Only when the source itself straddles the horizon is a
    /// grid of up to 33 x 33 output pixel centers mapped back, and the sign of W counted over the samples whose
    /// preimage lies inside the source; on a tie (for example when no sample sees the source), the first nonzero W at
    /// the output center, then at the output corners, decides. Negating both matrices negates every W (and keeps
    /// every preimage), so a homography and its negation always select the same matrix.
    /// </remarks>
    private ProjectiveTransform VisibleBranch(ProjectiveTransform forward, ProjectiveTransform inverse, int outputWidth, int outputHeight)
    {
        int cornerSign = 0;
        for (int corner = 0; corner < 4; corner++)
        {
            double x = (corner & 1) != 0 ? Width : 0.0;
            double y = (corner & 2) != 0 ? Height : 0.0;
            int sign = Math.Sign((x * forward.M13) + (y * forward.M23) + forward.M33);
            if (sign == 0)
            {
                continue;
            }

            if (cornerSign != 0 && sign != cornerSign)
            {
                cornerSign = 0;
                break;
            }

            cornerSign = sign;
        }

        if (cornerSign != 0)
        {
            return cornerSign > 0 ? inverse : inverse.Negated();
        }

        const int GridSize = 33;
        int columns = Math.Min(outputWidth, GridSize);
        int rows = Math.Min(outputHeight, GridSize);
        int balance = 0;
        for (int j = 0; j < rows; j++)
        {
            double y = Math.Floor((j + 0.5) * outputHeight / rows) + 0.5;
            for (int i = 0; i < columns; i++)
            {
                double x = Math.Floor((i + 0.5) * outputWidth / columns) + 0.5;
                double w = (x * inverse.M13) + (y * inverse.M23) + inverse.M33;
                double u = ((x * inverse.M11) + (y * inverse.M21) + inverse.M31) / w;
                double v = ((x * inverse.M12) + (y * inverse.M22) + inverse.M32) / w;
                if (u >= 0 && u <= Width && v >= 0 && v <= Height)
                {
                    balance += w > 0 ? 1 : -1;
                }
            }
        }

        if (balance > 0)
        {
            return inverse;
        }

        if (balance < 0)
        {
            return inverse.Negated();
        }

        ReadOnlySpan<(double X, double Y)> probes =
        [
            (outputWidth * 0.5, outputHeight * 0.5),
            (0.5, 0.5),
            (outputWidth - 0.5, 0.5),
            (0.5, outputHeight - 0.5),
            (outputWidth - 0.5, outputHeight - 0.5),
        ];

        foreach ((double x, double y) in probes)
        {
            double w = (x * inverse.M13) + (y * inverse.M23) + inverse.M33;
            if (w > 0)
            {
                return inverse;
            }

            if (w < 0)
            {
                return inverse.Negated();
            }
        }

        // W vanishes at every probe: use the sign of the first nonzero perspective term so the choice stays deterministic.
        foreach (double term in (ReadOnlySpan<double>)[inverse.M33, inverse.M13, inverse.M23])
        {
            if (term > 0)
            {
                return inverse;
            }

            if (term < 0)
            {
                return inverse.Negated();
            }
        }

        return inverse;
    }

    /// <summary>Resamples through <paramref name="forward"/> (source to output) into a new pixel buffer.</summary>
    private byte[] WarpAffine(AffineTransform forward, int outWidth, int outHeight, ResizeFilter filter, RgbaColor? backgroundColor)
    {
        if (!forward.TryInvert(out AffineTransform inverse))
        {
            throw new ArgumentException("The transform must be finite and invertible.", nameof(forward));
        }

        return RasterWarper.Warp(this, ProjectiveTransform.FromAffine(inverse), outWidth, outHeight, filter, backgroundColor ?? DefaultBackground());
    }

    /// <summary>The whole-pixel size covering a continuous extent (tolerating rounding noise), at least 1.</summary>
    private static int SizeFromExtent(double extent, string paramName)
    {
        double size = Math.Ceiling(extent - 1e-6);
        if (double.IsNaN(size) || size > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(paramName, "The transformed image size exceeds the largest supported size.");
        }

        return Math.Max(1, (int)size);
    }

    private static void ThrowIfNotWarpFilter(ResizeFilter filter)
    {
        ThrowIfUndefined(filter, nameof(filter));
        if (filter == ResizeFilter.Box)
        {
            throw new ArgumentOutOfRangeException(
                nameof(filter), filter, "Box is an area filter for axis-aligned resizing; use NearestNeighbor, Bilinear, Bicubic or Lanczos3 for geometric transforms.");
        }
    }

    private static void ThrowIfNotSkewAngle(double degrees, string paramName)
    {
        if (!double.IsFinite(degrees) || degrees <= -90 || degrees >= 90)
        {
            throw new ArgumentOutOfRangeException(paramName, degrees, "The skew angle must be strictly between -90 and 90 degrees.");
        }
    }

    private static void ThrowIfNotMaxSkew(double maxAngleDegrees)
    {
        if (!double.IsFinite(maxAngleDegrees) || maxAngleDegrees <= 0 || maxAngleDegrees > 45)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAngleDegrees), maxAngleDegrees, "The largest skew angle must be greater than 0 and at most 45 degrees.");
        }
    }

    /// <summary>
    /// Writes the BT.601 luminance of row <paramref name="y"/> into <paramref name="dst"/> (<see cref="Width"/> bytes),
    /// compositing the formats with alpha over white.
    /// </summary>
    private void LuminanceRow(int y, Span<byte> dst) => LuminanceRow(y, 0, dst[..Width]);

    /// <summary>
    /// Writes the BT.601 luminance of the <c>dst.Length</c> pixels of row <paramref name="y"/> starting at column
    /// <paramref name="start"/> into <paramref name="dst"/>, compositing the formats with alpha over white.
    /// </summary>
    private void LuminanceRow(int y, int start, Span<byte> dst)
    {
        ReadOnlySpan<byte> row = GetReadOnlyRowSpan(y);
        switch (Format)
        {
            case PixelFormat.Rgba32:
                for (int x = 0, i = start * 4; x < dst.Length; x++, i += 4)
                {
                    int alpha = row[i + 3];
                    int gray = ((77 * row[i]) + (150 * row[i + 1]) + (29 * row[i + 2]) + 128) >> 8;
                    dst[x] = (byte)(((gray * alpha) + (255 * (255 - alpha)) + 127) / 255);
                }

                break;
            case PixelFormat.Rgb24:
                for (int x = 0, i = start * 3; x < dst.Length; x++, i += 3)
                {
                    dst[x] = (byte)(((77 * row[i]) + (150 * row[i + 1]) + (29 * row[i + 2]) + 128) >> 8);
                }

                break;
            case PixelFormat.Gray8:
                row.Slice(start, dst.Length).CopyTo(dst);
                break;
            case PixelFormat.Mono1:
                for (int x = 0; x < dst.Length; x++)
                {
                    int sx = start + x;
                    dst[x] = ((row[sx >> 3] >> (7 - (sx & 7))) & 1) != 0 ? (byte)255 : (byte)0;
                }

                break;
            default:
            {
                // The formats added later: 8-bit luma (16-bit luma narrowed), alpha composited over white.
                bool wide = Format.Is16Bit();
                for (int x = 0; x < dst.Length; x++)
                {
                    int sx = start + x;
                    if (wide)
                    {
                        Rgba64Color c = PixelAccess.Read64(row, Format, sx);
                        long gray = c.ToGray16();
                        dst[x] = Rgba64Color.To8((ushort)(((gray * c.A) + (65535L * (65535 - c.A)) + 32767) / 65535));
                    }
                    else
                    {
                        RgbaColor c = PixelAccess.Read(row, Format, sx);
                        int gray = c.ToGray8();
                        dst[x] = (byte)(((gray * c.A) + (255 * (255 - c.A)) + 127) / 255);
                    }
                }

                break;
            }
        }
    }

    /// <summary>
    /// The luminance of this image box-averaged by a whole factor so that its longer side is at most
    /// <paramref name="maxSide"/>, row-major in a <paramref name="width"/> x <paramref name="height"/> array.
    /// </summary>
    private byte[] WorkingLuminance(int maxSide, out int width, out int height)
    {
        // In long: Width + factor - 1 overflows int for sides near int.MaxValue.
        int factor = (int)Math.Max(1L, ((long)Math.Max(Width, Height) + maxSide - 1) / maxSide);
        width = (int)(((long)Width + factor - 1) / factor);
        height = (int)(((long)Height + factor - 1) / factor);
        byte[] result = new byte[width * height];

        // Rows are read in bounded chunks, so an extremely wide image needs no full-width scratch row.
        byte[] chunk = new byte[Math.Min(Width, LuminanceChunk)];
        long[] sums = new long[width];

        for (int by = 0; by < height; by++)
        {
            Array.Clear(sums);
            long y0 = (long)by * factor;
            int y1 = (int)Math.Min(Height, y0 + factor);
            for (int y = (int)y0; y < y1; y++)
            {
                // In long: x0 + chunk.Length overflows int when Width is near int.MaxValue.
                for (long x0 = 0; x0 < Width; x0 += chunk.Length)
                {
                    int start = (int)x0;
                    int count = (int)Math.Min(chunk.Length, Width - x0);
                    LuminanceRow(y, start, chunk.AsSpan(0, count));
                    for (int i = 0; i < count; i++)
                    {
                        sums[(int)((x0 + i) / factor)] += chunk[i];
                    }
                }
            }

            for (int bx = 0; bx < width; bx++)
            {
                long x0 = (long)bx * factor;
                long count = (Math.Min(Width, x0 + factor) - x0) * (y1 - y0);
                result[(by * width) + bx] = (byte)((sums[bx] + (count / 2)) / count);
            }
        }

        return result;
    }

    /// <summary>Otsu's threshold: the level t maximizing the between-class variance of {≤ t} and {&gt; t}.</summary>
    private static int OtsuThreshold(ReadOnlySpan<int> histogram, long total)
    {
        double sumAll = 0;
        for (int i = 0; i < 256; i++)
        {
            sumAll += (double)i * histogram[i];
        }

        double sumBelow = 0;
        long weightBelow = 0;
        double bestVariance = -1;
        int best = 0;
        for (int t = 0; t < 255; t++)
        {
            weightBelow += histogram[t];
            if (weightBelow == 0)
            {
                continue;
            }

            long weightAbove = total - weightBelow;
            if (weightAbove == 0)
            {
                break;
            }

            sumBelow += (double)t * histogram[t];
            double meanBelow = sumBelow / weightBelow;
            double meanAbove = (sumAll - sumBelow) / weightAbove;
            double variance = (double)weightBelow * weightAbove * (meanBelow - meanAbove) * (meanBelow - meanAbove);
            if (variance > bestVariance)
            {
                bestVariance = variance;
                best = t;
            }
        }

        return best;
    }

    /// <summary>
    /// Computes the squared Sobel gradient magnitude of every pixel (luminance, borders replicated). Returns the
    /// largest one, and the bounding box of the pixels whose value is at least <paramref name="minSquared"/>
    /// (<c>Right &lt; Left</c> when there are none).
    /// </summary>
    private long ScanEdgeEnergy(long minSquared, out (int Left, int Top, int Right, int Bottom) bounds)
    {
        byte[] above = new byte[Width];
        byte[] current = new byte[Width];
        byte[] below = new byte[Width];
        LuminanceRow(0, current);
        current.CopyTo(above, 0);

        long max = 0;
        int left = Width;
        int right = -1;
        int top = -1;
        int bottom = -1;
        for (int y = 0; y < Height; y++)
        {
            if (y + 1 < Height)
            {
                LuminanceRow(y + 1, below);
            }
            else
            {
                current.CopyTo(below, 0);
            }

            for (int x = 0; x < Width; x++)
            {
                int xl = x > 0 ? x - 1 : 0;
                int xr = x + 1 < Width ? x + 1 : x;
                int gx = (above[xr] + (2 * current[xr]) + below[xr]) - (above[xl] + (2 * current[xl]) + below[xl]);
                int gy = (below[xl] + (2 * below[x]) + below[xr]) - (above[xl] + (2 * above[x]) + above[xr]);
                long squared = ((long)gx * gx) + ((long)gy * gy);
                max = Math.Max(max, squared);
                if (squared >= minSquared)
                {
                    left = Math.Min(left, x);
                    right = Math.Max(right, x);
                    bottom = y;
                    if (top < 0)
                    {
                        top = y;
                    }
                }
            }

            // Rotate the three-row window down by one.
            (above, current, below) = (current, below, above);
        }

        bounds = (left, top, right, bottom);
        return max;
    }

    /// <summary>
    /// The horizontal projection profile of a point set, scored by its variance for candidate rotations. Immutable, so
    /// candidates can be scored concurrently, each worker with its own bins.
    /// </summary>
    private sealed class SkewProfile
    {
        private readonly float[] _xs;
        private readonly float[] _ys;
        private readonly int _points;
        private readonly int _binCount;
        private readonly double _offset;

        public SkewProfile(float[] xs, float[] ys, int points, int width, int height)
        {
            _xs = xs;
            _ys = ys;
            _points = points;
            double halfDiagonal = Math.Sqrt(((double)width * width) + ((double)height * height)) / 2.0;
            _offset = Math.Ceiling(halfDiagonal) + 2;
            _binCount = (int)(2 * _offset) + 2;
        }

        /// <summary>
        /// Writes the score of each of the first <paramref name="count"/> angles to the same index of
        /// <paramref name="scores"/>, in parallel when there is enough work (or with as many <paramref name="workers"/> as given).
        /// </summary>
        public void ScoreAll(double[] angles, double[] scores, int count, int? workers)
        {
            // One point projected for one angle costs about as much as one pixel of a simple row operation.
            bool worthwhile = (long)(_points + _binCount) * count >= ParallelRows.PixelThreshold;
            int degree = Math.Min(workers ?? (worthwhile ? Environment.ProcessorCount : 1), count);
            if (degree <= 1)
            {
                int[] bins = ArrayPool<int>.Shared.Rent(_binCount);
                for (int i = 0; i < count; i++)
                {
                    scores[i] = Score(angles[i], bins.AsSpan(0, _binCount));
                }

                ArrayPool<int>.Shared.Return(bins);
                return;
            }

            Parallel.For(
                0,
                count,
                new ParallelOptions { MaxDegreeOfParallelism = degree },
                () => ArrayPool<int>.Shared.Rent(_binCount),
                (i, _, bins) =>
                {
                    scores[i] = Score(angles[i], bins.AsSpan(0, _binCount));
                    return bins;
                },
                bins => ArrayPool<int>.Shared.Return(bins));
        }

        /// <summary>
        /// The sum of squared bin counts (proportional to the profile variance, as the total is fixed) of the rows the
        /// points fall in after rotating them clockwise by <paramref name="degrees"/>.
        /// </summary>
        private double Score(double degrees, Span<int> bins)
        {
            (double sin, double cos) = Math.SinCos(degrees * Math.PI / 180.0);
            bins.Clear();
            ReadOnlySpan<float> xs = _xs.AsSpan(0, _points);
            ReadOnlySpan<float> ys = _ys.AsSpan(0, _points);
            for (int i = 0; i < xs.Length; i++)
            {
                // Clockwise rotation in y-down coordinates: y' = x·sin + y·cos.
                int bin = (int)((xs[i] * sin) + (ys[i] * cos) + _offset);
                bins[bin]++;
            }

            double score = 0;
            foreach (int count in bins)
            {
                score += (double)count * count;
            }

            return score;
        }
    }
}
