namespace DocuNet.Core.Imaging;

/// <summary>A color as hue, saturation and lightness (the HSL cylinder over sRGB values).</summary>
/// <remarks>
/// <see cref="ColorSpaceConverter"/> produces <see cref="H"/> in <c>[0, 360)</c> degrees and <see cref="S"/> and
/// <see cref="L"/> in <c>[0, 1]</c>; achromatic colors (grays) have <c>H = 0</c> and <c>S = 0</c>. On input, any finite
/// hue is accepted (it is reduced modulo 360) and <see cref="S"/> and <see cref="L"/> are clamped to <c>[0, 1]</c>.
/// </remarks>
/// <param name="H">Hue in degrees: 0 red, 120 green, 240 blue.</param>
/// <param name="S">Saturation, 0 (gray) to 1.</param>
/// <param name="L">Lightness, 0 (black) to 1 (white).</param>
public readonly record struct HslColor(double H, double S, double L);
