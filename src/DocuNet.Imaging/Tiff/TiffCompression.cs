namespace DocuNet.Imaging.Tiff;

/// <summary>TIFF compression schemes supported by <see cref="TiffCodec"/> (values are the TIFF tag 259 codes).</summary>
public enum TiffCompression
{
    /// <summary>Uncompressed strips.</summary>
    None = 1,

    /// <summary>Lempel-Ziv-Welch, 9-12 bit codes, MSB first.</summary>
    Lzw = 5,

    /// <summary>zlib/Deflate ("Adobe Deflate"; 32946 is read as a synonym).</summary>
    Deflate = 8,

    /// <summary>Macintosh PackBits run-length encoding.</summary>
    PackBits = 32773,
}
