namespace DocuNet.Core.Documents;

/// <summary>
/// Known document and image file formats supported (or extensible) by DocuNet.
/// </summary>
public enum DocumentFormat
{
    Unknown = 0,
    Pdf,
    Png,
    Jpeg,
    Tiff,
    Bmp,
    WebP
}
