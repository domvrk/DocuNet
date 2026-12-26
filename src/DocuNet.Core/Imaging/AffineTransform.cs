namespace DocuNet.Core.Imaging;

/// <summary>
/// A 2-D affine transform (a 2×3 matrix) mapping a point (x, y) to
/// (<c>x·M11 + y·M21 + Tx</c>, <c>x·M12 + y·M22 + Ty</c>), the row-vector convention of
/// <see cref="System.Numerics.Matrix3x2"/>. Used by
/// <see cref="RasterImage.Transform(AffineTransform, int, int, ResizeFilter, RgbaColor?)"/>.
/// </summary>
/// <remarks>
/// Coordinates are image coordinates: x grows to the right, y grows downward, and pixel (i, j) covers the unit square
/// <c>[i, i + 1) × [j, j + 1)</c>, so its center is (<c>i + 0.5</c>, <c>j + 0.5</c>). In this y-down space a positive
/// rotation angle turns the image clockwise on screen. Note that <c>default(AffineTransform)</c> is the all-zero
/// (singular) matrix; use <see cref="Identity"/> for the identity.
/// </remarks>
/// <param name="M11">The x scale / rotation component: the weight of x in the new x.</param>
/// <param name="M12">The weight of x in the new y.</param>
/// <param name="M21">The weight of y in the new x.</param>
/// <param name="M22">The y scale / rotation component: the weight of y in the new y.</param>
/// <param name="Tx">The horizontal translation.</param>
/// <param name="Ty">The vertical translation.</param>
public readonly record struct AffineTransform(double M11, double M12, double M21, double M22, double Tx, double Ty)
{
    /// <summary>The identity transform (every point maps to itself).</summary>
    public static AffineTransform Identity => new(1, 0, 0, 1, 0, 0);

    /// <summary>True when every component is a finite number (neither NaN nor infinite).</summary>
    public bool IsFinite =>
        double.IsFinite(M11) && double.IsFinite(M12) && double.IsFinite(M21) && double.IsFinite(M22) && double.IsFinite(Tx) && double.IsFinite(Ty);

    /// <summary>A translation by (<paramref name="dx"/>, <paramref name="dy"/>).</summary>
    public static AffineTransform CreateTranslation(double dx, double dy) => new(1, 0, 0, 1, dx, dy);

    /// <summary>A scale by <paramref name="scaleX"/> horizontally and <paramref name="scaleY"/> vertically about the origin.</summary>
    public static AffineTransform CreateScale(double scaleX, double scaleY) => new(scaleX, 0, 0, scaleY, 0, 0);

    /// <summary>A uniform scale by <paramref name="scale"/> about the origin.</summary>
    public static AffineTransform CreateScale(double scale) => CreateScale(scale, scale);

    /// <summary>
    /// A rotation by <paramref name="degrees"/> clockwise (on screen, where y grows downward) about
    /// (<paramref name="centerX"/>, <paramref name="centerY"/>).
    /// </summary>
    /// <remarks>
    /// Exact quarter turns use exact sines and cosines (0, ±1), so a 90° rotation maps whole-pixel coordinates to
    /// whole-pixel coordinates without rounding error.
    /// </remarks>
    /// <param name="degrees">The clockwise angle in degrees.</param>
    /// <param name="centerX">The x coordinate of the fixed point.</param>
    /// <param name="centerY">The y coordinate of the fixed point.</param>
    public static AffineTransform CreateRotation(double degrees, double centerX = 0, double centerY = 0)
    {
        (double sin, double cos) = SinCosDegrees(degrees);

        // x' = cx + (x - cx)·cos - (y - cy)·sin ; y' = cy + (x - cx)·sin + (y - cy)·cos
        return new AffineTransform(
            cos,
            sin,
            -sin,
            cos,
            centerX - (centerX * cos) + (centerY * sin),
            centerY - (centerX * sin) - (centerY * cos));
    }

    /// <summary>
    /// A shear about the origin: x' = x + y·tan(<paramref name="degreesX"/>) and y' = y + x·tan(<paramref name="degreesY"/>)
    /// (the convention of <see cref="System.Numerics.Matrix3x2.CreateSkew(float, float)"/>, in degrees).
    /// </summary>
    /// <param name="degreesX">The angle by which vertical lines lean (positive leans their bottom to the right).</param>
    /// <param name="degreesY">The angle by which horizontal lines lean (positive leans their right end downward).</param>
    public static AffineTransform CreateSkew(double degreesX, double degreesY) =>
        new(1, Math.Tan(degreesY * Math.PI / 180.0), Math.Tan(degreesX * Math.PI / 180.0), 1, 0, 0);

    /// <summary>Returns the transform that applies this transform first, then <paramref name="next"/>.</summary>
    /// <param name="next">The transform applied second.</param>
    /// <returns>The composition.</returns>
    public AffineTransform Then(AffineTransform next) => new(
        (M11 * next.M11) + (M12 * next.M21),
        (M11 * next.M12) + (M12 * next.M22),
        (M21 * next.M11) + (M22 * next.M21),
        (M21 * next.M12) + (M22 * next.M22),
        (Tx * next.M11) + (Ty * next.M21) + next.Tx,
        (Tx * next.M12) + (Ty * next.M22) + next.Ty);

    /// <summary>Maps the point (<paramref name="x"/>, <paramref name="y"/>).</summary>
    /// <returns>The transformed point.</returns>
    public (double X, double Y) TransformPoint(double x, double y) =>
        ((x * M11) + (y * M21) + Tx, (x * M12) + (y * M22) + Ty);

    /// <summary>Computes the inverse transform.</summary>
    /// <remarks>
    /// The linear part is scaled so its largest entry has magnitude 1 before the determinant is formed, so uniformly
    /// tiny or huge transforms invert without underflow or overflow.
    /// </remarks>
    /// <param name="inverse">The inverse, or <see cref="Identity"/> when there is none.</param>
    /// <returns>
    /// False when the transform is not invertible: a component is not finite, or the determinant is zero or negligible
    /// relative to its terms (the matrix collapses the plane onto a line or a point).
    /// </returns>
    public bool TryInvert(out AffineTransform inverse)
    {
        inverse = Identity;
        if (!IsFinite)
        {
            return false;
        }

        // Scale the linear part so its largest entry has magnitude 1 before forming the determinant, so uniformly tiny
        // or huge matrices (a scale by 1e-200 or 1e200) invert without underflow or overflow: A⁻¹ = (A / s)⁻¹ / s.
        double scale = Math.Max(Math.Max(Math.Abs(M11), Math.Abs(M12)), Math.Max(Math.Abs(M21), Math.Abs(M22)));
        if (scale <= 0)
        {
            return false;
        }

        double n11 = M11 / scale;
        double n12 = M12 / scale;
        double n21 = M21 / scale;
        double n22 = M22 / scale;
        double a = n11 * n22;
        double b = n12 * n21;
        double det = a - b;
        if (Math.Abs(det) <= 1e-12 * Math.Max(Math.Abs(a), Math.Abs(b)))
        {
            return false;
        }

        double i11 = n22 / det / scale;
        double i12 = -n12 / det / scale;
        double i21 = -n21 / det / scale;
        double i22 = n11 / det / scale;
        var result = new AffineTransform(
            i11,
            i12,
            i21,
            i22,
            -((Tx * i11) + (Ty * i21)),
            -((Tx * i12) + (Ty * i22)));
        if (!result.IsFinite)
        {
            return false;
        }

        inverse = result;
        return true;
    }

    /// <summary>The sine and cosine of an angle in degrees, exact for multiples of 90°.</summary>
    internal static (double Sin, double Cos) SinCosDegrees(double degrees)
    {
        double normalized = degrees % 360.0;
        if (normalized < 0)
        {
            normalized += 360.0;
        }

        return normalized switch
        {
            0.0 => (0.0, 1.0),
            90.0 => (1.0, 0.0),
            180.0 => (0.0, -1.0),
            270.0 => (-1.0, 0.0),
            _ => Math.SinCos(normalized * Math.PI / 180.0),
        };
    }
}
