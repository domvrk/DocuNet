using DocuNet.Core.Imaging;

namespace DocuNet.Pdf.Rendering;

/// <summary>
/// A PDF transformation matrix <c>[a b c d e f]</c> (§8.3.4): a point <c>(x, y)</c> maps to
/// <c>(a·x + c·y + e, b·x + d·y + f)</c>. Wraps <see cref="AffineTransform"/> (same row-vector convention)
/// with PDF-specific metrics and helpers.
/// </summary>
internal readonly record struct PdfMatrix
{
    private readonly AffineTransform _transform;

    /// <summary>Creates a PDF transformation matrix from its six coefficients.</summary>
    public PdfMatrix(double a, double b, double c, double d, double e, double f) =>
        _transform = new AffineTransform(a, b, c, d, e, f);

    private PdfMatrix(AffineTransform transform) => _transform = transform;

    public double A => _transform.M11;

    public double B => _transform.M12;

    public double C => _transform.M21;

    public double D => _transform.M22;

    public double E => _transform.Tx;

    public double F => _transform.Ty;

    /// <summary>The identity transformation.</summary>
    public static PdfMatrix Identity { get; } = new(AffineTransform.Identity);

    /// <summary>A translation by <c>(tx, ty)</c>.</summary>
    public static PdfMatrix Translation(double tx, double ty) => new(AffineTransform.CreateTranslation(tx, ty));

    /// <summary>A scaling by <c>(sx, sy)</c>.</summary>
    public static PdfMatrix Scaling(double sx, double sy) => new(AffineTransform.CreateScale(sx, sy));

    /// <summary>The determinant <c>a·d − b·c</c> (the signed area scale factor).</summary>
    public double Determinant => (A * D) - (B * C);

    /// <summary>True when every coefficient is a finite number.</summary>
    public bool IsFinite => _transform.IsFinite;

    /// <summary>
    /// The largest factor by which the matrix stretches a vector (its largest singular value). Used to turn a
    /// device-space tolerance into a user-space one.
    /// </summary>
    public double MaxScale
    {
        get
        {
            // Singular values of the 2x2 part: sqrt of the eigenvalues of MᵀM.
            double p = (A * A) + (B * B);
            double q = (C * C) + (D * D);
            double r = (A * C) + (B * D);
            double half = (p + q) / 2;
            double root = Math.Sqrt(Math.Max(0, (((p - q) / 2) * ((p - q) / 2)) + (r * r)));
            return Math.Sqrt(half + root);
        }
    }

    /// <summary>The smallest factor by which the matrix stretches a vector (its smallest singular value).</summary>
    public double MinScale
    {
        get
        {
            double max = MaxScale;
            return max > 0 ? Math.Abs(Determinant) / max : 0;
        }
    }

    /// <summary>Returns <c>this × other</c>: apply this matrix first, then <paramref name="other"/>.</summary>
    public PdfMatrix Multiply(PdfMatrix other) => new(_transform.Then(other._transform));

    /// <summary>Transforms a point.</summary>
    public (double X, double Y) Apply(double x, double y) => _transform.TransformPoint(x, y);

    /// <summary>Transforms a vector (ignores the translation).</summary>
    public (double X, double Y) ApplyVector(double x, double y) => ((A * x) + (C * y), (B * x) + (D * y));

    /// <summary>Inverts the matrix; false (and the identity) for a singular or non-finite matrix.</summary>
    public bool TryInvert(out PdfMatrix inverse)
    {
        double det = Determinant;
        if (!double.IsFinite(det) || Math.Abs(det) < 1e-12)
        {
            inverse = Identity;
            return false;
        }

        inverse = new PdfMatrix(
            D / det,
            -B / det,
            -C / det,
            A / det,
            ((C * F) - (D * E)) / det,
            ((B * E) - (A * F)) / det);
        return inverse.IsFinite;
    }

    /// <summary>Reads a 6-number array such as a form's <c>/Matrix</c>; false when it is not one.</summary>
    public static bool TryFromArray(double[] values, out PdfMatrix matrix)
    {
        if (values.Length == 6)
        {
            matrix = new PdfMatrix(values[0], values[1], values[2], values[3], values[4], values[5]);
            return matrix.IsFinite;
        }

        matrix = Identity;
        return false;
    }
}
