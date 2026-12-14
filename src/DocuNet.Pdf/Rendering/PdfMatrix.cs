namespace DocuNet.Pdf.Rendering;

/// <summary>
/// A PDF transformation matrix <c>[a b c d e f]</c> (§8.3.4): a point <c>(x, y)</c> maps to
/// <c>(a·x + c·y + e, b·x + d·y + f)</c>.
/// </summary>
internal readonly record struct PdfMatrix(double A, double B, double C, double D, double E, double F)
{
    /// <summary>The identity transformation.</summary>
    public static PdfMatrix Identity { get; } = new(1, 0, 0, 1, 0, 0);

    /// <summary>A translation by <c>(tx, ty)</c>.</summary>
    public static PdfMatrix Translation(double tx, double ty) => new(1, 0, 0, 1, tx, ty);

    /// <summary>A scaling by <c>(sx, sy)</c>.</summary>
    public static PdfMatrix Scaling(double sx, double sy) => new(sx, 0, 0, sy, 0, 0);

    /// <summary>The determinant <c>a·d − b·c</c> (the signed area scale factor).</summary>
    public double Determinant => (A * D) - (B * C);

    /// <summary>True when every coefficient is a finite number.</summary>
    public bool IsFinite =>
        double.IsFinite(A) && double.IsFinite(B) && double.IsFinite(C) && double.IsFinite(D) && double.IsFinite(E) && double.IsFinite(F);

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
    public PdfMatrix Multiply(PdfMatrix other) => new(
        (A * other.A) + (B * other.C),
        (A * other.B) + (B * other.D),
        (C * other.A) + (D * other.C),
        (C * other.B) + (D * other.D),
        (E * other.A) + (F * other.C) + other.E,
        (E * other.B) + (F * other.D) + other.F);

    /// <summary>Transforms a point.</summary>
    public (double X, double Y) Apply(double x, double y) => ((A * x) + (C * y) + E, (B * x) + (D * y) + F);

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
