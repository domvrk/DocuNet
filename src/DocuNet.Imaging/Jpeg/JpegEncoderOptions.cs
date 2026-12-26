namespace DocuNet.Imaging.Jpeg;

/// <summary>Chroma subsampling used when encoding color JPEGs.</summary>
public enum JpegChromaSubsampling
{
    /// <summary>No subsampling: full-resolution chroma (best for text and sharp edges, largest files).</summary>
    Yuv444,

    /// <summary>Chroma halved horizontally.</summary>
    Yuv422,

    /// <summary>Chroma halved horizontally and vertically (the common default for photographs).</summary>
    Yuv420,
}

/// <summary>JPEG encoder settings that <see cref="Core.Codecs.EncodeOptions"/> does not cover.</summary>
public sealed record JpegEncoderOptions
{
    /// <summary>The default settings: baseline coding, 4:2:0 chroma subsampling, no restart markers.</summary>
    public static readonly JpegEncoderOptions Default = new();

    /// <summary>Chroma subsampling for color images (ignored for grayscale).</summary>
    public JpegChromaSubsampling ChromaSubsampling { get; init; } = JpegChromaSubsampling.Yuv420;

    /// <summary>
    /// Number of MCUs between <c>RSTn</c> resynchronisation markers (0 = none, max 65535). In the single-component scans
    /// of a <see cref="Progressive"/> file an MCU is one 8x8 block.
    /// </summary>
    public int RestartInterval { get; init; }

    /// <summary>
    /// True to write a progressive (<c>SOF2</c>) file: the same pixels as the baseline file, coded in several scans of
    /// increasing detail with optimized Huffman tables. Usually smaller than baseline (the default, false), but slower to
    /// write and read, and it needs memory for the coefficients of the whole image.
    /// </summary>
    public bool Progressive { get; init; }
}
