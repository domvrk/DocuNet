namespace DocuNet.Core.Imaging;

/// <summary>
/// The resampling filter used by <see cref="RasterImage.Resize(int, int, ResizeFilter)"/> and the methods built on it.
/// </summary>
/// <remarks>
/// Every filter except <see cref="NearestNeighbor"/> is applied as a separable two-pass convolution (choosing
/// whichever pass order needs the smaller working buffer). When an axis is shrunk, the filter's support is widened by
/// the shrink ratio so that every source pixel contributes to the result (anti-aliased resampling).
/// </remarks>
public enum ResizeFilter
{
    /// <summary>Point sampling: each output pixel copies the source pixel under its center. Fastest; no smoothing.</summary>
    NearestNeighbor,

    /// <summary>Linear (triangle) interpolation with a support of 1 pixel.</summary>
    Bilinear,

    /// <summary>
    /// Cubic convolution with the Catmull-Rom spline (B = 0, C = 0.5; support of 2 pixels): sharper than
    /// <see cref="Bilinear"/>, interpolating (it reproduces the source exactly at the original sample positions).
    /// </summary>
    Bicubic,

    /// <summary>Windowed sinc with a 3-lobe Lanczos window (support of 3 pixels): the sharpest, highest-quality filter.</summary>
    Lanczos3,

    /// <summary>
    /// Box filter: true area averaging (each output pixel averages the exact source footprint it covers).
    /// </summary>
    Box,
}
