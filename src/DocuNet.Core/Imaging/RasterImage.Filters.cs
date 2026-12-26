using DocuNet.Core.Internal;

namespace DocuNet.Core.Imaging;

/// <content>
/// Spatial filters: Gaussian and box blur, sharpening, edge detection, pixelation, vignette and arbitrary convolution.
/// Every method returns a newly allocated image of the same size and <see cref="Format"/>, keeping <see cref="DpiX"/>,
/// <see cref="DpiY"/> and the ICC, EXIF and XMP profiles. Neighborhoods are clamped to the edge (pixels outside the image
/// repeat the nearest edge pixel). <see cref="PixelFormat.Rgba32"/> is filtered in premultiplied alpha, so the hidden
/// color of transparent pixels does not bleed into visible ones (pixels whose filtered alpha rounds to 0 become
/// transparent black); <see cref="PixelFormat.Mono1"/> is filtered as gray (0 or 255) and thresholded at 128, with the
/// padding bits at the end of each row zero.
/// </content>
public sealed partial class RasterImage
{
    /// <summary>The largest <c>sigma</c> accepted by the Gaussian filters (a kernel radius of 30,000 pixels).</summary>
    public const double MaxBlurSigma = 10_000;

    /// <summary>The largest <c>radius</c> accepted by <see cref="BoxBlur"/>, which keeps its exact 64-bit sums from overflowing.</summary>
    public const int MaxBoxBlurRadius = 1_000_000;

    /// <summary>
    /// Returns this image blurred with a Gaussian of standard deviation <paramref name="sigma"/> pixels: a separable
    /// convolution (horizontal, then vertical) with the normalized kernel <c>exp(−d² / 2σ²)</c> over
    /// <c>|d| ≤ ceil(3σ)</c>, clamp-to-edge.
    /// </summary>
    /// <remarks>A <paramref name="sigma"/> of at most 10⁻⁶ (0 included) returns an unchanged copy. See the type remarks for alpha and <see cref="PixelFormat.Mono1"/> handling.</remarks>
    /// <param name="sigma">The standard deviation in pixels (finite, 0 to <see cref="MaxBlurSigma"/>).</param>
    /// <returns>The blurred image.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="sigma"/> is negative, NaN, infinite or above <see cref="MaxBlurSigma"/>.</exception>
    public RasterImage GaussianBlur(double sigma)
    {
        if (!double.IsFinite(sigma) || sigma < 0 || sigma > MaxBlurSigma)
        {
            throw new ArgumentOutOfRangeException(nameof(sigma), sigma, $"The sigma must be a finite number from 0 to {MaxBlurSigma}.");
        }

        if (sigma <= RasterFilters.IdentityGaussianSigma)
        {
            return CopyImageWithZeroPadding(); // the nearest tap's weight exp(−1 / 2σ²) is 0 in double precision
        }

        RasterImage result = CreateSameShape();
        RasterFilters.Separable(this, RasterFilters.GaussianKernel(sigma), (y, row) => RasterFilters.EncodeRow(row, Format, result.GetRowSpan(y), Width));
        return result;
    }

    /// <summary>
    /// Returns this image blurred with a box filter: every pixel becomes the average of the
    /// <c>(2 × radius + 1)²</c> square around it, clamp-to-edge, rounded to nearest.
    /// </summary>
    /// <remarks>
    /// The average is computed with exact 64-bit integer sliding sums, separably, so the cost per pixel does not depend
    /// on <paramref name="radius"/>, and an opaque <see cref="PixelFormat.Rgba32"/> image gives exactly the colors of the
    /// same <see cref="PixelFormat.Rgb24"/> image. A <paramref name="radius"/> of 0 returns an unchanged copy. See the type
    /// remarks for alpha and <see cref="PixelFormat.Mono1"/> handling.
    /// </remarks>
    /// <param name="radius">The radius in pixels (0 to <see cref="MaxBoxBlurRadius"/>).</param>
    /// <returns>The blurred image.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="radius"/> is negative or above <see cref="MaxBoxBlurRadius"/>.</exception>
    public RasterImage BoxBlur(int radius)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(radius);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(radius, MaxBoxBlurRadius);
        if (radius == 0)
        {
            return CopyImageWithZeroPadding();
        }

        return new RasterImage(Width, Height, Format, RasterAverages.BoxBlur(this, radius), DpiX, DpiY)
        {
            IccProfileData = IccProfileData,
            ExifProfileData = ExifProfileData,
            XmpProfileData = XmpProfileData,
        };
    }

    /// <summary>
    /// Returns this image sharpened by adding back <paramref name="amount"/> times its difference from a Gaussian blur of
    /// <paramref name="sigma"/>: <c>out = in + amount × (in − blur(in))</c>. Equivalent to
    /// <see cref="UnsharpMask"/> with a threshold of 0.
    /// </summary>
    /// <param name="sigma">The standard deviation of the blur in pixels (finite, greater than 0, at most <see cref="MaxBlurSigma"/>).</param>
    /// <param name="amount">The strength (finite, at least 0; 0 returns an unchanged copy).</param>
    /// <returns>The sharpened image.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="sigma"/> or <paramref name="amount"/> is out of range.</exception>
    public RasterImage GaussianSharpen(double sigma = 1.0, double amount = 1.0) => UnsharpMask(sigma, amount, 0);

    /// <summary>
    /// Returns this image sharpened with an unsharp mask: each color channel becomes
    /// <c>in + amount × (in − blur(in))</c>, where <c>blur</c> is <see cref="GaussianBlur"/> with <paramref name="sigma"/>,
    /// but only where <c>|in − blur(in)|</c> is at least <paramref name="threshold"/> (in 8-bit levels), so flat areas and
    /// fine noise below the threshold are left alone.
    /// </summary>
    /// <remarks>
    /// For <see cref="PixelFormat.Rgba32"/> alpha is kept unchanged and each straight color channel is compared with the
    /// straight (un-premultiplied) blur, whose weights are the neighbors' alphas, so the hidden color of transparent pixels
    /// does not bleed in and an alpha edge over a flat color does not halo; fully transparent pixels become transparent
    /// black. The threshold applies to straight levels. A <paramref name="sigma"/> of at most 10⁻⁶ blurs nothing, so it
    /// returns an unchanged copy. An
    /// <paramref name="amount"/> of 0 returns an unchanged copy. See the type remarks for <see cref="PixelFormat.Mono1"/> handling.
    /// </remarks>
    /// <param name="sigma">The standard deviation of the blur in pixels (finite, greater than 0, at most <see cref="MaxBlurSigma"/>).</param>
    /// <param name="amount">The strength (finite, at least 0).</param>
    /// <param name="threshold">The smallest difference (in 8-bit levels) that is sharpened.</param>
    /// <returns>The sharpened image.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="sigma"/> or <paramref name="amount"/> is out of range.</exception>
    public RasterImage UnsharpMask(double sigma = 1.0, double amount = 1.0, byte threshold = 0)
    {
        if (!double.IsFinite(sigma) || sigma <= 0 || sigma > MaxBlurSigma)
        {
            throw new ArgumentOutOfRangeException(nameof(sigma), sigma, $"The sigma must be a finite number greater than 0 and at most {MaxBlurSigma}.");
        }

        if (!double.IsFinite(amount) || amount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(amount), amount, "The amount must be a finite number of at least zero.");
        }

        if (amount is 0.0)
        {
            return CopyImageWithZeroPadding();
        }

        if (sigma <= RasterFilters.IdentityGaussianSigma)
        {
            return CopyImageWithZeroPadding(); // the blur is the identity, so there is no difference to add back
        }

        RasterImage result = CreateSameShape();
        int channels = Format.GetChannelCount();
        if (Format.HasAlpha())
        {
            int alphaIndex = channels - 1;
            double[] straight = new double[Width * channels];
            double[] sharpenedStraight = new double[Width * channels];
            RasterFilters.Separable(this, RasterFilters.GaussianKernel(sigma), (y, blurred) =>
            {
                RasterFilters.DecodeStraightRow(this, y, straight);
                for (int i = 0; i < straight.Length; i += channels)
                {
                    double blurredAlpha = blurred[i + alphaIndex];
                    for (int c = 0; c < alphaIndex; c++)
                    {
                        // Straight color against the straight (un-premultiplied) blur, so an alpha edge over a flat
                        // color is not mistaken for a color edge.
                        double value = straight[i + c];
                        double difference = blurredAlpha > 0 ? value - (blurred[i + c] * 255.0 / blurredAlpha) : 0.0;
                        sharpenedStraight[i + c] = Math.Abs(difference) >= threshold ? value + (amount * difference) : value;
                    }

                    sharpenedStraight[i + alphaIndex] = straight[i + alphaIndex]; // alpha is kept
                }

                // A transparent pixel stays transparent black.
                RasterFilters.EncodeStraightRow(sharpenedStraight, Format, result.GetRowSpan(y), Width);
            });

            return result;
        }

        float[] original = new float[Width * channels];
        double[] sharpened = new double[Width * channels];
        RasterFilters.Separable(this, RasterFilters.GaussianKernel(sigma), (y, blurred) =>
        {
            RasterFilters.DecodeRow(this, y, original);
            for (int i = 0; i < original.Length; i++)
            {
                double value = original[i];
                double difference = value - blurred[i];
                sharpened[i] = Math.Abs(difference) >= threshold ? value + (amount * difference) : value;
            }

            RasterFilters.EncodeRow(sharpened, Format, result.GetRowSpan(y), Width);
        });

        return result;
    }

    /// <summary>
    /// Returns an edge map of this image: each color channel (R, G and B, or gray) becomes the gradient magnitude of the
    /// 3 × 3 operator <paramref name="mode"/> at that pixel (clamp-to-edge), clamped to 255, so flat areas become black and
    /// edges bright. The operators are not normalized: a step from 0 to 255 gives a full-scale response.
    /// </summary>
    /// <remarks>
    /// For <see cref="PixelFormat.Rgba32"/> the gradients are taken on premultiplied colors (so the hidden color of
    /// transparent pixels has no effect, and edges against transparency show), and the alpha of every pixel is kept
    /// unchanged. For <see cref="PixelFormat.Mono1"/> the magnitude is thresholded at 128.
    /// </remarks>
    /// <param name="mode">The gradient operator.</param>
    /// <returns>The edge map.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode"/> is not a defined <see cref="EdgeDetectorMode"/>.</exception>
    public RasterImage EdgeDetection(EdgeDetectorMode mode = EdgeDetectorMode.Sobel)
    {
        ThrowIfUndefined(mode, nameof(mode));
        (float side, float center) = mode switch
        {
            EdgeDetectorMode.Prewitt => (1f, 1f),
            EdgeDetectorMode.Scharr => (3f, 10f),
            _ => (1f, 2f),
        };

        RasterImage result = CreateSameShape();
        int channels = Format.GetChannelCount();
        int colors = Format.HasAlpha() ? channels - 1 : channels;
        double[] straight = Format.HasAlpha() ? new double[Width * channels] : [];
        int rowLength = Width * channels;
        float[] above = new float[rowLength];
        float[] current = new float[rowLength];
        float[] below = new float[rowLength];
        double[] output = new double[rowLength];
        RasterFilters.DecodeRow(this, 0, current);
        current.CopyTo(above, 0);

        for (int y = 0; y < Height; y++)
        {
            if (y + 1 < Height)
            {
                RasterFilters.DecodeRow(this, y + 1, below);
            }
            else
            {
                current.CopyTo(below, 0);
            }

            for (int x = 0; x < Width; x++)
            {
                int l = Math.Max(x - 1, 0) * channels;
                int m = x * channels;
                int r = Math.Min(x + 1, Width - 1) * channels;
                for (int c = 0; c < colors; c++)
                {
                    float magnitude;
                    if (mode == EdgeDetectorMode.Laplacian)
                    {
                        magnitude = Math.Abs(above[m + c] + below[m + c] + current[l + c] + current[r + c] - (4 * current[m + c]));
                    }
                    else
                    {
                        float gx = (side * (above[r + c] - above[l + c])) + (center * (current[r + c] - current[l + c])) + (side * (below[r + c] - below[l + c]));
                        float gy = (side * (below[l + c] - above[l + c])) + (center * (below[m + c] - above[m + c])) + (side * (below[r + c] - above[r + c]));
                        magnitude = MathF.Sqrt((gx * gx) + (gy * gy));
                    }

                    output[m + c] = magnitude;
                }
            }

            Span<byte> dst = result.GetRowSpan(y);
            if (Format.HasAlpha())
            {
                // Straight colors with the source alpha (not an un-premultiplication of the magnitudes); a transparent
                // source pixel stays transparent black.
                RasterFilters.DecodeStraightRow(this, y, straight);
                for (int i = colors; i < rowLength; i += channels)
                {
                    output[i] = straight[i];
                }

                RasterFilters.EncodeStraightRow(output, Format, dst, Width);
            }
            else
            {
                RasterFilters.EncodeRow(output, Format, dst, Width);
            }

            (above, current, below) = (current, below, above);
        }

        return result;
    }

    /// <summary>
    /// Returns this image pixelated: it is divided into <paramref name="blockSize"/> × <paramref name="blockSize"/> blocks
    /// from the top-left corner (the blocks on the right and bottom edges may be smaller), and every pixel of a block
    /// becomes the block's average, rounded to nearest (premultiplied for <see cref="PixelFormat.Rgba32"/>; thresholded at
    /// 128 for <see cref="PixelFormat.Mono1"/>).
    /// </summary>
    /// <remarks>A <paramref name="blockSize"/> of 1 returns an unchanged copy.</remarks>
    /// <param name="blockSize">The block side in pixels (at least 1).</param>
    /// <returns>The pixelated image.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="blockSize"/> is less than 1.</exception>
    public RasterImage Pixelate(int blockSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(blockSize, 1);
        if (blockSize == 1)
        {
            return CopyImageWithZeroPadding();
        }

        RasterImage result = CreateSameShape();
        int channels = RasterAverages.IntegerLanes(Format);
        int blocksX = (int)(((long)Width + blockSize - 1) / blockSize);
        long[] ints = new long[Width * channels];
        long[] blockSums = new long[blocksX * channels];
        long[] pixelSums = new long[channels];
        byte[] firstRow = new byte[Stride];

        for (long top = 0; top < Height; top += blockSize)
        {
            int bandHeight = (int)Math.Min(blockSize, Height - top);
            Array.Clear(blockSums);
            for (int y = (int)top; y < top + bandHeight; y++)
            {
                RasterAverages.DecodeIntegers(this, y, ints);
                for (int x = 0; x < Width; x++)
                {
                    int b = (x / blockSize) * channels;
                    for (int c = 0; c < channels; c++)
                    {
                        blockSums[b + c] += ints[(x * channels) + c];
                    }
                }
            }

            Array.Clear(firstRow);
            for (int bx = 0; bx < blocksX; bx++)
            {
                long left = (long)bx * blockSize;
                int blockWidth = (int)Math.Min(blockSize, Width - left);
                long count = (long)blockWidth * bandHeight;
                blockSums.AsSpan(bx * channels, channels).CopyTo(pixelSums);
                for (int x = (int)left; x < left + blockWidth; x++)
                {
                    RasterAverages.WritePixelAverage(pixelSums, Format, count, firstRow, x);
                }
            }

            for (int y = (int)top; y < top + bandHeight; y++)
            {
                firstRow.CopyTo(result.GetRowSpan(y));
            }
        }

        return result;
    }

    /// <summary>
    /// Returns this image with a vignette: the pixels are blended towards <paramref name="color"/> (default opaque black)
    /// by a smooth weight that is 0 at the center and grows to 1 on the ellipse with semi-axes
    /// <c>radiusX × Width</c> and <c>radiusY × Height</c> (and stays 1 outside it).
    /// </summary>
    /// <remarks>
    /// <para>
    /// For a pixel center at normalized elliptical distance <c>d</c> from the image center
    /// (<c>d = sqrt((dx / (radiusX·Width))² + (dy / (radiusY·Height))²)</c>), the weight is the smoothstep
    /// <c>t = s²(3 − 2s)</c> with <c>s = min(d, 1)</c>. The color is composited over the pixel with opacity
    /// <c>t × color.A / 255</c> (source-over, in straight alpha for <see cref="PixelFormat.Rgba32"/>, which can therefore
    /// become more opaque). The default radii of 0.5 put the ellipse through the middle of each edge.
    /// </para>
    /// <para>
    /// For <see cref="PixelFormat.Gray8"/> the color is reduced to gray with <see cref="RgbaColor.ToGray8"/>; for
    /// <see cref="PixelFormat.Mono1"/> the blended gray is thresholded at 128.
    /// </para>
    /// </remarks>
    /// <param name="color">The vignette color, or null for <see cref="RgbaColor.Black"/>.</param>
    /// <param name="radiusX">The horizontal semi-axis as a fraction of the width (finite, greater than 0).</param>
    /// <param name="radiusY">The vertical semi-axis as a fraction of the height (finite, greater than 0).</param>
    /// <returns>The image with the vignette.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="radiusX"/> or <paramref name="radiusY"/> is not a finite number greater than zero.</exception>
    public RasterImage Vignette(RgbaColor? color = null, double radiusX = 0.5, double radiusY = 0.5)
    {
        Guard.ThrowIfNotFinitePositive(radiusX);
        Guard.ThrowIfNotFinitePositive(radiusY);

        RgbaColor tint = color ?? RgbaColor.Black;
        double tintGray = tint.ToGray8();
        double tintOpacity = tint.A / 255.0;
        double cx = Width / 2.0;
        double cy = Height / 2.0;
        double ax = radiusX * Width;
        double ay = radiusY * Height;
        RasterImage result = CreateSameShape();

        for (int y = 0; y < Height; y++)
        {
            ReadOnlySpan<byte> src = GetReadOnlyRowSpan(y);
            Span<byte> dst = result.GetRowSpan(y);
            double ny = (y + 0.5 - cy) / ay;
            for (int x = 0; x < Width; x++)
            {
                double nx = (x + 0.5 - cx) / ax;
                double s = Math.Min(1.0, Math.Sqrt((nx * nx) + (ny * ny)));
                double opacity = s * s * (3 - (2 * s)) * tintOpacity;
                switch (Format)
                {
                    case PixelFormat.Rgba32:
                    {
                        int i = x * 4;
                        double alpha = src[i + 3] / 255.0;
                        double outAlpha = opacity + (alpha * (1 - opacity));
                        byte outAlphaByte = RasterFilters.ToByte(outAlpha * 255);
                        if (outAlphaByte == 0)
                        {
                            break; // (nearly) transparent: transparent black
                        }

                        double under = alpha * (1 - opacity);
                        dst[i] = RasterFilters.ToByte(((tint.R * opacity) + (src[i] * under)) / outAlpha);
                        dst[i + 1] = RasterFilters.ToByte(((tint.G * opacity) + (src[i + 1] * under)) / outAlpha);
                        dst[i + 2] = RasterFilters.ToByte(((tint.B * opacity) + (src[i + 2] * under)) / outAlpha);
                        dst[i + 3] = outAlphaByte;
                        break;
                    }
                    case PixelFormat.Rgb24:
                    {
                        int i = x * 3;
                        dst[i] = RasterFilters.ToByte(src[i] + ((tint.R - src[i]) * opacity));
                        dst[i + 1] = RasterFilters.ToByte(src[i + 1] + ((tint.G - src[i + 1]) * opacity));
                        dst[i + 2] = RasterFilters.ToByte(src[i + 2] + ((tint.B - src[i + 2]) * opacity));
                        break;
                    }
                    case PixelFormat.Gray8:
                        dst[x] = RasterFilters.ToByte(src[x] + ((tintGray - src[x]) * opacity));
                        break;
                    case PixelFormat.Mono1:
                    {
                        double gray = ((src[x >> 3] >> (7 - (x & 7))) & 1) != 0 ? 255.0 : 0.0;
                        if (RasterFilters.ToByte(gray + ((tintGray - gray) * opacity)) >= 128)
                        {
                            dst[x >> 3] |= (byte)(0x80 >> (x & 7));
                        }

                        break;
                    }
                    default:
                        VignettePixel(src, dst, x, tint, opacity);
                        break;
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Vignettes pixel <paramref name="x"/> of a format added after <see cref="PixelFormat.Mono1"/> in normalized
    /// straight-alpha channels at the format's own precision: source-over of the tint for the formats with alpha (a result
    /// whose alpha rounds to 0 stays transparent black), a blend toward it otherwise.
    /// </summary>
    private void VignettePixel(ReadOnlySpan<byte> src, Span<byte> dst, int x, RgbaColor tint, double opacity)
    {
        PixelAccess.ReadUnit(src, Format, x, out double r, out double g, out double b, out double a);
        double tr = tint.R / 255.0;
        double tg = tint.G / 255.0;
        double tb = tint.B / 255.0;
        if (!Format.HasAlpha())
        {
            PixelAccess.WriteUnit(dst, Format, x, r + ((tr - r) * opacity), g + ((tg - g) * opacity), b + ((tb - b) * opacity), 1.0);
            return;
        }

        double outAlpha = opacity + (a * (1 - opacity));
        bool transparent = Format.Is16Bit() ? PixelAccess.ToU16(outAlpha) == 0 : PixelAccess.ToU8(outAlpha) == 0;
        if (transparent)
        {
            return; // (nearly) transparent: transparent black
        }

        double under = a * (1 - opacity);
        PixelAccess.WriteUnit(
            dst,
            Format,
            x,
            ((tr * opacity) + (r * under)) / outAlpha,
            ((tg * opacity) + (g * under)) / outAlpha,
            ((tb * opacity) + (b * under)) / outAlpha,
            outAlpha);
    }

    /// <summary>
    /// Returns this image filtered with an arbitrary <paramref name="kernelWidth"/> × <paramref name="kernelHeight"/>
    /// kernel, given row-major: <c>out(x, y) = Σ kernel[j × kernelWidth + i] × in(x + i − kernelWidth / 2, y + j − kernelHeight / 2)</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The kernel is applied as given, without flipping (a correlation, as in most image tools; for the usual symmetric
    /// kernels this is the same as a convolution) and without normalizing, so its entries should sum to 1 to keep the
    /// brightness (an edge kernel summing to 0 gives a dark image with bright edges). Borders clamp to the edge.
    /// </para>
    /// <para>
    /// All channels, alpha included, are filtered; <see cref="PixelFormat.Rgba32"/> in premultiplied alpha. Results are
    /// clamped to 8 bits. See the type remarks for <see cref="PixelFormat.Mono1"/> handling. The cost per pixel is
    /// proportional to the number of nonzero kernel entries.
    /// </para>
    /// </remarks>
    /// <param name="kernel">The kernel weights, <c>kernelWidth × kernelHeight</c> finite numbers, row-major.</param>
    /// <param name="kernelWidth">The kernel width (odd, at least 1).</param>
    /// <param name="kernelHeight">The kernel height (odd, at least 1).</param>
    /// <returns>The filtered image.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="kernelWidth"/> or <paramref name="kernelHeight"/> is not a positive odd number.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="kernel"/> does not hold exactly <c>kernelWidth × kernelHeight</c> entries, or an entry is NaN or infinite.
    /// </exception>
    public RasterImage Convolve(ReadOnlySpan<double> kernel, int kernelWidth, int kernelHeight)
    {
        if (kernelWidth < 1 || kernelWidth % 2 == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(kernelWidth), kernelWidth, "The kernel width must be a positive odd number.");
        }

        if (kernelHeight < 1 || kernelHeight % 2 == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(kernelHeight), kernelHeight, "The kernel height must be a positive odd number.");
        }

        if (kernel.Length != (long)kernelWidth * kernelHeight)
        {
            throw new ArgumentException($"The kernel must hold exactly {(long)kernelWidth * kernelHeight} entries ({kernelWidth} x {kernelHeight}), not {kernel.Length}.", nameof(kernel));
        }

        foreach (double weight in kernel)
        {
            if (!double.IsFinite(weight))
            {
                throw new ArgumentException("Every kernel entry must be a finite number.", nameof(kernel));
            }
        }

        RasterImage result = CreateSameShape();
        RasterFilters.Correlate(this, kernel, kernelWidth, kernelHeight, (y, row) => RasterConvolutionKernels.EncodeRow(row, Format, result.GetRowSpan(y), Width));
        return result;
    }
}
