namespace DocuNet.Core.Imaging;

/// <summary>
/// A 16-bit-per-channel RGBA color value (straight alpha), the native pixel value of <see cref="PixelFormat.Rgba64"/>,
/// <see cref="PixelFormat.Rgb48"/> and <see cref="PixelFormat.Gray16"/>.
/// </summary>
/// <remarks>
/// 8-bit values scale exactly: <see cref="FromRgbaColor"/> multiplies each channel by 257 (so 0 → 0 and 255 → 65535),
/// and <see cref="ToRgbaColor"/> rounds <c>v / 257</c> to the nearest integer, so an 8-bit color survives the round trip
/// unchanged.
/// </remarks>
/// <param name="R">Red, 0 to 65535.</param>
/// <param name="G">Green, 0 to 65535.</param>
/// <param name="B">Blue, 0 to 65535.</param>
/// <param name="A">Alpha, 0 (transparent) to 65535 (opaque).</param>
public readonly record struct Rgba64Color(ushort R, ushort G, ushort B, ushort A = ushort.MaxValue)
{
    /// <summary>Fully transparent black (0, 0, 0, 0).</summary>
    public static readonly Rgba64Color Transparent = new(0, 0, 0, 0);

    /// <summary>Opaque black.</summary>
    public static readonly Rgba64Color Black = new(0, 0, 0, ushort.MaxValue);

    /// <summary>Opaque white.</summary>
    public static readonly Rgba64Color White = new(ushort.MaxValue, ushort.MaxValue, ushort.MaxValue, ushort.MaxValue);

    /// <summary>Widens an 8-bit color exactly: every channel is multiplied by 257.</summary>
    /// <param name="color">The 8-bit color.</param>
    /// <returns>The 16-bit color.</returns>
    public static Rgba64Color FromRgbaColor(RgbaColor color) =>
        new(To16(color.R), To16(color.G), To16(color.B), To16(color.A));

    /// <summary>Narrows to 8 bits per channel, rounding each channel to the nearest value (<c>(v + 128) / 257</c>).</summary>
    /// <returns>The 8-bit color.</returns>
    public RgbaColor ToRgbaColor() => new(To8(R), To8(G), To8(B), To8(A));

    /// <summary>
    /// Computes perceptual luminance (BT.601) in the range 0..65535 with the same integer weights as
    /// <see cref="RgbaColor.ToGray8"/>: <c>(77 R + 150 G + 29 B + 128) / 256</c>, so a gray color maps to its own level.
    /// </summary>
    public ushort ToGray16() => (ushort)(((77 * R) + (150 * G) + (29 * B) + 128) >> 8);

    /// <summary>An 8-bit channel value widened exactly to 16 bits (<c>v × 257</c>).</summary>
    internal static ushort To16(byte value) => (ushort)(value * 257);

    /// <summary>A 16-bit channel value rounded to the nearest 8-bit value (<c>(v + 128) / 257</c>).</summary>
    internal static byte To8(ushort value) => (byte)((value + 128) / 257);
}
