using DocuNet.Core.Codecs;
using DocuNet.Imaging;
using DocuNet.Pdf.Writing;

namespace DocuNet.Pdf;

/// <summary>Registration helpers for <see cref="PdfCodec"/>.</summary>
public static class PdfCodecExtensions
{
    /// <summary>
    /// Registers a <see cref="PdfCodec"/>. The codec is constructed explicitly (no reflection or assembly scanning),
    /// so this is Native-AOT safe.
    /// </summary>
    public static CodecRegistry RegisterPdfCodec(
        this CodecRegistry registry,
        ImageDecodeLimits? limits = null,
        PdfImageEncodingOptions? imageOptions = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        return registry.Register(new PdfCodec(limits, imageOptions));
    }
}
