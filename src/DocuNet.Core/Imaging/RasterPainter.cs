namespace DocuNet.Core.Imaging;

/// <summary>
/// Composites the coverage that <see cref="RasterPath.Fill"/> produces onto an image. A pixel's paint alpha is
/// multiplied by its coverage (at most 1), and coverage below 1e-6 is ignored.
/// </summary>
internal abstract class RasterPainter
{
    /// <summary>Paints the pixels from (<paramref name="x"/>, <paramref name="y"/>) on, each with its own coverage.</summary>
    public abstract void PaintCells(int y, int x, ReadOnlySpan<float> coverage);

    /// <summary>Paints <paramref name="length"/> pixels from (<paramref name="x"/>, <paramref name="y"/>) on, all with the same <paramref name="coverage"/>.</summary>
    public abstract void PaintRun(int y, int x, int length, float coverage);

    /// <summary>Finishes the fill; every pixel is painted when this returns.</summary>
    public virtual void Complete()
    {
    }
}

/// <summary>
/// Paints one color. In a run of equal coverage every pixel gets the same source, so the result depends on the backdrop
/// alone: an opaque color replaces the run, and otherwise the results are remembered instead of computed again.
/// </summary>
/// <remarks>Every pixel value comes from <see cref="RasterCompositor.CompositePixel"/>, also the remembered ones.</remarks>
internal sealed class SolidPainter : RasterPainter
{
    /// <summary>Pixels painted one by one at some coverage before a <see cref="ChannelMap"/> (256 pixels of work) is made for it.</summary>
    private const int MapThreshold = 512;

    /// <summary>In shorter runs, comparing each backdrop with the last one costs more than it saves.</summary>
    private const int MinRememberedRun = 16;

    private readonly RasterImage _target;
    private readonly PixelFormat _format;
    private readonly int _bytesPerPixel;
    private readonly BlendMode _blendMode;
    private readonly double _r;
    private readonly double _g;
    private readonly double _b;
    private readonly double _a;

    private ChannelMap _full;
    private ChannelMap _partial;

    public SolidPainter(RasterImage target, RgbaColor color, BlendMode blendMode)
    {
        _target = target;
        _format = target.Format;
        _bytesPerPixel = _format.GetBytesPerPixel();
        _blendMode = blendMode;
        _r = color.R / 255.0;
        _g = color.G / 255.0;
        _b = color.B / 255.0;
        _a = color.A / 255.0;
    }

    public override void PaintCells(int y, int x, ReadOnlySpan<float> coverage)
    {
        Span<byte> row = _target.GetRowSpan(y);
        for (int i = 0; i < coverage.Length; i++)
        {
            double c = coverage[i];
            if (c >= 1e-6)
            {
                CompositePixel(row, x + i, Alpha(c));
            }
        }
    }

    public override void PaintRun(int y, int x, int length, float coverage)
    {
        if (coverage < 1e-6)
        {
            return;
        }

        Span<byte> row = _target.GetRowSpan(y);
        double alpha = Alpha(coverage);
        if (_format == PixelFormat.Mono1)
        {
            PaintMonoRun(row, x, length, alpha);
            return;
        }

        Span<byte> pixels = row.Slice(x * _bytesPerPixel, length * _bytesPerPixel);
        if (alpha >= 1 && _blendMode == BlendMode.Normal)
        {
            // Nothing of the backdrop is left, so every pixel becomes what the first one does.
            CompositePixel(pixels, 0, alpha);
            RasterImage.FillPattern(pixels, pixels[.._bytesPerPixel]);
            return;
        }

        if (!_format.Is16Bit())
        {
            ref ChannelMap map = ref coverage >= 1 ? ref _full : ref _partial;
            if (!map.Coverage.Equals(coverage))
            {
                map = new ChannelMap { Coverage = coverage };
            }

            if (map.Results is null && (map.Seen += length) >= MapThreshold)
            {
                map.Results = BuildMap(alpha);
            }

            if (map.Results is { } results)
            {
                PaintMapped(pixels, results, alpha);
                return;
            }
        }

        if (length < MinRememberedRun)
        {
            for (int i = 0; i < length; i++)
            {
                CompositePixel(pixels, i, alpha);
            }

            return;
        }

        PaintRemembered(pixels, alpha);
    }

    private double Alpha(double coverage) => _a * Math.Min(coverage, 1);

    private void CompositePixel(Span<byte> row, int x, double alpha) =>
        RasterCompositor.CompositePixel(row, _format, x, _r, _g, _b, alpha, _blendMode, AlphaCompositionMode.SrcOver);

    /// <summary>Paints a run pixel by pixel, reusing the last result while the backdrop stays the same.</summary>
    private void PaintRemembered(Span<byte> pixels, double alpha)
    {
        int size = _bytesPerPixel;
        Span<byte> before = stackalloc byte[8];
        before = before[..size];
        ReadOnlySpan<byte> after = default;
        for (int i = 0; i < pixels.Length; i += size)
        {
            Span<byte> pixel = pixels.Slice(i, size);
            if (!after.IsEmpty && pixel.SequenceEqual(before))
            {
                after.CopyTo(pixel);
                continue;
            }

            pixel.CopyTo(before);
            CompositePixel(pixel, 0, alpha);
            after = pixel;
        }
    }

    /// <summary>
    /// The composited value of every backdrop value, 256 per byte of a pixel, for an opaque backdrop. The blend modes are
    /// separable, so there each channel of the result depends only on the same channel of the backdrop.
    /// </summary>
    private byte[] BuildMap(double alpha)
    {
        int size = _bytesPerPixel;
        byte[] results = new byte[256 * size];
        Span<byte> pixel = stackalloc byte[size];
        for (int value = 0; value < 256; value++)
        {
            pixel.Fill((byte)value);
            if (_format.HasAlpha())
            {
                pixel[size - 1] = byte.MaxValue;
            }

            CompositePixel(pixel, 0, alpha);
            for (int channel = 0; channel < size; channel++)
            {
                results[(channel * 256) + value] = pixel[channel];
            }
        }

        return results;
    }

    private void PaintMapped(Span<byte> pixels, ReadOnlySpan<byte> results, double alpha)
    {
        switch (_format)
        {
            case PixelFormat.Gray8:
                results = results[..256];
                for (int i = 0; i < pixels.Length; i++)
                {
                    pixels[i] = results[pixels[i]];
                }

                return;
            case PixelFormat.Rgb24:
            case PixelFormat.Bgr24:
            {
                ReadOnlySpan<byte> second = results.Slice(256, 256);
                ReadOnlySpan<byte> third = results.Slice(512, 256);
                results = results[..256];
                for (int i = 0; i + 2 < pixels.Length; i += 3)
                {
                    pixels[i] = results[pixels[i]];
                    pixels[i + 1] = second[pixels[i + 1]];
                    pixels[i + 2] = third[pixels[i + 2]];
                }

                return;
            }
            default:
                PaintMappedWithAlpha(pixels, results, alpha);
                return;
        }
    }

    /// <summary><see cref="PaintMapped"/> for the formats with alpha, whose map holds only for opaque pixels.</summary>
    private void PaintMappedWithAlpha(Span<byte> pixels, ReadOnlySpan<byte> results, double alpha)
    {
        int size = _bytesPerPixel;
        byte opaqueAlpha = results[^1];
        int i = 0;
        while (i < pixels.Length)
        {
            if (size == 4)
            {
                ReadOnlySpan<byte> second = results.Slice(256, 256);
                ReadOnlySpan<byte> third = results.Slice(512, 256);
                for (; i + 3 < pixels.Length && pixels[i + 3] == byte.MaxValue; i += 4)
                {
                    pixels[i] = results[pixels[i]];
                    pixels[i + 1] = second[pixels[i + 1]];
                    pixels[i + 2] = third[pixels[i + 2]];
                    pixels[i + 3] = opaqueAlpha;
                }
            }
            else
            {
                for (; i + 1 < pixels.Length && pixels[i + 1] == byte.MaxValue; i += 2)
                {
                    pixels[i] = results[pixels[i]];
                    pixels[i + 1] = opaqueAlpha;
                }
            }

            int start = i;
            while (i < pixels.Length && pixels[i + size - 1] != byte.MaxValue)
            {
                i += size;
            }

            PaintRemembered(pixels[start..i], alpha);
        }
    }

    /// <summary>Paints a run on 1-bit pixels, where there are only two backdrops, a whole byte at a time.</summary>
    private void PaintMonoRun(Span<byte> row, int x, int length, double alpha)
    {
        Span<byte> samples = [0b0100_0000]; // a black and a white pixel
        CompositePixel(samples, 0, alpha);
        CompositePixel(samples, 1, alpha);
        int fromBlack = PixelAccess.MonoBit(samples, 0) ? 0xFF : 0;
        int fromWhite = PixelAccess.MonoBit(samples, 1) ? 0xFF : 0;

        int end = x + length;
        for (int index = x >> 3; index <= (end - 1) >> 3; index++)
        {
            int first = Math.Max(x - (index * 8), 0);
            int last = Math.Min(end - (index * 8), 8);
            int mask = (0xFF >> first) & ~(0xFF >> last);
            int before = row[index];
            int after = (before & fromWhite) | (~before & fromBlack);
            row[index] = (byte)((before & ~mask) | (after & mask));
        }
    }

    /// <summary>The composited results at one coverage, once enough pixels had it.</summary>
    private struct ChannelMap
    {
        public float Coverage;
        public int Seen;
        public byte[]? Results;
    }
}

/// <summary>
/// Paints a gradient. On a large image the runs are collected in batches, each painted by several threads, since every
/// pixel has its own color to compute.
/// </summary>
/// <remarks>A batch holds at most <see cref="MaxBatchedRuns"/> runs, so the memory does not grow with the image height.</remarks>
internal sealed class GradientPainter : RasterPainter
{
    /// <summary>The most runs kept before they are painted (64 KiB of them).</summary>
    internal const int MaxBatchedRuns = 4096;

    private readonly RasterImage _target;
    private readonly PixelFormat _format;
    private readonly GradientPaint _paint;
    private readonly BlendMode _blendMode;
    private readonly bool _isOpaque; // each full pixel replaces its backdrop
    private readonly List<Run>? _runs;
    private long _runPixels;

    public GradientPainter(RasterImage target, GradientPaint paint, BlendMode blendMode)
    {
        _target = target;
        _format = target.Format;
        _paint = paint;
        _blendMode = blendMode;
        _isOpaque = paint.IsOpaque && blendMode == BlendMode.Normal;

        // Where even a full batch has too few pixels for several threads (a narrow image), runs are painted right away.
        _runs = ParallelRows.ShouldParallelize(target.Width, Math.Min(target.Height, MaxBatchedRuns)) ? [] : null;
    }

    public override void PaintCells(int y, int x, ReadOnlySpan<float> coverage)
    {
        Span<byte> row = _target.GetRowSpan(y);
        double centerY = y + 0.5;
        for (int i = 0; i < coverage.Length; i++)
        {
            double c = coverage[i];
            if (c >= 1e-6)
            {
                _paint.Sample(x + i + 0.5, centerY, out double r, out double g, out double b, out double a);
                RasterCompositor.CompositePixel(row, _format, x + i, r, g, b, a * Math.Min(c, 1), _blendMode, AlphaCompositionMode.SrcOver);
            }
        }
    }

    public override void PaintRun(int y, int x, int length, float coverage)
    {
        if (coverage < 1e-6)
        {
            return;
        }

        var run = new Run(y, x, length, coverage);
        if (_runs is null || (_runs.Count > 0 && _runs[^1].Y == y))
        {
            Paint(run); // two threads must never work on the same row: Mono1 pixels share bytes
            return;
        }

        _runs.Add(run);
        _runPixels += length;
        if (_runs.Count == MaxBatchedRuns)
        {
            PaintBatch();
        }
    }

    public override void Complete() => PaintBatch();

    /// <summary>Paints the collected runs, which are all on different rows, and forgets them.</summary>
    private void PaintBatch()
    {
        if (_runs is not { Count: > 0 } runs)
        {
            return;
        }

        ParallelRows.ForRange((int)(_runPixels / runs.Count), runs.Count, (start, end) =>
        {
            for (int i = start; i < end; i++)
            {
                Paint(runs[i]);
            }
        });
        runs.Clear();
        _runPixels = 0;
    }

    private void Paint(Run run)
    {
        Span<byte> row = _target.GetRowSpan(run.Y);
        if (_isOpaque && run.Coverage >= 1)
        {
            PaintOpaque(row, run.X, run.X + run.Length, run.Y + 0.5);
        }
        else
        {
            PaintBlended(row, run.X, run.X + run.Length, run.Y + 0.5, Math.Min(run.Coverage, 1));
        }
    }

    /// <summary>Paints pixels of which nothing of the backdrop is left: the gradient's color is the result.</summary>
    private void PaintOpaque(Span<byte> row, int start, int end, double centerY)
    {
        for (int x = start; x < end; x++)
        {
            _paint.Sample(x + 0.5, centerY, out double r, out double g, out double b, out double a);
            RasterCompositor.Write(row, _format, x, r, g, b, a);
        }
    }

    private void PaintBlended(Span<byte> row, int start, int end, double centerY, double coverage)
    {
        for (int x = start; x < end; x++)
        {
            _paint.Sample(x + 0.5, centerY, out double r, out double g, out double b, out double a);
            RasterCompositor.CompositePixel(row, _format, x, r, g, b, a * coverage, _blendMode, AlphaCompositionMode.SrcOver);
        }
    }

    private readonly record struct Run(int Y, int X, int Length, float Coverage);
}
