namespace DocuNet.Core.Imaging;

/// <summary>
/// Inverse-mapping resampler behind <see cref="RasterImage.Rotate(double, ResizeFilter, RgbaColor?, bool)"/>,
/// <see cref="RasterImage.Skew"/> and the <c>RasterImage.Transform</c> overloads: every destination pixel center is
/// mapped back into the source through the inverse transform and the source is sampled there.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="ResizeFilter.NearestNeighbor"/> copies the source pixel containing the mapped point. <see cref="ResizeFilter.Bilinear"/>,
/// <see cref="ResizeFilter.Bicubic"/> (Catmull-Rom) and <see cref="ResizeFilter.Lanczos3"/> are evaluated as separable
/// kernels along the source axes around the mapped point. Where the transform shrinks the image locally (estimated
/// from the Jacobian of the inverse mapping at each pixel), the kernel is widened by the shrink factor (up to
/// <see cref="MaxFilterScale"/>) so the result is anti-aliased.
/// </para>
/// <para>
/// Taps that fall outside the source read the background color, so the image edges blend smoothly into the
/// background instead of being stair-stepped. Channels are handled as in <see cref="RasterResizer"/>: premultiplied
/// alpha for the formats with alpha, 16-bit channels with their full precision, gray intensity thresholded at 128 for <see cref="PixelFormat.Mono1"/>
/// (whose row padding bits stay zero).
/// </para>
/// </remarks>
internal static class RasterWarper
{
    /// <summary>The largest factor by which a kernel is widened for local shrinking (bounds the per-pixel cost).</summary>
    private const double MaxFilterScale = 8.0;

    /// <summary>The most taps per axis: <c>2 · 3 (Lanczos3) · MaxFilterScale + 2</c>, rounded up.</summary>
    internal const int MaxTaps = 52;

    /// <summary>
    /// Renders a <paramref name="dstWidth"/> x <paramref name="dstHeight"/> image of <paramref name="source"/>'s format
    /// whose pixel at continuous point p shows the source at <c>inverse(p)</c>, and returns its pixel buffer.
    /// </summary>
    /// <param name="source">The image to sample.</param>
    /// <param name="inverse">The destination-to-source mapping (points with a non-positive homogeneous W are background).</param>
    /// <param name="dstWidth">The output width.</param>
    /// <param name="dstHeight">The output height.</param>
    /// <param name="filter">A filter other than <see cref="ResizeFilter.Box"/>.</param>
    /// <param name="background">The color of everything outside the source.</param>
    public static byte[] Warp(RasterImage source, ProjectiveTransform inverse, int dstWidth, int dstHeight, ResizeFilter filter, RgbaColor background)
    {
        PixelFormat format = source.Format;
        int dstStride = format.CalculateStride(dstWidth);
        byte[] result = new byte[format.CalculateBufferSize(dstWidth, dstHeight)];
        int channels = RasterResizer.ChannelCount(format);

        double[] bgArray = new double[4];
        DecodeColor(background, format, bgArray);

        // The background as encoded pixel bytes, for pixels that see no source at all.
        int bytesPerPixel = Math.Max(1, format.GetBitsPerPixel() / 8);
        byte[] bgPixelArray = new byte[8];
        RasterResizer.EncodePixel(bgArray.AsSpan(0, channels), format, 0, bgPixelArray, 1.0);
        bool bgMonoWhite = format == PixelFormat.Mono1 && (bgPixelArray[0] & 0x80) != 0;
        if (format == PixelFormat.Mono1)
        {
            Array.Clear(bgPixelArray);
        }

        bool constantScale = HasConstantScale(inverse);
        bool vectorized = filter != ResizeFilter.NearestNeighbor && (long)dstWidth * dstHeight >= RasterWarpKernel.MinPixels && RasterWarpKernel.IsSupported(format);

        ParallelRows.ForRange(dstWidth, dstHeight, (startY, endY) =>
        {
            var sampler = new Sampler(source, filter, channels, bgArray);
            Span<double> pixel = stackalloc double[4];
            Span<double> wx = stackalloc double[MaxTaps];
            Span<double> wy = stackalloc double[MaxTaps];
            Span<double> rowAccumulator = stackalloc double[4];
            ReadOnlySpan<byte> bgPixel = bgPixelArray;
            Span<double> kernelWeights = stackalloc double[2 * MaxTaps];
            (double scaleU, double scaleV) = constantScale ? LocalScales(inverse, 0, 0, inverse.M33) : default;

            for (int dy = startY; dy < endY; dy++)
            {
                Span<byte> dstRow = result.AsSpan(dy * dstStride, dstStride);
                double y = dy + 0.5;
                int dx = 0;
                while (dx < dstWidth)
                {
                    double x = dx + 0.5;
                    double w = (x * inverse.M13) + (y * inverse.M23) + inverse.M33;
                    double u = ((x * inverse.M11) + (y * inverse.M21) + inverse.M31) / w;
                    double v = ((x * inverse.M12) + (y * inverse.M22) + inverse.M32) / w;

                    bool sampled = w > 0 && double.IsFinite(u) && double.IsFinite(v);
                    if (sampled)
                    {
                        if (filter == ResizeFilter.NearestNeighbor)
                        {
                            sampled = sampler.TryCopyNearest(u, v, dstRow, dx, bytesPerPixel);
                        }
                        else
                        {
                            if (!constantScale)
                            {
                                (scaleU, scaleV) = LocalScales(inverse, u, v, w);
                            }

                            if (vectorized && sampler.IsWellInside(u, v, scaleU, scaleV))
                            {
                                int next = RasterWarpKernel.RenderRun(source, inverse, filter, kernelWeights, dstRow, dx, dy, dstWidth);
                                if (next > dx)
                                {
                                    dx = next;
                                    continue;
                                }
                            }

                            sampled = sampler.TrySampleFiltered(u, v, scaleU, scaleV, wx, wy, rowAccumulator, pixel);
                            if (sampled)
                            {
                                RasterResizer.EncodePixel(pixel[..channels], format, dx, dstRow, 1.0);
                            }
                        }
                    }

                    if (!sampled)
                    {
                        WriteBackground(format, dstRow, dx, bytesPerPixel, bgPixel, bgMonoWhite);
                    }

                    dx++;
                }
            }
        });

        return result;
    }

    /// <summary>True for a mapping without perspective terms: its <see cref="LocalScales"/> are the same everywhere.</summary>
    internal static bool HasConstantScale(in ProjectiveTransform inverse) => inverse.M13 is 0.0 && inverse.M23 is 0.0;

    /// <summary>
    /// The local shrink factors along the source axes at the source point (<paramref name="u"/>, <paramref name="v"/>)
    /// of homogeneous weight <paramref name="w"/>, from the Jacobian of the inverse mapping, between 1 and
    /// <see cref="MaxFilterScale"/>.
    /// </summary>
    internal static (double ScaleU, double ScaleV) LocalScales(in ProjectiveTransform inverse, double u, double v, double w)
    {
        double dudx = (inverse.M11 - (u * inverse.M13)) / w;
        double dudy = (inverse.M21 - (u * inverse.M23)) / w;
        double dvdx = (inverse.M12 - (v * inverse.M13)) / w;
        double dvdy = (inverse.M22 - (v * inverse.M23)) / w;
        double scaleU = Math.Clamp(Math.Sqrt((dudx * dudx) + (dudy * dudy)), 1.0, MaxFilterScale);
        double scaleV = Math.Clamp(Math.Sqrt((dvdx * dvdx) + (dvdy * dvdy)), 1.0, MaxFilterScale);
        return (double.IsNaN(scaleU) ? 1.0 : scaleU, double.IsNaN(scaleV) ? 1.0 : scaleV);
    }

    private static void WriteBackground(PixelFormat format, Span<byte> dstRow, int x, int bytesPerPixel, ReadOnlySpan<byte> bgPixel, bool bgMonoWhite)
    {
        if (format == PixelFormat.Mono1)
        {
            if (bgMonoWhite)
            {
                dstRow[x >> 3] |= (byte)(0x80 >> (x & 7));
            }

            return;
        }

        bgPixel[..bytesPerPixel].CopyTo(dstRow.Slice(x * bytesPerPixel, bytesPerPixel));
    }

    /// <summary>
    /// The channels of <paramref name="color"/> in the resampling space of <paramref name="format"/> (see
    /// <see cref="RasterResizer.DecodePixel"/>): premultiplied RGBA, RGB, BT.601 gray, or gray thresholded to 0/255.
    /// </summary>
    internal static void DecodeColor(RgbaColor color, PixelFormat format, Span<double> dst)
    {
        switch (format)
        {
            case PixelFormat.Rgba32:
            case PixelFormat.Rgba64:
                dst[0] = color.R * color.A;
                dst[1] = color.G * color.A;
                dst[2] = color.B * color.A;
                dst[3] = color.A;
                break;
            case PixelFormat.Bgra32:
                dst[0] = color.B * color.A;
                dst[1] = color.G * color.A;
                dst[2] = color.R * color.A;
                dst[3] = color.A;
                break;
            case PixelFormat.Rgb24:
            case PixelFormat.Rgb48:
                dst[0] = color.R;
                dst[1] = color.G;
                dst[2] = color.B;
                break;
            case PixelFormat.Bgr24:
                dst[0] = color.B;
                dst[1] = color.G;
                dst[2] = color.R;
                break;
            case PixelFormat.Gray8:
                dst[0] = color.ToGray8();
                break;
            case PixelFormat.GrayAlpha16:
                dst[0] = color.ToGray8() * color.A;
                dst[1] = color.A;
                break;
            case PixelFormat.Gray16:
                dst[0] = Rgba64Color.FromRgbaColor(color).ToGray16() / 257.0;
                break;
            default:
                dst[0] = color.ToGray8() >= 128 ? 255.0 : 0.0;
                break;
        }
    }

    /// <summary>Reads source pixels around a continuous point.</summary>
    private readonly ref struct Sampler
    {
        private readonly ReadOnlySpan<byte> _pixels;
        private readonly ReadOnlySpan<double> _background;
        private readonly PixelFormat _format;
        private readonly ResizeFilter _filter;
        private readonly int _width;
        private readonly int _height;
        private readonly int _stride;
        private readonly int _channels;
        private readonly double _support;

        public Sampler(RasterImage source, ResizeFilter filter, int channels, ReadOnlySpan<double> background)
        {
            _pixels = source.ReadOnlyData;
            _format = source.Format;
            _filter = filter;
            _width = source.Width;
            _height = source.Height;
            _stride = source.Stride;
            _channels = channels;
            _background = background;
            _support = filter == ResizeFilter.NearestNeighbor ? 0.5 : RasterResizer.FilterSupport(filter);
        }

        /// <summary>Copies the source pixel containing (u, v) into pixel <paramref name="dx"/> of a zeroed row, if inside.</summary>
        public bool TryCopyNearest(double u, double v, Span<byte> dstRow, int dx, int bytesPerPixel)
        {
            if (!(u >= 0 && u < _width && v >= 0 && v < _height))
            {
                return false;
            }

            int sx = Math.Min(_width - 1, (int)u);
            int sy = Math.Min(_height - 1, (int)v);
            ReadOnlySpan<byte> row = _pixels.Slice(sy * _stride, _stride);
            if (_format == PixelFormat.Mono1)
            {
                if (((row[sx >> 3] >> (7 - (sx & 7))) & 1) != 0)
                {
                    dstRow[dx >> 3] |= (byte)(0x80 >> (dx & 7));
                }

                return true;
            }

            row.Slice(sx * bytesPerPixel, bytesPerPixel).CopyTo(dstRow.Slice(dx * bytesPerPixel, bytesPerPixel));
            return true;
        }

        /// <summary>
        /// True when the filter window around (u, v) lies inside the source with <see cref="RasterWarpKernel.Margin"/>
        /// pixels to spare at the right edge.
        /// </summary>
        public bool IsWellInside(double u, double v, double scaleU, double scaleV)
        {
            double radiusU = _support * scaleU;
            double radiusV = _support * scaleV;
            double px = u - 0.5;
            double py = v - 0.5;
            return px - radiusU >= 0 && py - radiusV >= 0 && px + radiusU < _width - RasterWarpKernel.Margin && py + radiusV < _height;
        }

        /// <summary>
        /// Filters the source around (u, v) with the kernel widened by (<paramref name="scaleU"/>, <paramref name="scaleV"/>)
        /// into <paramref name="pixel"/> (normalized channel values). False when no tap touches the source, so the
        /// pixel is pure background.
        /// </summary>
        public bool TrySampleFiltered(
            double u, double v, double scaleU, double scaleV, Span<double> wx, Span<double> wy, Span<double> rowAccumulator, Span<double> pixel)
        {
            double radiusU = _support * scaleU;
            double radiusV = _support * scaleV;
            double px = u - 0.5;
            double py = v - 0.5;
            if (px + radiusU <= -1 || py + radiusV <= -1 || px - radiusU >= _width || py - radiusV >= _height)
            {
                return false;
            }

            int x0 = (int)Math.Ceiling(px - radiusU);
            int y0 = (int)Math.Ceiling(py - radiusV);
            int countX = Weights(px, x0, radiusU, scaleU, wx);
            int countY = Weights(py, y0, radiusV, scaleV, wy);

            pixel[.._channels].Clear();
            for (int j = 0; j < countY; j++)
            {
                double weightY = wy[j];
                int sy = y0 + j;
                if (sy < 0 || sy >= _height)
                {
                    AddScaled(pixel, _background, weightY, _channels);
                    continue;
                }

                ReadOnlySpan<byte> row = _pixels.Slice(sy * _stride, _stride);
                rowAccumulator[.._channels].Clear();
                for (int i = 0; i < countX; i++)
                {
                    double weightX = wx[i];
                    int sx = x0 + i;
                    if (sx < 0 || sx >= _width)
                    {
                        AddScaled(rowAccumulator, _background, weightX, _channels);
                    }
                    else
                    {
                        AddPixel(row, sx, weightX, rowAccumulator);
                    }
                }

                AddScaled(pixel, rowAccumulator, weightY, _channels);
            }

            return true;
        }

        /// <summary>Normalized kernel weights for taps <paramref name="first"/>, <c>first + 1</c>, ... around <paramref name="center"/>.</summary>
        private int Weights(double center, int first, double radius, double scale, Span<double> weights)
        {
            int last = (int)Math.Floor(center + radius);
            int count = Math.Clamp(last - first + 1, 1, MaxTaps);
            double sum = 0;
            for (int k = 0; k < count; k++)
            {
                double weight = RasterResizer.FilterWeight(_filter, (first + k - center) / scale);
                weights[k] = weight;
                sum += weight;
            }

            if (sum <= 1e-12)
            {
                // Degenerate window: take the nearest tap.
                weights[..count].Clear();
                weights[Math.Clamp((int)Math.Round(center) - first, 0, count - 1)] = 1.0;
                return count;
            }

            for (int k = 0; k < count; k++)
            {
                weights[k] /= sum;
            }

            return count;
        }

        private void AddPixel(ReadOnlySpan<byte> row, int x, double weight, Span<double> accumulator)
        {
            switch (_format)
            {
                case PixelFormat.Rgba32:
                {
                    int i = x * 4;
                    double alpha = row[i + 3];
                    accumulator[0] += weight * row[i] * alpha;
                    accumulator[1] += weight * row[i + 1] * alpha;
                    accumulator[2] += weight * row[i + 2] * alpha;
                    accumulator[3] += weight * alpha;
                    break;
                }
                case PixelFormat.Rgb24:
                {
                    int i = x * 3;
                    accumulator[0] += weight * row[i];
                    accumulator[1] += weight * row[i + 1];
                    accumulator[2] += weight * row[i + 2];
                    break;
                }
                case PixelFormat.Gray8:
                    accumulator[0] += weight * row[x];
                    break;
                case PixelFormat.Mono1:
                    if (((row[x >> 3] >> (7 - (x & 7))) & 1) != 0)
                    {
                        accumulator[0] += weight * 255.0;
                    }

                    break;
                default:
                {
                    // The formats added later share RasterResizer's channel space (premultiplied, 8-bit scale).
                    Span<double> channels = stackalloc double[4];
                    RasterResizer.DecodePixel(row, _format, x, channels);
                    for (int c = 0; c < _channels; c++)
                    {
                        accumulator[c] += weight * channels[c];
                    }

                    break;
                }
            }
        }

        private static void AddScaled(Span<double> accumulator, ReadOnlySpan<double> values, double weight, int channels)
        {
            for (int c = 0; c < channels; c++)
            {
                accumulator[c] += weight * values[c];
            }
        }
    }
}
