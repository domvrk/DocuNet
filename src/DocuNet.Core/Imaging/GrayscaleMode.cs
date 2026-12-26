namespace DocuNet.Core.Imaging;

/// <summary>The luma weights <see cref="ColorMatrix.CreateGrayscale"/> and <see cref="RasterImage.Grayscale"/> reduce color with.</summary>
public enum GrayscaleMode
{
    /// <summary>ITU-R BT.709 (sRGB, HDTV) weights: <c>0.2126 R + 0.7152 G + 0.0722 B</c>.</summary>
    Bt709,

    /// <summary>ITU-R BT.601 (SDTV, JPEG) weights: <c>0.299 R + 0.587 G + 0.114 B</c>.</summary>
    Bt601,
}
