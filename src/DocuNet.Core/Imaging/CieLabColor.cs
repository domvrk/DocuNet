namespace DocuNet.Core.Imaging;

/// <summary>A color in the CIE 1976 L*a*b* space relative to the D65 white (<see cref="CieXyzColor.D65White"/>).</summary>
/// <remarks>
/// <see cref="L"/> runs from 0 (black) to 100 (white); <see cref="A"/> runs from green (negative) to red (positive) and
/// <see cref="B"/> from blue (negative) to yellow (positive), roughly within <c>±128</c> for sRGB colors. Color
/// differences are measured with <see cref="ColorSpaceConverter.DeltaE76"/> and <see cref="ColorSpaceConverter.DeltaE2000(CieLabColor, CieLabColor)"/>.
/// </remarks>
/// <param name="L">Lightness L*, 0 to 100.</param>
/// <param name="A">The a* (green–red) axis.</param>
/// <param name="B">The b* (blue–yellow) axis.</param>
public readonly record struct CieLabColor(double L, double A, double B);
