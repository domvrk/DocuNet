namespace DocuNet.Core.Imaging;

/// <summary>
/// A lightweight 8-bit RGBA color value (straight alpha).
/// </summary>
public readonly record struct RgbaColor(byte R, byte G, byte B, byte A = 255)
{
    /// <summary>Fully transparent black (0, 0, 0, 0).</summary>
    public static readonly RgbaColor Transparent = new(0, 0, 0, 0);

    /// <summary>Opaque black.</summary>
    public static readonly RgbaColor Black = new(0, 0, 0, 255);

    /// <summary>Opaque white.</summary>
    public static readonly RgbaColor White = new(255, 255, 255, 255);

    /// <summary>Computes perceptual luminance (BT.601) in the range 0..255.</summary>
    public byte ToGray8() => (byte)(((77 * R) + (150 * G) + (29 * B) + 128) >> 8);
}
