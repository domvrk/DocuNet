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
        int channels = source.Format.GetChannelCount();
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
    /// Every sample adds its taps in kernel order, whatever the vector width.
    /// </summary>
    public static void Correlate(RasterImage source, ReadOnlySpan<double> kernel, int kernelWidth, int kernelHeight, FilteredRowHandler handler)
    {
        int channels = source.Format.GetChannelCount();

        // With its edge pixels repeated on both sides, a row needs no clamping. A tap further away than the image is wide
        // reads the same edge pixel for every output pixel, so the padding never has to exceed the width.
        int padding = Math.Min(kernelWidth / 2, source.Width - 1);
        int paddedLength = checked((source.Width + (2 * padding)) * channels);
        KernelTaps taps = KernelTaps.Create(kernel, kernelWidth, padding, channels);
        int height = source.Height;
        int rowLength = source.Width * channels;
        float[]?[] ring = new float[]?[Math.Min(kernelHeight, height)]; // the padded source rows the kernel spans
        int[] ringRows = new int[ring.Length];
        float[][] window = new float[taps.Rows.Length][];
        double[]? sums = null;
        try
        {
            sums = ArrayPool<double>.Shared.Rent(rowLength);
            for (int y = 0; y < height; y++)
            {
                for (int k = 0; k < window.Length; k++)
                {
                    int sourceY = (int)Math.Clamp((long)y + taps.Rows[k] - (kernelHeight / 2), 0, height - 1);
                    int slot = sourceY % ring.Length;
                    float[]? row = ring[slot];
                    if (row is null || ringRows[slot] != sourceY)
                    {
                        row ??= ArrayPool<float>.Shared.Rent(paddedLength);
                        ring[slot] = row;
                        DecodePaddedRow(source, sourceY, row.AsSpan(0, paddedLength), padding);
                        ringRows[slot] = sourceY;
                    }

                    window[k] = row;
                }

                Span<double> output = sums.AsSpan(0, rowLength);
                RasterConvolutionKernels.SumTaps(taps, window, output);
                handler(y, output); // kept in double: a huge kernel must not overflow a float before un-premultiplying
            }
        }
        finally
        {
            if (sums is not null)
            {
                ArrayPool<double>.Shared.Return(sums);
            }

            foreach (float[]? row in ring)
            {
                if (row is not null)
                {
                    ArrayPool<float>.Shared.Return(row);
                }
            }
        }
    }

    /// <summary>Decodes row <paramref name="y"/> as <see cref="DecodeRow"/> does, with <paramref name="padding"/> copies of its edge pixels on each side.</summary>
    private static void DecodePaddedRow(RasterImage source, int y, Span<float> dst, int padding)
    {
        int channels = source.Format.GetChannelCount();
        int margin = padding * channels;
        Span<float> row = dst[margin..^margin];
        RasterConvolutionKernels.DecodeRow(source, y, row);
        for (int i = 0; i < margin; i += channels)
        {
            row[..channels].CopyTo(dst[i..]);
            row[^channels..].CopyTo(dst[(margin + row.Length + i)..]);
        }
    }
}
