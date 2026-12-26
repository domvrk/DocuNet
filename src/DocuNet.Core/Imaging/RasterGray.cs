using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace DocuNet.Core.Imaging;

/// <summary>
/// Reads rows of any format as 8-bit BT.601 gray levels (<see cref="RgbaColor.ToGray8"/>, alpha ignored), and counts and
/// thresholds them.
/// </summary>
/// <remarks>
/// The row loops are marked <see cref="MethodImplOptions.AggressiveOptimization"/> because a process that converts a few
/// pages would otherwise spend most of its time in their unoptimized first-tier versions.
/// </remarks>
internal static class RasterGray
{
    /// <summary>The length of the histogram of <see cref="CountLevels(ReadOnlySpan{byte}, Span{long})"/>: four tables of 256 counts.</summary>
    public const int HistogramLength = 4 * 256;

    /// <summary>The pixels from which a run is worth the vector code: compiling it takes longer than a first call for a small image.</summary>
    private const int MinVectorPixels = 256;

    /// <summary>The pixels of a row that are converted at a time where a stack buffer holds their gray levels, a multiple of 8.</summary>
    public const int ChunkPixels = 1024;

    /// <summary>
    /// Returns the gray levels of a <paramref name="row"/> of <paramref name="width"/> pixels: its own bytes for
    /// <see cref="PixelFormat.Gray8"/>, otherwise <paramref name="buffer"/> (of that length), filled.
    /// </summary>
    public static ReadOnlySpan<byte> Levels(ReadOnlySpan<byte> row, PixelFormat format, int width, Span<byte> buffer)
    {
        if (format == PixelFormat.Gray8)
        {
            return row[..width];
        }

        Read(row, format, 0, buffer);
        return buffer;
    }

    /// <summary>Writes the gray levels of <c>dst.Length</c> pixels from column <paramref name="start"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Read(ReadOnlySpan<byte> row, PixelFormat format, int start, Span<byte> dst)
    {
        switch (format)
        {
            case PixelFormat.Rgba32:
            case PixelFormat.Bgra32:
                ReadColors(row.Slice(start * 4, dst.Length * 4), 4, format == PixelFormat.Bgra32, dst);
                break;
            case PixelFormat.Rgb24:
            case PixelFormat.Bgr24:
                ReadColors(row.Slice(start * 3, dst.Length * 3), 3, format == PixelFormat.Bgr24, dst);
                break;
            case PixelFormat.Gray8:
                row.Slice(start, dst.Length).CopyTo(dst);
                break;
            case PixelFormat.Gray16:
                RasterSimd.Narrow16To8(row.Slice(start * 2, dst.Length * 2), dst, dst.Length);
                break;
            case PixelFormat.Mono1:
                for (int x = 0; x < dst.Length; x++)
                {
                    dst[x] = PixelAccess.MonoBit(row, start + x) ? (byte)255 : (byte)0;
                }

                break;
            default:
                for (int x = 0; x < dst.Length; x++)
                {
                    dst[x] = PixelAccess.Gray8(row, format, start + x);
                }

                break;
        }
    }

    /// <summary>
    /// Writes a row of <paramref name="width"/> pixels as <see cref="PixelFormat.Mono1"/>: white where the gray level is at
    /// least <paramref name="threshold"/>, with zero padding bits.
    /// </summary>
    public static void ToMono1(ReadOnlySpan<byte> row, PixelFormat format, Span<byte> dst, int width, byte threshold)
    {
        if (format == PixelFormat.Gray8)
        {
            Threshold(row[..width], threshold, dst);
            return;
        }

        Span<byte> buffer = stackalloc byte[ChunkPixels];
        for (int remaining = width, start = 0; remaining > 0; remaining -= ChunkPixels, start += ChunkPixels)
        {
            Span<byte> gray = buffer[..Math.Min(remaining, ChunkPixels)];
            Read(row, format, start, gray);
            Threshold(gray, threshold, dst[(start >> 3)..]);
        }
    }

    /// <summary>
    /// Counts the gray levels of a <paramref name="row"/> of <paramref name="width"/> pixels, as
    /// <see cref="CountLevels(ReadOnlySpan{byte}, Span{long})"/> does. <paramref name="buffer"/> holds the levels of
    /// <c>buffer.Length</c> pixels at a time; <see cref="PixelFormat.Gray8"/> does not need it.
    /// </summary>
    public static void CountLevels(ReadOnlySpan<byte> row, PixelFormat format, int width, Span<byte> buffer, Span<long> histogram)
    {
        if (format == PixelFormat.Gray8)
        {
            CountLevels(row[..width], histogram);
            return;
        }

        int start = 0;
        while (start < width)
        {
            Span<byte> gray = buffer[..Math.Min(width - start, buffer.Length)];
            Read(row, format, start, gray);
            CountLevels(gray, histogram);
            start += gray.Length;
        }
    }

    /// <summary>
    /// Adds the number of pixels of each gray level to <paramref name="histogram"/>. Level <c>v</c> is counted in the entries
    /// <c>v</c>, <c>256 + v</c>, <c>512 + v</c> and <c>768 + v</c>, so that equal neighbors, as on blank paper, do not wait
    /// for each other's count.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void CountLevels(ReadOnlySpan<byte> gray, Span<long> histogram)
    {
        Span<long> first = histogram[..256];
        Span<long> second = histogram.Slice(256, 256);
        Span<long> third = histogram.Slice(512, 256);
        Span<long> fourth = histogram.Slice(768, 256);
        int x = 0;
        for (; x < gray.Length - 3; x += 4)
        {
            first[gray[x]]++;
            second[gray[x + 1]]++;
            third[gray[x + 2]]++;
            fourth[gray[x + 3]]++;
        }

        for (; x < gray.Length; x++)
        {
            first[gray[x]]++;
        }
    }

    /// <summary>
    /// Whether a run of <paramref name="pixels"/> pixels uses the vector code, which reads bytes as the halves of
    /// little-endian integers.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool UseVectors(int pixels) =>
        BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated && pixels >= MinVectorPixels;

    /// <summary>
    /// The luma <c>(77 R + 150 G + 29 B + 128) >> 8</c> of pixels of 3 or 4 bytes. The sum is at most 65,408, so 16 bits
    /// hold it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ReadColors(ReadOnlySpan<byte> src, int pixelBytes, bool blueFirst, Span<byte> dst)
    {
        int first = blueFirst ? 29 : 77;
        int third = blueFirst ? 77 : 29;
        int x = UseVectors(dst.Length) ? ReadColorVectors(src, pixelBytes, first, third, dst) : 0;
        for (int i = x * pixelBytes; x < dst.Length; x++, i += pixelBytes)
        {
            dst[x] = (byte)(((first * src[i]) + (150 * src[i + 1]) + (third * src[i + 2]) + 128) >> 8);
        }
    }

    /// <summary>The part of <see cref="ReadColors"/> that vectors can do. Returns the number of pixels done.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int ReadColorVectors(ReadOnlySpan<byte> src, int pixelBytes, int first, int third, Span<byte> dst)
    {
        int x = 0;
        // Every pixel becomes a 32-bit lane: its first and third channel in one vector of 16-bit halves, the second in another.
        Vector128<byte> spread = pixelBytes == 4
            ? Vector128.Create((byte)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15)
            : Vector128.Create((byte)0, 1, 2, 2, 3, 4, 5, 5, 6, 7, 8, 8, 9, 10, 11, 11);
        Vector128<ushort> outer = Vector128.Create((uint)(first | (third << 16))).AsUInt16();
        Vector128<ushort> middle = Vector128.Create(150u).AsUInt16();
        int step = 4 * pixelBytes;
        for (int i = 0; i <= src.Length - (3 * step) - 16; i += 4 * step, x += 16)
        {
            Vector128<ushort> low = Vector128.Narrow(
                Luma(src.Slice(i, 16), spread, outer, middle), Luma(src.Slice(i + step, 16), spread, outer, middle));
            Vector128<ushort> high = Vector128.Narrow(
                Luma(src.Slice(i + (2 * step), 16), spread, outer, middle), Luma(src.Slice(i + (3 * step), 16), spread, outer, middle));
            Vector128.Narrow(low, high).CopyTo(dst.Slice(x, 16));
        }

        return x;
    }

    /// <summary>The luma of four pixels, each in a 32-bit lane.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> Luma(ReadOnlySpan<byte> pixels, Vector128<byte> spread, Vector128<ushort> outer, Vector128<ushort> middle)
    {
        Vector128<ushort> channels = Vector128.Shuffle(Vector128.Create(pixels), spread).AsUInt16();
        Vector128<uint> firstAndThird = ((channels & Vector128.Create((ushort)0x00FF)) * outer).AsUInt32();
        Vector128<uint> second = ((channels >>> 8) * middle).AsUInt32();
        Vector128<uint> sum = firstAndThird + (firstAndThird >>> 16) + second + Vector128.Create(128u);
        return (sum >>> 8) & Vector128.Create(0xFFu);
    }

    /// <summary>Sets the bits of the gray levels of at least <paramref name="threshold"/> and clears the others.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Threshold(ReadOnlySpan<byte> gray, byte threshold, Span<byte> dst)
    {
        int x = UseVectors(gray.Length) ? ThresholdVectors(gray, threshold, dst) : 0;
        for (; x < gray.Length; x += 8)
        {
            int bits = 0;
            int end = Math.Min(8, gray.Length - x);
            for (int i = 0; i < end; i++)
            {
                bits |= gray[x + i] >= threshold ? 0x80 >> i : 0;
            }

            dst[x >> 3] = (byte)bits;
        }
    }

    /// <summary>The part of <see cref="Threshold"/> that vectors can do. Returns the number of pixels done, a multiple of 16.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int ThresholdVectors(ReadOnlySpan<byte> gray, byte threshold, Span<byte> dst)
    {
        // The first pixel of a byte is its highest bit.
        Vector128<byte> reverse = Vector128.Create((byte)7, 6, 5, 4, 3, 2, 1, 0, 15, 14, 13, 12, 11, 10, 9, 8);
        Vector128<byte> limit = Vector128.Create(threshold);
        int x = 0;
        for (; x <= gray.Length - 16; x += 16)
        {
            Vector128<byte> white = Vector128.GreaterThanOrEqual(Vector128.Shuffle(Vector128.Create(gray.Slice(x, 16)), reverse), limit);
            uint bits = white.ExtractMostSignificantBits();
            dst[x >> 3] = (byte)bits;
            dst[(x >> 3) + 1] = (byte)(bits >> 8);
        }

        return x;
    }
}
