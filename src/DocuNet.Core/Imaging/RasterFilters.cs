namespace DocuNet.Core.Imaging;

/// <summary>
/// Receives one filtered row of interleaved channels (laid out as by <see cref="RasterFilters.DecodeRow"/>), kept in
/// double precision so that large intermediate values do not overflow before <see cref="RasterFilters.EncodeRow"/>.
/// </summary>
internal delegate void FilteredRowHandler(int y, ReadOnlySpan<double> row);

/// <summary>
/// Neighborhood filters on rows of float channels, with clamp-to-edge borders: <see cref="PixelFormat.Rgba32"/> as
/// premultiplied <c>(R·A/255, G·A/255, B·A/255, A)</c>, <see cref="PixelFormat.Rgb24"/> as RGB, and the gray formats as
/// one gray channel (<see cref="PixelFormat.Mono1"/> as 0 or 255). Memory is bounded by the rows a kernel spans, not
/// by the image.
/// </summary>
internal static class RasterFilters
{
    /// <summary>The number of float channels per pixel of <paramref name="format"/>.</summary>
    public static int Channels(PixelFormat format) => RasterResizer.ChannelCount(format);

    /// <summary>Decodes row <paramref name="y"/> of <paramref name="source"/> to float channels (premultiplied for <see cref="PixelFormat.Rgba32"/>).</summary>
    public static void DecodeRow(RasterImage source, int y, Span<float> dst)
    {
        ReadOnlySpan<byte> row = source.GetReadOnlyRowSpan(y);
        int width = source.Width;
        switch (source.Format)
        {
            case PixelFormat.Rgba32:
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
            case PixelFormat.Gray8:
                for (int i = 0; i < dst.Length; i++)
                {
                    dst[i] = row[i];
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
    /// Encodes float channels into a zeroed destination row: values are clamped and rounded; <see cref="PixelFormat.Rgba32"/>
    /// is un-premultiplied (a pixel whose alpha rounds to 0 stays transparent black), and <see cref="PixelFormat.Mono1"/>
    /// is white when the rounded gray level is at least 128 (the padding bits stay zero).
    /// </summary>
    public static void EncodeRow(ReadOnlySpan<double> src, PixelFormat format, Span<byte> dstRow, int width)
    {
        switch (format)
        {
            case PixelFormat.Rgba32:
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
            case PixelFormat.Gray8:
                for (int i = 0; i < src.Length; i++)
                {
                    dstRow[i] = ToByte(src[i]);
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
        double[] prefix = new double[kernel.Length + 1];
        for (int i = 0; i < kernel.Length; i++)
        {
            prefix[i + 1] = prefix[i] + kernel[i];
        }

        int rowLength = width * channels;
        int ringSize = (int)Math.Min((2L * radius) + 1, height);
        float[][] ring = new float[ringSize][];
        for (int i = 0; i < ringSize; i++)
        {
            ring[i] = new float[rowLength];
        }

        float[] decoded = new float[rowLength];
        double[] accumulator = new double[rowLength];
        int loaded = 0;

        for (int y = 0; y < height; y++)
        {
            int last = (int)Math.Min(height - 1L, (long)y + radius);
            for (; loaded <= last; loaded++)
            {
                DecodeRow(source, loaded, decoded);
                ConvolveLine(decoded, ring[loaded % ringSize], width, channels, kernel, prefix);
            }

            Array.Clear(accumulator);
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

                AddScaled(accumulator, ring[j % ringSize], weight);
            }

            handler(y, accumulator);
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

    private static void AddScaled(double[] accumulator, float[] row, double weight)
    {
        for (int i = 0; i < accumulator.Length; i++)
        {
            accumulator[i] += weight * row[i];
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
        for (int i = 0; i < ringSize; i++)
        {
            ring[i] = new float[rowLength];
        }

        // Column offsets clamped once per output column would cost a table per tap; clamp inline instead.
        double[] accumulator = new double[rowLength];
        int loaded = 0;
        for (int y = 0; y < height; y++)
        {
            int last = (int)Math.Min(height - 1L, (long)y + ry);
            for (; loaded <= last; loaded++)
            {
                DecodeRow(source, loaded, ring[loaded % ringSize]);
            }

            Array.Clear(accumulator);
            for (int j = 0; j < kernelHeight; j++)
            {
                int sy = (int)Math.Clamp((long)y + j - ry, 0, height - 1);
                float[] row = ring[sy % ringSize];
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
                            accumulator[d + c] += weight * row[s + c];
                        }
                    }
                }
            }

            handler(y, accumulator); // kept in double: a huge kernel must not overflow a float before un-premultiplying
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
        int channels = Channels(format);
        int rowLength = width * channels;
        long[] ints = new long[rowLength];
        long[] horizontal = new long[rowLength];
        long[] vertical = new long[rowLength];
        byte[] destination = new byte[format.CalculateBufferSize(width, height)];
        int stride = format.CalculateStride(width);
        long side = (2L * radius) + 1;
        long count = side * side;

        // Initial vertical window of row 0: rows −r .. r clamped, i.e. row 0 (r + 1 times), rows 1 .. min(r, H − 1) once
        // each, and row H − 1 for each index beyond the image.
        HorizontalSums(source, 0, radius, ints, horizontal);
        AddTimes(vertical, horizontal, radius + 1L);
        long inside = Math.Min(radius, height - 1L);
        for (int k = 1; k <= inside; k++)
        {
            HorizontalSums(source, k, radius, ints, horizontal);
            AddTimes(vertical, horizontal, 1);
        }

        if (radius > inside)
        {
            HorizontalSums(source, height - 1, radius, ints, horizontal);
            AddTimes(vertical, horizontal, radius - inside);
        }

        for (int y = 0; y < height; y++)
        {
            if (y > 0)
            {
                // Slide down: row clamp(y + r) enters, row clamp(y − 1 − r) leaves.
                HorizontalSums(source, (int)Math.Min(height - 1L, (long)y + radius), radius, ints, horizontal);
                AddTimes(vertical, horizontal, 1);
                HorizontalSums(source, (int)Math.Max(0L, (long)y - 1 - radius), radius, ints, horizontal);
                AddTimes(vertical, horizontal, -1);
            }

            WriteAverages(vertical, format, count, destination.AsSpan(y * stride, stride), width);
        }

        return destination;
    }

    /// <summary>Decodes row <paramref name="y"/> to integers and writes its horizontal clamp-to-edge window sums.</summary>
    private static void HorizontalSums(RasterImage source, int y, int radius, long[] ints, long[] sums)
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

    /// <summary>Decodes a row to integers: <see cref="PixelFormat.Rgba32"/> as <c>(R·A, G·A, B·A, A)</c>, others as their 8-bit values.</summary>
    public static void DecodeIntegers(RasterImage source, int y, long[] dst)
    {
        ReadOnlySpan<byte> row = source.GetReadOnlyRowSpan(y);
        switch (source.Format)
        {
            case PixelFormat.Rgba32:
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
        int channels = Channels(format);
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
            default:
                if ((sums[0] + (count / 2)) / count >= 128)
                {
                    dstRow[x >> 3] |= (byte)(0x80 >> (x & 7));
                }

                break;
        }
    }

    private static void AddTimes(long[] accumulator, long[] values, long times)
    {
        for (int i = 0; i < accumulator.Length; i++)
        {
            accumulator[i] += values[i] * times;
        }
    }
}
