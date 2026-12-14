namespace DocuNet.Core.Imaging;

/// <summary>
/// A clockwise orthogonal rotation, as applied by <see cref="RasterImage.Rotate(RotationAngle)"/>,
/// <see cref="Documents.DocumentPage.Rotate(RotationAngle)"/> and <see cref="Documents.Document.Rotate(RotationAngle)"/>.
/// The underlying value is the angle in degrees.
/// </summary>
public enum RotationAngle
{
    /// <summary>No rotation.</summary>
    None = 0,

    /// <summary>A quarter turn clockwise (width and height swap).</summary>
    Clockwise90 = 90,

    /// <summary>A half turn.</summary>
    Clockwise180 = 180,

    /// <summary>Three quarter turns clockwise, i.e. a quarter turn counter-clockwise (width and height swap).</summary>
    Clockwise270 = 270,
}

/// <summary>Validation and arithmetic helpers for <see cref="RotationAngle"/>.</summary>
internal static class RotationAngleHelpers
{
    /// <summary>Throws <see cref="ArgumentOutOfRangeException"/> unless <paramref name="angle"/> is a defined value.</summary>
    public static void ThrowIfUndefined(RotationAngle angle, string paramName = "angle")
    {
        if (angle is not (RotationAngle.None or RotationAngle.Clockwise90 or RotationAngle.Clockwise180 or RotationAngle.Clockwise270))
        {
            throw new ArgumentOutOfRangeException(paramName, angle, "The rotation must be 0, 90, 180 or 270 degrees clockwise.");
        }
    }

    /// <summary>True when the rotation is a quarter turn, which swaps width and height.</summary>
    public static bool SwapsAxes(this RotationAngle angle) => angle is RotationAngle.Clockwise90 or RotationAngle.Clockwise270;

    /// <summary>The single rotation equivalent to applying <paramref name="first"/>, then <paramref name="second"/>.</summary>
    public static RotationAngle Then(this RotationAngle first, RotationAngle second) =>
        (RotationAngle)(((int)first + (int)second) % 360);
}
