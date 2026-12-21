namespace DocuNet.Core.Imaging;

/// <summary>
/// A color in full-range ITU-R BT.601 Y′CbCr as used by JPEG/JFIF: all three components on the 8-bit scale
/// <c>[0, 255]</c>, with the chroma components centered on 128.
/// </summary>
/// <remarks>
/// <see cref="ColorSpaceConverter"/> computes, from gamma-encoded sRGB values <c>R, G, B</c> on the <c>[0, 255]</c> scale
/// (16-bit colors are placed on it as <c>v / 257</c>):
/// <c>Y = 0.299 R + 0.587 G + 0.114 B</c>, <c>Cb = 128 + (B − Y) / 1.772</c> and <c>Cr = 128 + (R − Y) / 1.402</c>
/// (that is <c>Cb = 128 − 0.168736 R − 0.331264 G + 0.5 B</c> and <c>Cr = 128 + 0.5 R − 0.418688 G − 0.081312 B</c>).
/// The values are not rounded, so the inverse recovers the color exactly up to the final rounding to 8 or 16 bits.
/// Because they are not rounded either, the chroma of saturated colors slightly exceeds the byte range: pure blue has
/// <c>Cb = 255.5</c> and pure yellow <c>Cb = 0.5</c> (likewise <c>Cr</c> for red and cyan); JPEG codecs clamp when they
/// round to bytes. Some combinations of the three components lie outside the RGB cube and are clamped on the way back.
/// </remarks>
/// <param name="Y">Luma Y′, 0 (black) to 255 (white).</param>
/// <param name="Cb">Blue-difference chroma, 0 to 255 (128 = neutral).</param>
/// <param name="Cr">Red-difference chroma, 0 to 255 (128 = neutral).</param>
public readonly record struct YCbCrColor(double Y, double Cb, double Cr);
