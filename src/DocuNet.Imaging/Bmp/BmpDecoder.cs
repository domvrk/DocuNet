using System.Buffers.Binary;
using System.Numerics;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Internal;

namespace DocuNet.Imaging.Bmp;

/// <summary>Decodes a Windows bitmap held in memory.</summary>
/// <remarks>
/// <para>File layout:</para>
/// <code>
/// BITMAPFILEHEADER  "BM", file size, 2 reserved words, offset of the pixel data        (14 bytes)
/// DIB header        size (12, 40, 52, 56, 108 or 124), width, height, planes, bits per pixel,
///                   compression, image size, X/Y pixels per metre, colors used, ... (masks from V2 on)
/// [masks]           3 or 4 DWORD channel masks after a 40-byte header with BI_BITFIELDS / BI_ALPHABITFIELDS
/// [palette]         BGRX quads (BGR triples for the 12-byte core header), for 1, 4 and 8 bits per pixel
/// pixel data        rows padded to 4 bytes; bottom-up unless the height is negative
/// </code>
/// </remarks>
internal static class BmpDecoder
{
    private const string Fmt = "BMP";
    private const int FileHeaderSize = 14;
    private const int CoreHeaderSize = 12;
    private const int InfoHeaderSize = 40;

    /// <summary>The largest DIB header read while identifying a file (the largest one defined has 124 bytes).</summary>
    private const int MaxIdentifiedHeaderSize = 4096;

    // Compression values (biCompression).
    private const uint BiRgb = 0;
    private const uint BiRle8 = 1;
    private const uint BiRle4 = 2;
    private const uint BiBitFields = 3;
    private const uint BiAlphaBitFields = 6;

    private const double MetresPerInch = 0.0254;

    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static RasterImage Decode(byte[] data, ImageDecodeLimits limits, CancellationToken cancellationToken = default)
    {
        if (data.Length < 2 || data[0] != 'B' || data[1] != 'M')
        {
            throw new ImageCodecException("BMP: missing 'BM' signature");
        }

        if (data.Length < FileHeaderSize + 4)
        {
            throw new ImageCodecException("BMP: the file header is truncated");
        }

        Header header = Header.Read(data);
        ImageIO.CheckDimensions(header.Width, header.Height, limits, Fmt);

        long stride = (((long)header.Width * header.BitsPerPixel) + 31) / 32 * 4;
        long usedRowBytes = (((long)header.Width * header.BitsPerPixel) + 7) / 8;
        long end = header.PixelOffset + (stride * (header.Height - 1)) + usedRowBytes;
        if (end > data.Length)
        {
            throw new ImageCodecException(
                $"BMP: the pixel data ({header.Height} rows of {stride} bytes at offset {header.PixelOffset}) lies outside the {data.Length} byte file");
        }

        return header.BitsPerPixel <= 8
            ? DecodePalette(data, header, (int)stride, limits, cancellationToken)
            : DecodeDirect(data, header, (int)stride, limits, cancellationToken);
    }

    /// <summary>
    /// Reads the file and DIB headers and, where they decide the decoded pixel format, the channel masks and color table.
    /// The pixel array is not read, nor is its presence checked.
    /// </summary>
    /// <exception cref="ImageCodecException">The headers are malformed, truncated, unsupported or over the limits.</exception>
    public static async ValueTask<DocumentInfo> IdentifyAsync(HeaderReader reader, ImageDecodeLimits limits)
    {
        byte[] start = new byte[FileHeaderSize + 4];
        if (!await reader.TryReadAsync(start.AsMemory(0, 2)).ConfigureAwait(false) || start[0] != 'B' || start[1] != 'M')
        {
            throw new ImageCodecException("BMP: missing 'BM' signature");
        }

        if (!await reader.TryReadAsync(start.AsMemory(2)).ConfigureAwait(false))
        {
            throw new ImageCodecException("BMP: the file header is truncated");
        }

        uint size = ReadU32(start, FileHeaderSize);
        if (size is < CoreHeaderSize or > MaxIdentifiedHeaderSize)
        {
            throw new ImageCodecException($"BMP: unsupported DIB header size {size}");
        }

        byte[] data = [.. start, .. await reader.ReadAsync((int)size - 4).ConfigureAwait(false)];
        Header header = Header.Read(data);
        ImageIO.CheckDimensions(header.Width, header.Height, limits, Fmt);

        // Everything up to the end of the color table: masks following a 40-byte header, then the palette entries.
        int metadataEnd = (int)header.PaletteOffset + (header.PaletteEntries * header.PaletteEntrySize);
        if (metadataEnd > data.Length)
        {
            data = [.. data, .. await reader.ReadAsync(metadataEnd - data.Length).ConfigureAwait(false)];
        }

        PixelFormat format = header.BitsPerPixel <= 8
            ? ChoosePaletteFormat(header, ReadPalette(data, header))
            : ChooseDirectFormat(ReadMasks(data, header));
        return new DocumentInfo(DocumentFormat.Bmp, header.Width, header.Height, header.DpiX, header.DpiY, pageCount: 1, format);
    }

    /// <summary>Black and white 1-bit palettes decode to <c>Mono1</c>, gray ones to <c>Gray8</c>, others to <c>Rgb24</c>.</summary>
    private static PixelFormat ChoosePaletteFormat(Header header, RgbaColor[] palette)
    {
        if (header.BitsPerPixel == 1 && palette.All(c => c == RgbaColor.Black || c == RgbaColor.White))
        {
            return PixelFormat.Mono1;
        }

        return palette.All(c => c.R == c.G && c.G == c.B) ? PixelFormat.Gray8 : PixelFormat.Rgb24;
    }

    private static PixelFormat ChooseDirectFormat(ChannelMasks masks) =>
        masks.Alpha.Mask != 0 ? PixelFormat.Rgba32 : PixelFormat.Rgb24;

    private static RasterImage DecodePalette(byte[] data, Header header, int stride, ImageDecodeLimits limits, CancellationToken cancellationToken)
    {
        RgbaColor[] palette = ReadPalette(data, header);
        PixelFormat format = ChoosePaletteFormat(header, palette);
        RasterImage image = CreateImage(header, format, limits);
        int bits = header.BitsPerPixel;
        int mask = (1 << bits) - 1;
        for (int y = 0; y < header.Height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> source = SourceRow(data, header, stride, y);
            Span<byte> target = image.GetRowSpan(y);
            for (int x = 0; x < header.Width; x++)
            {
                int bitPos = x * bits;
                int index = (source[bitPos >> 3] >> (8 - bits - (bitPos & 7))) & mask;
                if (index >= palette.Length)
                {
                    throw new ImageCodecException($"BMP: pixel ({x}, {y}) uses color index {index} of a {palette.Length}-entry color table");
                }

                RgbaColor color = palette[index];
                switch (format)
                {
                    case PixelFormat.Mono1:
                        if (color == RgbaColor.White)
                        {
                            target[x >> 3] |= (byte)(0x80 >> (x & 7));
                        }

                        break;
                    case PixelFormat.Gray8:
                        target[x] = color.R;
                        break;
                    default:
                        target[x * 3] = color.R;
                        target[(x * 3) + 1] = color.G;
                        target[(x * 3) + 2] = color.B;
                        break;
                }
            }
        }

        return image;
    }

    /// <summary>
    /// Reads the color table (<see cref="Header.PaletteEntries"/> entries; its bounds were checked against the pixel
    /// data offset by <see cref="Header.Read"/>).
    /// </summary>
    private static RgbaColor[] ReadPalette(byte[] data, Header header)
    {
        int count = header.PaletteEntries;
        int entrySize = header.PaletteEntrySize;
        var palette = new RgbaColor[count];
        for (int i = 0; i < count; i++)
        {
            int p = (int)header.PaletteOffset + (i * entrySize);
            palette[i] = new RgbaColor(data[p + 2], data[p + 1], data[p]);
        }

        return palette;
    }

    private static RasterImage DecodeDirect(byte[] data, Header header, int stride, ImageDecodeLimits limits, CancellationToken cancellationToken)
    {
        ChannelMasks masks = ReadMasks(data, header);
        bool hasAlpha = masks.Alpha.Mask != 0;
        RasterImage image = CreateImage(header, ChooseDirectFormat(masks), limits);
        int bytesPerPixel = header.BitsPerPixel / 8;
        int outputBytes = hasAlpha ? 4 : 3;

        for (int y = 0; y < header.Height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> source = SourceRow(data, header, stride, y);
            Span<byte> target = image.GetRowSpan(y);
            for (int x = 0; x < header.Width; x++)
            {
                ReadOnlySpan<byte> pixel = source.Slice(x * bytesPerPixel, bytesPerPixel);
                int o = x * outputBytes;
                if (bytesPerPixel == 3)
                {
                    target[o] = pixel[2];
                    target[o + 1] = pixel[1];
                    target[o + 2] = pixel[0];
                    continue;
                }

                uint value = bytesPerPixel == 2 ? BinaryPrimitives.ReadUInt16LittleEndian(pixel) : BinaryPrimitives.ReadUInt32LittleEndian(pixel);
                target[o] = masks.Red.Extract(value);
                target[o + 1] = masks.Green.Extract(value);
                target[o + 2] = masks.Blue.Extract(value);
                if (hasAlpha)
                {
                    target[o + 3] = masks.Alpha.Extract(value);
                }
            }
        }

        return image;
    }

    /// <summary>
    /// The channel masks of a 16- or 32-bit image: from the file for BI_BITFIELDS / BI_ALPHABITFIELDS, otherwise the
    /// BI_RGB defaults (5-5-5 for 16 bits; 8-8-8 for 32 bits, whose fourth byte is unused per the
    /// <c>BITMAPINFOHEADER</c> specification, so such images are opaque).
    /// </summary>
    private static ChannelMasks ReadMasks(byte[] data, Header header)
    {
        if (header.Compression is BiBitFields or BiAlphaBitFields)
        {
            // The masks occupy header bytes 40..55 in V2+ headers, or directly follow a 40-byte header: same offset.
            int at = FileHeaderSize + InfoHeaderSize;
            bool alpha = header.Compression == BiAlphaBitFields || header.Size >= 56;
            if (at + (alpha ? 16 : 12) > data.Length)
            {
                throw new ImageCodecException("BMP: the BI_BITFIELDS masks are truncated");
            }

            uint red = ReadU32(data, at);
            uint green = ReadU32(data, at + 4);
            uint blue = ReadU32(data, at + 8);
            uint alphaMask = alpha ? ReadU32(data, at + 12) : 0;
            CheckMasks(header, red, green, blue, alphaMask);
            return new ChannelMasks(new Channel(red), new Channel(green), new Channel(blue), new Channel(alphaMask));
        }

        return header.BitsPerPixel switch
        {
            16 => new ChannelMasks(new Channel(0x7C00), new Channel(0x03E0), new Channel(0x001F), new Channel(0)),
            24 => default, // read byte-wise
            _ => new ChannelMasks(new Channel(0x00FF0000), new Channel(0x0000FF00), new Channel(0x000000FF), new Channel(0)),
        };
    }

    /// <summary>
    /// Rejects channel masks that cannot describe a pixel: bits outside the pixel width, a zero color mask, a
    /// non-contiguous mask, masks that overlap, or a zero alpha mask with BI_ALPHABITFIELDS.
    /// </summary>
    private static void CheckMasks(Header header, uint red, uint green, uint blue, uint alpha)
    {
        uint pixelBits = header.BitsPerPixel == 16 ? 0x0000FFFFu : 0xFFFFFFFFu;
        if (red == 0 || green == 0 || blue == 0)
        {
            throw new ImageCodecException($"BMP: BI_BITFIELDS color mask is zero (red {red:X8}, green {green:X8}, blue {blue:X8})");
        }

        if (header.Compression == BiAlphaBitFields && alpha == 0)
        {
            throw new ImageCodecException("BMP: BI_ALPHABITFIELDS image with a zero alpha mask");
        }

        foreach (uint mask in (ReadOnlySpan<uint>)[red, green, blue, alpha])
        {
            if ((mask & ~pixelBits) != 0)
            {
                throw new ImageCodecException($"BMP: channel mask {mask:X8} has bits outside the {header.BitsPerPixel}-bit pixel");
            }

            ulong shifted = mask == 0 ? 0 : (ulong)(mask >> BitOperations.TrailingZeroCount(mask));
            if (mask != 0 && !BitOperations.IsPow2(shifted + 1))
            {
                throw new ImageCodecException($"BMP: channel mask {mask:X8} is not contiguous");
            }
        }

        if ((red & green) != 0 || (red & blue) != 0 || (green & blue) != 0 || ((red | green | blue) & alpha) != 0)
        {
            throw new ImageCodecException("BMP: channel masks overlap");
        }
    }

    private static ReadOnlySpan<byte> SourceRow(byte[] data, Header header, int stride, int y)
    {
        int storedRow = header.TopDown ? y : header.Height - 1 - y;
        return data.AsSpan((int)(header.PixelOffset + ((long)storedRow * stride)));
    }

    private static RasterImage CreateImage(Header header, PixelFormat format, ImageDecodeLimits limits)
    {
        byte[] pixels = new byte[ImageIO.CheckPixelBuffer(header.Width, header.Height, format, limits, Fmt)];
        return new RasterImage(header.Width, header.Height, format, pixels, header.DpiX, header.DpiY);
    }

    private static uint ReadU32(byte[] data, int at) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(at));


    /// <summary>The fields of the file and DIB headers that the decoder needs, validated.</summary>
    private sealed class Header
    {
        public uint Size { get; private init; }
        public int Width { get; private init; }
        public int Height { get; private init; }
        public bool TopDown { get; private init; }
        public int BitsPerPixel { get; private init; }
        public uint Compression { get; private init; }
        public long PixelOffset { get; private init; }

        /// <summary>The number of color table entries (palette images only; 0 otherwise).</summary>
        public int PaletteEntries { get; private init; }

        /// <summary>3 bytes (BGR) for the core header, otherwise 4 (BGRX).</summary>
        public int PaletteEntrySize { get; private init; }
        public long PaletteOffset { get; private init; }
        public double DpiX { get; private init; }
        public double DpiY { get; private init; }

        private static int ReadI32(byte[] data, int at) => BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(at));

        private static ushort ReadU16(byte[] data, int at) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(at));

        public static Header Read(byte[] data)
        {
            uint size = ReadU32(data, FileHeaderSize);
            if (size != CoreHeaderSize && size < InfoHeaderSize)
            {
                throw new ImageCodecException($"BMP: unsupported DIB header size {size}");
            }

            if (FileHeaderSize + (long)size > data.Length || (size == CoreHeaderSize && data.Length < FileHeaderSize + CoreHeaderSize))
            {
                throw new ImageCodecException("BMP: the DIB header is truncated");
            }

            long width;
            long height;
            int bitsPerPixel;
            int planes;
            uint compression = BiRgb;
            uint colorsUsed = 0;
            double dpiX = 72;
            double dpiY = 72;
            if (size == CoreHeaderSize)
            {
                width = ReadU16(data, 18);
                height = ReadU16(data, 20);
                planes = ReadU16(data, 22);
                bitsPerPixel = ReadU16(data, 24);
            }
            else
            {
                width = ReadI32(data, 18);
                height = ReadI32(data, 22);
                planes = ReadU16(data, 26);
                bitsPerPixel = ReadU16(data, 28);
                compression = ReadU32(data, 30);
                colorsUsed = ReadU32(data, 46);
                (dpiX, dpiY) = ReadResolution(ReadI32(data, 38), ReadI32(data, 42));
            }

            if (planes != 1)
            {
                throw new ImageCodecException($"BMP: the number of planes must be 1, found {planes}");
            }

            CheckEncoding(bitsPerPixel, compression);

            // Channel masks: after a 40-byte header, or inside a V2+ header (red/green/blue at 40..51, alpha at 52..55).
            bool bitFields = compression is BiBitFields or BiAlphaBitFields;
            int maskBytes = compression == BiAlphaBitFields ? 16 : 12;
            if (bitFields && size != InfoHeaderSize && size < InfoHeaderSize + maskBytes)
            {
                throw new ImageCodecException($"BMP: a {size}-byte DIB header cannot hold the BI_BITFIELDS channel masks");
            }

            long paletteOffset = FileHeaderSize + size + (bitFields && size == InfoHeaderSize ? maskBytes : 0);
            int paletteEntries = 0;
            if (bitsPerPixel <= 8)
            {
                int capacity = 1 << bitsPerPixel;
                if (colorsUsed > capacity)
                {
                    throw new ImageCodecException($"BMP: {colorsUsed} colors used exceeds the {capacity} a {bitsPerPixel}-bit image can index");
                }

                paletteEntries = colorsUsed == 0 ? capacity : (int)colorsUsed;
            }

            int entrySize = size == CoreHeaderSize ? 3 : 4;
            long pixelOffset = ReadU32(data, 10);
            long declaredPaletteEntries = bitsPerPixel <= 8 ? paletteEntries : colorsUsed;
            long paletteEnd = paletteOffset + (declaredPaletteEntries * entrySize);
            if (pixelOffset < paletteEnd)
            {
                throw new ImageCodecException(declaredPaletteEntries > 0
                    ? $"BMP: the {declaredPaletteEntries}-entry color table overlaps the pixel data at offset {pixelOffset}"
                    : $"BMP: the pixel data offset {pixelOffset} overlaps the headers ({paletteEnd} bytes)");
            }

            return new Header
            {
                Size = size,
                Width = (int)Math.Clamp(width, int.MinValue, int.MaxValue),
                Height = (int)Math.Clamp(Math.Abs(height), 0, int.MaxValue),
                TopDown = height < 0,
                BitsPerPixel = bitsPerPixel,
                Compression = compression,
                PixelOffset = pixelOffset,
                PaletteOffset = paletteOffset,
                PaletteEntries = paletteEntries,
                PaletteEntrySize = entrySize,
                DpiX = dpiX,
                DpiY = dpiY,
            };
        }

        private static void CheckEncoding(int bitsPerPixel, uint compression)
        {
            switch (compression)
            {
                case BiRgb:
                    if (bitsPerPixel is not (1 or 4 or 8 or 16 or 24 or 32))
                    {
                        throw new ImageCodecException($"BMP: unsupported bit depth {bitsPerPixel}");
                    }

                    break;
                case BiBitFields or BiAlphaBitFields:
                    if (bitsPerPixel is not (16 or 32))
                    {
                        throw new ImageCodecException($"BMP: BI_BITFIELDS needs 16 or 32 bits per pixel, found {bitsPerPixel}");
                    }

                    break;
                case BiRle8 or BiRle4:
                    throw new ImageCodecException("BMP: run-length encoded (RLE4/RLE8) bitmaps are not supported");
                default:
                    throw new ImageCodecException($"BMP: unsupported compression {compression}");
            }
        }

        /// <summary>Pixels per metre to DPI; a missing or invalid axis takes the other's value, or 72.</summary>
        private static (double X, double Y) ReadResolution(int xPelsPerMeter, int yPelsPerMeter)
        {
            int x = xPelsPerMeter > 0 ? xPelsPerMeter : yPelsPerMeter;
            int y = yPelsPerMeter > 0 ? yPelsPerMeter : xPelsPerMeter;
            if (x <= 0 || y <= 0)
            {
                return (72, 72);
            }

            return (ImageIO.SanitizeDpi(x * MetresPerInch), ImageIO.SanitizeDpi(y * MetresPerInch));
        }
    }

    private readonly record struct ChannelMasks(Channel Red, Channel Green, Channel Blue, Channel Alpha);

    /// <summary>One color channel of a direct-color pixel: its mask, and how to scale the masked value to 8 bits.</summary>
    private readonly struct Channel
    {
        private readonly int _shift;
        private readonly uint _max;

        public Channel(uint mask)
        {
            Mask = mask;
            _shift = mask == 0 ? 0 : BitOperations.TrailingZeroCount(mask);
            _max = mask >> _shift;
        }

        public uint Mask { get; }

        public byte Extract(uint pixel)
        {
            if (_max == 0)
            {
                return 0;
            }

            ulong value = (pixel & Mask) >> _shift;
            return (byte)(((value * 255) + (_max / 2)) / _max);
        }
    }
}
