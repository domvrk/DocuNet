namespace DocuNet.Imaging.Tiff;

/// <summary>TIFF compression schemes supported by <see cref="TiffCodec"/> (values are the TIFF tag 259 codes).</summary>
public enum TiffCompression
{
    /// <summary>Uncompressed strips.</summary>
    None = 1,

    /// <summary>
    /// CCITT 1D Modified Huffman run-length encoding (TIFF 6.0 §10): byte-aligned rows of Modified Huffman runs without
    /// EOL codes. Only for 1-bit pages: other pages are converted to <c>Mono1</c> first, and pages are written
    /// WhiteIsZero (<c>PhotometricInterpretation</c> 0).
    /// </summary>
    CcittRle = 2,

    /// <summary>
    /// CCITT Group 3 fax (ITU-T T.4). Pages are written one-dimensionally (<c>T4Options</c> 0): every row preceded by an
    /// EOL code, the strip ended by RTC. Only for 1-bit pages: other pages are converted to <c>Mono1</c> first, and pages
    /// are written WhiteIsZero (<c>PhotometricInterpretation</c> 0). Reading also accepts two-dimensional coding and
    /// fill bits (<c>T4Options</c> bits 0 and 2).
    /// </summary>
    CcittGroup3 = 3,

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
