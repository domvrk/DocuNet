using System.Buffers.Binary;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Internal;

namespace DocuNet.Imaging.Png;

/// <summary>Decodes a PNG file held in memory into a <see cref="RasterImage"/>.</summary>
/// <remarks>
/// <para>File layout: an 8-byte signature followed by chunks, each <c>length(4) type(4) data(length) crc(4)</c>:</para>
/// <code>
/// IHDR  width, height, bit depth, color type, interlace     (must come first)
/// PLTE  palette, 3 bytes per entry                          (indexed images)
/// tRNS  transparency: one gray/RGB key, or alpha per palette entry
/// pHYs  pixels per metre                                    (DPI)
/// iCCP  profile name, compression method 0, zlib ICC profile (color management; before PLTE and IDAT)
/// eXIf  raw EXIF profile (a TIFF structure, with the Orientation tag)
/// iTXt  keyword "XML:com.adobe.xmp": the XMP packet (UTF-8, optionally zlib-compressed)
/// IDAT  zlib stream of filtered scanlines (may be split over several chunks)
/// IEND  end of file
/// </code>
/// <para>
/// Each decompressed scanline starts with a filter-type byte; filters predict a byte from its left, upper and
/// upper-left neighbours (bytes, not pixels, <c>bpp</c> bytes apart). Adam7 interlacing stores seven reduced
/// sub-images one after another, each filtered independently.
/// </para>
/// <para>
/// The decoder is strict about everything needed to reconstruct the pixels and tolerant of damaged
/// optional data: a CRC mismatch in a critical chunk (<c>IHDR</c>, <c>PLTE</c>, <c>IDAT</c>, <c>IEND</c>) rejects the
/// file, while an ancillary chunk (lowercase first letter, e.g. <c>tRNS</c>, <c>pHYs</c>, <c>iCCP</c>, <c>tEXt</c>)
/// with a bad CRC is discarded as if absent. A <c>tRNS</c> chunk in a gray+alpha or RGBA image (color types 4 and 6,
/// which already carry alpha and may not have one) is ignored; a malformed <c>tRNS</c> for the other color types is
/// still rejected.
/// </para>
/// </remarks>
internal static class PngDecoder
{
    private const string Fmt = "PNG";

    private const uint ChunkIhdr = 0x49484452; // "IHDR"
    private const uint ChunkPlte = 0x504C5445; // "PLTE"
    private const uint ChunkTrns = 0x74524E53; // "tRNS"
    private const uint ChunkPhys = 0x70485973; // "pHYs"
    private const uint ChunkIccp = 0x69434350; // "iCCP"
    private const uint ChunkExif = 0x65584966; // "eXIf"
    private const uint ChunkItxt = 0x69545874; // "iTXt"
    private const uint ChunkIdat = 0x49444154; // "IDAT"
    private const uint ChunkIend = 0x49454E44; // "IEND"

    /// <summary>
    /// The longest chunk read while identifying a file; the chunks it reads hold at most 768 bytes (a full palette).
    /// </summary>
    private const int MaxHeaderChunkLength = 4096;

    /// <summary>The 8-byte PNG file signature.</summary>
    public static ReadOnlySpan<byte> Signature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>Adam7 passes: (first x, first y, x step, y step).</summary>
    private static readonly (int X, int Y, int Dx, int Dy)[] Adam7Passes =
    [
        (0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2),
    ];

    private static readonly (int X, int Y, int Dx, int Dy)[] SinglePass = [(0, 0, 1, 1)];

    public static RasterImage Decode(byte[] data, ImageDecodeLimits limits) => Decode(data, limits, preserveHighBitDepth: false);

    /// <summary>
    /// Decodes a PNG; with <paramref name="preserveHighBitDepth"/>, 16-bit images decode to <c>Gray16</c>, <c>Rgb48</c> or
    /// (with alpha or <c>tRNS</c>) <c>Rgba64</c> at full precision instead of keeping the high byte of every sample.
    /// </summary>
    public static RasterImage Decode(byte[] data, ImageDecodeLimits limits, bool preserveHighBitDepth, CancellationToken cancellationToken = default)
    {
        if (!data.AsSpan().StartsWith(Signature))
        {
            throw new ImageCodecException("PNG: missing PNG signature");
        }

        var state = new PngState { PreserveHighBitDepth = preserveHighBitDepth };
        ReadChunks(data, state, limits, cancellationToken);
        // The profile describes the source samples: gray for color types 0 and 4 even when alpha or a tRNS key expands
        // them to RGBA, RGB for color types 2, 3 and 6.
        bool sourceGray = state.Header is { ColorType: 0 or 4 };
        return ImageIO.AttachIccProfile(DecodePixels(state, limits, cancellationToken), state.IccProfile, sourceGray)
            .WithMetadataSharingBuffer(state.Exif, state.Xmp);
    }

    /// <summary>
    /// Reads the chunks before the image data: the size from <c>IHDR</c>, the resolution from <c>pHYs</c>, and
    /// <c>PLTE</c>/<c>tRNS</c>, which decide the decoded pixel format. Stops at the first <c>IDAT</c> chunk header, or where
    /// a file cut off between chunks ends.
    /// </summary>
    /// <exception cref="ImageCodecException">A header chunk is malformed or truncated, or the image is over the limits.</exception>
    public static ValueTask<DocumentInfo> IdentifyAsync(HeaderReader reader, ImageDecodeLimits limits) =>
        IdentifyAsync(reader, limits, preserveHighBitDepth: false);

    /// <summary>
    /// As <see cref="IdentifyAsync(HeaderReader, ImageDecodeLimits)"/>; with <paramref name="preserveHighBitDepth"/> the
    /// reported pixel format of a 16-bit image is the one <see cref="Decode(byte[], ImageDecodeLimits, bool, CancellationToken)"/> returns
    /// (<c>Gray16</c>, <c>Rgb48</c> or <c>Rgba64</c>).
    /// </summary>
    public static async ValueTask<DocumentInfo> IdentifyAsync(HeaderReader reader, ImageDecodeLimits limits, bool preserveHighBitDepth)
    {
        byte[] prefix = new byte[8];
        if (!await reader.TryReadAsync(prefix).ConfigureAwait(false) || !prefix.AsSpan().SequenceEqual(Signature))
        {
            throw new ImageCodecException("PNG: missing PNG signature");
        }

        var state = new PngState { PreserveHighBitDepth = preserveHighBitDepth };
        while (await reader.TryReadAsync(prefix).ConfigureAwait(false))
        {
            uint length = BinaryPrimitives.ReadUInt32BigEndian(prefix);
            uint type = BinaryPrimitives.ReadUInt32BigEndian(prefix.AsSpan(4));
            ValidateChunkType(prefix.AsSpan(4));
            if ((state.Header is null) != (type == ChunkIhdr))
            {
                throw new ImageCodecException("PNG: IHDR must be the first chunk and appear only once");
            }

            if (type == ChunkIdat)
            {
                break;
            }

            if (type == ChunkExif)
            {
                if (!state.ExifSeen)
                {
                    if (length <= (long)limits.MaxExifProfileBytes + ExifMetadata.JpegIdentifier.Length && length + 4L <= Array.MaxLength)
                    {
                        byte[] exifChunk = await reader.ReadAsync((int)length + 4).ConfigureAwait(false);
                        if (CheckCrc(prefix.AsSpan(4), BinaryPrimitives.ReadUInt32BigEndian(exifChunk.AsSpan((int)length)), Crc32.Append(Crc32.Compute(prefix.AsSpan(4)), exifChunk.AsSpan(0, (int)length))))
                        {
                            ReadExif(exifChunk.AsSpan(0, (int)length), state, limits);
                        }

                        continue;
                    }

                    state.ExifSeen = true;
                }

                await reader.SkipAsync(length + 4L).ConfigureAwait(false);
                continue;
            }

            if (type is not (ChunkIhdr or ChunkPlte or ChunkTrns or ChunkPhys))
            {
                if (type == ChunkIend)
                {
                    throw new ImageCodecException("PNG: missing IDAT chunk");
                }

                if (!IsAncillary(prefix.AsSpan(4)))
                {
                    throw new ImageCodecException($"PNG: unsupported critical chunk '{ChunkName(prefix.AsSpan(4))}'");
                }

                await reader.SkipAsync(length + 4L).ConfigureAwait(false);
                continue;
            }

            if (length > MaxHeaderChunkLength)
            {
                throw new ImageCodecException($"PNG: chunk '{ChunkName(prefix.AsSpan(4))}' has invalid length {length}");
            }

            byte[] body = await reader.ReadAsync((int)length + 4).ConfigureAwait(false);
            ReadHeaderChunk(type, prefix, body, state, limits);
        }

        PngHeader header = state.Header ?? throw new ImageCodecException("PNG: missing IHDR chunk");
        ValidatePaletteAndTransparency(header, state);
        return new DocumentInfo(
            DocumentFormat.Png, header.Width, header.Height, state.DpiX, state.DpiY, pageCount: 1, ChooseFormat(header, state))
        {
            Orientation = state.Exif is { } exif && ExifMetadata.TryGetOrientation(exif, out ExifOrientation orientation) ? orientation : null,
        };
    }

    /// <summary>Checks and applies one <c>IHDR</c>, <c>PLTE</c>, <c>tRNS</c> or <c>pHYs</c> chunk while identifying.</summary>
    /// <param name="type">The chunk type.</param>
    /// <param name="prefix">The chunk's length and type bytes.</param>
    /// <param name="bodyAndCrc">The chunk data followed by its 4-byte CRC.</param>
    /// <param name="state">Receives the chunk's content.</param>
    /// <param name="limits">Decode budgets.</param>
    private static void ReadHeaderChunk(uint type, ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> bodyAndCrc, PngState state, ImageDecodeLimits limits)
    {
        ReadOnlySpan<byte> typeBytes = prefix[4..];
        ReadOnlySpan<byte> body = bodyAndCrc[..^4];
        byte[] covered = [.. typeBytes, .. body];
        uint storedCrc = BinaryPrimitives.ReadUInt32BigEndian(bodyAndCrc[^4..]);
        if (CheckCrc(typeBytes, storedCrc, Crc32.Compute(covered)))
        {
            CheckChunkOrder(type, typeBytes, state);
            ApplyHeaderChunk(type, body, state, limits);
        }
    }

    /// <summary>Returns true for a matching CRC, and false for a damaged ancillary chunk, which is discarded as if absent (PNG §13.2).</summary>
    /// <exception cref="ImageCodecException">A critical chunk is damaged.</exception>
    private static bool CheckCrc(ReadOnlySpan<byte> typeBytes, uint storedCrc, uint actualCrc)
    {
        if (storedCrc == actualCrc)
        {
            return true;
        }

        return IsAncillary(typeBytes)
            ? false
            : throw new ImageCodecException(
                $"PNG: CRC mismatch in chunk '{ChunkName(typeBytes)}' (stored 0x{storedCrc:X8}, computed 0x{actualCrc:X8})");
    }

    /// <summary>Applies an <c>IHDR</c>, <c>PLTE</c>, <c>tRNS</c> or <c>pHYs</c> chunk.</summary>
    private static void ApplyHeaderChunk(uint type, ReadOnlySpan<byte> body, PngState state, ImageDecodeLimits limits)
    {
        switch (type)
        {
            case ChunkIhdr:
                state.Header = ReadHeader(body, limits);
                break;
            case ChunkPlte:
                ReadPalette(body, state);
                break;
            case ChunkPhys:
                ReadPhysicalSize(body, state);
                break;
            case ChunkTrns when state.Header!.Value.ColorType is not (4 or 6): // prohibited with a full alpha channel (PNG §11.3.2.1); ignored
                if (state.Palette is null && state.Header.Value.ColorType == 3)
                {
                    throw new ImageCodecException("PNG: tRNS chunk must follow the PLTE chunk");
                }

                state.Transparency = body.ToArray();
                break;
            default:
                break;
        }
    }

    private static void ReadChunks(byte[] data, PngState state, ImageDecodeLimits limits, CancellationToken cancellationToken)
    {
        int pos = Signature.Length;
        bool first = true;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (data.Length - pos < 12)
            {
                throw new ImageCodecException("PNG: file is truncated (missing IEND chunk)");
            }

            uint length = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos));
            if (length > (uint)(data.Length - pos - 12))
            {
                throw new ImageCodecException($"PNG: chunk length {length} at offset {pos} runs past the end of the file");
            }

            ReadOnlySpan<byte> typeBytes = data.AsSpan(pos + 4, 4);
            uint type = BinaryPrimitives.ReadUInt32BigEndian(typeBytes);
            ReadOnlySpan<byte> body = data.AsSpan(pos + 8, (int)length);
            uint storedCrc = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos + 8 + (int)length));
            uint actualCrc = Crc32.Compute(data.AsSpan(pos + 4, 4 + (int)length));
            ValidateChunkType(typeBytes);
            if (first != (type == ChunkIhdr))
            {
                throw new ImageCodecException("PNG: IHDR must be the first chunk and appear only once");
            }

            first = false;
            pos += 12 + (int)length;
            if (!CheckCrc(typeBytes, storedCrc, actualCrc))
            {
                continue;
            }

            CheckChunkOrder(type, typeBytes, state);

            switch (type)
            {
                case ChunkIhdr or ChunkPlte or ChunkTrns or ChunkPhys:
                    ApplyHeaderChunk(type, body, state, limits);
                    break;
                case ChunkIccp:
                    ReadIccProfile(data.AsMemory(pos - 4 - (int)length, (int)length), state, limits);
                    break;
                case ChunkExif:
                    ReadExif(body, state, limits);
                    break;
                case ChunkItxt:
                    ReadXmp(data.AsMemory(pos - 4 - (int)length, (int)length), state, limits);
                    break;
                case ChunkIdat:
                    state.CompressedData.Write(body);
                    break;
                case ChunkIend:
                    if (length != 0)
                    {
                        throw new ImageCodecException("PNG: IEND chunk must be empty");
                    }

                    return;
                default:
                    // Ancillary chunks (lowercase first letter) are safe to ignore; unknown critical ones are not.
                    if (!IsAncillary(typeBytes))
                    {
                        throw new ImageCodecException($"PNG: unsupported critical chunk '{ChunkName(typeBytes)}'");
                    }

                    break;
            }
        }
    }

    /// <summary>
    /// Enforces the chunk ordering rules of PNG §5.6: PLTE, tRNS and pHYs at most once and before the first
    /// IDAT, and all IDAT chunks consecutive.
    /// </summary>
    private static void CheckChunkOrder(uint type, ReadOnlySpan<byte> typeBytes, PngState state)
    {
        if (type == ChunkIdat)
        {
            if (state.IdatEnded)
            {
                throw new ImageCodecException("PNG: IDAT chunks must be consecutive");
            }

            state.InIdat = true;
            return;
        }

        if (state.InIdat)
        {
            state.InIdat = false;
            state.IdatEnded = true;
        }

        if (type is not (ChunkPlte or ChunkTrns or ChunkPhys))
        {
            return;
        }

        if (state.IdatEnded)
        {
            throw new ImageCodecException($"PNG: '{ChunkName(typeBytes)}' chunk must appear before the image data");
        }

        if (type == ChunkTrns && state.Header is { ColorType: 4 or 6 })
        {
            // Prohibited with a full alpha channel and ignored (see Decode): it takes no part in the duplicate and
            // PLTE ordering rules, so an ignored tRNS cannot fail an otherwise valid image.
            return;
        }

        if (!state.SeenChunks.Add(type))
        {
            throw new ImageCodecException($"PNG: duplicate '{ChunkName(typeBytes)}' chunk");
        }

        if (type == ChunkPlte && state.SeenChunks.Contains(ChunkTrns))
        {
            throw new ImageCodecException("PNG: PLTE chunk must appear before tRNS");
        }
    }

    private static void ValidateChunkType(ReadOnlySpan<byte> type)
    {
        foreach (byte b in type)
        {
            if (!char.IsAsciiLetter((char)b))
            {
                throw new ImageCodecException("PNG: invalid chunk type (chunk types are four ASCII letters)");
            }
        }
    }

    /// <summary>True for an ancillary chunk type: bit 5 of the first byte set (a lowercase first letter).</summary>
    private static bool IsAncillary(ReadOnlySpan<byte> type) => (type[0] & 0x20) != 0;

    private static string ChunkName(ReadOnlySpan<byte> type) => System.Text.Encoding.ASCII.GetString(type);

    private static PngHeader ReadHeader(ReadOnlySpan<byte> body, ImageDecodeLimits limits)
    {
        if (body.Length != 13)
        {
            throw new ImageCodecException("PNG: IHDR chunk must be 13 bytes long");
        }

        uint width = BinaryPrimitives.ReadUInt32BigEndian(body);
        uint height = BinaryPrimitives.ReadUInt32BigEndian(body[4..]);
        ImageIO.CheckDimensions(width, height, limits, Fmt);

        var header = new PngHeader((int)width, (int)height, body[8], body[9], body[12]);
        bool validDepth = header.ColorType switch
        {
            0 => header.BitDepth is 1 or 2 or 4 or 8 or 16,
            3 => header.BitDepth is 1 or 2 or 4 or 8,
            2 or 4 or 6 => header.BitDepth is 8 or 16,
            _ => throw new ImageCodecException($"PNG: invalid color type {header.ColorType}"),
        };

        if (!validDepth)
        {
            throw new ImageCodecException($"PNG: bit depth {header.BitDepth} is not allowed for color type {header.ColorType}");
        }

        if (body[10] != 0 || body[11] != 0)
        {
            throw new ImageCodecException("PNG: unknown compression or filter method");
        }

        if (header.Interlace > 1)
        {
            throw new ImageCodecException($"PNG: unknown interlace method {header.Interlace}");
        }

        return header;
    }

    private static void ReadPalette(ReadOnlySpan<byte> body, PngState state)
    {
        if (body.Length == 0 || body.Length % 3 != 0 || body.Length > 256 * 3)
        {
            throw new ImageCodecException("PNG: PLTE chunk must hold 1 to 256 RGB entries");
        }

        state.Palette = body.ToArray();
    }

    private static void ReadPhysicalSize(ReadOnlySpan<byte> body, PngState state)
    {
        if (body.Length != 9)
        {
            throw new ImageCodecException("PNG: pHYs chunk must be 9 bytes long");
        }

        uint ppmX = BinaryPrimitives.ReadUInt32BigEndian(body);
        uint ppmY = BinaryPrimitives.ReadUInt32BigEndian(body[4..]);
        if (body[8] == 1 && ppmX > 0 && ppmY > 0)
        {
            // Unit 1 = metre; 0.0254 metres per inch.
            state.DpiX = ImageIO.SanitizeDpi(ppmX * 0.0254);
            state.DpiY = ImageIO.SanitizeDpi(ppmY * 0.0254);
        }
    }

    /// <summary>
    /// Reads an <c>iCCP</c> chunk (PNG §11.3.3.3): a 1–79 byte Latin-1 profile name, a NUL, compression method 0 and
    /// the zlib-compressed profile. The chunk is optional metadata, so only the first one is considered, and it is
    /// ignored rather than failing the image when it is misplaced (it must precede <c>PLTE</c> and <c>IDAT</c>), has an
    /// invalid name, an unknown compression method, an incomplete or corrupt zlib stream, or a profile over
    /// <see cref="ImageDecodeLimits.MaxIccProfileBytes"/>. Inflation stops at the budget, so a decompression bomb costs
    /// nothing more.
    /// </summary>
    private static void ReadIccProfile(ReadOnlyMemory<byte> body, PngState state, ImageDecodeLimits limits)
    {
        if (state.IccChunkSeen)
        {
            return;
        }

        state.IccChunkSeen = true;
        if (state.Palette is not null || state.InIdat || state.IdatEnded || state.CompressedData.Length > 0)
        {
            return; // after PLTE or the image data: not a valid iCCP position
        }

        int nul = body.Span[..Math.Min(body.Length, 81)].IndexOf((byte)0);
        if (nul < 1 || !IsValidKeyword(body.Span[..nul]) || nul + 1 >= body.Length || body.Span[nul + 1] != 0)
        {
            return; // missing or invalid name, or an unknown compression method
        }

        state.IccProfile = ImageIO.TryInflateBounded(body[(nul + 2)..], limits.MaxIccProfileBytes);
    }

    /// <summary>
    /// Keeps the first <c>eXIf</c> chunk's EXIF profile when it is not empty and within
    /// <see cref="ImageDecodeLimits.MaxExifProfileBytes"/> (later ones are ignored). A leading JPEG <c>"Exif\0\0"</c>
    /// identifier, which some writers wrongly include, is dropped.
    /// </summary>
    private static void ReadExif(ReadOnlySpan<byte> body, PngState state, ImageDecodeLimits limits)
    {
        if (state.ExifSeen)
        {
            return;
        }

        state.ExifSeen = true;
        ReadOnlySpan<byte> exif = ExifMetadata.SkipJpegIdentifier(body);
        if (!exif.IsEmpty && exif.Length <= limits.MaxExifProfileBytes)
        {
            state.Exif = exif.ToArray();
        }
    }

    /// <summary>The <c>iTXt</c> keyword under which XMP packets are stored.</summary>
    internal static ReadOnlySpan<byte> XmpKeyword => "XML:com.adobe.xmp"u8;

    /// <summary>
    /// Keeps the XMP packet of the first well-formed <c>iTXt</c> chunk with the keyword <c>XML:com.adobe.xmp</c>
    /// (keyword, NUL, compression flag, compression method, language tag, NUL, translated keyword, NUL, text), inflating
    /// it when compressed, as long as it is within <see cref="ImageDecodeLimits.MaxXmpProfileBytes"/>; anything
    /// malformed or over the limit is ignored.
    /// </summary>
    private static void ReadXmp(ReadOnlyMemory<byte> body, PngState state, ImageDecodeLimits limits)
    {
        ReadOnlySpan<byte> span = body.Span;
        if (state.Xmp is not null || !span.StartsWith(XmpKeyword) || span.Length < XmpKeyword.Length + 5 || span[XmpKeyword.Length] != 0)
        {
            return;
        }

        int flagPos = XmpKeyword.Length + 1;
        byte compressed = span[flagPos];
        byte method = span[flagPos + 1];
        int languageEnd = span[(flagPos + 2)..].IndexOf((byte)0);
        if (languageEnd < 0)
        {
            return;
        }

        int translatedStart = flagPos + 2 + languageEnd + 1;
        int translatedEnd = span[translatedStart..].IndexOf((byte)0);
        if (translatedEnd < 0)
        {
            return;
        }

        int textStart = translatedStart + translatedEnd + 1;
        ReadOnlyMemory<byte> text = body[textStart..];
        if (compressed == 0)
        {
            if (!text.IsEmpty && text.Length <= limits.MaxXmpProfileBytes)
            {
                state.Xmp = text.ToArray();
            }
        }
        else if (compressed == 1 && method == 0)
        {
            state.Xmp = ImageIO.TryInflateBounded(text, limits.MaxXmpProfileBytes);
        }
    }

    /// <summary>
    /// True for a valid PNG keyword (PNG §11.3.4.2, used by <c>iCCP</c> profile names): 1–79 printable Latin-1
    /// characters (0x20–0x7E, 0xA1–0xFF) without leading, trailing or consecutive spaces.
    /// </summary>
    internal static bool IsValidKeyword(ReadOnlySpan<byte> keyword)
    {
        if (keyword.Length is < 1 or > 79 || keyword[0] == ' ' || keyword[^1] == ' ')
        {
            return false;
        }

        for (int i = 0; i < keyword.Length; i++)
        {
            byte c = keyword[i];
            if (c is < 0x20 or (> 0x7E and < 0xA1) || (c == ' ' && keyword[i - 1] == ' '))
            {
                return false;
            }
        }

        return true;
    }

    private static RasterImage DecodePixels(PngState state, ImageDecodeLimits limits, CancellationToken cancellationToken)
    {
        PngHeader header = state.Header ?? throw new ImageCodecException("PNG: missing IHDR chunk");
        if (state.CompressedData.Length == 0)
        {
            throw new ImageCodecException("PNG: missing IDAT chunk");
        }

        ValidatePaletteAndTransparency(header, state);

        int channels = header.ColorType switch { 2 => 3, 4 => 2, 6 => 4, _ => 1 };
        int bitsPerPixel = channels * header.BitDepth;
        var passes = header.Interlace == 1 ? Adam7Passes : SinglePass;

        // Total size of the decompressed, still-filtered data: one filter byte plus the packed pixels per row.
        long rawSize = 0;
        int maxRowBytes = 0;
        foreach (var (x0, y0, dx, dy) in passes)
        {
            long passWidth = PassSize(header.Width, x0, dx);
            long passHeight = PassSize(header.Height, y0, dy);
            if (passWidth > 0 && passHeight > 0)
            {
                long rowBytes = ((passWidth * bitsPerPixel) + 7) / 8;
                rawSize += passHeight * (1 + rowBytes);
                maxRowBytes = (int)Math.Max(maxRowBytes, Math.Min(rowBytes, int.MaxValue));
            }
        }

        byte[] raw = new byte[ImageIO.CheckBuffer(rawSize, limits, Fmt, "decompressed scanline data")];
        PixelFormat format = ChooseFormat(header, state);
        byte[] pixels = new byte[ImageIO.CheckPixelBuffer(header.Width, header.Height, format, limits, Fmt)];

        ImageIO.InflateExact(state.CompressedData.GetBuffer().AsMemory(0, (int)state.CompressedData.Length), raw, Fmt, "image data", cancellationToken);

        var image = new RasterImage(header.Width, header.Height, format, pixels, state.DpiX, state.DpiY);
        var emitter = new PixelEmitter(header, state, image);
        int filterStride = Math.Max(1, bitsPerPixel / 8);
        byte[] zeroRow = new byte[maxRowBytes];
        int offset = 0;

        foreach (var (x0, y0, dx, dy) in passes)
        {
            int passWidth = PassSize(header.Width, x0, dx);
            int passHeight = PassSize(header.Height, y0, dy);
            if (passWidth == 0 || passHeight == 0)
            {
                continue;
            }

            int rowBytes = (int)((((long)passWidth * bitsPerPixel) + 7) / 8);
            ReadOnlySpan<byte> prior = zeroRow.AsSpan(0, rowBytes);
            for (int r = 0; r < passHeight; r++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                byte filter = raw[offset];
                Span<byte> row = raw.AsSpan(offset + 1, rowBytes);
                Unfilter(filter, row, prior, filterStride);
                emitter.EmitRow(row, passWidth, y0 + (r * dy), x0, dx);
                prior = row;
                offset += 1 + rowBytes;
            }
        }

        return image;
    }

    private static int PassSize(int size, int start, int step) => size > start ? (size - start + step - 1) / step : 0;

    private static void ValidatePaletteAndTransparency(PngHeader header, PngState state)
    {
        if (header.ColorType == 3 && state.Palette is null)
        {
            throw new ImageCodecException("PNG: indexed-color image has no PLTE chunk");
        }

        if (header.ColorType is 0 or 4 && state.Palette is not null)
        {
            throw new ImageCodecException("PNG: PLTE chunk is not allowed in a grayscale image");
        }

        if (header.ColorType == 3 && state.Palette!.Length / 3 > 1 << header.BitDepth)
        {
            throw new ImageCodecException(
                $"PNG: PLTE has {state.Palette.Length / 3} entries, more than a {header.BitDepth}-bit index can address");
        }

        if (state.Transparency is not { } trns)
        {
            return;
        }

        bool valid = header.ColorType switch
        {
            0 => trns.Length == 2,
            2 => trns.Length == 6,
            3 => trns.Length <= state.Palette!.Length / 3,
            _ => false,
        };

        if (!valid)
        {
            throw new ImageCodecException($"PNG: tRNS chunk is invalid for color type {header.ColorType}");
        }
    }

    private static PixelFormat ChooseFormat(PngHeader header, PngState state)
    {
        bool hasKey = state.Transparency is not null;
        if (state.PreserveHighBitDepth && header.BitDepth == 16)
        {
            return header.ColorType switch
            {
                0 when !hasKey => PixelFormat.Gray16,
                2 when !hasKey => PixelFormat.Rgb48,
                _ => PixelFormat.Rgba64,
            };
        }

        return header.ColorType switch
        {
            0 when hasKey => PixelFormat.Rgba32,
            0 when header.BitDepth == 1 => PixelFormat.Mono1,
            0 => PixelFormat.Gray8,
            2 or 3 when !hasKey => PixelFormat.Rgb24,
            _ => PixelFormat.Rgba32,
        };
    }

    /// <summary>Reverses the PNG filter of one scanline in place (PNG spec §9).</summary>
    private static void Unfilter(byte filter, Span<byte> row, ReadOnlySpan<byte> prior, int bpp)
    {
        switch (filter)
        {
            case 0: // None
                break;
            case 1: // Sub: left
                for (int i = bpp; i < row.Length; i++)
                {
                    row[i] += row[i - bpp];
                }

                break;
            case 2: // Up: above
                for (int i = 0; i < row.Length; i++)
                {
                    row[i] += prior[i];
                }

                break;
            case 3: // Average of left and above
                for (int i = 0; i < row.Length; i++)
                {
                    int left = i >= bpp ? row[i - bpp] : 0;
                    row[i] += (byte)((left + prior[i]) >> 1);
                }

                break;
            case 4: // Paeth predictor
                for (int i = 0; i < row.Length; i++)
                {
                    int left = i >= bpp ? row[i - bpp] : 0;
                    int upLeft = i >= bpp ? prior[i - bpp] : 0;
                    row[i] += (byte)Paeth(left, prior[i], upLeft);
                }

                break;
            default:
                throw new ImageCodecException($"PNG: invalid scanline filter type {filter}");
        }
    }

    /// <summary>The Paeth predictor: whichever of left, above, upper-left is closest to left + above - upper-left.</summary>
    internal static int Paeth(int a, int b, int c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a);
        int pb = Math.Abs(p - b);
        int pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc)
        {
            return a;
        }

        return pb <= pc ? b : c;
    }

    private readonly record struct PngHeader(int Width, int Height, byte BitDepth, byte ColorType, byte Interlace);

    private sealed class PngState
    {
        public PngHeader? Header { get; set; }
        public byte[]? Palette { get; set; }
        public byte[]? Transparency { get; set; }
        public double DpiX { get; set; } = 72.0;

        /// <summary>True to decode 16-bit samples to the 16-bit pixel formats instead of keeping their high byte.</summary>
        public bool PreserveHighBitDepth { get; init; }
        public double DpiY { get; set; } = 72.0;
        public MemoryStream CompressedData { get; } = new();

        /// <summary>The inflated <c>iCCP</c> profile, or null when absent, malformed or over budget.</summary>
        public byte[]? IccProfile { get; set; }

        /// <summary>True once an <c>iCCP</c> chunk was seen (later ones are ignored).</summary>
        public bool IccChunkSeen { get; set; }

        /// <summary>The <c>eXIf</c> EXIF profile, or null when absent or over budget.</summary>
        public byte[]? Exif { get; set; }

        /// <summary>True once an intact <c>eXIf</c> chunk was seen (later ones are ignored).</summary>
        public bool ExifSeen { get; set; }

        /// <summary>The XMP packet of an <c>iTXt</c> chunk, or null when absent, malformed or over budget.</summary>
        public byte[]? Xmp { get; set; }

        /// <summary>The once-only ancillary/palette chunk types seen so far.</summary>
        public HashSet<uint> SeenChunks { get; } = [];

        /// <summary>True while reading a run of IDAT chunks.</summary>
        public bool InIdat { get; set; }

        /// <summary>True once a chunk other than IDAT followed the IDAT run.</summary>
        public bool IdatEnded { get; set; }
    }

    /// <summary>Converts unfiltered scanlines into the output pixel format.</summary>
    private sealed class PixelEmitter
    {
        private readonly int _bitDepth;
        private readonly int _colorType;
        private readonly byte[] _palette;
        private readonly byte[]? _trns;
        private readonly RasterImage _image;

        /// <summary>True when the output keeps 16-bit samples (<c>Gray16</c>, <c>Rgb48</c>, <c>Rgba64</c>).</summary>
        private readonly bool _wide;

        public PixelEmitter(PngHeader header, PngState state, RasterImage image)
        {
            _wide = image.Format.Is16Bit();
            _bitDepth = header.BitDepth;
            _colorType = header.ColorType;
            _palette = state.Palette ?? [];
            _trns = state.Transparency;
            _image = image;
        }

        public void EmitRow(ReadOnlySpan<byte> row, int count, int y, int x0, int dx)
        {
            Span<byte> output = _image.GetRowSpan(y);
            for (int i = 0, x = x0; i < count; i++, x += dx)
            {
                switch (_colorType)
                {
                    case 0:
                        EmitGray(row, output, i, x);
                        break;
                    case 2:
                        EmitRgb(row, output, i, x);
                        break;
                    case 3:
                        EmitIndexed(row, output, i, x);
                        break;
                    case 4 when _wide:
                    {
                        int g = SampleReader.Read(row, i * 2, _bitDepth);
                        Put16(output, x, g, g, g, SampleReader.Read(row, (i * 2) + 1, _bitDepth));
                        break;
                    }

                    case 6 when _wide:
                    {
                        int s = i * 4;
                        Put16(
                            output,
                            x,
                            SampleReader.Read(row, s, _bitDepth),
                            SampleReader.Read(row, s + 1, _bitDepth),
                            SampleReader.Read(row, s + 2, _bitDepth),
                            SampleReader.Read(row, s + 3, _bitDepth));
                        break;
                    }

                    case 4:
                    {
                        byte g = SampleReader.To8Bit(SampleReader.Read(row, i * 2, _bitDepth), _bitDepth);
                        byte a = SampleReader.To8Bit(SampleReader.Read(row, (i * 2) + 1, _bitDepth), _bitDepth);
                        Put(output, x, g, g, g, a);
                        break;
                    }

                    default:
                    {
                        int s = i * 4;
                        Put(
                            output,
                            x,
                            SampleReader.To8Bit(SampleReader.Read(row, s, _bitDepth), _bitDepth),
                            SampleReader.To8Bit(SampleReader.Read(row, s + 1, _bitDepth), _bitDepth),
                            SampleReader.To8Bit(SampleReader.Read(row, s + 2, _bitDepth), _bitDepth),
                            SampleReader.To8Bit(SampleReader.Read(row, s + 3, _bitDepth), _bitDepth));
                        break;
                    }
                }
            }
        }

        private void EmitGray(ReadOnlySpan<byte> row, Span<byte> output, int i, int x)
        {
            int sample = SampleReader.Read(row, i, _bitDepth);
            if (_image.Format == PixelFormat.Mono1)
            {
                if (sample != 0)
                {
                    output[x >> 3] |= (byte)(0x80 >> (x & 7));
                }

                return;
            }

            if (_wide)
            {
                int key16 = _trns is null ? -1 : (_trns[0] << 8) | _trns[1];
                Put16(output, x, sample, sample, sample, sample == key16 ? 0 : 65535);
                return;
            }

            byte g = SampleReader.To8Bit(sample, _bitDepth);
            if (_trns is null)
            {
                output[x] = g;
                return;
            }

            int key = (_trns[0] << 8) | _trns[1];
            Put(output, x, g, g, g, sample == key ? (byte)0 : (byte)255);
        }

        private void EmitRgb(ReadOnlySpan<byte> row, Span<byte> output, int i, int x)
        {
            int r = SampleReader.Read(row, i * 3, _bitDepth);
            int g = SampleReader.Read(row, (i * 3) + 1, _bitDepth);
            int b = SampleReader.Read(row, (i * 3) + 2, _bitDepth);
            byte alpha = 255;
            if (_trns is not null
                && r == ((_trns[0] << 8) | _trns[1])
                && g == ((_trns[2] << 8) | _trns[3])
                && b == ((_trns[4] << 8) | _trns[5]))
            {
                alpha = 0;
            }

            if (_wide)
            {
                Put16(output, x, r, g, b, alpha == 0 ? 0 : 65535);
                return;
            }

            Put(output, x, SampleReader.To8Bit(r, _bitDepth), SampleReader.To8Bit(g, _bitDepth), SampleReader.To8Bit(b, _bitDepth), alpha);
        }

        /// <summary>Writes 16-bit samples to pixel <paramref name="x"/> of a <c>Gray16</c>, <c>Rgb48</c> or <c>Rgba64</c> row.</summary>
        private void Put16(Span<byte> output, int x, int r, int g, int b, int a)
        {
            switch (_image.Format)
            {
                case PixelFormat.Gray16:
                    BinaryPrimitives.WriteUInt16LittleEndian(output[(x * 2)..], (ushort)g);
                    break;
                case PixelFormat.Rgb48:
                {
                    int d = x * 6;
                    BinaryPrimitives.WriteUInt16LittleEndian(output[d..], (ushort)r);
                    BinaryPrimitives.WriteUInt16LittleEndian(output[(d + 2)..], (ushort)g);
                    BinaryPrimitives.WriteUInt16LittleEndian(output[(d + 4)..], (ushort)b);
                    break;
                }
                default:
                {
                    int d = x * 8;
                    BinaryPrimitives.WriteUInt16LittleEndian(output[d..], (ushort)r);
                    BinaryPrimitives.WriteUInt16LittleEndian(output[(d + 2)..], (ushort)g);
                    BinaryPrimitives.WriteUInt16LittleEndian(output[(d + 4)..], (ushort)b);
                    BinaryPrimitives.WriteUInt16LittleEndian(output[(d + 6)..], (ushort)a);
                    break;
                }
            }
        }

        private void EmitIndexed(ReadOnlySpan<byte> row, Span<byte> output, int i, int x)
        {
            int index = SampleReader.Read(row, i, _bitDepth);
            int p = index * 3;
            if (p + 2 >= _palette.Length)
            {
                throw new ImageCodecException($"PNG: palette index {index} is outside the {_palette.Length / 3}-entry palette");
            }

            byte alpha = _trns is not null && index < _trns.Length ? _trns[index] : (byte)255;
            Put(output, x, _palette[p], _palette[p + 1], _palette[p + 2], alpha);
        }

        private void Put(Span<byte> output, int x, byte r, byte g, byte b, byte a)
        {
            if (_image.Format == PixelFormat.Rgb24)
            {
                int d = x * 3;
                output[d] = r;
                output[d + 1] = g;
                output[d + 2] = b;
            }
            else
            {
                int d = x * 4;
                output[d] = r;
                output[d + 1] = g;
                output[d + 2] = b;
                output[d + 3] = a;
            }
        }
    }
}
