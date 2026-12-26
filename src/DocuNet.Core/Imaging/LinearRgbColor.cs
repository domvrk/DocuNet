namespace DocuNet.Core.Imaging;

/// <summary>
/// A color in linear-light RGB with the sRGB primaries and D65 white point (IEC 61966-2-1 without the transfer curve).
/// </summary>
/// <remarks>
/// In-gamut channels are in <c>[0, 1]</c>; values outside that range describe colors outside the sRGB gamut, which
/// <see cref="ColorSpaceConverter"/> clamps when converting back to an 8- or 16-bit color. See
/// <see cref="ColorSpaceConverter.ToLinearRgb(RgbaColor)"/>.
/// </remarks>
/// <param name="R">Linear red (1 = full intensity).</param>
/// <param name="G">Linear green (1 = full intensity).</param>
/// <param name="B">Linear blue (1 = full intensity).</param>
public readonly record struct LinearRgbColor(double R, double G, double B);
