namespace DocuNet.Core.Documents;

/// <summary>
/// Known document and image file formats supported (or extensible) by DocuNet.
/// </summary>
public enum DocumentFormat
{
    /// <summary>An unknown or unrecognised format.</summary>
    Unknown = 0,

    /// <summary>Portable Document Format.</summary>
    Pdf,

    /// <summary>Portable Network Graphics.</summary>
    Png,

    /// <summary>JPEG (JFIF).</summary>
    Jpeg,

    /// <summary>Tagged Image File Format, possibly multi-page.</summary>
    Tiff,

    /// <summary>Windows bitmap.</summary>
    Bmp,

    /// <summary>WebP (reserved; no built-in codec).</summary>
    WebP,

    /// <summary>Graphics Interchange Format (GIF87a, GIF89a), possibly animated.</summary>
    Gif
}
