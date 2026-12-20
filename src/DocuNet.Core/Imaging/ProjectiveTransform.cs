namespace DocuNet.Core.Imaging;

/// <summary>
/// A 2-D projective transform (homography; a 3×3 matrix) mapping a point (x, y) to (<c>X / W</c>, <c>Y / W</c>) where
/// <c>X = x·M11 + y·M21 + M31</c>, <c>Y = x·M12 + y·M22 + M32</c> and <c>W = x·M13 + y·M23 + M33</c> (the row-vector
/// convention of <see cref="AffineTransform"/>). Used by
/// <see cref="RasterImage.Transform(ProjectiveTransform, int, int, ResizeFilter, RgbaColor?)"/> for perspective
/// correction, for example to rectify a photographed page with <see cref="FromQuad"/>.
/// </summary>
/// <remarks>
/// Coordinates are image coordinates as described on <see cref="AffineTransform"/> (y down, pixel centers at
/// half-integers). Points where <c>W</c> is zero or negative lie on or beyond the horizon and have no image. Note that
/// <c>default(ProjectiveTransform)</c> is the all-zero (singular) matrix; use <see cref="Identity"/> for the identity.
/// </remarks>
/// <param name="M11">Row 1, column 1.</param>
/// <param name="M12">Row 1, column 2.</param>
/// <param name="M13">Row 1, column 3 (perspective term of x).</param>
/// <param name="M21">Row 2, column 1.</param>
/// <param name="M22">Row 2, column 2.</param>
/// <param name="M23">Row 2, column 3 (perspective term of y).</param>
/// <param name="M31">Row 3, column 1 (horizontal translation).</param>
/// <param name="M32">Row 3, column 2 (vertical translation).</param>
/// <param name="M33">Row 3, column 3 (homogeneous scale, usually 1).</param>
public readonly record struct ProjectiveTransform(
    double M11, double M12, double M13,
    double M21, double M22, double M23,
    double M31, double M32, double M33)
{
    /// <summary>The identity transform.</summary>
    public static ProjectiveTransform Identity => new(1, 0, 0, 0, 1, 0, 0, 0, 1);

    /// <summary>True when every component is a finite number (neither NaN nor infinite).</summary>
    public bool IsFinite =>
        double.IsFinite(M11) && double.IsFinite(M12) && double.IsFinite(M13) &&
        double.IsFinite(M21) && double.IsFinite(M22) && double.IsFinite(M23) &&
        double.IsFinite(M31) && double.IsFinite(M32) && double.IsFinite(M33);

    /// <summary>The projective form of an affine transform (the same mapping, with no perspective terms).</summary>
    /// <param name="transform">The affine transform.</param>
    /// <returns>The equivalent projective transform.</returns>
    public static ProjectiveTransform FromAffine(AffineTransform transform) =>
        new(transform.M11, transform.M12, 0, transform.M21, transform.M22, 0, transform.Tx, transform.Ty, 1);

    /// <summary>
    /// The homography that maps the four source corners onto the four destination corners
    /// (<paramref name="src0"/> to <paramref name="dst0"/>, and so on), composed from the closed-form maps of the unit
    /// square onto each quadrilateral (on coordinates normalized for numerical stability).
    /// </summary>
    /// <remarks>
    /// <para>
    /// To rectify a photographed page, pass the page's four corners in the photo as the source and the corners of the
    /// output rectangle (for example (0, 0), (w, 0), (w, h), (0, h)) as the destination, then call
    /// <see cref="RasterImage.Transform(ProjectiveTransform, int, int, ResizeFilter, RgbaColor?)"/> with a
    /// <c>w × h</c> output. Corners are in the continuous image coordinates of <see cref="AffineTransform"/>, so the
    /// outer corners of a <c>w × h</c> image are (0, 0) and (w, h).
    /// </para>
    /// <para>
    /// A homography is defined only up to a nonzero factor. The result is scaled so that <see cref="M33"/> is 1 when
    /// <see cref="M33"/> is not negligible relative to the other components; otherwise (for example when the source
    /// origin maps to the destination horizon, so <see cref="M33"/> is 0) it is scaled so its largest component has
    /// magnitude 1.
    /// </para>
    /// </remarks>
    /// <returns>The homography.</returns>
    /// <exception cref="ArgumentException">
    /// A coordinate is not finite, or either quadrilateral is degenerate (three of its corners are collinear, or
    /// corners coincide), so no unique homography exists.
    /// </exception>
#pragma warning disable S107 // Four source and four destination corners are the natural signature of a quad-to-quad mapping.
    public static ProjectiveTransform FromQuad(
        (double X, double Y) src0, (double X, double Y) src1, (double X, double Y) src2, (double X, double Y) src3,
        (double X, double Y) dst0, (double X, double Y) dst1, (double X, double Y) dst2, (double X, double Y) dst3)
#pragma warning restore S107
    {
        ReadOnlySpan<(double X, double Y)> src = [src0, src1, src2, src3];
        ReadOnlySpan<(double X, double Y)> dst = [dst0, dst1, dst2, dst3];
        for (int i = 0; i < 4; i++)
        {
            if (!double.IsFinite(src[i].X) || !double.IsFinite(src[i].Y) || !double.IsFinite(dst[i].X) || !double.IsFinite(dst[i].Y))
            {
                throw new ArgumentException("Every corner coordinate must be a finite number.");
            }
        }

        // Hartley normalization: move each quad's centroid to the origin and scale its mean corner distance to √2.
        AffineTransform srcNorm = Normalization(src);
        AffineTransform dstNorm = Normalization(dst);
        ThrowIfCollinear(src, srcNorm, nameof(src0));
        ThrowIfCollinear(dst, dstNorm, nameof(dst0));

        // Normalized source → unit square → normalized destination. The unit-square maps have M33 = 1 by
        // construction for every non-degenerate quadrilateral, so no component of the result is assumed nonzero.
        ProjectiveTransform squareToSrc = UnitSquareToQuad(src, srcNorm);
        ProjectiveTransform squareToDst = UnitSquareToQuad(dst, dstNorm);
        if (!squareToSrc.TryInvert(out ProjectiveTransform srcToSquare) || !FromAffine(dstNorm).TryInvert(out ProjectiveTransform dstDenorm))
        {
            throw new ArgumentException("The quadrilaterals are degenerate (collinear or coincident corners); no unique homography maps one onto the other.");
        }

        // p ↦ p·Ts·(Qs⁻¹·Qd)·Td⁻¹.
        ProjectiveTransform result = FromAffine(srcNorm).Then(srcToSquare).Then(squareToDst).Then(dstDenorm);
        double largest = result.MaxAbs();
        if (!result.IsFinite || largest <= 0 || !double.IsFinite(1.0 / largest))
        {
            throw new ArgumentException("The quadrilaterals are degenerate; no finite homography maps one onto the other.");
        }

        result = Math.Abs(result.M33) > 1e-12 * largest ? result.Scaled(1.0 / result.M33) : result.Scaled(1.0 / largest);
        if (!result.TryInvert(out _))
        {
            throw new ArgumentException("The quadrilaterals are degenerate; the mapping between them is not invertible.");
        }

        return result;
    }

    /// <summary>Returns the transform that applies this transform first, then <paramref name="next"/>.</summary>
    /// <param name="next">The transform applied second.</param>
    /// <returns>The composition.</returns>
    public ProjectiveTransform Then(ProjectiveTransform next) => new(
        (M11 * next.M11) + (M12 * next.M21) + (M13 * next.M31),
        (M11 * next.M12) + (M12 * next.M22) + (M13 * next.M32),
        (M11 * next.M13) + (M12 * next.M23) + (M13 * next.M33),
        (M21 * next.M11) + (M22 * next.M21) + (M23 * next.M31),
        (M21 * next.M12) + (M22 * next.M22) + (M23 * next.M32),
        (M21 * next.M13) + (M22 * next.M23) + (M23 * next.M33),
        (M31 * next.M11) + (M32 * next.M21) + (M33 * next.M31),
        (M31 * next.M12) + (M32 * next.M22) + (M33 * next.M32),
        (M31 * next.M13) + (M32 * next.M23) + (M33 * next.M33));

    /// <summary>
    /// Maps the point (<paramref name="x"/>, <paramref name="y"/>). The result is not finite (infinite or NaN) when the
    /// point lies on the horizon (<c>W == 0</c>).
    /// </summary>
    /// <returns>The transformed point.</returns>
    public (double X, double Y) TransformPoint(double x, double y)
    {
        double w = (x * M13) + (y * M23) + M33;
        return (((x * M11) + (y * M21) + M31) / w, ((x * M12) + (y * M22) + M32) / w);
    }

    /// <summary>Computes the inverse transform (by the adjugate matrix).</summary>
    /// <remarks>
    /// The matrix is scaled so its largest component has magnitude 1 before the determinant is formed, so uniformly
    /// tiny or huge matrices (such as a scale by 1e-120 or 1e120) invert without underflow or overflow.
    /// </remarks>
    /// <param name="inverse">The inverse, or <see cref="Identity"/> when there is none.</param>
    /// <returns>
    /// False when the transform is not invertible: a component is not finite, the determinant is zero or negligible
    /// (at most 1e-12 times the sum of the magnitudes of its six product terms), or the inverse is not finite.
    /// </returns>
    public bool TryInvert(out ProjectiveTransform inverse)
    {
        inverse = Identity;
        if (!IsFinite)
        {
            return false;
        }

        double r1 = Math.Max(Math.Max(Math.Abs(M11), Math.Abs(M12)), Math.Abs(M13));
        double r2 = Math.Max(Math.Max(Math.Abs(M21), Math.Abs(M22)), Math.Abs(M23));
        double r3 = Math.Max(Math.Max(Math.Abs(M31), Math.Abs(M32)), Math.Abs(M33));
        if (r1 <= 0 || r2 <= 0 || r3 <= 0)
        {
            return false;
        }

        // Row-normalize M = diag(r1, r2, r3) * N so each row of N has max magnitude 1 (preventing determinant
        // tolerance underflow when rows differ by 150+ orders of magnitude); then M⁻¹ = N⁻¹ * diag(1/r1, 1/r2, 1/r3).
        var n = new ProjectiveTransform(
            M11 / r1, M12 / r1, M13 / r1,
            M21 / r2, M22 / r2, M23 / r2,
            M31 / r3, M32 / r3, M33 / r3);

        double c11 = (n.M22 * n.M33) - (n.M23 * n.M32);
        double c12 = (n.M23 * n.M31) - (n.M21 * n.M33);
        double c13 = (n.M21 * n.M32) - (n.M22 * n.M31);
        double det = (n.M11 * c11) + (n.M12 * c12) + (n.M13 * c13);

        // The determinant is judged against the magnitude of its six product terms before any cancellation (a row
        // that is a multiple of another cancels them all, leaving only rounding noise in det).
        double detScale =
            Math.Abs(n.M11 * n.M22 * n.M33) + Math.Abs(n.M11 * n.M23 * n.M32) +
            Math.Abs(n.M12 * n.M21 * n.M33) + Math.Abs(n.M12 * n.M23 * n.M31) +
            Math.Abs(n.M13 * n.M21 * n.M32) + Math.Abs(n.M13 * n.M22 * n.M31);
        if (detScale <= 0 || Math.Abs(det) <= 1e-12 * detScale)
        {
            return false;
        }

        var result = new ProjectiveTransform(
            c11 / det / r1,
            ((n.M13 * n.M32) - (n.M12 * n.M33)) / det / r2,
            ((n.M12 * n.M23) - (n.M13 * n.M22)) / det / r3,
            c12 / det / r1,
            ((n.M11 * n.M33) - (n.M13 * n.M31)) / det / r2,
            ((n.M13 * n.M21) - (n.M11 * n.M23)) / det / r3,
            c13 / det / r1,
            ((n.M12 * n.M31) - (n.M11 * n.M32)) / det / r2,
            ((n.M11 * n.M22) - (n.M12 * n.M21)) / det / r3);
        if (!result.IsFinite)
        {
            return false;
        }

        inverse = result;
        return true;
    }

    /// <summary>True when this transform is a nonzero multiple of <see cref="Identity"/> (exactly the identity mapping).</summary>
    internal bool IsScaledIdentity =>
        M12 is 0.0 && M13 is 0.0 && M21 is 0.0 && M23 is 0.0 && M31 is 0.0 && M32 is 0.0 &&
        M11 is not 0.0 && M11.Equals(M22) && M22.Equals(M33) && double.IsFinite(M11);

    /// <summary>The largest component magnitude.</summary>
    internal double MaxAbs() =>
        Math.Max(
            Math.Max(Math.Max(Math.Abs(M11), Math.Abs(M12)), Math.Max(Math.Abs(M13), Math.Abs(M21))),
            Math.Max(Math.Max(Math.Max(Math.Abs(M22), Math.Abs(M23)), Math.Max(Math.Abs(M31), Math.Abs(M32))), Math.Abs(M33)));

    /// <summary>This transform with every component negated (the same mapping, with the opposite sign of W).</summary>
    internal ProjectiveTransform Negated() => new(-M11, -M12, -M13, -M21, -M22, -M23, -M31, -M32, -M33);

    /// <summary>This transform with every component divided by <paramref name="divisor"/> (the same mapping).</summary>
    internal ProjectiveTransform Normalized(double divisor) =>
        new(M11 / divisor, M12 / divisor, M13 / divisor, M21 / divisor, M22 / divisor, M23 / divisor, M31 / divisor, M32 / divisor, M33 / divisor);

    private ProjectiveTransform Scaled(double factor) =>
        new(M11 * factor, M12 * factor, M13 * factor, M21 * factor, M22 * factor, M23 * factor, M31 * factor, M32 * factor, M33 * factor);

    /// <summary>Throws when any three of the four corners are collinear (within a tolerance, after normalization).</summary>
    private static void ThrowIfCollinear(ReadOnlySpan<(double X, double Y)> corners, AffineTransform normalization, string paramName)
    {
        Span<(double X, double Y)> p = stackalloc (double X, double Y)[4];
        for (int i = 0; i < 4; i++)
        {
            p[i] = normalization.TransformPoint(corners[i].X, corners[i].Y);
        }

        for (int skip = 0; skip < 4; skip++)
        {
            (double X, double Y) a = p[skip == 0 ? 1 : 0];
            (double X, double Y) b = p[skip <= 1 ? 2 : 1];
            (double X, double Y) c = p[skip <= 2 ? 3 : 2];
            double cross = ((b.X - a.X) * (c.Y - a.Y)) - ((b.Y - a.Y) * (c.X - a.X));

            // Normalized corners lie about √2 from the origin, so a non-degenerate triangle has an area of order 1.
            if (Math.Abs(cross) < 1e-9)
            {
                throw new ArgumentException("Three corners of a quadrilateral are collinear, so no unique homography exists.", paramName);
            }
        }
    }

    /// <summary>The similarity moving the points' centroid to the origin and their mean distance from it to √2.</summary>
    private static AffineTransform Normalization(ReadOnlySpan<(double X, double Y)> points)
    {
        double cx = 0;
        double cy = 0;
        foreach ((double x, double y) in points)
        {
            cx += x;
            cy += y;
        }

        cx /= points.Length;
        cy /= points.Length;
        double meanDistance = 0;
        foreach ((double x, double y) in points)
        {
            meanDistance += Math.Sqrt(((x - cx) * (x - cx)) + ((y - cy) * (y - cy)));
        }

        meanDistance /= points.Length;
        if (!double.IsFinite(meanDistance) || meanDistance <= 0)
        {
            throw new ArgumentException("The quadrilateral is degenerate (all corners coincide).");
        }

        double scale = Math.Sqrt(2.0) / meanDistance;
        return AffineTransform.CreateTranslation(-cx, -cy).Then(AffineTransform.CreateScale(scale));
    }

    /// <summary>
    /// The homography mapping the unit square's corners (0, 0), (1, 0), (1, 1), (0, 1) onto the four
    /// <paramref name="corners"/> after <paramref name="normalization"/> (Heckbert's closed form; <see cref="M33"/> is 1).
    /// </summary>
    private static ProjectiveTransform UnitSquareToQuad(ReadOnlySpan<(double X, double Y)> corners, AffineTransform normalization)
    {
        (double x0, double y0) = normalization.TransformPoint(corners[0].X, corners[0].Y);
        (double x1, double y1) = normalization.TransformPoint(corners[1].X, corners[1].Y);
        (double x2, double y2) = normalization.TransformPoint(corners[2].X, corners[2].Y);
        (double x3, double y3) = normalization.TransformPoint(corners[3].X, corners[3].Y);

        double dx1 = x1 - x2;
        double dx2 = x3 - x2;
        double dx3 = x0 - x1 + x2 - x3;
        double dy1 = y1 - y2;
        double dy2 = y3 - y2;
        double dy3 = y0 - y1 + y2 - y3;
        double det = (dx1 * dy2) - (dx2 * dy1);
        if (Math.Abs(det) < 1e-12)
        {
            throw new ArgumentException("The quadrilateral is degenerate (collinear corners); no unique homography exists.");
        }

        double g = ((dx3 * dy2) - (dx2 * dy3)) / det;
        double h = ((dx1 * dy3) - (dx3 * dy1)) / det;

        // (u, v) ↦ ((a·u + b·v + c) / W, (d·u + e·v + f) / W) with W = g·u + h·v + 1.
        return new ProjectiveTransform(
            x1 - x0 + (g * x1), y1 - y0 + (g * y1), g,
            x3 - x0 + (h * x3), y3 - y0 + (h * y3), h,
            x0, y0, 1);
    }
}
