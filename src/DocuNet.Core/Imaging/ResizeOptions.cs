namespace DocuNet.Core.Imaging;

/// <summary>
/// The settings of <see cref="RasterImage.Resize(ResizeOptions)"/>: a target box, how the image is mapped onto it
/// (<see cref="Mode"/>), the resampling filter, the anchor used for cropping and padding, the padding color and whether
/// images may be enlarged.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Width"/> and <see cref="Height"/> must both be greater than zero, except that for
/// <see cref="ResizeMode.Stretch"/>, <see cref="ResizeMode.Max"/> and <see cref="ResizeMode.Min"/> one of them (not
/// both) may be 0, meaning "derive it from the image's aspect ratio": the missing side becomes
/// <c>Max(1, Round(otherSide × sourceRatio))</c> (halves away from zero), and all three modes then scale the image to
/// exactly that size, so the given side reaches its value (<see cref="ResizeMode.Max"/> and <see cref="ResizeMode.Min"/>
/// still honor <see cref="AllowUpscale"/>: without it, an image that would grow is copied unchanged). <see cref="ResizeMode.Crop"/>, <see cref="ResizeMode.Pad"/> and
/// <see cref="ResizeMode.BoxPad"/> need both sides. Negative values are rejected when assigned; the other combinations
/// are checked by <see cref="RasterImage.Resize(ResizeOptions)"/>.
/// </para>
/// <para>
/// <see cref="AllowUpscale"/> per mode: <see cref="ResizeMode.Stretch"/> and <see cref="ResizeMode.BoxPad"/> ignore it;
/// for <see cref="ResizeMode.Max"/>, <see cref="ResizeMode.Min"/>, <see cref="ResizeMode.Crop"/> and
/// <see cref="ResizeMode.Pad"/>, false caps the scale factor at 1 (see each <see cref="ResizeMode"/> member for the
/// exact result).
/// </para>
/// </remarks>
public sealed record ResizeOptions
{
    private readonly int _width;
    private readonly int _height;

    /// <summary>The target box width in pixels (0 only to derive it from the aspect ratio; see the remarks).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public int Width
    {
        get => _width;
        init
        {
            if (value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(Width), value, "The width must be 0 or more.");
            }

            _width = value;
        }
    }

    /// <summary>The target box height in pixels (0 only to derive it from the aspect ratio; see the remarks).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public int Height
    {
        get => _height;
        init
        {
            if (value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(Height), value, "The height must be 0 or more.");
            }

            _height = value;
        }
    }

    /// <summary>How the image is mapped onto the box. Defaults to <see cref="ResizeMode.Max"/>.</summary>
    public ResizeMode Mode { get; init; } = ResizeMode.Max;

    /// <summary>The resampling filter used when the image is scaled. Defaults to <see cref="ResizeFilter.Lanczos3"/>.</summary>
    public ResizeFilter Filter { get; init; } = ResizeFilter.Lanczos3;

    /// <summary>
    /// Which part of the image is kept when cropping (<see cref="ResizeMode.Crop"/>, <see cref="ResizeMode.BoxPad"/>)
    /// and where it is placed when padding (<see cref="ResizeMode.Pad"/>, <see cref="ResizeMode.BoxPad"/>). Defaults to
    /// <see cref="AnchorPosition.Center"/>.
    /// </summary>
    public AnchorPosition Anchor { get; init; } = AnchorPosition.Center;

    /// <summary>
    /// The color of the padding added by <see cref="ResizeMode.Pad"/> and <see cref="ResizeMode.BoxPad"/>, or null for
    /// the default: <see cref="RgbaColor.Transparent"/> for images with alpha (<c>Rgba32</c>, <c>Bgra32</c>,
    /// <c>GrayAlpha16</c>, <c>Rgba64</c>) and <see cref="RgbaColor.White"/> for the other formats. The color is converted to the
    /// image's format as <see cref="RasterImage.SetPixel"/> would.
    /// </summary>
    public RgbaColor? PadColor { get; init; }

    /// <summary>
    /// Whether <see cref="ResizeMode.Max"/>, <see cref="ResizeMode.Min"/>, <see cref="ResizeMode.Crop"/> and
    /// <see cref="ResizeMode.Pad"/> may enlarge the image (true, the default) or only shrink it (false).
    /// </summary>
    public bool AllowUpscale { get; init; } = true;
}
