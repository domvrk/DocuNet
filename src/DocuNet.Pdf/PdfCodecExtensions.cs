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

    /// <summary>Registers a <see cref="PdfCodec"/> that reads files with explicit <paramref name="openOptions"/>.</summary>
    /// <param name="registry">The registry.</param>
    /// <param name="limits">Budgets for the input and every decoded or rendered image (enforced in every mode).</param>
    /// <param name="imageOptions">How images are compressed when encoding.</param>
    /// <param name="openOptions">How PDF files are read (<see cref="PdfOpenOptions.LenientMode"/> recovers damaged files).</param>
    public static CodecRegistry RegisterPdfCodec(
        this CodecRegistry registry,
        ImageDecodeLimits? limits,
        PdfImageEncodingOptions? imageOptions,
        PdfOpenOptions openOptions)
    {
        ArgumentNullException.ThrowIfNull(registry);
        return registry.Register(new PdfCodec(limits, imageOptions, openOptions));
    }

    /// <summary>Registers a <see cref="PdfCodec"/> that reads strictly or, when <paramref name="lenient"/>, recovers damaged files.</summary>
    public static CodecRegistry RegisterPdfCodec(this CodecRegistry registry, bool lenient, ImageDecodeLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        return registry.Register(new PdfCodec(limits, imageOptions: null, lenient ? PdfOpenOptions.LenientMode : PdfOpenOptions.Strict));
    }
}
