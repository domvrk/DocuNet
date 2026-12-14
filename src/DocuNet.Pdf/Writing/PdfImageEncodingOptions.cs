using System.IO.Compression;

namespace DocuNet.Pdf.Writing;

/// <summary>How the color samples of an image page are compressed.</summary>
public enum PdfImageCompression
{
    /// <summary>Lossless <c>/FlateDecode</c> (zlib), optionally with PNG row predictors.</summary>
    Flate,

    /// <summary>Lossy baseline JPEG (<c>/DCTDecode</c>). Applies to <c>Rgb24</c>, <c>Gray8</c> and the color part of <c>Rgba32</c>.</summary>
    Jpeg,
}

/// <summary>Options controlling how <see cref="PdfDocumentBuilder.AddImagePage"/> embeds a raster image.</summary>
public sealed record PdfImageEncodingOptions
{
    /// <summary>The default options: lossless Flate with PNG predictors at optimal compression.</summary>
    public static readonly PdfImageEncodingOptions Default = new();

    /// <summary>
    /// Compression for the color samples. <c>Mono1</c> images and <c>/SMask</c> alpha channels are always
    /// stored losslessly with Flate.
    /// </summary>
    public PdfImageCompression Compression { get; init; } = PdfImageCompression.Flate;

    /// <summary>JPEG quality (1..100) used when <see cref="Compression"/> is <see cref="PdfImageCompression.Jpeg"/>.</summary>
    public int JpegQuality { get; init; } = 90;

    /// <summary>The zlib compression level for Flate streams.</summary>
    public CompressionLevel FlateLevel { get; init; } = CompressionLevel.Optimal;

    /// <summary>
    /// True to apply the PNG "Up" row predictor (<c>/DecodeParms &lt;&lt; /Predictor 12 ... &gt;&gt;</c>) before Flate,
    /// which typically shrinks photographs and gradients considerably.
    /// </summary>
    public bool UsePngPredictor { get; init; } = true;
}
