using System.Buffers;
using System.Runtime.CompilerServices;

namespace DocuNet.Core.Imaging;

/// <summary>
/// Exact integer averages over blocks of pixels, for <see cref="RasterImage.BoxBlur"/> and <see cref="RasterImage.Pixelate"/>.
/// </summary>
/// <remarks>
/// The row loops are marked <see cref="MethodImplOptions.AggressiveOptimization"/> because a process that blurs a few images
/// would otherwise spend most of its time in their unoptimized first-tier versions.
/// </remarks>
internal static class RasterAverages
{
    /// <summary>
    /// The number of integer lanes per pixel used by <see cref="DecodeIntegers"/> and <see cref="WritePixelAverage"/>:
    /// the channel count, except for <see cref="PixelFormat.Rgba64"/>, whose exact premultiplied colors <c>C·A</c>
    /// (up to 32 bits) are split into high and low 16-bit halves (7 lanes: <c>Ch₀..₂, A, Cl₀..₂</c>) so the 64-bit sums
    /// of a <see cref="RasterImage.MaxBoxBlurRadius"/> window cannot overflow.
    /// </summary>
    public static int IntegerLanes(PixelFormat format) => format == PixelFormat.Rgba64 ? 7 : format.GetChannelCount();

    /// <summary>
    /// Box blur with exact 64-bit integer sums: every output pixel is the average of the
    /// <c>(2r + 1)²</c> window around it (clamp-to-edge), computed with sliding sums so the cost per pixel does not depend
    /// on <paramref name="radius"/>. <see cref="PixelFormat.Rgba32"/> is averaged in premultiplied alpha (color sums
    /// <c>Σ c·a</c>, alpha sum <c>Σ a</c>, color <c>Σ c·a / Σ a</c>) and rounded to nearest.
    /// </summary>
    public static byte[] BoxBlur(RasterImage source, int radius)
    {
        int width = source.Width;
        int height = source.Height;
        PixelFormat format = source.Format;
        int rowLength = width * IntegerLanes(format);
        long[]? ints = null;
        long[]? horizontal = null;
        long[]? vertical = null;
        try
        {
            ints = ArrayPool<long>.Shared.Rent(rowLength);
            horizontal = ArrayPool<long>.Shared.Rent(rowLength);
            vertical = ArrayPool<long>.Shared.Rent(rowLength);
            Span<long> intsSpan = ints.AsSpan(0, rowLength);
            Span<long> horizSpan = horizontal.AsSpan(0, rowLength);
            Span<long> vertSpan = vertical.AsSpan(0, rowLength);
            vertSpan.Clear();

            byte[] destination = new byte[format.CalculateBufferSize(width, height)];
            int stride = format.CalculateStride(width);
            long side = (2L * radius) + 1;
            long count = side * side;

            // Vertical window of the first row: that row, once more for each index above the image, and the rows below it, the
            // last one once more for each index beyond the image.
            int inside = Math.Min(radius, height - 1);
            for (int k = 0; k <= inside; k++)
            {
                long above = k == 0 ? radius : 0;
                long below = k == height - 1 ? radius - k : 0;
                AddRow(source, k, radius, intsSpan, horizSpan, vertSpan, 1 + above + below);
            }

            for (int y = 0; y < height; y++)
            {
                if (y > 0)
                {
                    // Slide down: row clamp(y + r) enters, row clamp(y − 1 − r) leaves.
                    AddRow(source, (int)Math.Min(height - 1L, (long)y + radius), radius, intsSpan, horizSpan, vertSpan, 1);
                    AddRow(source, (int)Math.Max(0L, (long)y - 1 - radius), radius, intsSpan, horizSpan, vertSpan, -1);
                }

                WriteAverages(vertSpan, format, count, destination.AsSpan(y * stride, stride), width);
            }

            return destination;
        }
        finally
        {
            if (ints is not null)
            {
                ArrayPool<long>.Shared.Return(ints);
            }

            if (horizontal is not null)
            {
                ArrayPool<long>.Shared.Return(horizontal);
            }

            if (vertical is not null)
            {
                ArrayPool<long>.Shared.Return(vertical);
            }
        }
    }

    /// <summary>Adds the horizontal window sums of row <paramref name="y"/>, <paramref name="times"/> times, to <paramref name="vertical"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void AddRow(RasterImage source, int y, int radius, Span<long> ints, Span<long> horizontal, Span<long> vertical, long times)
    {
        HorizontalSums(source, y, radius, ints, horizontal);
        RasterSimd.AddTimes(vertical, horizontal, times);
    }

    /// <summary>Decodes row <paramref name="y"/> to integers and writes its horizontal clamp-to-edge window sums.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization | MethodImplOptions.NoInlining)]
    private static void HorizontalSums(RasterImage source, int y, int radius, Span<long> ints, Span<long> sums)
    {
        int width = source.Width;
        DecodeIntegers(source, y, ints);
        int channels = ints.Length / width;
        for (int c = 0; c < channels; c++)
        {
            // Window of x = 0: indices −r .. r clamped.
            long sum = (radius + 1L) * ints[c];
            long inside = Math.Min(radius, width - 1L);
            for (int k = 1; k <= inside; k++)
            {
                sum += ints[(k * channels) + c];
            }

            sum += (radius - inside) * ints[((width - 1) * channels) + c];
            sums[c] = sum;
            int x = 1;
            while (x < width)
            {
                if (x > radius && x < width - radius)
                {
                    // Until the window reaches the last pixel, both of its ends are inside the row.
                    int end = ((width - radius) * channels) + c;
                    for (int i = (x * channels) + c; i < end; i += channels)
                    {
                        sum += ints[i + (radius * channels)] - ints[i - ((radius + 1) * channels)];
                        sums[i] = sum;
                    }

                    x = width - radius;
                }

                int entering = (int)Math.Min(width - 1L, (long)x + radius);
                int leaving = (int)Math.Max(0L, (long)x - 1 - radius);
                sum += ints[(entering * channels) + c] - ints[(leaving * channels) + c];
                sums[(x * channels) + c] = sum;
                x++;
            }
        }
    }

    /// <summary>
    /// Decodes a row to integers in storage order: the 8-bit formats with alpha as exact premultiplied <c>(C·A, ..., A)</c>,
    /// <see cref="PixelFormat.Rgba64"/> as the exact products <c>C·A</c> split into high and low 16-bit halves (see
    /// <see cref="IntegerLanes"/>), the others as their 8- or 16-bit values. <paramref name="dst"/> holds
    /// <c>width × IntegerLanes(format)</c> values.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void DecodeIntegers(RasterImage source, int y, Span<long> dst)
    {
        ReadOnlySpan<byte> row = source.GetReadOnlyRowSpan(y);
        switch (source.Format)
        {
            case PixelFormat.GrayAlpha16:
                for (int i = 0; i < dst.Length; i += 2)
                {
                    int alpha = row[i + 1];
                    dst[i] = row[i] * alpha;
                    dst[i + 1] = alpha;
                }

                break;
            case PixelFormat.Rgb48:
            case PixelFormat.Gray16:
                for (int i = 0; i < dst.Length; i++)
                {
                    dst[i] = PixelAccess.ReadU16(row, i * 2);
                }

                break;
            case PixelFormat.Rgba64:
                for (int i = 0, p = 0; i < dst.Length; i += 7, p += 8)
                {
                    long alpha = PixelAccess.ReadU16(row, p + 6);
                    for (int c = 0; c < 3; c++)
                    {
                        long product = PixelAccess.ReadU16(row, p + (c * 2)) * alpha; // exact, < 2³²
                        dst[i + c] = product >> 16;
                        dst[i + 4 + c] = product & 0xFFFF;
                    }

                    dst[i + 3] = alpha;
                }

                break;
            case PixelFormat.Rgba32:
            case PixelFormat.Bgra32:
                for (int i = 0; i < dst.Length; i += 4)
                {
                    int alpha = row[i + 3];
                    dst[i] = row[i] * alpha;
                    dst[i + 1] = row[i + 1] * alpha;
                    dst[i + 2] = row[i + 2] * alpha;
                    dst[i + 3] = alpha;
                }

                break;
            case PixelFormat.Rgb24:
            case PixelFormat.Bgr24:
            case PixelFormat.Gray8:
                for (int i = 0; i < dst.Length; i++)
                {
                    dst[i] = row[i];
                }

                break;
            default:
                for (int x = 0; x < dst.Length; x++)
                {
                    dst[x] = ((row[x >> 3] >> (7 - (x & 7))) & 1) != 0 ? 255 : 0;
                }

                break;
        }
    }

    /// <summary>
    /// Writes integer sums over <paramref name="count"/> pixels as rounded averages into a zeroed row (see
    /// <see cref="DecodeIntegers"/> for the channels); <see cref="PixelFormat.Mono1"/> is white at an average of at least 128.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void WriteAverages(ReadOnlySpan<long> sums, PixelFormat format, long count, Span<byte> dstRow, int width)
    {
        int channels = IntegerLanes(format);
        for (int x = 0; x < width; x++)
        {
            WritePixelAverage(sums.Slice(x * channels, channels), format, count, dstRow, x);
        }
    }

    /// <summary>Writes the rounded average of one pixel's channel sums over <paramref name="count"/> pixels at column <paramref name="x"/> of a zeroed row.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void WritePixelAverage(ReadOnlySpan<long> sums, PixelFormat format, long count, Span<byte> dstRow, int x)
    {
        switch (format)
        {
            case PixelFormat.Rgba32:
            case PixelFormat.Bgra32:
            {
                long alphaSum = sums[3];
                byte alpha = (byte)((alphaSum + (count / 2)) / count);
                if (alpha == 0)
                {
                    return; // transparent black
                }

                int i = x * 4;
                dstRow[i] = (byte)((sums[0] + (alphaSum / 2)) / alphaSum);
                dstRow[i + 1] = (byte)((sums[1] + (alphaSum / 2)) / alphaSum);
                dstRow[i + 2] = (byte)((sums[2] + (alphaSum / 2)) / alphaSum);
                dstRow[i + 3] = alpha;
                break;
            }
            case PixelFormat.Rgb24:
            case PixelFormat.Bgr24:
            {
                int i = x * 3;
                dstRow[i] = (byte)((sums[0] + (count / 2)) / count);
                dstRow[i + 1] = (byte)((sums[1] + (count / 2)) / count);
                dstRow[i + 2] = (byte)((sums[2] + (count / 2)) / count);
                break;
            }
            case PixelFormat.Gray8:
                dstRow[x] = (byte)((sums[0] + (count / 2)) / count);
                break;
            case PixelFormat.GrayAlpha16:
            {
                long alphaSum = sums[1];
                byte alpha = (byte)((alphaSum + (count / 2)) / count);
                if (alpha == 0)
                {
                    return; // transparent black
                }

                dstRow[x * 2] = (byte)((sums[0] + (alphaSum / 2)) / alphaSum);
                dstRow[(x * 2) + 1] = alpha;
                break;
            }
            case PixelFormat.Rgb48:
            case PixelFormat.Gray16:
                for (int c = 0; c < sums.Length; c++)
                {
                    PixelAccess.WriteU16(dstRow, ((x * sums.Length) + c) * 2, (ushort)((sums[c] + (count / 2)) / count));
                }

                break;
            case PixelFormat.Rgba64:
            {
                long alphaSum = sums[3];
                ushort alpha = (ushort)((alphaSum + (count / 2)) / count);
                if (alpha == 0)
                {
                    return; // transparent black
                }

                int i = x * 8;
                for (int c = 0; c < 3; c++)
                {
                    // Exact premultiplied sums: Σ(C·A) = Σhigh · 65536 + Σlow; C = Σ(C·A) / Σ A, rounded. With at most
                    // 2³¹ − 1 pixels, Σ(C·A) + Σ A / 2 is below 2⁶³, which avoids the far slower 128-bit division.
                    if (count <= int.MaxValue)
                    {
                        PixelAccess.WriteU16(dstRow, i + (c * 2), (ushort)(((sums[c] << 16) + sums[4 + c] + (alphaSum / 2)) / alphaSum));
                        continue;
                    }

                    Int128 product = ((Int128)sums[c] << 16) + sums[4 + c];
                    Int128 color = (product + (alphaSum / 2)) / alphaSum;
                    PixelAccess.WriteU16(dstRow, i + (c * 2), (ushort)Int128.Min(color, 65535));
                }

                PixelAccess.WriteU16(dstRow, i + 6, alpha);
                break;
            }
            default:
                if ((sums[0] + (count / 2)) / count >= 128)
                {
                    dstRow[x >> 3] |= (byte)(0x80 >> (x & 7));
                }

                break;
        }
    }
}
