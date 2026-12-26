namespace DocuNet.Core.Imaging;

/// <summary>
/// The EXIF / TIFF <c>Orientation</c> tag (274, <c>0x0112</c>; EXIF 2.3, TIFF 6.0): how the stored pixel rows and
/// columns map onto the image as it should be displayed. Each name gives the visual position of the stored
/// 0th row, then of the stored 0th column. <see cref="RasterImage.AutoOrient"/> applies the transform each value
/// describes, so that the pixels are stored upright and the tag becomes <see cref="TopLeft"/>.
/// </summary>
public enum ExifOrientation
{
    /// <summary>1: normal; the stored pixels are already upright.</summary>
    TopLeft = 1,

    /// <summary>2: mirrored horizontally; displayed after <see cref="FlipMode.Horizontal"/>.</summary>
    TopRight = 2,

    /// <summary>3: upside down; displayed after a 180° rotation.</summary>
    BottomRight = 3,

    /// <summary>4: mirrored vertically; displayed after <see cref="FlipMode.Vertical"/>.</summary>
    BottomLeft = 4,

    /// <summary>5: transposed (mirrored along the main diagonal); displayed after a 90° clockwise rotation and a horizontal flip.</summary>
    LeftTop = 5,

    /// <summary>6: displayed after a 90° clockwise rotation (typical of a camera held upright, rotated right).</summary>
    RightTop = 6,

    /// <summary>7: transversed (mirrored along the anti-diagonal); displayed after a 270° clockwise rotation and a horizontal flip.</summary>
    RightBottom = 7,

    /// <summary>8: displayed after a 270° clockwise (90° counter-clockwise) rotation.</summary>
    LeftBottom = 8,
}

/// <summary>Helpers for <see cref="ExifOrientation"/>.</summary>
internal static class ExifOrientationHelpers
{
    /// <summary>True when <paramref name="orientation"/> is one of the eight defined values.</summary>
    public static bool IsDefined(ExifOrientation orientation) => orientation is >= ExifOrientation.TopLeft and <= ExifOrientation.LeftBottom;

    /// <summary>Throws <see cref="ArgumentOutOfRangeException"/> unless <paramref name="orientation"/> is a defined value.</summary>
    public static void ThrowIfUndefined(ExifOrientation orientation, string paramName = "orientation")
    {
        if (!IsDefined(orientation))
        {
            throw new ArgumentOutOfRangeException(paramName, orientation, "The orientation must be one of the EXIF values 1 to 8.");
        }
    }

    /// <summary>True for the orientations whose upright image has width and height swapped (5 to 8).</summary>
    public static bool SwapsAxes(this ExifOrientation orientation) => orientation is >= ExifOrientation.LeftTop and <= ExifOrientation.LeftBottom;
}
