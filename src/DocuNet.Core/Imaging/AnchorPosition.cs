namespace DocuNet.Core.Imaging;

/// <summary>
/// Where an image is placed within a larger canvas (padding) or which part of a larger image is kept (cropping), as
/// used by <see cref="RasterImage.Pad(int, int, AnchorPosition, RgbaColor?)"/> and
/// <see cref="RasterImage.Resize(ResizeOptions)"/>.
/// </summary>
/// <remarks>
/// On an axis the anchor does not name (for example the horizontal axis of <see cref="Top"/>), the image is centered;
/// when the leftover space is odd, the extra pixel goes after the image (right or bottom) for padding, and the cropped
/// window starts at <c>floor(overflow / 2)</c> for cropping.
/// </remarks>
public enum AnchorPosition
{
    /// <summary>Centered on both axes.</summary>
    Center,

    /// <summary>Top edge, centered horizontally.</summary>
    Top,

    /// <summary>Bottom edge, centered horizontally.</summary>
    Bottom,

    /// <summary>Left edge, centered vertically.</summary>
    Left,

    /// <summary>Right edge, centered vertically.</summary>
    Right,

    /// <summary>Top-left corner.</summary>
    TopLeft,

    /// <summary>Top-right corner.</summary>
    TopRight,

    /// <summary>Bottom-left corner.</summary>
    BottomLeft,

    /// <summary>Bottom-right corner.</summary>
    BottomRight,
}

/// <summary>Offset arithmetic for <see cref="AnchorPosition"/>.</summary>
internal static class AnchorPositionHelpers
{
    /// <summary>The horizontal offset of the anchored item for <paramref name="slack"/> pixels of leftover width (0 .. slack).</summary>
    public static int OffsetX(this AnchorPosition anchor, int slack) => anchor switch
    {
        AnchorPosition.Left or AnchorPosition.TopLeft or AnchorPosition.BottomLeft => 0,
        AnchorPosition.Right or AnchorPosition.TopRight or AnchorPosition.BottomRight => slack,
        _ => slack / 2,
    };

    /// <summary>The vertical offset of the anchored item for <paramref name="slack"/> pixels of leftover height (0 .. slack).</summary>
    public static int OffsetY(this AnchorPosition anchor, int slack) => anchor switch
    {
        AnchorPosition.Top or AnchorPosition.TopLeft or AnchorPosition.TopRight => 0,
        AnchorPosition.Bottom or AnchorPosition.BottomLeft or AnchorPosition.BottomRight => slack,
        _ => slack / 2,
    };
}
