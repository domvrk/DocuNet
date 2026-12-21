using System.Buffers;

namespace DocuNet.Core.Imaging;

/// <summary>
/// Receives one filtered row of interleaved channels (laid out as by <see cref="RasterFilters.DecodeRow"/>), kept in
/// double precision so that large intermediate values do not overflow before <see cref="RasterFilters.EncodeRow"/>.
/// </summary>
internal delegate void FilteredRowHandler(int y, ReadOnlySpan<double> row);

/// <summary>
/// Neighborhood filters on rows of float channels in storage order, with clamp-to-edge borders: the formats with alpha
/// as premultiplied colors (<c>C·A/255</c>) followed by <c>A</c>, the RGB/BGR formats as their three channels, and the
/// gray formats as one gray channel (<see cref="PixelFormat.Mono1"/> as 0 or 255). Every channel is on the 8-bit scale
/// <c>[0, 255]</c>: 16-bit channels enter as <c>v / 257</c> (keeping the fraction) and leave as <c>round(v × 257)</c>, so the
/// same formulas and thresholds serve every format and 16-bit precision is kept. Memory is bounded by the rows a kernel
/// spans, not by the image.
/// </summary>
internal static class RasterFilters
{
    /// <summary>The number of float channels per pixel of <paramref name="format"/>.</summary>
    public static int Channels(PixelFormat format) => RasterResizer.ChannelCount(format);

    /// <summary>
    /// The number of integer lanes per pixel used by <see cref="DecodeIntegers"/> and <see cref="WritePixelAverage"/>:
    /// the channel count, except for <see cref="PixelFormat.Rgba64"/>, whose exact premultiplied colors <c>C·A</c>
    /// (up to 32 bits) are split into high and low 16-bit halves (7 lanes: <c>Ch₀..₂, A, Cl₀..₂</c>) so the 64-bit sums
    /// of a <see cref="RasterImage.MaxBoxBlurRadius"/> window cannot overflow.
    /// </summary>
    public static int IntegerLanes(PixelFormat format) => format == PixelFormat.Rgba64 ? 7 : Channels(format);

    /// <summary>Decodes row <paramref name="y"/> of <paramref name="source"/> to float channels (premultiplied for <see cref="PixelFormat.Rgba32"/>).</summary>
    public static void DecodeRow(RasterImage source, int y, Span<float> dst)
    {
        ReadOnlySpan<byte> row = source.GetReadOnlyRowSpan(y);
        int width = source.Width;
        switch (source.Format)
        {
            case PixelFormat.Rgba32:
            case PixelFormat.Bgra32:
                for (int i = 0; i < width * 4; i += 4)
                {
                    float alpha = row[i + 3];
                    dst[i] = row[i] * alpha / 255f;
                    dst[i + 1] = row[i + 1] * alpha / 255f;
                    dst[i + 2] = row[i + 2] * alpha / 255f;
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
            case PixelFormat.GrayAlpha16:
                for (int i = 0; i < width * 2; i += 2)
                {
                    float alpha = row[i + 1];
                    dst[i] = row[i] * alpha / 255f;
                    dst[i + 1] = alpha;
                }

                break;
            case PixelFormat.Rgb48:
            case PixelFormat.Gray16:
                for (int i = 0; i < dst.Length; i++)
                {
                    dst[i] = (float)(PixelAccess.ReadU16(row, i * 2) / 257.0);
                }

                break;
            case PixelFormat.Rgba64:
                for (int i = 0; i < width * 4; i += 4)
                {
                    double alpha = PixelAccess.ReadU16(row, (i + 3) * 2) / 257.0;
                    double scale = alpha / 255.0 / 257.0;
                    dst[i] = (float)(PixelAccess.ReadU16(row, i * 2) * scale);
                    dst[i + 1] = (float)(PixelAccess.ReadU16(row, (i + 1) * 2) * scale);
                    dst[i + 2] = (float)(PixelAccess.ReadU16(row, (i + 2) * 2) * scale);
                    dst[i + 3] = (float)alpha;
                }

                break;
            default:
                for (int x = 0; x < width; x++)
                {
                    dst[x] = ((row[x >> 3] >> (7 - (x & 7))) & 1) != 0 ? 255f : 0f;
                }

                break;
        }
    }

    /// <summary>
    /// Decodes row <paramref name="y"/> of <paramref name="source"/> to straight (not premultiplied) channels in storage
    /// order on the 8-bit scale, alpha last for the formats that have it (<see cref="PixelFormat.Mono1"/> as 0 or 255).
    /// </summary>
    public static void DecodeStraightRow(RasterImage source, int y, Span<double> dst)
    {
        ReadOnlySpan<byte> row = source.GetReadOnlyRowSpan(y);
        int width = source.Width;
        switch (source.Format)
        {
            case PixelFormat.Mono1:
                for (int x = 0; x < width; x++)
                {
                    dst[x] = ((row[x >> 3] >> (7 - (x & 7))) & 1) != 0 ? 255.0 : 0.0;
                }

                break;
            case PixelFormat.Rgb48:
            case PixelFormat.Rgba64:
            case PixelFormat.Gray16:
                for (int i = 0; i < width * source.Format.GetChannelCount(); i++)
                {
                    dst[i] = PixelAccess.ReadU16(row, i * 2) / 257.0;
                }

                break;
            default:
                for (int i = 0; i < width * source.Format.GetChannelCount(); i++)
                {
                    dst[i] = row[i];
                }

                break;
        }
    }

    /// <summary>
    /// Encodes straight channels (laid out as by <see cref="DecodeStraightRow"/>) into a zeroed destination row, clamped
    /// and rounded to the format's precision; a pixel whose alpha rounds to 0 stays transparent black, and
    /// <see cref="PixelFormat.Mono1"/> is white at a rounded gray level of at least 128.
    /// </summary>
    public static void EncodeStraightRow(ReadOnlySpan<double> src, PixelFormat format, Span<byte> dstRow, int width)
    {
        if (!format.HasAlpha())
        {
            EncodeRow(src, format, dstRow, width);
            return;
        }

        int channels = format.GetChannelCount();
        bool wide = format.Is16Bit();
        for (int i = 0; i < width * channels; i += channels)
        {
            double alpha = src[i + channels - 1];
            if (wide ? PixelAccess.ScaledToU16(alpha) == 0 : ToByte(alpha) == 0)
            {
                continue; // transparent black
            }

            for (int c = 0; c < channels; c++)
            {
                if (wide)
                {
                    PixelAccess.WriteU16(dstRow, (i + c) * 2, PixelAccess.ScaledToU16(src[i + c]));
                }
                else
                {
                    dstRow[i + c] = ToByte(src[i + c]);
                }
            }
        }
    }

    /// <summary>
    /// Encodes float channels into a zeroed destination row: values are clamped and rounded (16-bit channels from the
    /// 8-bit scale as <c>round(v × 257)</c>); the formats with alpha are un-premultiplied (a pixel whose alpha rounds to
    /// 0 stays transparent black), and <see cref="PixelFormat.Mono1"/> is white when the rounded gray level is at least
    /// 128 (the padding bits stay zero).
    /// </summary>
    public static void EncodeRow(ReadOnlySpan<double> src, PixelFormat format, Span<byte> dstRow, int width)
    {
        switch (format)
        {
            case PixelFormat.Rgba32:
            case PixelFormat.Bgra32:
                for (int i = 0; i < width * 4; i += 4)
                {
                    double alpha = src[i + 3];
                    byte alphaByte = ToByte(alpha);
                    if (alphaByte == 0)
                    {
                        continue;
                    }

                    double scale = 255.0 / alpha;
                    dstRow[i] = ToByte(src[i] * scale);
                    dstRow[i + 1] = ToByte(src[i + 1] * scale);
                    dstRow[i + 2] = ToByte(src[i + 2] * scale);
                    dstRow[i + 3] = alphaByte;
                }

                break;
            case PixelFormat.Rgb24:
            case PixelFormat.Bgr24:
            case PixelFormat.Gray8:
                for (int i = 0; i < width * format.GetChannelCount(); i++)
                {
                    dstRow[i] = ToByte(src[i]);
                }

                break;
            case PixelFormat.GrayAlpha16:
                for (int i = 0; i < width * 2; i += 2)
                {
                    double alpha = src[i + 1];
                    byte alphaByte = ToByte(alpha);
                    if (alphaByte == 0)
                    {
                        continue;
                    }

                    dstRow[i] = ToByte(src[i] * 255.0 / alpha);
                    dstRow[i + 1] = alphaByte;
                }

                break;
            case PixelFormat.Rgb48:
            case PixelFormat.Gray16:
                for (int i = 0; i < width * format.GetChannelCount(); i++)
                {
                    PixelAccess.WriteU16(dstRow, i * 2, PixelAccess.ScaledToU16(src[i]));
                }

                break;
            case PixelFormat.Rgba64:
                for (int i = 0; i < width * 4; i += 4)
                {
                    double alpha = src[i + 3];
                    ushort alpha16 = PixelAccess.ScaledToU16(alpha);
                    if (alpha16 == 0)
                    {
                        continue;
                    }

                    double scale = 255.0 / alpha;
                    PixelAccess.WriteU16(dstRow, i * 2, PixelAccess.ScaledToU16(src[i] * scale));
                    PixelAccess.WriteU16(dstRow, (i + 1) * 2, PixelAccess.ScaledToU16(src[i + 1] * scale));
                    PixelAccess.WriteU16(dstRow, (i + 2) * 2, PixelAccess.ScaledToU16(src[i + 2] * scale));
                    PixelAccess.WriteU16(dstRow, (i + 3) * 2, alpha16);
                }

                break;
            default:
                for (int x = 0; x < width; x++)
                {
                    if (ToByte(src[x]) >= 128)
                    {
                        dstRow[x >> 3] |= (byte)(0x80 >> (x & 7));
                    }
                }

                break;
        }
    }

    /// <summary>Clamps to <c>[0, 255]</c> and rounds half up (NaN becomes 0).</summary>
    public static byte ToByte(double value) => value >= 0 ? (byte)(Math.Min(value, 255.0) + 0.5) : (byte)0;

    /// <summary>
    /// The sigma at and below which a Gaussian is the identity: the nearest tap's weight <c>exp(−1 / 2σ²)</c> is below
    /// <c>exp(−5 × 10¹¹)</c>, which is 0 in double precision.
    /// </summary>
    public const double IdentityGaussianSigma = 1e-6;

    /// <summary>
    /// The normalized 1-D Gaussian of <paramref name="sigma"/> over <c>[−radius, radius]</c>, <c>radius = ceil(3σ)</c>;
    /// the identity kernel <c>[1]</c> for a sigma of at most <see cref="IdentityGaussianSigma"/>.
    /// </summary>
    public static double[] GaussianKernel(double sigma)
    {
        if (sigma <= IdentityGaussianSigma)
        {
            return [1.0];
        }

        int radius = (int)Math.Ceiling(3 * sigma);
        double[] kernel = new double[(2 * radius) + 1];
        double sum = 0;
        for (int i = 0; i < kernel.Length; i++)
        {
            double ratio = (i - radius) / sigma; // d / σ, not d² / 2σ², which underflows to 0 / 0 for a tiny σ
            kernel[i] = Math.Exp(-0.5 * ratio * ratio);
            sum += kernel[i];
        }

        for (int i = 0; i < kernel.Length; i++)
        {
            kernel[i] /= sum;
        }

        return kernel;
    }

    /// <summary>
    /// Runs the separable convolution with the symmetric, odd-length <paramref name="kernel"/> on both axes (horizontal
    /// pass first, kept in a ring of rows, then the vertical pass) and hands each output row to <paramref name="handler"/>
    /// in order. Borders clamp to the edge: the weights of taps outside the image fold onto the edge pixel.
    /// </summary>
    public static void Separable(RasterImage source, double[] kernel, FilteredRowHandler handler)
    {
        int width = source.Width;
        int height = source.Height;
        int channels = Channels(source.Format);
        int radius = kernel.Length / 2;
        int rowLength = width * channels;
        int ringSize = (int)Math.Min((2L * radius) + 1, height);

        double[]? prefix = null;
        float[][] ring = new float[ringSize][];
        float[]? decoded = null;
        double[]? accumulator = null;
        int rentedRingRows = 0;
        try
        {
            prefix = ArrayPool<double>.Shared.Rent(kernel.Length + 1);
            decoded = ArrayPool<float>.Shared.Rent(rowLength);
            accumulator = ArrayPool<double>.Shared.Rent(rowLength);
            prefix[0] = 0;
            for (int i = 0; i < kernel.Length; i++)
            {
                prefix[i + 1] = prefix[i] + kernel[i];
            }

            for (int i = 0; i < ringSize; i++)
            {
                ring[i] = ArrayPool<float>.Shared.Rent(rowLength);
                rentedRingRows++;
            }

            Span<float> decSpan = decoded.AsSpan(0, rowLength);
            Span<double> accSpan = accumulator.AsSpan(0, rowLength);
            int loaded = 0;

            for (int y = 0; y < height; y++)
            {
                int last = (int)Math.Min(height - 1L, (long)y + radius);
                for (; loaded <= last; loaded++)
                {
                    DecodeRow(source, loaded, decSpan);
                    ConvolveLine(decSpan, ring[loaded % ringSize].AsSpan(0, rowLength), width, channels, kernel, prefix);
                }

                accSpan.Clear();
                int first = (int)Math.Max(0L, (long)y - radius);
                for (int j = first; j <= last; j++)
                {
                    double weight = kernel[j - y + radius];
                    if (j == 0 && y < radius)
                    {
                        weight += prefix[radius - y]; // taps above the image
                    }

                    if (j == height - 1 && (long)y + radius > height - 1)
                    {
                        weight += prefix[kernel.Length] - prefix[height - y + radius]; // taps below the image
                    }

                    RasterSimd.AddScaled(accSpan, ring[j % ringSize].AsSpan(0, rowLength), weight);
                }

                handler(y, accSpan);
            }
        }
        finally
        {
            if (prefix is not null)
            {
                ArrayPool<double>.Shared.Return(prefix);
            }

            if (decoded is not null)
            {
                ArrayPool<float>.Shared.Return(decoded);
            }

            if (accumulator is not null)
            {
                ArrayPool<double>.Shared.Return(accumulator);
            }

            for (int i = 0; i < rentedRingRows; i++)
            {
                ArrayPool<float>.Shared.Return(ring[i]);
            }
        }
    }

    /// <summary>Convolves one row of interleaved channels with a symmetric 1-D kernel, folding out-of-range taps onto the edges.</summary>
    private static void ConvolveLine(ReadOnlySpan<float> src, Span<float> dst, int width, int channels, double[] kernel, double[] prefix)
    {
        int radius = kernel.Length / 2;
        Span<double> sum = stackalloc double[4];
        for (int x = 0; x < width; x++)
        {
            sum.Clear();
            int first = (int)Math.Max(0L, (long)x - radius);
            int last = (int)Math.Min(width - 1L, (long)x + radius);
            for (int j = first; j <= last; j++)
            {
                double weight = kernel[j - x + radius];
                if (j == 0 && x < radius)
                {
                    weight += prefix[radius - x];
                }

                if (j == width - 1 && (long)x + radius > width - 1)
                {
                    weight += prefix[kernel.Length] - prefix[width - x + radius];
                }

                int s = j * channels;
                for (int c = 0; c < channels; c++)
                {
                    sum[c] += weight * src[s + c];
                }
            }

            int d = x * channels;
            for (int c = 0; c < channels; c++)
            {
                dst[d + c] = (float)sum[c];
            }
        }
    }

    /// <summary>
    /// Runs a 2-D kernel (correlation: <c>out(x, y) = Σ kernel[j, i] · in(x + i − kw/2, y + j − kh/2)</c>, not flipped)
    /// with clamp-to-edge borders and hands each output row to <paramref name="handler"/> in order.
    /// </summary>
    public static void Correlate(RasterImage source, ReadOnlySpan<double> kernel, int kernelWidth, int kernelHeight, FilteredRowHandler handler)
    {
        int width = source.Width;
        int height = source.Height;
        int channels = Channels(source.Format);
        int rowLength = width * channels;
        int rx = kernelWidth / 2;
        int ry = kernelHeight / 2;
        int ringSize = Math.Min(kernelHeight, height);
        float[][] ring = new float[ringSize][];
        double[] accumulator = ArrayPool<double>.Shared.Rent(rowLength);
        int rentedRingRows = 0;
        try
        {
            for (int i = 0; i < ringSize; i++)
            {
                ring[i] = ArrayPool<float>.Shared.Rent(rowLength);
                rentedRingRows++;
            }

            Span<double> accSpan = accumulator.AsSpan(0, rowLength);
            int loaded = 0;
            for (int y = 0; y < height; y++)
            {
                int last = (int)Math.Min(height - 1L, (long)y + ry);
                for (; loaded <= last; loaded++)
                {
                    DecodeRow(source, loaded, ring[loaded % ringSize].AsSpan(0, rowLength));
                }

                accSpan.Clear();
                for (int j = 0; j < kernelHeight; j++)
                {
                    int sy = (int)Math.Clamp((long)y + j - ry, 0, height - 1);
                    ReadOnlySpan<float> row = ring[sy % ringSize].AsSpan(0, rowLength);
                    ReadOnlySpan<double> weights = kernel.Slice(j * kernelWidth, kernelWidth);
                    for (int i = 0; i < kernelWidth; i++)
                    {
                        double weight = weights[i];
                        if (weight is 0.0)
                        {
                            continue;
                        }

                        long offset = (long)i - rx;
                        for (int x = 0; x < width; x++)
                        {
                            int s = (int)Math.Clamp(x + offset, 0, width - 1) * channels;
                            int d = x * channels;
                            for (int c = 0; c < channels; c++)
                            {
                                accSpan[d + c] += weight * row[s + c];
                            }
                        }
                    }
                }

                handler(y, accSpan); // kept in double: a huge kernel must not overflow a float before un-premultiplying
            }
        }
        finally
        {
            ArrayPool<double>.Shared.Return(accumulator);
            for (int i = 0; i < rentedRingRows; i++)
            {
                ArrayPool<float>.Shared.Return(ring[i]);
            }
        }
    }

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
        int channels = IntegerLanes(format);
        int rowLength = width * channels;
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

            // Initial vertical window of row 0: rows −r .. r clamped, i.e. row 0 (r + 1 times), rows 1 .. min(r, H − 1) once
            // each, and row H − 1 for each index beyond the image.
            HorizontalSums(source, 0, radius, intsSpan, horizSpan);
            RasterSimd.AddTimes(vertSpan, horizSpan, radius + 1L);
            long inside = Math.Min(radius, height - 1L);
            for (int k = 1; k <= inside; k++)
            {
                HorizontalSums(source, k, radius, intsSpan, horizSpan);
                RasterSimd.AddTimes(vertSpan, horizSpan, 1);
            }

            if (radius > inside)
            {
                HorizontalSums(source, height - 1, radius, intsSpan, horizSpan);
                RasterSimd.AddTimes(vertSpan, horizSpan, radius - inside);
            }

            for (int y = 0; y < height; y++)
            {
                if (y > 0)
                {
                    // Slide down: row clamp(y + r) enters, row clamp(y − 1 − r) leaves.
                    HorizontalSums(source, (int)Math.Min(height - 1L, (long)y + radius), radius, intsSpan, horizSpan);
                    RasterSimd.AddTimes(vertSpan, horizSpan, 1);
                    HorizontalSums(source, (int)Math.Max(0L, (long)y - 1 - radius), radius, intsSpan, horizSpan);
                    RasterSimd.AddTimes(vertSpan, horizSpan, -1);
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

    /// <summary>Decodes row <paramref name="y"/> to integers and writes its horizontal clamp-to-edge window sums.</summary>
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
            for (int x = 1; x < width; x++)
            {
                int entering = (int)Math.Min(width - 1L, (long)x + radius);
                int leaving = (int)Math.Max(0L, (long)x - 1 - radius);
                sum += ints[(entering * channels) + c] - ints[(leaving * channels) + c];
                sums[(x * channels) + c] = sum;
            }
        }
    }

    /// <summary>
    /// Decodes a row to integers in storage order: the 8-bit formats with alpha as exact premultiplied <c>(C·A, ..., A)</c>,
    /// <see cref="PixelFormat.Rgba64"/> as the exact products <c>C·A</c> split into high and low 16-bit halves (see
    /// <see cref="IntegerLanes"/>), the others as their 8- or 16-bit values. <paramref name="dst"/> holds
    /// <c>width × IntegerLanes(format)</c> values.
    /// </summary>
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
    public static void WriteAverages(ReadOnlySpan<long> sums, PixelFormat format, long count, Span<byte> dstRow, int width)
    {
        int channels = IntegerLanes(format);
        for (int x = 0; x < width; x++)
        {
            WritePixelAverage(sums.Slice(x * channels, channels), format, count, dstRow, x);
        }
    }

    /// <summary>Writes the rounded average of one pixel's channel sums over <paramref name="count"/> pixels at column <paramref name="x"/> of a zeroed row.</summary>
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
                    // Exact premultiplied sums: Σ(C·A) = Σhigh · 65536 + Σlow; C = Σ(C·A) / Σ A, rounded, in 128 bits.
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
