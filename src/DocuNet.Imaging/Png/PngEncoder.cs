using System.Buffers.Binary;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Internal;

namespace DocuNet.Imaging.Png;

/// <summary>
/// Writes a <see cref="RasterImage"/> as a non-interlaced PNG in its native pixel format: <c>Rgb48</c>, <c>Rgba64</c>
/// and <c>Gray16</c> as 16-bit color types 2, 6 and 0, <c>GrayAlpha16</c> as 8-bit gray + alpha (color type 4), and
/// <c>Bgra32</c>/<c>Bgr24</c> as 8-bit RGBA/RGB.
/// </summary>
internal static class PngEncoder
{
    private const int MaxIdatChunk = 256 * 1024;

    /// <summary>How many bytes of 16-bit samples are swapped between two cancellation checks.</summary>
    private const int CancellationCheckBytes = 1024 * 1024;

    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static void Encode(RasterImage image, Stream output, CancellationToken cancellationToken = default)
    {
        // BGR has no PNG color type: swap to RGB (lossless, metadata kept).
        image = image.Format switch
        {
            PixelFormat.Bgra32 => image.ConvertTo(PixelFormat.Rgba32),
            PixelFormat.Bgr24 => image.ConvertTo(PixelFormat.Rgb24),
            _ => image,
        };

        (byte colorType, byte bitDepth, int bytesPerPixel) = image.Format switch
        {
            PixelFormat.Rgba32 => ((byte)6, (byte)8, 4),
            PixelFormat.Rgb24 => ((byte)2, (byte)8, 3),
            PixelFormat.Gray8 => ((byte)0, (byte)8, 1),
            PixelFormat.Mono1 => ((byte)0, (byte)1, 1),
            PixelFormat.GrayAlpha16 => ((byte)4, (byte)8, 2),
            PixelFormat.Rgba64 => ((byte)6, (byte)16, 8),
            PixelFormat.Rgb48 => ((byte)2, (byte)16, 6),
            PixelFormat.Gray16 => ((byte)0, (byte)16, 2),
            _ => throw new ArgumentException($"PNG: unsupported pixel format {image.Format}", nameof(image)),
        };

        output.Write(PngDecoder.Signature);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, image.Width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..], image.Height);
        ihdr[8] = bitDepth;
        ihdr[9] = colorType;
        ihdr[10] = 0; // compression: deflate
        ihdr[11] = 0; // filter method: adaptive
        ihdr[12] = 0; // no interlace
        WriteChunk(output, "IHDR"u8, ihdr);

        // iCCP must precede PLTE and IDAT; an image with an iCCP chunk must not also carry sRGB (never written here).
        if (ImageIO.ShouldWriteIccProfile(image, grayChannels: colorType is 0 or 4))
        {
            WriteChunk(output, "iCCP"u8, BuildIccpChunk(image.IccProfile));
        }

        // eXIf before the image data, so that header-only readers (Identify) see the orientation.
        if (image.HasExifProfile)
        {
            WriteChunk(output, "eXIf"u8, image.ExifProfile);
        }

        if (image.HasXmpProfile)
        {
            WriteChunk(output, "iTXt"u8, BuildXmpChunk(image.XmpProfile));
        }

        Span<byte> phys = stackalloc byte[9];
        BinaryPrimitives.WriteUInt32BigEndian(phys, DpiToPixelsPerMetre(image.DpiX));
        BinaryPrimitives.WriteUInt32BigEndian(phys[4..], DpiToPixelsPerMetre(image.DpiY));
        phys[8] = 1; // unit: metre
        WriteChunk(output, "pHYs"u8, phys);

        // PNG stores 16-bit samples big-endian; the RasterImage formats are little-endian, so the rows are byte-swapped.
        RasterImage samples = bitDepth == 16 ? SwapSampleBytes(image, cancellationToken) : image;
        byte[] compressed = CompressRows(samples, bytesPerPixel, adaptive: bitDepth >= 8, cancellationToken);
        for (int offset = 0; offset < compressed.Length; offset += MaxIdatChunk)
        {
            cancellationToken.ThrowIfCancellationRequested();
            WriteChunk(output, "IDAT"u8, compressed.AsSpan(offset, Math.Min(MaxIdatChunk, compressed.Length - offset)));
        }

        WriteChunk(output, "IEND"u8, []);
    }

    /// <summary>A pixel-only copy of a 16-bit image with the two bytes of every sample swapped (little- to big-endian).</summary>
    private static RasterImage SwapSampleBytes(RasterImage image, CancellationToken cancellationToken)
    {
        byte[] swapped = image.ReadOnlyData[..image.Format.CalculateBufferSize(image.Width, image.Height)].ToArray();
        for (int i = 0; i + 1 < swapped.Length; i += 2)
        {
            if (i % CancellationCheckBytes == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            (swapped[i], swapped[i + 1]) = (swapped[i + 1], swapped[i]);
        }

        return new RasterImage(image.Width, image.Height, image.Format, swapped, image.DpiX, image.DpiY);
    }

    /// <summary>The <c>iCCP</c> chunk body: profile name, NUL, compression method 0 (zlib), compressed profile.</summary>
    private static byte[] BuildIccpChunk(ReadOnlySpan<byte> profile)
    {
        ReadOnlySpan<byte> name = "ICC Profile"u8;
        byte[] compressed = ImageIO.ZlibCompress(profile);
        byte[] body = new byte[name.Length + 2 + compressed.Length];
        name.CopyTo(body);
        compressed.CopyTo(body.AsSpan(name.Length + 2)); // the NUL separator and method byte 0 are already zero
        return body;
    }

    /// <summary>
    /// The uncompressed <c>iTXt</c> chunk body of an XMP packet: keyword <c>XML:com.adobe.xmp</c>, NUL, compression flag
    /// 0, method 0, empty language tag and translated keyword (each NUL-terminated), then the packet.
    /// </summary>
    private static byte[] BuildXmpChunk(ReadOnlySpan<byte> xmp)
    {
        ReadOnlySpan<byte> keyword = PngDecoder.XmpKeyword;
        byte[] body = new byte[keyword.Length + 5 + xmp.Length];
        keyword.CopyTo(body);
        xmp.CopyTo(body.AsSpan(keyword.Length + 5)); // the separators, flag and method bytes are already zero
        return body;
    }

    private static uint DpiToPixelsPerMetre(double dpi) => (uint)Math.Clamp(Math.Round(dpi / 0.0254), 1, uint.MaxValue);

    /// <summary>
    /// The zlib stream of all filtered rows. Those of a large image are filtered and compressed in blocks, on several cores;
    /// its bytes do not depend on how many.
    /// </summary>
    private static byte[] CompressRows(RasterImage image, int bpp, bool adaptive, CancellationToken cancellationToken)
    {
        byte[]? compressed = ParallelDeflate.TryCompress(
            image.Stride + 1,
            image.Height,
            Environment.ProcessorCount,
            (long)PngFilters.Count * image.Stride,
            () => CreateCandidates(image.Stride),
            (startRow, endRow, candidates, result) => FilterRows(image, bpp, adaptive, startRow, endRow, candidates, result, cancellationToken),
            cancellationToken);
        if (compressed is not null)
        {
            return compressed;
        }

        byte[] rows = new byte[checked((image.Stride + 1) * image.Height)];
        FilterRows(image, bpp, adaptive, 0, image.Height, CreateCandidates(image.Stride), rows, cancellationToken);
        return ImageIO.ZlibCompress(rows, cancellationToken);
    }

    /// <summary>A buffer for one row under each of the five filters.</summary>
    private static byte[][] CreateCandidates(int stride) =>
        [new byte[stride], new byte[stride], new byte[stride], new byte[stride], new byte[stride]];

    /// <summary>
    /// Prefixes every row from <paramref name="startRow"/> to before <paramref name="endRow"/> with a filter type.
    /// For 8- and 16-bit data each row uses whichever of the five filters gives the
    /// smallest sum of absolute (signed) residuals, the heuristic recommended by the PNG specification; sub-byte
    /// images use filter 0, which compresses best for them.
    /// </summary>
    private static void FilterRows(
        RasterImage image, int bpp, bool adaptive, int startRow, int endRow, byte[][] candidates, Span<byte> result, CancellationToken cancellationToken)
    {
        int stride = image.Stride;
        ReadOnlySpan<byte> prior = startRow == 0 ? new byte[stride] : image.GetReadOnlyRowSpan(startRow - 1);

        for (int y = startRow; y < endRow; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> row = image.GetReadOnlyRowSpan(y);
            Span<byte> target = result.Slice((y - startRow) * (stride + 1), stride + 1);

            int best = 0;
            if (adaptive)
            {
                long bestScore = long.MaxValue;
                for (int filter = 0; filter < PngFilters.Count; filter++)
                {
                    cancellationToken.ThrowIfCancellationRequested(); // a row can be many megabytes
                    PngFilters.Apply(filter, row, prior, bpp, candidates[filter]);
                    long score = PngFilters.Score(candidates[filter]);
                    if (score < bestScore)
                    {
                        bestScore = score;
                        best = filter;
                    }
                }

                candidates[best].CopyTo(target[1..]);
            }
            else
            {
                row.CopyTo(target[1..]);
            }

            target[0] = (byte)best;
            prior = row;
        }
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(word, data.Length);
        output.Write(word);
        output.Write(type);
        output.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(word, Crc32.Append(Crc32.Compute(type), data));
        output.Write(word);
    }
}
