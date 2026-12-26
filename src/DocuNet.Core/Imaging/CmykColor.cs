namespace DocuNet.Core.Imaging;

/// <summary>A device CMYK color (subtractive cyan, magenta, yellow and black ink coverage).</summary>
/// <remarks>
/// Each component is in <c>[0, 1]</c> (0 = no ink, 1 = full coverage). <see cref="ColorSpaceConverter"/> uses the
/// uncalibrated (non-ICC) relation <c>K = 1 − max(R, G, B)</c>, <c>C = (1 − R − K) / (1 − K)</c> (and likewise M, Y),
/// with <c>C = M = Y = 0</c> for black; the inverse is <c>R = (1 − C)(1 − K)</c>. Use an ICC profile for
/// press-accurate conversions.
/// </remarks>
/// <param name="C">Cyan, 0 to 1.</param>
/// <param name="M">Magenta, 0 to 1.</param>
/// <param name="Y">Yellow, 0 to 1.</param>
/// <param name="K">Black (key), 0 to 1.</param>
public readonly record struct CmykColor(double C, double M, double Y, double K);
