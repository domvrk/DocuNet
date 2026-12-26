namespace DocuNet.Core.Imaging;

/// <summary>
/// How <see cref="RasterImage.ConvertTo(PixelFormat, DitherMode, byte)"/> reduces gray levels when converting to
/// <see cref="PixelFormat.Mono1"/> (and how the GIF encoder maps colors to a reduced palette).
/// </summary>
public enum DitherMode
{
    /// <summary>No dithering: each pixel is thresholded on its own.</summary>
    None = 0,

    /// <summary>
    /// Floyd–Steinberg error diffusion: the thresholding error of each pixel is spread to its unprocessed neighbors
    /// (7/16 right, 3/16 below-left, 5/16 below, 1/16 below-right), so areas of gray keep their average brightness.
    /// </summary>
    FloydSteinberg = 1,

    /// <summary>
    /// Atkinson error diffusion: 1/8 of the error goes to each of six neighbors (two to the right, three on the next
    /// row, one two rows below); only 3/4 of the error is passed on, which gives crisper, higher-contrast results.
    /// </summary>
    Atkinson = 2,

    /// <summary>
    /// Jarvis–Judice–Ninke error diffusion: the error is spread over twelve neighbors on the current and next two rows,
    /// with weights 7 and 5 on the current row, 3 5 7 5 3 and 1 3 5 3 1 below (divided by 48). Smoother than Floyd–Steinberg.
    /// </summary>
    JarvisJudiceNinke = 3,

    /// <summary>
    /// Stucki error diffusion: twelve neighbors like Jarvis–Judice–Ninke, with weights 8 and 4 on the current row,
    /// 2 4 8 4 2 and 1 2 4 2 1 below (divided by 42). Sharper than Jarvis–Judice–Ninke.
    /// </summary>
    Stucki = 4,

    /// <summary>Ordered dithering with the 4 × 4 Bayer threshold matrix: fast, position-only, with a regular cross-hatch texture.</summary>
    Bayer4x4 = 5,

    /// <summary>Ordered dithering with the 8 × 8 Bayer threshold matrix: 64 gray levels with a finer regular texture.</summary>
    Bayer8x8 = 6,
}
