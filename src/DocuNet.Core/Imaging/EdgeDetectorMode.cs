namespace DocuNet.Core.Imaging;

/// <summary>The gradient operator <see cref="RasterImage.EdgeDetection"/> uses.</summary>
public enum EdgeDetectorMode
{
    /// <summary>The 3 × 3 Sobel operator (weights 1, 2, 1): the gradient magnitude <c>sqrt(Gx² + Gy²)</c>.</summary>
    Sobel,

    /// <summary>The 3 × 3 Prewitt operator (weights 1, 1, 1): the gradient magnitude <c>sqrt(Gx² + Gy²)</c>.</summary>
    Prewitt,

    /// <summary>The 3 × 3 Scharr operator (weights 3, 10, 3): the gradient magnitude <c>sqrt(Gx² + Gy²)</c>, more rotation invariant than Sobel.</summary>
    Scharr,

    /// <summary>The absolute value of the 3 × 3 four-neighbor Laplacian <c>[0 1 0; 1 −4 1; 0 1 0]</c>.</summary>
    Laplacian,
}
