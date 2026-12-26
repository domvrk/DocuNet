namespace DocuNet.Core.Imaging;

/// <summary>A CIE L*a*b* color in cylindrical form, CIE LCh(ab) (D65).</summary>
/// <remarks>
/// <c>C = sqrt(a² + b²)</c> and <c>H = atan2(b, a)</c> in degrees, which <see cref="ColorSpaceConverter"/> reports in
/// <c>[0, 360)</c> (0 for an achromatic color, whose chroma is 0).
/// </remarks>
/// <param name="L">Lightness L*, 0 to 100.</param>
/// <param name="C">Chroma C*ab, 0 or more.</param>
/// <param name="H">Hue angle h(ab) in degrees.</param>
public readonly record struct CieLchColor(double L, double C, double H);
