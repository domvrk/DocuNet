namespace DocuNet.Core.Imaging;

/// <summary>
/// Conversions between gamma-encoded sRGB colors (<see cref="RgbaColor"/>, <see cref="Rgba64Color"/>) and the color
/// spaces <see cref="LinearRgbColor"/>, <see cref="HslColor"/>, <see cref="HsvColor"/>, <see cref="CmykColor"/>,
/// <see cref="CieXyzColor"/>, <see cref="CieLabColor"/>, <see cref="CieLchColor"/> and <see cref="YCbCrColor"/>, plus the
/// CIE color differences <see cref="DeltaE76"/> and <see cref="DeltaE2000(CieLabColor, CieLabColor)"/>.
/// </summary>
/// <remarks>
/// <para>
/// 8-bit channels are read as <c>v / 255</c> and 16-bit channels as <c>v / 65535</c>. Converting back clamps each
/// channel to <c>[0, 1]</c> (colors outside the sRGB gamut are clipped per channel; NaN becomes 0) and rounds half up to
/// the target precision. Alpha is not part of any color space: the conversions to sRGB take it as an argument (opaque by
/// default) and the conversions from sRGB ignore it (they do not composite).
/// </para>
/// <para>
/// The sRGB transfer function and primaries follow IEC 61966-2-1: <c>linear = c / 12.92</c> for <c>c ≤ 0.04045</c>,
/// otherwise <c>((c + 0.055) / 1.055)^2.4</c>; linear RGB maps to XYZ (D65, <c>Y = 1</c> for white) with the matrix
/// <c>[0.4124564 0.3575761 0.1804375; 0.2126729 0.7151522 0.0721750; 0.0193339 0.1191920 0.9503041]</c> and back with
/// its exact inverse. CIE L*a*b* (CIE 1976) is relative to <see cref="CieXyzColor.D65White"/> (taken as the matrix's row sums, so
/// sRGB white is exactly <c>L* = 100, a* = b* = 0</c>) with the CIE constants
/// ε = 216/24389 and κ = 24389/27. All conversions are pure functions of their arguments and allocate nothing.
/// </para>
/// </remarks>
public static class ColorSpaceConverter
{
    private const double Epsilon = 216.0 / 24389.0;
    private const double Kappa = 24389.0 / 27.0;

    // BT.601 luma weights and the derived JFIF chroma scales 2(1 − Kb) = 1.772 and 2(1 − Kr) = 1.402.
    private const double Kr = 0.299;
    private const double Kg = 0.587;
    private const double Kb = 0.114;
    private const double CbScale = 2 * (1 - Kb);
    private const double CrScale = 2 * (1 - Kr);

    // IEC 61966-2-1 linear sRGB → XYZ (D65).
    private const double M11 = 0.4124564, M12 = 0.3575761, M13 = 0.1804375;
    private const double M21 = 0.2126729, M22 = 0.7151522, M23 = 0.0721750;
    private const double M31 = 0.0193339, M32 = 0.1191920, M33 = 0.9503041;

    /// <summary>
    /// The Lab reference white: <see cref="CieXyzColor.D65White"/> as the sRGB matrix itself maps white (its row sums,
    /// which differ from the rounded constants by up to 1e-7), so sRGB white and grays are exactly neutral in Lab and LCh.
    /// </summary>
    private static readonly CieXyzColor LabWhite = new(M11 + M12 + M13, M21 + M22 + M23, M31 + M32 + M33);

    /// <summary>The exact inverse of the XYZ matrix (row-major), so that RGB → XYZ → RGB round trips to rounding error.</summary>
    private static readonly double[] InverseMatrix = Invert3x3(M11, M12, M13, M21, M22, M23, M31, M32, M33);

    // ------------------------------------------------------------------ sRGB transfer function


    /// <summary>Decodes one gamma-encoded sRGB channel in <c>[0, 1]</c> to linear light (IEC 61966-2-1).</summary>
    /// <param name="value">The encoded value (not clamped; negative values are mirrored).</param>
    /// <returns>The linear value.</returns>
    public static double SrgbToLinear(double value)
    {
        double magnitude = Math.Abs(value);
        double linear = magnitude <= 0.04045 ? magnitude / 12.92 : Math.Pow((magnitude + 0.055) / 1.055, 2.4);
        return value < 0 ? -linear : linear;
    }

    /// <summary>Encodes one linear-light channel with the sRGB transfer function (IEC 61966-2-1).</summary>
    /// <param name="value">The linear value (not clamped; negative values are mirrored).</param>
    /// <returns>The gamma-encoded value.</returns>
    public static double LinearToSrgb(double value)
    {
        double magnitude = Math.Abs(value);
        double encoded = magnitude <= 0.0031308 ? magnitude * 12.92 : (1.055 * Math.Pow(magnitude, 1.0 / 2.4)) - 0.055;
        return value < 0 ? -encoded : encoded;
    }

    // ------------------------------------------------------------------ From sRGB and between color spaces

    /// <summary>Converts an sRGB color to linear RGB.</summary>
    public static LinearRgbColor ToLinearRgb(RgbaColor color) => LinearFromUnit(Unit(color.R), Unit(color.G), Unit(color.B));

    /// <summary>Converts a 16-bit sRGB color to linear RGB.</summary>
    public static LinearRgbColor ToLinearRgb(Rgba64Color color) => LinearFromUnit(Unit(color.R), Unit(color.G), Unit(color.B));

    /// <summary>Converts CIE XYZ (D65) to linear RGB (may be outside <c>[0, 1]</c> for out-of-gamut colors).</summary>
    public static LinearRgbColor ToLinearRgb(CieXyzColor xyz)
    {
        double[] m = InverseMatrix;
        return new LinearRgbColor(
            (m[0] * xyz.X) + (m[1] * xyz.Y) + (m[2] * xyz.Z),
            (m[3] * xyz.X) + (m[4] * xyz.Y) + (m[5] * xyz.Z),
            (m[6] * xyz.X) + (m[7] * xyz.Y) + (m[8] * xyz.Z));
    }

    /// <summary>Converts an sRGB color to HSL.</summary>
    public static HslColor ToHsl(RgbaColor color) => HslFromUnit(Unit(color.R), Unit(color.G), Unit(color.B));

    /// <summary>Converts a 16-bit sRGB color to HSL.</summary>
    public static HslColor ToHsl(Rgba64Color color) => HslFromUnit(Unit(color.R), Unit(color.G), Unit(color.B));

    /// <summary>Converts an sRGB color to HSV.</summary>
    public static HsvColor ToHsv(RgbaColor color) => HsvFromUnit(Unit(color.R), Unit(color.G), Unit(color.B));

    /// <summary>Converts a 16-bit sRGB color to HSV.</summary>
    public static HsvColor ToHsv(Rgba64Color color) => HsvFromUnit(Unit(color.R), Unit(color.G), Unit(color.B));

    /// <summary>Converts an sRGB color to device CMYK (see <see cref="CmykColor"/>).</summary>
    public static CmykColor ToCmyk(RgbaColor color) => CmykFromUnit(Unit(color.R), Unit(color.G), Unit(color.B));

    /// <summary>Converts a 16-bit sRGB color to device CMYK (see <see cref="CmykColor"/>).</summary>
    public static CmykColor ToCmyk(Rgba64Color color) => CmykFromUnit(Unit(color.R), Unit(color.G), Unit(color.B));

    /// <summary>Converts an sRGB color to CIE XYZ (D65).</summary>
    public static CieXyzColor ToCieXyz(RgbaColor color) => ToCieXyz(ToLinearRgb(color));

    /// <summary>Converts a 16-bit sRGB color to CIE XYZ (D65).</summary>
    public static CieXyzColor ToCieXyz(Rgba64Color color) => ToCieXyz(ToLinearRgb(color));

    /// <summary>Converts linear RGB to CIE XYZ (D65) with the IEC 61966-2-1 matrix.</summary>
    public static CieXyzColor ToCieXyz(LinearRgbColor color) => new(
        (M11 * color.R) + (M12 * color.G) + (M13 * color.B),
        (M21 * color.R) + (M22 * color.G) + (M23 * color.B),
        (M31 * color.R) + (M32 * color.G) + (M33 * color.B));

    /// <summary>Converts CIE L*a*b* (D65) to CIE XYZ.</summary>
    public static CieXyzColor ToCieXyz(CieLabColor lab)
    {
        double fy = (lab.L + 16) / 116.0;
        double fx = fy + (lab.A / 500.0);
        double fz = fy - (lab.B / 200.0);
        double fx3 = fx * fx * fx;
        double fz3 = fz * fz * fz;
        double xr = fx3 > Epsilon ? fx3 : ((116 * fx) - 16) / Kappa;
        double yr = lab.L > Kappa * Epsilon ? fy * fy * fy : lab.L / Kappa;
        double zr = fz3 > Epsilon ? fz3 : ((116 * fz) - 16) / Kappa;
        CieXyzColor white = LabWhite;
        return new CieXyzColor(xr * white.X, yr * white.Y, zr * white.Z);
    }

    /// <summary>Converts an sRGB color to CIE L*a*b* (D65).</summary>
    public static CieLabColor ToCieLab(RgbaColor color) => ToCieLab(ToCieXyz(color));

    /// <summary>Converts a 16-bit sRGB color to CIE L*a*b* (D65).</summary>
    public static CieLabColor ToCieLab(Rgba64Color color) => ToCieLab(ToCieXyz(color));

    /// <summary>Converts CIE XYZ to CIE L*a*b* relative to the D65 white of the sRGB matrix (see the type remarks).</summary>
    public static CieLabColor ToCieLab(CieXyzColor xyz)
    {
        CieXyzColor white = LabWhite;
        double fx = LabF(xyz.X / white.X);
        double fy = LabF(xyz.Y / white.Y);
        double fz = LabF(xyz.Z / white.Z);
        return new CieLabColor((116 * fy) - 16, 500 * (fx - fy), 200 * (fy - fz));
    }

    /// <summary>
    /// Converts cylindrical CIE LCh(ab) to CIE L*a*b*. A chroma of 0 or less is neutral (<c>a* = b* = 0</c>) whatever the
    /// hue, even NaN; any other hue is reduced modulo 360 first, so large finite angles keep their periodicity.
    /// </summary>
    public static CieLabColor ToCieLab(CieLchColor lch)
    {
        if (lch.C <= 0)
        {
            return new CieLabColor(lch.L, 0.0, 0.0);
        }

        double radians = NormalizeDegrees(lch.H) * (Math.PI / 180.0);
        return new CieLabColor(lch.L, lch.C * Math.Cos(radians), lch.C * Math.Sin(radians));
    }

    /// <summary>The chroma below which <see cref="ToCieLch(CieLabColor)"/> treats a color as neutral (<c>C = H = 0</c>).</summary>
    private const double AchromaticChroma = 1e-10;

    /// <summary>Converts an sRGB color to CIE LCh(ab) (D65).</summary>
    public static CieLchColor ToCieLch(RgbaColor color) => ToCieLch(ToCieLab(color));

    /// <summary>Converts a 16-bit sRGB color to CIE LCh(ab) (D65).</summary>
    public static CieLchColor ToCieLch(Rgba64Color color) => ToCieLch(ToCieLab(color));

    /// <summary>
    /// Converts CIE L*a*b* to its cylindrical form, with the hue in <c>[0, 360)</c>. A neutral color (chroma below
    /// <c>1e-10</c>, e.g. sRGB white or gray, whose a*/b* carry only floating-point residue) gives <c>C = 0, H = 0</c>.
    /// </summary>
    public static CieLchColor ToCieLch(CieLabColor lab)
    {
        double chroma = Math.Sqrt((lab.A * lab.A) + (lab.B * lab.B));
        if (chroma < AchromaticChroma)
        {
            return new CieLchColor(lab.L, 0.0, 0.0);
        }

        return new CieLchColor(lab.L, chroma, NormalizeDegrees(Math.Atan2(lab.B, lab.A) * (180.0 / Math.PI)));
    }

    /// <summary>Converts an sRGB color to full-range BT.601 (JFIF) Y′CbCr on the <c>[0, 255]</c> scale.</summary>
    public static YCbCrColor ToYCbCr(RgbaColor color) => YCbCrFromScaled(color.R, color.G, color.B);

    /// <summary>
    /// Converts a 16-bit sRGB color to full-range BT.601 (JFIF) Y′CbCr on the <c>[0, 255]</c> scale (channels placed on
    /// it as <c>v / 257</c>, keeping their fraction).
    /// </summary>
    public static YCbCrColor ToYCbCr(Rgba64Color color) => YCbCrFromScaled(color.R / 257.0, color.G / 257.0, color.B / 257.0);

    // ------------------------------------------------------------------ To 8-bit sRGB

    /// <summary>Converts linear RGB to an 8-bit sRGB color (clamped).</summary>
    /// <param name="color">The linear color.</param>
    /// <param name="alpha">The alpha of the result.</param>
    public static RgbaColor ToRgba(LinearRgbColor color, byte alpha = 255) =>
        FromUnit(LinearToSrgb(color.R), LinearToSrgb(color.G), LinearToSrgb(color.B), alpha);

    /// <summary>Converts HSL to an 8-bit sRGB color.</summary>
    /// <param name="color">The HSL color (hue reduced modulo 360, S and L clamped to <c>[0, 1]</c>).</param>
    /// <param name="alpha">The alpha of the result.</param>
    public static RgbaColor ToRgba(HslColor color, byte alpha = 255)
    {
        (double r, double g, double b) = HslToUnit(color);
        return FromUnit(r, g, b, alpha);
    }

    /// <summary>Converts HSV to an 8-bit sRGB color.</summary>
    /// <param name="color">The HSV color (hue reduced modulo 360, S and V clamped to <c>[0, 1]</c>).</param>
    /// <param name="alpha">The alpha of the result.</param>
    public static RgbaColor ToRgba(HsvColor color, byte alpha = 255)
    {
        (double r, double g, double b) = HsvToUnit(color);
        return FromUnit(r, g, b, alpha);
    }

    /// <summary>Converts device CMYK to an 8-bit sRGB color: <c>R = (1 − C)(1 − K)</c> and likewise G, B.</summary>
    /// <param name="color">The CMYK color (components clamped to <c>[0, 1]</c>).</param>
    /// <param name="alpha">The alpha of the result.</param>
    public static RgbaColor ToRgba(CmykColor color, byte alpha = 255)
    {
        (double r, double g, double b) = CmykToUnit(color);
        return FromUnit(r, g, b, alpha);
    }

    /// <summary>Converts CIE XYZ (D65) to an 8-bit sRGB color (clamped).</summary>
    /// <param name="xyz">The XYZ color.</param>
    /// <param name="alpha">The alpha of the result.</param>
    public static RgbaColor ToRgba(CieXyzColor xyz, byte alpha = 255) => ToRgba(ToLinearRgb(xyz), alpha);

    /// <summary>Converts CIE L*a*b* (D65) to an 8-bit sRGB color (clamped).</summary>
    /// <param name="lab">The L*a*b* color.</param>
    /// <param name="alpha">The alpha of the result.</param>
    public static RgbaColor ToRgba(CieLabColor lab, byte alpha = 255) => ToRgba(ToCieXyz(lab), alpha);

    /// <summary>Converts CIE LCh(ab) (D65) to an 8-bit sRGB color (clamped).</summary>
    /// <param name="lch">The LCh color.</param>
    /// <param name="alpha">The alpha of the result.</param>
    public static RgbaColor ToRgba(CieLchColor lch, byte alpha = 255) => ToRgba(ToCieLab(lch), alpha);

    /// <summary>Converts full-range BT.601 (JFIF) Y′CbCr to an 8-bit sRGB color (clamped).</summary>
    /// <param name="color">The Y′CbCr color, components on the <c>[0, 255]</c> scale.</param>
    /// <param name="alpha">The alpha of the result.</param>
    public static RgbaColor ToRgba(YCbCrColor color, byte alpha = 255)
    {
        (double r, double g, double b) = YCbCrToScaled(color);
        return FromUnit(r / 255.0, g / 255.0, b / 255.0, alpha);
    }

    // ------------------------------------------------------------------ To 16-bit sRGB

    /// <summary>Converts linear RGB to a 16-bit sRGB color (clamped).</summary>
    /// <param name="color">The linear color.</param>
    /// <param name="alpha">The alpha of the result.</param>
    public static Rgba64Color ToRgba64(LinearRgbColor color, ushort alpha = ushort.MaxValue) =>
        FromUnit64(LinearToSrgb(color.R), LinearToSrgb(color.G), LinearToSrgb(color.B), alpha);

    /// <summary>Converts HSL to a 16-bit sRGB color.</summary>
    /// <param name="color">The HSL color (hue reduced modulo 360, S and L clamped to <c>[0, 1]</c>).</param>
    /// <param name="alpha">The alpha of the result.</param>
    public static Rgba64Color ToRgba64(HslColor color, ushort alpha = ushort.MaxValue)
    {
        (double r, double g, double b) = HslToUnit(color);
        return FromUnit64(r, g, b, alpha);
    }

    /// <summary>Converts HSV to a 16-bit sRGB color.</summary>
    /// <param name="color">The HSV color (hue reduced modulo 360, S and V clamped to <c>[0, 1]</c>).</param>
    /// <param name="alpha">The alpha of the result.</param>
    public static Rgba64Color ToRgba64(HsvColor color, ushort alpha = ushort.MaxValue)
    {
        (double r, double g, double b) = HsvToUnit(color);
        return FromUnit64(r, g, b, alpha);
    }

    /// <summary>Converts device CMYK to a 16-bit sRGB color: <c>R = (1 − C)(1 − K)</c> and likewise G, B.</summary>
    /// <param name="color">The CMYK color (components clamped to <c>[0, 1]</c>).</param>
    /// <param name="alpha">The alpha of the result.</param>
    public static Rgba64Color ToRgba64(CmykColor color, ushort alpha = ushort.MaxValue)
    {
        (double r, double g, double b) = CmykToUnit(color);
        return FromUnit64(r, g, b, alpha);
    }

    /// <summary>Converts CIE XYZ (D65) to a 16-bit sRGB color (clamped).</summary>
    /// <param name="xyz">The XYZ color.</param>
    /// <param name="alpha">The alpha of the result.</param>
    public static Rgba64Color ToRgba64(CieXyzColor xyz, ushort alpha = ushort.MaxValue) => ToRgba64(ToLinearRgb(xyz), alpha);

    /// <summary>Converts CIE L*a*b* (D65) to a 16-bit sRGB color (clamped).</summary>
    /// <param name="lab">The L*a*b* color.</param>
    /// <param name="alpha">The alpha of the result.</param>
    public static Rgba64Color ToRgba64(CieLabColor lab, ushort alpha = ushort.MaxValue) => ToRgba64(ToCieXyz(lab), alpha);

    /// <summary>Converts CIE LCh(ab) (D65) to a 16-bit sRGB color (clamped).</summary>
    /// <param name="lch">The LCh color.</param>
    /// <param name="alpha">The alpha of the result.</param>
    public static Rgba64Color ToRgba64(CieLchColor lch, ushort alpha = ushort.MaxValue) => ToRgba64(ToCieLab(lch), alpha);

    /// <summary>Converts full-range BT.601 (JFIF) Y′CbCr to a 16-bit sRGB color (clamped).</summary>
    /// <param name="color">The Y′CbCr color, components on the <c>[0, 255]</c> scale.</param>
    /// <param name="alpha">The alpha of the result.</param>
    public static Rgba64Color ToRgba64(YCbCrColor color, ushort alpha = ushort.MaxValue)
    {
        (double r, double g, double b) = YCbCrToScaled(color);
        return FromUnit64(r / 255.0, g / 255.0, b / 255.0, alpha);
    }

    // ------------------------------------------------------------------ Color differences

    /// <summary>The CIE 1976 color difference ΔE*ab: the Euclidean distance between two L*a*b* colors.</summary>
    public static double DeltaE76(CieLabColor a, CieLabColor b)
    {
        double dl = a.L - b.L;
        double da = a.A - b.A;
        double db = a.B - b.B;
        return Math.Sqrt((dl * dl) + (da * da) + (db * db));
    }

    /// <summary>
    /// The CIEDE2000 color difference ΔE00 (CIE 142-2001) with the parametric factors <c>kL = kC = kH = 1</c>,
    /// implemented as in Sharma, Wu and Dalal, "The CIEDE2000 Color-Difference Formula: Implementation Notes,
    /// Supplementary Test Data, and Mathematical Observations" (Color Research &amp; Application 30(1), 2005).
    /// </summary>
    public static double DeltaE2000(CieLabColor a, CieLabColor b) => DeltaE2000(a, b, 1.0, 1.0, 1.0);

    /// <summary>The CIEDE2000 color difference ΔE00 with explicit parametric weighting factors.</summary>
    /// <param name="a">The reference color.</param>
    /// <param name="b">The sample color.</param>
    /// <param name="kL">The lightness weighting factor (1 for reference conditions; 2 is common for textiles).</param>
    /// <param name="kC">The chroma weighting factor.</param>
    /// <param name="kH">The hue weighting factor.</param>
    /// <exception cref="ArgumentOutOfRangeException">A weighting factor is not a finite number greater than zero.</exception>
    public static double DeltaE2000(CieLabColor a, CieLabColor b, double kL, double kC, double kH)
    {
        ThrowIfNotPositive(kL);
        ThrowIfNotPositive(kC);
        ThrowIfNotPositive(kH);

        const double Pow25To7 = 6103515625.0; // 25^7
        const double DegToRad = Math.PI / 180.0;

        double c1 = Math.Sqrt((a.A * a.A) + (a.B * a.B));
        double c2 = Math.Sqrt((b.A * b.A) + (b.B * b.B));
        double cBar = (c1 + c2) / 2;
        double cBar7 = Math.Pow(cBar, 7);
        double g = 0.5 * (1 - Math.Sqrt(cBar7 / (cBar7 + Pow25To7)));

        double a1 = (1 + g) * a.A;
        double a2 = (1 + g) * b.A;
        double c1p = Math.Sqrt((a1 * a1) + (a.B * a.B));
        double c2p = Math.Sqrt((a2 * a2) + (b.B * b.B));
        double h1p = (a1 is 0.0 && a.B is 0.0) ? 0 : NormalizeDegrees(Math.Atan2(a.B, a1) / DegToRad);
        double h2p = (a2 is 0.0 && b.B is 0.0) ? 0 : NormalizeDegrees(Math.Atan2(b.B, a2) / DegToRad);

        double dLp = b.L - a.L;
        double dCp = c2p - c1p;
        double chromaProduct = c1p * c2p;
        double dhp;
        if (chromaProduct is 0.0)
        {
            dhp = 0;
        }
        else
        {
            dhp = h2p - h1p;
            if (dhp > 180)
            {
                dhp -= 360;
            }
            else if (dhp < -180)
            {
                dhp += 360;
            }
        }

        double dHp = 2 * Math.Sqrt(chromaProduct) * Math.Sin(dhp * DegToRad / 2);

        double lBarP = (a.L + b.L) / 2;
        double cBarP = (c1p + c2p) / 2;
        double hBarP;
        if (chromaProduct is 0.0)
        {
            hBarP = h1p + h2p;
        }
        else if (Math.Abs(h1p - h2p) <= 180)
        {
            hBarP = (h1p + h2p) / 2;
        }
        else if (h1p + h2p < 360)
        {
            hBarP = (h1p + h2p + 360) / 2;
        }
        else
        {
            hBarP = (h1p + h2p - 360) / 2;
        }

        double t = 1
            - (0.17 * Math.Cos((hBarP - 30) * DegToRad))
            + (0.24 * Math.Cos(2 * hBarP * DegToRad))
            + (0.32 * Math.Cos(((3 * hBarP) + 6) * DegToRad))
            - (0.20 * Math.Cos(((4 * hBarP) - 63) * DegToRad));
        double hueTerm = (hBarP - 275) / 25;
        double dTheta = 30 * Math.Exp(-(hueTerm * hueTerm));
        double cBarP7 = Math.Pow(cBarP, 7);
        double rc = 2 * Math.Sqrt(cBarP7 / (cBarP7 + Pow25To7));
        double lMid = (lBarP - 50) * (lBarP - 50);
        double sl = 1 + (0.015 * lMid / Math.Sqrt(20 + lMid));
        double sc = 1 + (0.045 * cBarP);
        double sh = 1 + (0.015 * cBarP * t);
        double rt = -Math.Sin(2 * dTheta * DegToRad) * rc;

        double lTerm = dLp / (kL * sl);
        double cTerm = dCp / (kC * sc);
        double hTerm = dHp / (kH * sh);
        return Math.Sqrt((lTerm * lTerm) + (cTerm * cTerm) + (hTerm * hTerm) + (rt * cTerm * hTerm));
    }

    // ------------------------------------------------------------------ Helpers

    private static double Unit(byte value) => value / 255.0;

    private static double Unit(ushort value) => value / 65535.0;

    private static LinearRgbColor LinearFromUnit(double r, double g, double b) => new(SrgbToLinear(r), SrgbToLinear(g), SrgbToLinear(b));

    /// <summary>A <c>[0, 1]</c> value clamped and rounded half up to 8 bits (NaN becomes 0).</summary>
    private static byte ToByte(double value) => value > 0 ? (byte)((Math.Min(value, 1.0) * 255.0) + 0.5) : (byte)0;

    /// <summary>A <c>[0, 1]</c> value clamped and rounded half up to 16 bits (NaN becomes 0).</summary>
    private static ushort ToUShort(double value) => value > 0 ? (ushort)((Math.Min(value, 1.0) * 65535.0) + 0.5) : (ushort)0;

    private static RgbaColor FromUnit(double r, double g, double b, byte alpha) => new(ToByte(r), ToByte(g), ToByte(b), alpha);

    private static Rgba64Color FromUnit64(double r, double g, double b, ushort alpha) => new(ToUShort(r), ToUShort(g), ToUShort(b), alpha);

    /// <summary>An angle in degrees reduced to <c>[0, 360)</c>; non-finite angles become 0.</summary>
    private static double NormalizeDegrees(double degrees)
    {
        if (!double.IsFinite(degrees))
        {
            return 0;
        }

        double reduced = degrees % 360.0;
        if (reduced < 0)
        {
            reduced += 360.0;
        }

        return reduced >= 360.0 ? 0 : reduced; // −1e−17 % 360 + 360 rounds to 360
    }

    private static double Clamp01(double value) => value > 0 ? Math.Min(value, 1.0) : 0.0;

    /// <summary>The hue (degrees in <c>[0, 360)</c>), max and min of an RGB triple in <c>[0, 1]</c>.</summary>
    private static (double Hue, double Max, double Min) HueMaxMin(double r, double g, double b)
    {
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double delta = max - min;
        if (delta <= 0)
        {
            return (0, max, min);
        }

        double hue;
        if (max.Equals(r))
        {
            hue = 60 * ((g - b) / delta);
        }
        else if (max.Equals(g))
        {
            hue = 60 * (((b - r) / delta) + 2);
        }
        else
        {
            hue = 60 * (((r - g) / delta) + 4);
        }

        return (NormalizeDegrees(hue), max, min);
    }

    private static HslColor HslFromUnit(double r, double g, double b)
    {
        (double hue, double max, double min) = HueMaxMin(r, g, b);
        double lightness = (max + min) / 2;
        double delta = max - min;
        double saturation = delta <= 0 ? 0 : delta / (1 - Math.Abs((2 * lightness) - 1));
        return new HslColor(hue, Clamp01(saturation), lightness);
    }

    private static HsvColor HsvFromUnit(double r, double g, double b)
    {
        (double hue, double max, double min) = HueMaxMin(r, g, b);
        double saturation = max <= 0 ? 0 : (max - min) / max;
        return new HsvColor(hue, saturation, max);
    }

    /// <summary>The RGB of a chroma <paramref name="chroma"/> at <paramref name="hue"/>, offset by <paramref name="m"/>.</summary>
    private static (double R, double G, double B) FromHueChroma(double hue, double chroma, double m)
    {
        double h = NormalizeDegrees(hue) / 60.0;
        double x = chroma * (1 - Math.Abs((h % 2) - 1));
        (double r, double g, double b) = (int)h switch
        {
            0 => (chroma, x, 0.0),
            1 => (x, chroma, 0.0),
            2 => (0.0, chroma, x),
            3 => (0.0, x, chroma),
            4 => (x, 0.0, chroma),
            _ => (chroma, 0.0, x),
        };

        return (r + m, g + m, b + m);
    }

    private static (double R, double G, double B) HslToUnit(HslColor color)
    {
        double s = Clamp01(color.S);
        double l = Clamp01(color.L);
        double chroma = (1 - Math.Abs((2 * l) - 1)) * s;
        return FromHueChroma(color.H, chroma, l - (chroma / 2));
    }

    private static (double R, double G, double B) HsvToUnit(HsvColor color)
    {
        double s = Clamp01(color.S);
        double v = Clamp01(color.V);
        double chroma = v * s;
        return FromHueChroma(color.H, chroma, v - chroma);
    }

    private static CmykColor CmykFromUnit(double r, double g, double b)
    {
        double max = Math.Max(r, Math.Max(g, b));
        double k = 1 - max;
        if (max <= 0)
        {
            return new CmykColor(0, 0, 0, 1);
        }

        return new CmykColor((max - r) / max, (max - g) / max, (max - b) / max, k);
    }

    private static (double R, double G, double B) CmykToUnit(CmykColor color)
    {
        double white = 1 - Clamp01(color.K);
        return ((1 - Clamp01(color.C)) * white, (1 - Clamp01(color.M)) * white, (1 - Clamp01(color.Y)) * white);
    }

    /// <summary>JFIF forward transform of R, G, B on the <c>[0, 255]</c> scale.</summary>
    private static YCbCrColor YCbCrFromScaled(double r, double g, double b)
    {
        double y = (Kr * r) + (Kg * g) + (Kb * b);
        return new YCbCrColor(y, 128 + ((b - y) / CbScale), 128 + ((r - y) / CrScale));
    }

    /// <summary>JFIF inverse transform to R, G, B on the <c>[0, 255]</c> scale (not clamped).</summary>
    private static (double R, double G, double B) YCbCrToScaled(YCbCrColor color)
    {
        double cb = color.Cb - 128;
        double cr = color.Cr - 128;
        double r = color.Y + (CrScale * cr);
        double b = color.Y + (CbScale * cb);
        double g = (color.Y - (Kr * r) - (Kb * b)) / Kg;
        return (r, g, b);
    }

    private static double LabF(double t) => t > Epsilon ? Math.Cbrt(t) : ((Kappa * t) + 16) / 116.0;

    private static double[] Invert3x3(double a, double b, double c, double d, double e, double f, double g, double h, double i)
    {
        double co11 = (e * i) - (f * h);
        double co12 = (f * g) - (d * i);
        double co13 = (d * h) - (e * g);
        double det = (a * co11) + (b * co12) + (c * co13);
        return
        [
            co11 / det, ((c * h) - (b * i)) / det, ((b * f) - (c * e)) / det,
            co12 / det, ((a * i) - (c * g)) / det, ((c * d) - (a * f)) / det,
            co13 / det, ((b * g) - (a * h)) / det, ((a * e) - (b * d)) / det,
        ];
    }

    private static void ThrowIfNotPositive(double value, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(value))] string? paramName = null)
    {
        if (!double.IsFinite(value) || value <= 0)
        {
            throw new ArgumentOutOfRangeException(paramName, value, "The weighting factor must be a finite number greater than zero.");
        }
    }
}
