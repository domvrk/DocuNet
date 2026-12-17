namespace DocuNet.Core.Imaging;

/// <summary>
/// How <see cref="RasterImage.ConvertTo(PixelFormat, DitherMode, byte)"/> reduces gray levels when converting to
/// <see cref="PixelFormat.Mono1"/>.
/// </summary>
public enum DitherMode
{
    /// <summary>No dithering: each pixel is thresholded on its own.</summary>
    None,

    /// <summary>
    /// Floyd–Steinberg error diffusion: the thresholding error of each pixel is spread to its unprocessed neighbors
    /// (7/16 right, 3/16 below-left, 5/16 below, 1/16 below-right), so areas of gray keep their average brightness.
    /// </summary>
    FloydSteinberg,
}
