namespace DocuNet.Core.Imaging;

/// <summary>
/// A 5 × 4 color transformation: a 4 × 4 linear map of the RGBA channels plus a translation, applied by
/// <see cref="RasterImage.ApplyColorMatrix"/> to every pixel with channels scaled to <c>[0, 1]</c>.
/// </summary>
/// <remarks>
/// <para>
/// The matrix uses the row-vector convention: the result is <c>[R G B A 1] × M</c>, so <c>Mij</c> is the weight of input
/// channel i (1 = R, 2 = G, 3 = B, 4 = A, 5 = the constant 1) in output channel j (1 = R, 2 = G, 3 = B, 4 = A):
/// </para>
/// <code>
/// R' = R·M11 + G·M21 + B·M31 + A·M41 + M51
/// G' = R·M12 + G·M22 + B·M32 + A·M42 + M52
/// B' = R·M13 + G·M23 + B·M33 + A·M43 + M53
/// A' = R·M14 + G·M24 + B·M34 + A·M44 + M54
/// </code>
/// <para>
/// Matrices compose with <see cref="Then"/> (or <c>*</c>): <c>a.Then(b)</c> applies <c>a</c> first, then <c>b</c>, with
/// no clamping in between (results are clamped to <c>[0, 1]</c> only when written to pixels). The default value is the
/// all-zero matrix, not <see cref="Identity"/>.
/// </para>
/// </remarks>
/// <param name="M11">Weight of input R in output R.</param>
/// <param name="M12">Weight of input R in output G.</param>
/// <param name="M13">Weight of input R in output B.</param>
/// <param name="M14">Weight of input R in output A.</param>
/// <param name="M21">Weight of input G in output R.</param>
/// <param name="M22">Weight of input G in output G.</param>
/// <param name="M23">Weight of input G in output B.</param>
/// <param name="M24">Weight of input G in output A.</param>
/// <param name="M31">Weight of input B in output R.</param>
/// <param name="M32">Weight of input B in output G.</param>
/// <param name="M33">Weight of input B in output B.</param>
/// <param name="M34">Weight of input B in output A.</param>
/// <param name="M41">Weight of input A in output R.</param>
/// <param name="M42">Weight of input A in output G.</param>
/// <param name="M43">Weight of input A in output B.</param>
/// <param name="M44">Weight of input A in output A.</param>
/// <param name="M51">Translation added to output R.</param>
/// <param name="M52">Translation added to output G.</param>
/// <param name="M53">Translation added to output B.</param>
/// <param name="M54">Translation added to output A.</param>
public readonly record struct ColorMatrix(
    double M11, double M12, double M13, double M14,
    double M21, double M22, double M23, double M24,
    double M31, double M32, double M33, double M34,
    double M41, double M42, double M43, double M44,
    double M51, double M52, double M53, double M54)
{
    /// <summary>BT.709 luma weights (also the weights of <see cref="CreateSaturation"/>).</summary>
    private const double Bt709R = 0.2126;
    private const double Bt709G = 0.7152;
    private const double Bt709B = 0.0722;

    /// <summary>The matrix that leaves every color unchanged.</summary>
    public static ColorMatrix Identity { get; } = new(
        1, 0, 0, 0,
        0, 1, 0, 0,
        0, 0, 1, 0,
        0, 0, 0, 1,
        0, 0, 0, 0);

    /// <summary>True when every entry is a finite number (neither NaN nor infinite).</summary>
    public bool IsFinite =>
        double.IsFinite(M11) && double.IsFinite(M12) && double.IsFinite(M13) && double.IsFinite(M14) &&
        double.IsFinite(M21) && double.IsFinite(M22) && double.IsFinite(M23) && double.IsFinite(M24) &&
        double.IsFinite(M31) && double.IsFinite(M32) && double.IsFinite(M33) && double.IsFinite(M34) &&
        double.IsFinite(M41) && double.IsFinite(M42) && double.IsFinite(M43) && double.IsFinite(M44) &&
        double.IsFinite(M51) && double.IsFinite(M52) && double.IsFinite(M53) && double.IsFinite(M54);

    /// <summary>Returns the matrix that applies this one first and then <paramref name="next"/> (the product <c>this × next</c>).</summary>
    /// <param name="next">The matrix to apply second.</param>
    /// <returns>The composed matrix.</returns>
    public ColorMatrix Then(ColorMatrix next) => this * next;

    /// <summary>
    /// Composes two matrices: the result applies <paramref name="first"/> and then <paramref name="second"/>, so
    /// <c>first * second</c> equals <c>first.Then(second)</c>. Composition is associative but not commutative.
    /// </summary>
    /// <param name="first">The matrix applied first.</param>
    /// <param name="second">The matrix applied second.</param>
    /// <returns>The composed matrix.</returns>
    public static ColorMatrix operator *(ColorMatrix first, ColorMatrix second)
    {
        ColorMatrix a = first;
        ColorMatrix b = second;

        // [v 1] × A gives [v' 1] (A extended to 5 × 5 with the column (0, 0, 0, 0, 1)); then × B. Row 5 of the product
        // carries A's translation through B and adds B's own.
        return new ColorMatrix(
            (a.M11 * b.M11) + (a.M12 * b.M21) + (a.M13 * b.M31) + (a.M14 * b.M41),
            (a.M11 * b.M12) + (a.M12 * b.M22) + (a.M13 * b.M32) + (a.M14 * b.M42),
            (a.M11 * b.M13) + (a.M12 * b.M23) + (a.M13 * b.M33) + (a.M14 * b.M43),
            (a.M11 * b.M14) + (a.M12 * b.M24) + (a.M13 * b.M34) + (a.M14 * b.M44),
            (a.M21 * b.M11) + (a.M22 * b.M21) + (a.M23 * b.M31) + (a.M24 * b.M41),
            (a.M21 * b.M12) + (a.M22 * b.M22) + (a.M23 * b.M32) + (a.M24 * b.M42),
            (a.M21 * b.M13) + (a.M22 * b.M23) + (a.M23 * b.M33) + (a.M24 * b.M43),
            (a.M21 * b.M14) + (a.M22 * b.M24) + (a.M23 * b.M34) + (a.M24 * b.M44),
            (a.M31 * b.M11) + (a.M32 * b.M21) + (a.M33 * b.M31) + (a.M34 * b.M41),
            (a.M31 * b.M12) + (a.M32 * b.M22) + (a.M33 * b.M32) + (a.M34 * b.M42),
            (a.M31 * b.M13) + (a.M32 * b.M23) + (a.M33 * b.M33) + (a.M34 * b.M43),
            (a.M31 * b.M14) + (a.M32 * b.M24) + (a.M33 * b.M34) + (a.M34 * b.M44),
            (a.M41 * b.M11) + (a.M42 * b.M21) + (a.M43 * b.M31) + (a.M44 * b.M41),
            (a.M41 * b.M12) + (a.M42 * b.M22) + (a.M43 * b.M32) + (a.M44 * b.M42),
            (a.M41 * b.M13) + (a.M42 * b.M23) + (a.M43 * b.M33) + (a.M44 * b.M43),
            (a.M41 * b.M14) + (a.M42 * b.M24) + (a.M43 * b.M34) + (a.M44 * b.M44),
            (a.M51 * b.M11) + (a.M52 * b.M21) + (a.M53 * b.M31) + (a.M54 * b.M41) + b.M51,
            (a.M51 * b.M12) + (a.M52 * b.M22) + (a.M53 * b.M32) + (a.M54 * b.M42) + b.M52,
            (a.M51 * b.M13) + (a.M52 * b.M23) + (a.M53 * b.M33) + (a.M54 * b.M43) + b.M53,
            (a.M51 * b.M14) + (a.M52 * b.M24) + (a.M53 * b.M34) + (a.M54 * b.M44) + b.M54);
    }

    /// <summary>Scales R, G and B by <paramref name="amount"/>: 1 leaves colors unchanged, 0 gives black, 2 doubles them.</summary>
    /// <param name="amount">The factor (finite, at least 0).</param>
    /// <returns>The brightness matrix.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="amount"/> is negative, NaN or infinite.</exception>
    public static ColorMatrix CreateBrightness(double amount)
    {
        ThrowIfNotFiniteNonNegative(amount, nameof(amount));
        return Diagonal(amount, amount, amount, 1);
    }

    /// <summary>
    /// Scales the distance of R, G and B from mid-gray (0.5) by <paramref name="amount"/>: <c>c' = (c − 0.5) × amount + 0.5</c>.
    /// 1 leaves colors unchanged and 0 gives uniform 50 % gray.
    /// </summary>
    /// <param name="amount">The factor (finite, at least 0).</param>
    /// <returns>The contrast matrix.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="amount"/> is negative, NaN or infinite.</exception>
    public static ColorMatrix CreateContrast(double amount)
    {
        ThrowIfNotFiniteNonNegative(amount, nameof(amount));
        double offset = 0.5 * (1 - amount);
        return Diagonal(amount, amount, amount, 1) with { M51 = offset, M52 = offset, M53 = offset };
    }

    /// <summary>
    /// Interpolates (or extrapolates) between the BT.709 gray of each color and the color itself:
    /// 1 leaves colors unchanged, 0 gives <see cref="CreateGrayscale"/> with <see cref="GrayscaleMode.Bt709"/>, and values above 1 oversaturate.
    /// </summary>
    /// <param name="amount">The saturation factor (finite, at least 0).</param>
    /// <returns>The saturation matrix.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="amount"/> is negative, NaN or infinite.</exception>
    public static ColorMatrix CreateSaturation(double amount)
    {
        ThrowIfNotFiniteNonNegative(amount, nameof(amount));
        double inverse = 1 - amount;
        double r = Bt709R * inverse;
        double g = Bt709G * inverse;
        double b = Bt709B * inverse;
        return new ColorMatrix(
            r + amount, r, r, 0,
            g, g + amount, g, 0,
            b, b, b + amount, 0,
            0, 0, 0, 1,
            0, 0, 0, 0);
    }

    /// <summary>
    /// Rotates the hue of every color by <paramref name="degrees"/> around the gray axis, keeping its luminance (approximately,
    /// as the SVG/CSS <c>hue-rotate</c> filter does). Grays are left unchanged; 0 and multiples of 360 give <see cref="Identity"/> exactly.
    /// </summary>
    /// <param name="degrees">The rotation in degrees (finite; any value, taken modulo 360).</param>
    /// <returns>The hue rotation matrix.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="degrees"/> is NaN or infinite.</exception>
    public static ColorMatrix CreateHue(double degrees)
    {
        if (!double.IsFinite(degrees))
        {
            throw new ArgumentOutOfRangeException(nameof(degrees), degrees, "The angle must be a finite number.");
        }

        double normalized = degrees % 360.0;
        if (normalized is 0.0)
        {
            return Identity;
        }

        (double sin, double cos) = AffineTransform.SinCosDegrees(normalized);

        // The SVG 1.1 feColorMatrix hueRotate matrix (luminance weights 0.213, 0.715, 0.072); rows here are columns there.
        return new ColorMatrix(
            0.213 + (cos * 0.787) - (sin * 0.213),
            0.213 - (cos * 0.213) + (sin * 0.143),
            0.213 - (cos * 0.213) - (sin * 0.787),
            0,
            0.715 - (cos * 0.715) - (sin * 0.715),
            0.715 + (cos * 0.285) + (sin * 0.140),
            0.715 - (cos * 0.715) + (sin * 0.715),
            0,
            0.072 - (cos * 0.072) + (sin * 0.928),
            0.072 - (cos * 0.072) - (sin * 0.283),
            0.072 + (cos * 0.928) + (sin * 0.072),
            0,
            0, 0, 0, 1,
            0, 0, 0, 0);
    }

    /// <summary>
    /// Moves R, G and B towards black or white: 1 leaves colors unchanged, values below 1 scale them towards black
    /// (<c>c' = c × amount</c>, so 0 gives black), and values above 1 blend them towards white
    /// (<c>c' = c + (1 − c) × (amount − 1)</c>, so 2 and above give white).
    /// </summary>
    /// <param name="amount">The lightness (finite, at least 0; values above 2 act as 2).</param>
    /// <returns>The lightness matrix.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="amount"/> is negative, NaN or infinite.</exception>
    public static ColorMatrix CreateLightness(double amount)
    {
        ThrowIfNotFiniteNonNegative(amount, nameof(amount));
        if (amount <= 1)
        {
            return Diagonal(amount, amount, amount, 1);
        }

        double toWhite = Math.Min(amount, 2.0) - 1;
        double scale = 1 - toWhite;
        return Diagonal(scale, scale, scale, 1) with { M51 = toWhite, M52 = toWhite, M53 = toWhite };
    }

    /// <summary>Replaces R, G and B with the luma of the color, weighted per <paramref name="mode"/>. Alpha is unchanged.</summary>
    /// <param name="mode">The luma weights.</param>
    /// <returns>The grayscale matrix.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode"/> is not a defined <see cref="GrayscaleMode"/>.</exception>
    public static ColorMatrix CreateGrayscale(GrayscaleMode mode = GrayscaleMode.Bt709)
    {
        (double r, double g, double b) = mode switch
        {
            GrayscaleMode.Bt709 => (Bt709R, Bt709G, Bt709B),
            GrayscaleMode.Bt601 => (0.299, 0.587, 0.114),
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "The value is not a defined GrayscaleMode."),
        };

        return new ColorMatrix(
            r, r, r, 0,
            g, g, g, 0,
            b, b, b, 0,
            0, 0, 0, 1,
            0, 0, 0, 0);
    }

    /// <summary>
    /// Blends each color with its sepia tone (the SVG/CSS <c>sepia</c> filter): 0 leaves colors unchanged and 1 gives
    /// full sepia. Alpha is unchanged.
    /// </summary>
    /// <param name="amount">The strength, from 0 to 1.</param>
    /// <returns>The sepia matrix.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="amount"/> is not a finite number from 0 to 1.</exception>
    public static ColorMatrix CreateSepia(double amount = 1.0)
    {
        ThrowIfNotUnitInterval(amount, nameof(amount));
        double keep = 1 - amount;
        return new ColorMatrix(
            keep + (amount * 0.393), amount * 0.349, amount * 0.272, 0,
            amount * 0.769, keep + (amount * 0.686), amount * 0.534, 0,
            amount * 0.189, amount * 0.168, keep + (amount * 0.131), 0,
            0, 0, 0, 1,
            0, 0, 0, 0);
    }

    /// <summary>Inverts R, G and B (<c>c' = 1 − c</c>), leaving alpha unchanged. Applying it twice gives <see cref="Identity"/>.</summary>
    /// <returns>The inversion matrix.</returns>
    public static ColorMatrix CreateInvert() => Diagonal(-1, -1, -1, 1) with { M51 = 1, M52 = 1, M53 = 1 };

    /// <summary>Scales alpha by <paramref name="amount"/>: 1 leaves it unchanged, 0 makes every pixel fully transparent.</summary>
    /// <param name="amount">The opacity, from 0 to 1.</param>
    /// <returns>The opacity matrix.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="amount"/> is not a finite number from 0 to 1.</exception>
    public static ColorMatrix CreateOpacity(double amount)
    {
        ThrowIfNotUnitInterval(amount, nameof(amount));
        return Diagonal(1, 1, 1, amount);
    }

    private static ColorMatrix Diagonal(double r, double g, double b, double a) => new(
        r, 0, 0, 0,
        0, g, 0, 0,
        0, 0, b, 0,
        0, 0, 0, a,
        0, 0, 0, 0);

    private static void ThrowIfNotFiniteNonNegative(double value, string paramName)
    {
        if (!double.IsFinite(value) || value < 0)
        {
            throw new ArgumentOutOfRangeException(paramName, value, "The value must be a finite number of at least zero.");
        }
    }

    private static void ThrowIfNotUnitInterval(double value, string paramName)
    {
        if (!double.IsFinite(value) || value < 0 || value > 1)
        {
            throw new ArgumentOutOfRangeException(paramName, value, "The value must be a finite number from 0 to 1.");
        }
    }
}
