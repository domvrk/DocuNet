using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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

    /// <summary>
    /// The columns of the image that a device pixel centred at <paramref name="u"/> in the unit square reads. Every pixel
    /// of a device column (or row, for an image turned by a quarter) has the same ones when the image is parallel to the axes.
    /// </summary>
    public SampleRange Columns(double u) => Range(u * _width, _footprintX, _averageX, _width, _image.Width);

    /// <summary>The rows of the image that a device pixel centred at <paramref name="v"/> in the unit square reads.</summary>
    public SampleRange Rows(double v) => Range((1 - v) * _height, _footprintY, _averageY, _height, _image.Height); // image row 0 is the top (v = 1)

    /// <summary>The color and opacity (0–255) at unit square position <c>(u, v)</c>, a device pixel's centre.</summary>
    public (RgbColor Color, int Alpha) Sample(double u, double v)
    {
        if (!_averageX && !_averageY)
        {
            int row = Clamp((1 - v) * _height, _image.Height);
            ReadOnlySpan<byte> nearest = _image.GetReadOnlyRowSpan(row).Slice(Clamp(u * _width, _image.Width) * 4, 4);
            return (new RgbColor(nearest[0], nearest[1], nearest[2]), nearest[3]);
        }

        Span<byte> pixel = stackalloc byte[4];
        Average(Columns(u), Rows(v), pixel);
        return (new RgbColor(pixel[0], pixel[1], pixel[2]), pixel[3]);
    }

    /// <summary>
    /// Writes one device row of an image parallel to the axes as RGBA. Pixel <c>i</c> covers the image columns
    /// <paramref name="across"/><c>[i]</c> and the image rows <paramref name="line"/>, or the other way round when the image
    /// is <paramref name="turned"/> by a quarter. A pixel whose range is empty becomes transparent.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // the first pages a process renders spend their time in this loop
    public void SampleRow(ReadOnlySpan<SampleRange> across, in SampleRange line, bool turned, Span<byte> output)
    {
        if (!_averageX && !_averageY)
        {
            ReadOnlySpan<uint> samples = MemoryMarshal.Cast<byte, uint>(_image.ReadOnlyData);
            Span<uint> pixels = MemoryMarshal.Cast<byte, uint>(output)[..across.Length];
            int first = turned ? line.Start : line.Start * _image.Width;
            int step = turned ? _image.Width : 1;
            for (int i = 0; i < across.Length; i++)
            {
                pixels[i] = across[i].IsEmpty ? 0 : samples[first + (across[i].Start * step)];
            }

            return;
        }

        for (int i = 0; i < across.Length; i++)
        {
            Span<byte> pixel = output.Slice(i * 4, 4);
            if (across[i].IsEmpty)
            {
                pixel.Clear();
            }
            else if (turned)
            {
                Average(line, across[i], pixel);
            }
            else
            {
                Average(across[i], line, pixel);
            }
        }
    }

    /// <summary>Writes the opacity-weighted average of the samples in <paramref name="columns"/> and <paramref name="rows"/> as RGBA.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // as for SampleRow
    private void Average(in SampleRange columns, in SampleRange rows, Span<byte> pixel)
    {
        double weights = 0, alphas = 0, red = 0, green = 0, blue = 0;
        int offset = columns.Start * 4;
        int length = (columns.End - columns.Start) * 4;
        int lastRow = rows.End - 1;
        double weightY = rows.First;
        for (int sy = rows.Start; sy <= lastRow; sy++, weightY = sy == lastRow ? rows.Last : 1)
        {
            ReadOnlySpan<byte> row = _image.ReadOnlyData.Slice((sy * _image.Stride) + offset, length);
            double weightX = columns.First;
            for (int s = 0; s + 3 < row.Length; s += 4, weightX = s + 4 == length ? columns.Last : 1)
            {
                double weight = weightX * weightY;
                double alpha = row[s + 3] * weight;
                weights += weight;
                alphas += alpha;
                red += row[s] * alpha;
                green += row[s + 1] * alpha;
                blue += row[s + 2] * alpha;
            }
        }

        if (alphas > 0 && weights > 0)
        {
            pixel[0] = ToByte(red / alphas);
            pixel[1] = ToByte(green / alphas);
            pixel[2] = ToByte(blue / alphas);
            pixel[3] = ToByte(alphas / weights);
        }
        else
        {
            pixel.Clear();
        }
    }

    /// <summary>The samples of one axis covered by a footprint, clipped to the image; one whole sample when the axis is not averaged.</summary>
    private static SampleRange Range(double centre, double footprint, bool average, double size, int samples)
    {
        if (!average)
        {
            int nearest = Clamp(centre, samples);
            return new SampleRange(nearest, nearest + 1, 1, 1);
        }

        double left = Math.Max(0, centre - (footprint / 2));
        double right = Math.Min(size, centre + (footprint / 2));
        int start = Clamp(left, samples);
        int end = Math.Clamp((int)Math.Ceiling(right), start + 1, samples);
        return new SampleRange(start, end, Overlap(start), Overlap(end - 1));

        double Overlap(int sample) => Math.Min(right, sample + 1) - Math.Max(left, sample);
    }

    private static int Clamp(double position, int size) => Math.Clamp((int)position, 0, size - 1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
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

    /// <summary>
    /// The samples <c>Start</c> to <c>End</c> (exclusive) of one axis that a device pixel reads, with the parts of the first
    /// and the last one that it covers; it covers those between completely. The default value reads nothing.
    /// </summary>
    public readonly record struct SampleRange(int Start, int End, double First, double Last)
    {
        /// <summary>True for a pixel outside the image.</summary>
        public bool IsEmpty => End == 0;
    }
}
