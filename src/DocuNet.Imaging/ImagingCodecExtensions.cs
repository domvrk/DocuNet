using DocuNet.Core.Codecs;
using DocuNet.Imaging.Bmp;
using DocuNet.Imaging.Gif;
using DocuNet.Imaging.Jpeg;
using DocuNet.Imaging.Png;
using DocuNet.Imaging.Tiff;

namespace DocuNet.Imaging;

/// <summary>Registration helpers for the DocuNet raster image codecs.</summary>
public static class ImagingCodecExtensions
{
    /// <summary>
    /// Registers <see cref="PngCodec"/>, <see cref="JpegCodec"/>, <see cref="TiffCodec"/>, <see cref="BmpCodec"/> and
    /// <see cref="GifCodec"/> with their default settings. Codecs are constructed explicitly (no reflection or assembly
    /// scanning), so this is Native-AOT safe.
    /// </summary>
    public static CodecRegistry RegisterDefaultImageCodecs(this CodecRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        return registry
            .Register(new PngCodec())
            .Register(new JpegCodec())
            .Register(new TiffCodec())
            .Register(new BmpCodec())
            .Register(new GifCodec());
    }
}
