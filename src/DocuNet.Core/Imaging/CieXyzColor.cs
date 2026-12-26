namespace DocuNet.Core.Imaging;

/// <summary>A color in the CIE 1931 XYZ space, scaled so that the D65 white has <c>Y = 1</c>.</summary>
/// <remarks>
/// <see cref="ColorSpaceConverter"/> relates XYZ to linear sRGB with the IEC 61966-2-1 matrix, under which sRGB white is
/// <see cref="D65White"/> (<c>X = 0.95047, Y = 1.0, Z = 1.08883</c>).
/// </remarks>
/// <param name="X">The X tristimulus value.</param>
/// <param name="Y">The Y tristimulus value (relative luminance, 1 = white).</param>
/// <param name="Z">The Z tristimulus value.</param>
public readonly record struct CieXyzColor(double X, double Y, double Z)
{
    /// <summary>The CIE standard illuminant D65 reference white (2° observer): <c>X = 0.95047, Y = 1.0, Z = 1.08883</c>.</summary>
    public static readonly CieXyzColor D65White = new(0.95047, 1.0, 1.08883);
}
