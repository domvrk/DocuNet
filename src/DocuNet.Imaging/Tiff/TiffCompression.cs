namespace DocuNet.Imaging.Tiff;

/// <summary>TIFF compression schemes supported by <see cref="TiffCodec"/> (values are the TIFF tag 259 codes).</summary>
public enum TiffCompression
{
    /// <summary>Uncompressed strips.</summary>
    None = 1,

    /// <summary>
    /// CCITT Group 4 fax (ITU-T T.6). Only for 1-bit pages: other pages are converted to <c>Mono1</c> first, and pages
    /// are written WhiteIsZero (<c>PhotometricInterpretation</c> 0), the fax convention every viewer expects.
    /// </summary>
    CcittGroup4 = 4,

    /// <summary>Lempel-Ziv-Welch, 9-12 bit codes, MSB first.</summary>
    Lzw = 5,

    /// <summary>zlib/Deflate ("Adobe Deflate"; 32946 is read as a synonym).</summary>
    Deflate = 8,

    /// <summary>Macintosh PackBits run-length encoding.</summary>
    PackBits = 32773,
}
