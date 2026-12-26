namespace DocuNet.Core.Imaging;

/// <summary>
/// How <see cref="RasterImage.Resize(ResizeOptions)"/> maps an image onto the requested
/// <see cref="ResizeOptions.Width"/> x <see cref="ResizeOptions.Height"/> box.
/// </summary>
public enum ResizeMode
{
    /// <summary>
    /// Resample to exactly the box size, ignoring the aspect ratio (as <see cref="RasterImage.Resize(int, int, ResizeFilter)"/>).
    /// <see cref="ResizeOptions.AllowUpscale"/> is ignored.
    /// </summary>
    Stretch,

    /// <summary>
    /// Scale, keeping the aspect ratio, to the largest size that fits inside the box (one side touches it, the other
    /// is at most the box). Without <see cref="ResizeOptions.AllowUpscale"/>, an image that already fits is copied unchanged.
    /// </summary>
    Max,

    /// <summary>
    /// Scale, keeping the aspect ratio, to the smallest size that covers the box (one side equals it, the other is at
    /// least the box), without cropping. Without <see cref="ResizeOptions.AllowUpscale"/>, an image that would have to be
    /// enlarged is copied unchanged.
    /// </summary>
    Min,

    /// <summary>
    /// Aspect fill ("cover"): scale, keeping the aspect ratio, so the image covers the box, then crop the overflow at
    /// <see cref="ResizeOptions.Anchor"/>, so the result is exactly the box. Without
    /// <see cref="ResizeOptions.AllowUpscale"/>, the image is never enlarged: it is scaled down only as far as needed (or
    /// not at all) and then cropped to the part of the box it covers, so the result may be smaller than the box.
    /// </summary>
    Crop,

    /// <summary>
    /// Letterbox: scale, keeping the aspect ratio, to fit inside the box (as <see cref="Max"/>), then pad to exactly the
    /// box with <see cref="ResizeOptions.PadColor"/>, placing the image at <see cref="ResizeOptions.Anchor"/>. Without
    /// <see cref="ResizeOptions.AllowUpscale"/>, an image that already fits is padded without being enlarged.
    /// </summary>
    Pad,

    /// <summary>
    /// No scaling at all: place the image on a canvas of exactly the box size at <see cref="ResizeOptions.Anchor"/>,
    /// padding each axis that is smaller than the box with <see cref="ResizeOptions.PadColor"/> and cropping each axis
    /// that is larger. <see cref="ResizeOptions.Filter"/> and <see cref="ResizeOptions.AllowUpscale"/> are ignored.
    /// </summary>
    BoxPad,
}
