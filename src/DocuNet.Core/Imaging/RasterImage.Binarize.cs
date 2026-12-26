using DocuNet.Core.Internal;

namespace DocuNet.Core.Imaging;

/// <content>Binarization: global (fixed, Otsu) and adaptive (Bradley, Sauvola) thresholding to <see cref="PixelFormat.Mono1"/>.</content>
public sealed partial class RasterImage
{
    /// <summary>
    /// Computes Otsu's global threshold of this image's gray levels: the level that splits the 256-bin histogram into
    /// the two classes with the largest between-class variance.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Gray levels are the BT.601 luma of <see cref="RgbaColor.ToGray8"/> (alpha ignored), as in
    /// <see cref="ConvertTo(PixelFormat, byte)"/>; <see cref="PixelFormat.Mono1"/> pixels count as 0 and 255.
    /// </para>
    /// <para>
    /// The split maximizes <c>w0 × w1 × (μ0 − μ1)²</c> exactly over every class boundary <c>t</c> (dark class <c>≤ t</c>,
    /// light class <c>&gt; t</c>). When a run of consecutive boundaries ties (equal within a relative 10⁻¹², as with
    /// empty histogram bins between the classes or a symmetric histogram such as 0, 85, 85, 170), the middle of the run
    /// is taken, so an image of only black and white gives 128. The returned value is <c>t + 1</c>,
    /// the lowest gray level of the light class, which is the convention of the <c>monoThreshold</c> parameters (a pixel
    /// is white when its gray level is at least the threshold). An image with a single gray level returns 128.
    /// </para>
    /// </remarks>
    /// <returns>The threshold, from 1 to 255.</returns>
    public byte ComputeOtsuThreshold()
    {
        long[] histogram = new long[256];
        byte[] gray = new byte[Width];
        for (int y = 0; y < Height; y++)
        {
            GrayChunk(GetReadOnlyRowSpan(y), 0, gray);
            foreach (byte value in gray)
            {
                histogram[value]++;
            }
        }

        return OtsuThreshold(histogram);
    }

    /// <summary>
    /// Returns this image binarized to <see cref="PixelFormat.Mono1"/> with a global or adaptive threshold.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every mode works on the BT.601 gray level of <see cref="RgbaColor.ToGray8"/> (alpha ignored, as in
    /// <see cref="ConvertTo(PixelFormat, byte)"/>):
    /// </para>
    /// <list type="bullet">
    /// <item><description>
    /// <see cref="ThresholdMode.Fixed"/>: a pixel is white when its gray level is at least <paramref name="fixedThreshold"/>;
    /// for a source that is not already <see cref="PixelFormat.Mono1"/>, the result equals <c>ConvertTo(PixelFormat.Mono1, fixedThreshold)</c>
    /// (a <see cref="PixelFormat.Mono1"/> source is copied, or made all white by a threshold of 0).
    /// </description></item>
    /// <item><description>
    /// <see cref="ThresholdMode.Otsu"/>: as <see cref="ThresholdMode.Fixed"/> with the threshold of <see cref="ComputeOtsuThreshold"/>.
    /// </description></item>
    /// <item><description>
    /// <see cref="ThresholdMode.Bradley"/>: with <c>mean</c> the average gray level of the
    /// <paramref name="windowSize"/> × <paramref name="windowSize"/> window centered on the pixel, the pixel is white when
    /// <c>gray &gt; mean × (1 − sensitivity)</c>, so it must be darker than its surroundings by more than the fraction
    /// <paramref name="sensitivity"/> to become black. <paramref name="sensitivity"/> must be in the open interval
    /// <c>(0, 1)</c>; larger values keep more pixels white (typical: 0.1–0.2).
    /// </description></item>
    /// <item><description>
    /// <see cref="ThresholdMode.Sauvola"/>: with <c>mean</c> and <c>stdDev</c> the average and standard deviation of the
    /// gray levels in the window, the pixel is white when <c>gray &gt; mean × (1 + k × (stdDev / 128 − 1))</c> with
    /// <c>k = sensitivity</c>. <paramref name="sensitivity"/> must be finite and at least 0 (typical: 0.2–0.5); larger values
    /// keep more low-contrast pixels white, and 0 thresholds at the local mean.
    /// </description></item>
    /// </list>
    /// <para>
    /// For the adaptive modes, the window is clipped at the image borders (only pixels inside the image are averaged) and
    /// a pixel exactly at its threshold is white when its gray level is at least 128, so uniform white and uniform black
    /// areas stay exact for every sensitivity. Window sums come from 64-bit running integral sums (column sums over the
    /// window's rows plus a prefix sum along the row), so the cost per pixel does not depend on
    /// <paramref name="windowSize"/> and no sum can overflow. <paramref name="windowSize"/> and
    /// <paramref name="sensitivity"/> are ignored (and not validated) by the global modes.
    /// </para>
    /// <para>
    /// The padding bits at the end of each row are zero. The result keeps <see cref="DpiX"/>, <see cref="DpiY"/> and the
    /// EXIF and XMP profiles; the ICC profile is kept only for a gray (<see cref="PixelFormat.Gray8"/> or
    /// <see cref="PixelFormat.Mono1"/>) source, as in <see cref="ConvertTo(PixelFormat, byte)"/>.
    /// </para>
    /// </remarks>
    /// <param name="mode">How the threshold is chosen.</param>
    /// <param name="fixedThreshold">The threshold of <see cref="ThresholdMode.Fixed"/>.</param>
    /// <param name="windowSize">The side of the square neighborhood of the adaptive modes, in pixels (odd, at least 3).</param>
    /// <param name="sensitivity">
    /// The sensitivity of the adaptive modes: Bradley's fraction in <c>(0, 1)</c>, or Sauvola's <c>k</c> (at least 0).
    /// </param>
    /// <returns>The binarized image.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="mode"/> is not a defined <see cref="ThresholdMode"/>, or for an adaptive mode
    /// <paramref name="windowSize"/> is even or less than 3, or <paramref name="sensitivity"/> is out of the mode's range.
    /// </exception>
    public RasterImage Binarize(ThresholdMode mode = ThresholdMode.Otsu, byte fixedThreshold = 128, int windowSize = 15, double sensitivity = 0.15)
    {
        Guard.ThrowIfUndefined(mode, nameof(mode));
        if (mode is ThresholdMode.Bradley or ThresholdMode.Sauvola)
        {
            if (windowSize < 3 || windowSize % 2 == 0)
            {
                throw new ArgumentOutOfRangeException(nameof(windowSize), windowSize, "The window size must be an odd number of at least 3.");
            }

            bool valid = mode == ThresholdMode.Bradley
                ? double.IsFinite(sensitivity) && sensitivity > 0 && sensitivity < 1
                : double.IsFinite(sensitivity) && sensitivity >= 0;
            if (!valid)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(sensitivity),
                    sensitivity,
                    mode == ThresholdMode.Bradley
                        ? "The Bradley sensitivity must be a finite number greater than 0 and less than 1."
                        : "The Sauvola sensitivity (k) must be a finite number of at least 0.");
            }
        }

        if (mode is ThresholdMode.Fixed or ThresholdMode.Otsu)
        {
            byte threshold = mode == ThresholdMode.Fixed ? fixedThreshold : ComputeOtsuThreshold();
            if (Format != PixelFormat.Mono1)
            {
                return ConvertTo(PixelFormat.Mono1, threshold);
            }

            // Black (0) and white (255) are both at least a threshold of 0; otherwise the bits are kept.
            RasterImage copy = CopyImageWithZeroPadding();
            if (threshold == 0)
            {
                copy._pixels.AsSpan().Fill(0xFF);
                ZeroMono1Padding(copy);
            }

            return copy;
        }

        var result = new RasterImage(Width, Height, PixelFormat.Mono1, DpiX, DpiY)
        {
            IccProfileData = Format.IsGrayFamily() ? IccProfileData : null,
            ExifProfileData = ExifProfileData,
            XmpProfileData = XmpProfileData,
        };

        BinarizeAdaptive(result, windowSize / 2, mode == ThresholdMode.Sauvola, sensitivity);
        return result;
    }

    /// <summary>
    /// Thresholds every pixel against the statistics of the window of <paramref name="radius"/> around it (clipped to the
    /// image), with sliding column sums: <c>columnSums[x]</c> holds the sum (and sum of squares) of column x over the
    /// window's rows, updated by one entering and one leaving row per output row, and a prefix sum along the row gives
    /// each window sum in O(1).
    /// </summary>
    private void BinarizeAdaptive(RasterImage result, int radius, bool sauvola, double k)
    {
        int width = Width;
        long[] columnSums = new long[width];
        long[] columnSquares = sauvola ? new long[width] : [];
        long[] prefix = new long[checked(width + 1)];
        long[] prefixSquares = sauvola ? new long[checked(width + 1)] : [];
        byte[] gray = new byte[width];
        byte[] current = new byte[width];

        // The window's rows for output row y are [y - radius, y + radius] clipped; start with those of row 0.
        int last = (int)Math.Min((long)radius, Height - 1L);
        for (int y = 0; y <= last; y++)
        {
            AddGrayRow(y, gray, columnSums, columnSquares, 1);
        }

        for (int y = 0; y < Height; y++)
        {
            if (y > 0)
            {
                long entering = (long)y + radius;
                if (entering < Height)
                {
                    AddGrayRow((int)entering, gray, columnSums, columnSquares, 1);
                }

                long leaving = (long)y - radius - 1;
                if (leaving >= 0)
                {
                    AddGrayRow((int)leaving, gray, columnSums, columnSquares, -1);
                }
            }

            for (int x = 0; x < width; x++)
            {
                prefix[x + 1] = prefix[x] + columnSums[x];
                if (sauvola)
                {
                    prefixSquares[x + 1] = prefixSquares[x] + columnSquares[x];
                }
            }

            long rows = Math.Min(Height - 1L, (long)y + radius) - Math.Max(0L, (long)y - radius) + 1;
            GrayChunk(GetReadOnlyRowSpan(y), 0, current);
            Span<byte> dst = result.GetRowSpan(y);
            for (int x = 0; x < width; x++)
            {
                int lo = (int)Math.Max(0L, (long)x - radius);
                int hi = (int)Math.Min(width - 1L, (long)x + radius);
                long count = (hi - lo + 1) * rows;
                long sum = prefix[hi + 1] - prefix[lo];
                int value = current[x];
                double threshold;
                if (sauvola)
                {
                    double mean = (double)sum / count;
                    double variance = Math.Max(0.0, ((double)(prefixSquares[hi + 1] - prefixSquares[lo]) / count) - (mean * mean));
                    threshold = mean * (1 + (k * ((Math.Sqrt(variance) / 128.0) - 1)));
                }
                else
                {
                    threshold = (double)sum / count * (1 - k);
                }

                if (value > threshold || (value >= threshold && value >= 128))
                {
                    dst[x >> 3] |= (byte)(0x80 >> (x & 7));
                }
            }
        }
    }

    /// <summary>Adds (<paramref name="sign"/> 1) or removes (−1) the gray levels of row <paramref name="y"/> to or from the column sums.</summary>
    private void AddGrayRow(int y, byte[] gray, long[] columnSums, long[] columnSquares, int sign)
    {
        GrayChunk(GetReadOnlyRowSpan(y), 0, gray);
        bool squares = columnSquares.Length != 0;
        for (int x = 0; x < gray.Length; x++)
        {
            int value = gray[x];
            columnSums[x] += sign * value;
            if (squares)
            {
                columnSquares[x] += sign * value * value;
            }
        }
    }

    /// <summary>The relative tolerance within which two between-class variances of Otsu's method tie.</summary>
    private const double OtsuTieTolerance = 1e-12;

    /// <summary>
    /// Otsu's threshold on a 256-bin histogram: one more than the middle of the first run of class boundaries with the
    /// largest between-class variance, or 128 when the histogram has a single nonempty bin.
    /// </summary>
    internal static byte OtsuThreshold(ReadOnlySpan<long> histogram)
    {
        long total = 0;
        Int128 sumAll = 0;
        for (int i = 0; i < 256; i++)
        {
            total += histogram[i];
            sumAll += (Int128)i * histogram[i];
        }

        Int128 sumBelow = 0;
        long weightBelow = 0;
        double bestVariance = -1;
        int first = -1;
        int last = -1;
        for (int t = 0; t < 255; t++)
        {
            weightBelow += histogram[t];
            sumBelow += (Int128)t * histogram[t];
            long weightAbove = total - weightBelow;
            if (weightBelow == 0 || weightAbove == 0)
            {
                continue;
            }

            // total² × w0 × w1 × (μ0 − μ1)² = (sumAll × w0 − sumBelow × total)² / (w0 × w1): computed in Int128
            // before converting to double so large symmetric histograms do not lose precision to cancellation.
            double numerator = (double)((sumAll * weightBelow) - (sumBelow * total));
            double variance = numerator * numerator / ((double)weightBelow * weightAbove);
            bool tie = Math.Abs(variance - bestVariance) <= OtsuTieTolerance * Math.Max(1.0, bestVariance);
            if (variance > bestVariance && !tie)
            {
                bestVariance = variance;
                first = t;
                last = t;
            }
            else if (tie && last == t - 1)
            {
                last = t; // the same between-class variance: the run of equal boundaries continues
            }
        }

        return first < 0 ? (byte)128 : (byte)(((first + last) / 2) + 1);
    }
}
