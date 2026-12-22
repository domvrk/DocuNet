using DocuNet.Core.Imaging;

namespace DocuNet.Pdf.Rendering;

/// <summary>
/// Samples an RGBA image drawn through a matrix. Along an axis on which the image is minified, a device pixel takes the
/// (opacity-weighted) average of the image area it covers, so thin lines get lighter instead of disappearing between
/// samples; along any other axis it takes the nearest sample, which keeps magnified images crisp.
/// </summary>
/// <remarks>
/// The area is the bounding box, in image space, of the pixel's footprint. That is exact for an image drawn parallel to
/// the axes (scaled, mirrored or turned by quarter turns). Otherwise (rotated by another angle, or sheared) the footprint
/// is a parallelogram and its bounding box an approximation that also takes in samples of neighbouring pixels: such an
/// image comes out slightly softer, and may be averaged along an axis on which it is not quite minified.
/// </remarks>
internal sealed class ImageSampler
{
    /// <summary>Footprints up to this much over one sample count as unscaled, so rounding noise does not blur a 1:1 image.</summary>
    private const double MinifyTolerance = 1e-3;

    private readonly RasterImage _image;
    private readonly double _width; // the full image's size in samples of _image; fractional when its last cell is partial
    private readonly double _height;
    private readonly double _footprintX; // the size of a device pixel in samples of _image
    private readonly double _footprintY;
    private readonly bool _averageX;
    private readonly bool _averageY;

    /// <param name="image">The full image, or a copy reduced by <paramref name="factorX"/> × <paramref name="factorY"/>.</param>
    /// <param name="factorX">Full image samples per sample of <paramref name="image"/>, horizontally.</param>
    /// <param name="factorY">Full image samples per sample of <paramref name="image"/>, vertically.</param>
    /// <param name="inverse">Maps device pixels to the unit square the image is drawn into.</param>
    /// <param name="fullWidth">The width of the full image (default: that of <paramref name="image"/>).</param>
    /// <param name="fullHeight">The height of the full image (default: that of <paramref name="image"/>).</param>
    public ImageSampler(RasterImage image, int factorX, int factorY, PdfMatrix inverse, int fullWidth = 0, int fullHeight = 0)
    {
        _image = image;
        _width = fullWidth > 0 ? (double)fullWidth / factorX : image.Width;
        _height = fullHeight > 0 ? (double)fullHeight / factorY : image.Height;
        _footprintX = Math.Min((Math.Abs(inverse.A) + Math.Abs(inverse.C)) * _width, 2 * _width);
        _footprintY = Math.Min((Math.Abs(inverse.B) + Math.Abs(inverse.D)) * _height, 2 * _height);
        _averageX = _footprintX > 1 + MinifyTolerance;
        _averageY = _footprintY > 1 + MinifyTolerance;
    }

    /// <summary>
    /// The powers of two by which each axis can be reduced beforehand while a device pixel still covers at least two
    /// (and fewer than four) of the reduced samples, which keeps the average accurate; 1 when it is not worth reducing.
    /// </summary>
    public (int X, int Y) ReductionFactors => (Factor(_footprintX, _image.Width), Factor(_footprintY, _image.Height));

    /// <summary>About how many samples of the image one device pixel reads.</summary>
    public double SamplesPerPixel => (_averageX ? _footprintX + 1 : 1) * (_averageY ? _footprintY + 1 : 1);

    /// <summary>The buffer size of <see cref="Reduce"/>'s result.</summary>
    public static long ReducedBytes(RasterImage image, int factorX, int factorY) =>
        4L * CeilingDivide(image.Width, factorX) * CeilingDivide(image.Height, factorY);

    /// <summary>The size of the row accumulator <see cref="Reduce"/> uses while it runs.</summary>
    public static long ReduceScratchBytes(RasterImage image, int factorX) => 4L * sizeof(long) * CeilingDivide(image.Width, factorX);

    /// <summary>Averages blocks of <paramref name="factorX"/> × <paramref name="factorY"/> samples (fewer at the right and bottom edges) into one.</summary>
    public static RasterImage Reduce(RasterImage image, int factorX, int factorY, CancellationToken cancellationToken)
    {
        int width = CeilingDivide(image.Width, factorX);
        int height = CeilingDivide(image.Height, factorY);
        int shift = System.Numerics.BitOperations.Log2((uint)factorX);
        byte[] output = new byte[ReducedBytes(image, factorX, factorY)];
        long[] sums = new long[width * 4]; // R, G, B weighted by alpha, then alpha
        for (int y = 0; y < height; y++)
        {
            Array.Clear(sums);
            int y0 = y * factorY;
            int rows = Math.Min(factorY, image.Height - y0);
            for (int sy = y0; sy < y0 + rows; sy++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ReadOnlySpan<byte> source = image.GetReadOnlyRowSpan(sy);
                for (int sx = 0; sx < image.Width; sx++)
                {
                    int s = sx * 4;
                    int t = (sx >> shift) * 4;
                    int alpha = source[s + 3];
                    sums[t] += source[s] * alpha;
                    sums[t + 1] += source[s + 1] * alpha;
                    sums[t + 2] += source[s + 2] * alpha;
                    sums[t + 3] += alpha;
                }
            }

            Span<byte> row = output.AsSpan(y * width * 4, width * 4);
            for (int x = 0; x < width; x++)
            {
                int t = x * 4;
                long alpha = sums[t + 3];
                if (alpha == 0)
                {
                    continue; // transparent
                }

                long count = (long)rows * Math.Min(factorX, image.Width - (x * factorX));
                row[t] = (byte)((sums[t] + (alpha / 2)) / alpha);
                row[t + 1] = (byte)((sums[t + 1] + (alpha / 2)) / alpha);
                row[t + 2] = (byte)((sums[t + 2] + (alpha / 2)) / alpha);
                row[t + 3] = (byte)((alpha + (count / 2)) / count);
            }
        }

        return new RasterImage(width, height, PixelFormat.Rgba32, output);
    }

    /// <summary>The color and opacity (0–255) at unit square position <c>(u, v)</c>, a device pixel's centre.</summary>
    public (RgbColor Color, int Alpha) Sample(double u, double v)
    {
        // Image row 0 is the top of the unit square (v = 1).
        double x = u * _width;
        double y = (1 - v) * _height;
        if (!_averageX && !_averageY)
        {
            ReadOnlySpan<byte> nearest = _image.GetReadOnlyRowSpan(Clamp(y, _image.Height)).Slice(Clamp(x, _image.Width) * 4, 4);
            return (new RgbColor(nearest[0], nearest[1], nearest[2]), nearest[3]);
        }

        (double left, double right) = Span(x, _footprintX, _averageX, _width, _image.Width);
        (double top, double bottom) = Span(y, _footprintY, _averageY, _height, _image.Height);
        int x0 = Clamp(left, _image.Width);
        int x1 = Math.Clamp((int)Math.Ceiling(right), x0 + 1, _image.Width);
        int y0 = Clamp(top, _image.Height);
        int y1 = Math.Clamp((int)Math.Ceiling(bottom), y0 + 1, _image.Height);

        double weights = 0, alphas = 0, red = 0, green = 0, blue = 0;
        for (int sy = y0; sy < y1; sy++)
        {
            double weightY = Math.Min(bottom, sy + 1) - Math.Max(top, sy);
            ReadOnlySpan<byte> row = _image.GetReadOnlyRowSpan(sy);
            for (int sx = x0; sx < x1; sx++)
            {
                double weight = (Math.Min(right, sx + 1) - Math.Max(left, sx)) * weightY;
                int s = sx * 4;
                double alpha = row[s + 3] * weight;
                weights += weight;
                alphas += alpha;
                red += row[s] * alpha;
                green += row[s + 1] * alpha;
                blue += row[s + 2] * alpha;
            }
        }

        return alphas > 0 && weights > 0
            ? (new RgbColor(ToByte(red / alphas), ToByte(green / alphas), ToByte(blue / alphas)), ToByte(alphas / weights))
            : (RgbColor.Black, 0);
    }

    /// <summary>The covered interval of one axis, clipped to the image; one whole sample when the axis is not averaged.</summary>
    private static (double Start, double End) Span(double centre, double footprint, bool average, double size, int samples)
    {
        if (!average)
        {
            int nearest = Clamp(centre, samples);
            return (nearest, nearest + 1);
        }

        return (Math.Max(0, centre - (footprint / 2)), Math.Min(size, centre + (footprint / 2)));
    }

    private static int Clamp(double position, int size) => Math.Clamp((int)position, 0, size - 1);

    private static byte ToByte(double value) => (byte)Math.Clamp(value + 0.5, 0, 255);

    private static int CeilingDivide(int value, int divisor) => (int)(((long)value + divisor - 1) / divisor);

    private static int Factor(double footprint, int size)
    {
        int factor = 1;
        while (factor * 4.0 <= footprint && factor < size && factor < 1 << 29)
        {
            factor *= 2;
        }

        return factor;
    }
}
