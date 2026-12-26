namespace DocuNet.Core.Imaging;

/// <summary>How <see cref="RasterImage.Binarize"/> chooses the gray level that separates black from white.</summary>
public enum ThresholdMode
{
    /// <summary>One global threshold given by the caller: a pixel is white when its gray level is at least that value.</summary>
    Fixed,

    /// <summary>
    /// One global threshold computed by Otsu's method (<see cref="RasterImage.ComputeOtsuThreshold"/>), which separates
    /// the gray histogram into the two classes with the largest between-class variance.
    /// </summary>
    Otsu,

    /// <summary>
    /// Bradley–Roth adaptive thresholding: a pixel is black when it is darker than the mean of its square neighborhood by
    /// more than a fraction (the sensitivity) of that mean. Robust against shading and uneven lighting.
    /// </summary>
    Bradley,

    /// <summary>
    /// Sauvola adaptive thresholding: the threshold of each pixel is <c>mean × (1 + k × (stdDev / 128 − 1))</c> over its
    /// square neighborhood, so low-contrast background is pushed to white while text keeps its strokes.
    /// </summary>
    Sauvola,
}
