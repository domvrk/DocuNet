using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Imaging.Color;
using DocuNet.Pdf.Filters;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;

namespace DocuNet.Pdf.Rendering;

/// <summary>
/// The rasterizing <see cref="IRenderDevice"/>: paints onto an RGB canvas with anti-aliased edges, honouring the
/// clip region, constant opacity and the work budget.
/// </summary>
internal sealed class RasterDevice : IRenderDevice
{
    /// <summary>Maximum deviation of flattened curves and round joins from the true geometry, in device pixels.</summary>
    private const double Tolerance = 0.2;

    /// <summary>Strokes thinner than this (in device pixels, in every direction) are drawn this wide.</summary>
    private const double MinLineWidth = 1.0;

    /// <summary>Shorter runs of pixels of the same coverage, or inside a clip mask, are painted one by one, which edges and a finely striped clip need.</summary>
    private const int MinRun = 16;

    private readonly RasterImage _canvas;
    private readonly PdfMatrix _pageToDevice;
    private readonly RenderBudget _budget;
    private readonly PdfWarnings _warnings;
    private readonly ScanlineRasterizer _rasterizer = new();
    private readonly GlyphRasterizer _glyphs = new();
    private readonly Dictionary<PdfStream, RasterImage?> _images = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<(PdfStream Image, int FactorX, int FactorY), RasterImage> _reducedImages = []; // PdfStream compares by reference
    private readonly PdfIccProfileCache _iccProfiles;
    private ImageSampler.SampleRange[] _imageColumns = []; // scratch of PaintAlignedImage, as is _imageRow
    private byte[] _imageRow = [];
    private long _keptImageBytes; // of _images

    /// <param name="canvas">The RGB24 canvas (already filled with the page background).</param>
    /// <param name="pageToDevice">Maps page space (points) to canvas pixels.</param>
    /// <param name="budget">The render budget.</param>
    /// <param name="warnings">The recovery mode; skipped images are recorded here.</param>
    /// <param name="iccProfiles">The render's shared ICC profiles (and their cumulative budget).</param>
    public RasterDevice(RasterImage canvas, PdfMatrix pageToDevice, RenderBudget budget, PdfWarnings warnings, PdfIccProfileCache iccProfiles)
    {
        _iccProfiles = iccProfiles;
        _canvas = canvas;
        _pageToDevice = pageToDevice;
        _budget = budget;
        _warnings = warnings;
        FullClip = ClipRegion.FromRectangle(new PixelRect(0, 0, canvas.Width, canvas.Height));
    }

    /// <summary>The number of reduced copies kept for image XObjects (for tests).</summary>
    internal int ReducedImageCount => _reducedImages.Count;

    /// <summary>The initial clip region: the whole canvas.</summary>
    public ClipRegion FullClip { get; }

    /// <inheritdoc />
    public void FillPath(PdfPath path, GraphicsState state, FillRule rule)
    {
        if (path.IsEmpty || state.FillSpace.IsPattern || !CanPaint(state, state.FillAlpha))
        {
            return;
        }

        PdfMatrix m = state.Ctm.Multiply(_pageToDevice);
        if (!m.IsFinite)
        {
            return;
        }

        List<Polyline> polygons = path.Flatten(m, Tolerance, _budget);
        if (polygons is [Polyline outline] && outline.TryGetRectangle(out double minX, out double minY, out double maxX, out double maxY))
        {
            FillRectangle(minX, minY, maxX, maxY, state.FillColor, state.FillAlpha, state.Clip!);
            return;
        }

        Paint(polygons, rule, state.FillColor, state.FillAlpha, state.Clip!);
    }

    /// <inheritdoc />
    public void StrokePath(PdfPath path, GraphicsState state)
    {
        if (path.IsEmpty || state.StrokeSpace.IsPattern || !CanPaint(state, state.StrokeAlpha))
        {
            return;
        }

        PdfMatrix m = state.Ctm.Multiply(_pageToDevice);
        double maxScale = m.MaxScale;
        if (!m.IsFinite || maxScale <= 1e-9)
        {
            return;
        }

        List<Polyline> outline;
        if (state.LineWidth * maxScale < MinLineWidth)
        {
            // Hairlines (and lines thinner than a pixel) are stroked in device space, one pixel wide.
            double scale = Math.Sqrt(Math.Abs(m.Determinant));
            double[] dash = Array.ConvertAll(state.Dash, d => d * scale);
            double phase = state.DashPhase * scale;
            if (!Array.TrueForAll(dash, double.IsFinite))
            {
                dash = []; // a pattern that overflows in device space is stroked solid
            }

            StrokeStyle style = state.StrokeStyle with
            {
                Width = MinLineWidth,
                Dash = dash,
                DashPhase = double.IsFinite(phase) ? phase : 0,
            };
            outline = Stroker.Stroke(path.Flatten(m, Tolerance, _budget), style, Tolerance, _budget);
        }
        else
        {
            // Stroke in user space, so a non-uniform CTM distorts pens, caps and dashes as the specification requires.
            double tolerance = Tolerance / maxScale;
            outline = Stroker.Stroke(path.Flatten(PdfMatrix.Identity, tolerance, _budget), state.StrokeStyle, tolerance, _budget);
            outline = outline.ConvertAll(p => p.Transform(m));
        }

        Paint(outline, FillRule.NonZero, state.StrokeColor, state.StrokeAlpha, state.Clip!);
    }

    /// <inheritdoc />
    public ClipRegion? IntersectClip(PdfPath path, GraphicsState state, FillRule rule)
    {
        ClipRegion current = state.Clip ?? FullClip;
        PdfMatrix m = state.Ctm.Multiply(_pageToDevice);
        if (current.IsEmpty || path.IsEmpty || !m.IsFinite)
        {
            return ClipRegion.FromRectangle(default); // clipping to an empty path hides everything
        }

        // Fast path: an axis-aligned rectangle on whole pixels needs no mask. A rectangle with fractional edges is
        // scan-converted like any other path, so its partially covered pixels get their exact coverage.
        if (path.TryGetAxisAlignedRectangle(m, out double minX, out double minY, out double maxX, out double maxY)
            && IsNearInteger(minX) && IsNearInteger(minY) && IsNearInteger(maxX) && IsNearInteger(maxY))
        {
            var rectangle = new PixelRect(Round(minX), Round(minY), Round(maxX), Round(maxY));
            return current.IntersectRectangle(rectangle, _budget);
        }

        return current.IntersectPath(path.Flatten(m, Tolerance, _budget), rule, _rasterizer, _budget);
    }

    /// <inheritdoc />
    public ClipRegion? IntersectClipPolygons(List<Polyline> polygons, GraphicsState state)
    {
        ClipRegion current = state.Clip ?? FullClip;
        if (current.IsEmpty || polygons.Count == 0 || !_pageToDevice.IsFinite)
        {
            return ClipRegion.FromRectangle(default); // a text clip without glyphs hides everything
        }

        var device = polygons.ConvertAll(p => p.Transform(_pageToDevice));
        return current.IntersectPath(device, FillRule.NonZero, _rasterizer, _budget);
    }

    /// <inheritdoc />
    public void DrawImage(PdfImageXObject image, GraphicsState state, bool isInline)
    {
        if (!CanPaint(state, state.FillAlpha) || (image.IsImageMask && state.FillSpace.IsPattern))
        {
            return;
        }

        PdfMatrix m = state.Ctm.Multiply(_pageToDevice);
        if (!m.TryInvert(out PdfMatrix inverse))
        {
            return; // a degenerate matrix paints nothing
        }

        RasterImage? rgba = isInline ? Decode(image) : CachedDecode(image);
        if (rgba is null)
        {
            return;
        }

        ClipRegion clip = state.Clip!;
        PixelRect area = UnitSquareBounds(m).Intersect(clip.Bounds);
        if (area.IsEmpty)
        {
            return;
        }

        _budget.AddWork(area.Area);
        var paint = new ImagePaint(
            CreateSampler(rgba, inverse, isInline ? null : image.Stream, area.Area), inverse, image.IsImageMask, state.FillColor, state.FillAlpha);
        if (inverse is { B: 0, C: 0 } or { A: 0, D: 0 })
        {
            PaintAlignedImage(paint, clip, area);
            return;
        }

        for (int y = area.Y0; y < area.Y1; y++)
        {
            _budget.CancellationToken.ThrowIfCancellationRequested();
            PaintImageRow(paint, clip, y, area.X0, area.X1);
        }
    }

    /// <inheritdoc />
    public void FillGlyph(GlyphOutline glyph, PdfMatrix glyphToUser, GraphicsState state, bool useStrokeColor)
    {
        PdfColorSpace space = useStrokeColor ? state.StrokeSpace : state.FillSpace;
        double alpha = useStrokeColor ? state.StrokeAlpha : state.FillAlpha;
        if (glyph.IsEmpty || space.IsPattern || !CanPaint(state, alpha))
        {
            return;
        }

        PdfMatrix m = glyphToUser.Multiply(state.Ctm).Multiply(_pageToDevice);
        if (!m.IsFinite)
        {
            return;
        }

        ClipRegion clip = state.Clip!;
        var sink = new PaintSink(_canvas, clip, useStrokeColor ? state.StrokeColor : state.FillColor, ToOpacity(alpha));
        if (_glyphs.TryFill(glyph, m, clip.Bounds, _budget, sink))
        {
            return;
        }

        _budget.AddWork(glyph.Polygons.Count);
        _rasterizer.Fill(glyph.Polygons, m, FillRule.NonZero, clip.Bounds, _budget, sink);
    }

    private static bool CanPaint(GraphicsState state, double alpha) => alpha > 0 && state.Clip is { IsEmpty: false };

    private static int Round(double value) => (int)Math.Clamp(Math.Round(value, MidpointRounding.AwayFromZero), -1e9, 1e9);

    private static bool IsNearInteger(double value) => Math.Abs(value - Math.Round(value)) <= 0.01;

    /// <summary>Scan-converts device-space polygons and blends the color through the coverage and the clip.</summary>
    private void Paint(List<Polyline> polygons, FillRule rule, RgbColor color, double alpha, ClipRegion clip) =>
        _rasterizer.Fill(polygons, rule, clip.Bounds, _budget, new PaintSink(_canvas, clip, color, ToOpacity(alpha)));

    private static float ToOpacity(double alpha) => (float)Math.Clamp(alpha, 0, 1);

    /// <summary>
    /// Paints a rectangle (page backgrounds, table shading, bars) exactly like <see cref="Paint"/>, for the same work: its
    /// rows take at most a few different coverages, each computed once, and are filled a run of pixels at a time.
    /// </summary>
    private void FillRectangle(double minX, double minY, double maxX, double maxY, RgbColor color, double alpha, ClipRegion clip)
    {
        PixelRect area = PixelRect.Enclosing(minX, minY, maxX, maxY).Intersect(clip.Bounds);
        if (area.IsEmpty || !ScanlineRasterizer.IsEdge(minY, maxY))
        {
            return;
        }

        _budget.AddWork(ScanlineRasterizer.RectangleWork);
        var sink = new PaintSink(_canvas, clip, color, ToOpacity(alpha));
        ReadOnlySpan<float> coverage = default;
        int start = 0;
        int coverageSamples = 0; // the sub-scanlines that coverage is for
        for (int y = area.Y0; y < area.Y1; y++)
        {
            int samples = ScanlineRasterizer.CountSamples(y, minY, maxY);
            _budget.AddWork(area.Width + (samples * ScanlineRasterizer.RectangleSampleWork));
            if (samples != coverageSamples)
            {
                coverage = _rasterizer.RectangleRow(minX - area.X0, maxX - area.X0, area.Width, samples, out start);
                coverageSamples = samples;
            }

            if (!coverage.IsEmpty)
            {
                sink.AddRectangleRow(y, area.X0 + start, coverage);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Blend(Span<byte> row, int offset, RgbColor color, int alpha)
    {
        if (alpha <= 0)
        {
            return;
        }

        if (alpha >= 255)
        {
            row[offset] = color.R;
            row[offset + 1] = color.G;
            row[offset + 2] = color.B;
            return;
        }

        int inverse = 255 - alpha;
        row[offset] = (byte)(((color.R * alpha) + (row[offset] * inverse) + 127) / 255);
        row[offset + 1] = (byte)(((color.G * alpha) + (row[offset + 1] * inverse) + 127) / 255);
        row[offset + 2] = (byte)(((color.B * alpha) + (row[offset + 2] * inverse) + 127) / 255);
    }

    /// <summary>The device pixels touched by the transformed unit square.</summary>
    private static PixelRect UnitSquareBounds(PdfMatrix m)
    {
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach ((double u, double v) in (ReadOnlySpan<(double, double)>)[(0, 0), (1, 0), (0, 1), (1, 1)])
        {
            (double x, double y) = m.Apply(u, v);
            minX = Math.Min(minX, x);
            maxX = Math.Max(maxX, x);
            minY = Math.Min(minY, y);
            maxY = Math.Max(maxY, y);
        }

        return double.IsFinite(minX) && double.IsFinite(maxX) && double.IsFinite(minY) && double.IsFinite(maxY)
            ? PixelRect.Enclosing(minX, minY, maxX, maxY)
            : default;
    }

    /// <summary>
    /// Paints one canvas row of an image: every pixel whose centre maps into the unit square takes the image color there
    /// (the fill color for stencil masks) with the image's opacity.
    /// </summary>
    private void PaintImageRow(in ImagePaint paint, ClipRegion clip, int y, int x0, int x1)
    {
        Span<byte> row = _canvas.GetRowSpan(y);
        ReadOnlySpan<byte> mask = clip.MaskRow(y);
        PdfMatrix inv = paint.Inverse;
        (double u, double v) = inv.Apply(x0 + 0.5, y + 0.5);
        for (int x = x0; x < x1; x++, u += inv.A, v += inv.B)
        {
            if (!(u >= 0 && u < 1 && v >= 0 && v < 1))
            {
                continue; // outside the unit square (or NaN)
            }

            (RgbColor color, int alpha) = paint.Sampler.Sample(u, v);
            BlendImagePixel(row, x * 3, paint, color, alpha, mask.IsEmpty ? (byte)255 : mask[x - clip.Bounds.X0]);
        }
    }

    /// <summary>
    /// Paints an image drawn parallel to the axes (scaled, mirrored or turned by quarter turns) with the same result as
    /// <see cref="PaintImageRow"/>: there <c>u</c> depends on the canvas column alone and <c>v</c> on the row alone (or the
    /// other way round, for an odd number of quarter turns), so the samples each column reads are found once for all rows.
    /// </summary>
    private void PaintAlignedImage(in ImagePaint paint, ClipRegion clip, PixelRect area)
    {
        ImageSampler sampler = paint.Sampler;
        PdfMatrix inv = paint.Inverse;
        bool turned = inv is { A: 0, D: 0 };
        if (_imageColumns.Length < area.Width)
        {
            // At least doubled, as growing to each width in turn would allocate quadratically; the area never exceeds the canvas.
            int capacity = Math.Min(Math.Max(area.Width, _imageColumns.Length * 2), _canvas.Width);
            _imageColumns = new ImageSampler.SampleRange[capacity];
            _imageRow = new byte[capacity * 4];
        }

        Span<byte> pixels = _imageRow.AsSpan(0, area.Width * 4);
        Span<ImageSampler.SampleRange> columns = _imageColumns.AsSpan(0, area.Width);
        (double u, double v) = inv.Apply(area.X0 + 0.5, area.Y0 + 0.5);
        double position = turned ? v : u;
        double step = turned ? inv.B : inv.A;
        for (int i = 0; i < columns.Length; i++, position += step) // stepped, not multiplied, to round as PaintImageRow does
        {
            columns[i] = SamplesAt(position, turned);
        }

        for (int y = area.Y0; y < area.Y1; y++)
        {
            _budget.CancellationToken.ThrowIfCancellationRequested();
            (u, v) = inv.Apply(area.X0 + 0.5, y + 0.5);
            ImageSampler.SampleRange line = SamplesAt(turned ? u : v, !turned);
            if (!line.IsEmpty)
            {
                sampler.SampleRow(columns, line, turned, pixels);
                PaintSampledRow(paint, clip, y, area.X0, pixels);
            }
        }

        // The rows or columns of the image read at a position in the unit square; none outside it (or for NaN).
        ImageSampler.SampleRange SamplesAt(double at, bool rows)
        {
            if (!(at >= 0 && at < 1))
            {
                return default;
            }

            return rows ? sampler.Rows(at) : sampler.Columns(at);
        }
    }

    /// <summary>
    /// Blends RGBA <paramref name="pixels"/> sampled from an image onto canvas row <paramref name="y"/> from column
    /// <paramref name="x0"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // the first pages a process renders spend their time in this loop
    private void PaintSampledRow(in ImagePaint paint, ClipRegion clip, int y, int x0, ReadOnlySpan<byte> pixels)
    {
        int width = pixels.Length / 4;
        Span<byte> row = _canvas.GetRowSpan(y).Slice(x0 * 3, width * 3);
        ReadOnlySpan<byte> mask = clip.MaskRow(y);
        if (!mask.IsEmpty)
        {
            mask = mask.Slice(x0 - clip.Bounds.X0, width);
        }

        for (int i = 0; i < width; i++)
        {
            ReadOnlySpan<byte> pixel = pixels.Slice(i * 4, 4);
            BlendImagePixel(row, i * 3, paint, new RgbColor(pixel[0], pixel[1], pixel[2]), pixel[3], mask.IsEmpty ? (byte)255 : mask[i]);
        }
    }

    /// <summary>Blends one image sample through the image's opacity and the clip's <paramref name="coverage"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BlendImagePixel(Span<byte> row, int offset, in ImagePaint paint, RgbColor color, int alpha, byte coverage)
    {
        if (paint.Opacity < 1)
        {
            alpha = (int)((alpha * paint.Opacity) + 0.5);
        }

        if (coverage < 255)
        {
            alpha = ((alpha * coverage) + 127) / 255; // full coverage changes nothing
        }

        Blend(row, offset, paint.IsStencil ? paint.Fill : color, alpha);
    }

    /// <summary>
    /// The sampler for drawing <paramref name="rgba"/> with <paramref name="inverse"/>. A strongly minified image is first
    /// averaged down by powers of two (once per image and size, for image XObjects), so drawing it many times does not
    /// read all its samples each time. Without room for the reduced copy (and the scratch memory to make it) the full image is averaged directly, and that
    /// work charged.
    /// </summary>
    private ImageSampler CreateSampler(RasterImage rgba, PdfMatrix inverse, PdfStream? cacheKey, long pixels)
    {
        var sampler = new ImageSampler(rgba, 1, 1, inverse);
        (int factorX, int factorY) = sampler.ReductionFactors;
        if (factorX > 1 || factorY > 1)
        {
            (PdfStream, int, int)? key = cacheKey is null ? null : (cacheKey, factorX, factorY);
            if (key is null || !_reducedImages.TryGetValue(key.Value, out RasterImage? reduced))
            {
                reduced = null;
                if (_budget.TryAllocate(ImageSampler.ReducedBytes(rgba, factorX, factorY), ImageSampler.ReduceScratchBytes(rgba, factorX)))
                {
                    _budget.AddWork((long)rgba.Width * rgba.Height / 16);
                    reduced = ImageSampler.Reduce(rgba, factorX, factorY, _budget.CancellationToken);
                    if (key is not null)
                    {
                        _reducedImages[key.Value] = reduced;
                    }
                }
            }

            if (reduced is not null)
            {
                sampler = new ImageSampler(reduced, factorX, factorY, inverse, rgba.Width, rgba.Height);
            }
        }

        _budget.AddWork((long)Math.Min(pixels * (sampler.SamplesPerPixel / 16), long.MaxValue / 4.0));
        return sampler;
    }

    private RasterImage? CachedDecode(PdfImageXObject image)
    {
        if (!_images.TryGetValue(image.Stream, out RasterImage? rgba))
        {
            rgba = Decode(image);
            _images[image.Stream] = rgba;
            _keptImageBytes += rgba?.ReadOnlyData.Length ?? 0;
        }

        return rgba;
    }

    /// <summary>
    /// Decodes an image and converts it to RGBA (for a stencil mask, the alpha is its coverage), checking the RGBA buffer
    /// size before converting. A malformed image
    /// is skipped (null), as is corrupt image data in lenient mode; exceeding a limit throws in every mode.
    /// </summary>
    private RasterImage? Decode(PdfImageXObject image)
    {
        ImageDecodeLimits limits = _budget.Limits;

        // Whatever the decoder reserves (an explicit mask can make the result much larger than the image) comes on top of these.
        using PageReservation.RetainedScope retained = PageReservation.Retain(_canvas.ReadOnlyData.Length + _keptImageBytes);
        if (image.Width > 0 && image.Height > 0)
        {
            long rgbaBytes = (long)image.Width * image.Height * 4;
            RenderBudget.CheckBuffer(rgbaBytes, limits); // fail before decoding anything
            PageReservation.Require(rgbaBytes);
        }

        RasterImage decoded;
        try
        {
            decoded = PdfImageExtractor.DecodeImage(image, limits, _warnings, _iccProfiles);
        }
        catch (Exception ex) when (PdfPageRenderer.IsSkippable(ex, _warnings))
        {
            _warnings.Add($"Image /{image.Name} was skipped ({ex.Message})");
            return null;
        }

        if (decoded.HasIccProfile && !image.IsImageMask)
        {
            // An /ICCBased Matrix/TRC (or gray TRC) image is color managed to sRGB; other profiles keep the device values.
            _budget.Allocate((long)decoded.Stride * decoded.Height);
            IccColorConverter.TryConvertToSrgb(decoded, out decoded);
        }

        long bytes = (long)decoded.Width * decoded.Height * 4;
        _budget.Allocate(bytes);
        RasterImage rgba = decoded.Format == PixelFormat.Rgba32 ? decoded : decoded.ConvertTo(PixelFormat.Rgba32);
        if (image.IsImageMask)
        {
            // A stencil's black samples paint and its white ones do not: keep that as opacity, which can be averaged.
            Span<byte> pixels = rgba.Data;
            for (int i = 0; i + 3 < pixels.Length; i += 4)
            {
                pixels[i + 3] = pixels[i] < 128 ? (byte)255 : (byte)0;
            }
        }

        return rgba;
    }

    /// <summary>Blends a color onto the canvas through the coverage and the clip.</summary>
    private readonly record struct PaintSink(RasterImage Canvas, ClipRegion Clip, RgbColor Color, float Opacity) : IGlyphCoverageSink
    {
        public int AlphaAt(int y, int x, float coverage)
        {
            ReadOnlySpan<byte> mask = Clip.MaskRow(y);
            float a = coverage * Opacity;
            return Quantize(mask.IsEmpty ? a : a * (mask[x - Clip.Bounds.X0] / 255f));
        }

        /// <summary>Paints a row of any shape: the inside, where the coverage does not change, a run at a time.</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)] // loops over pixels, slow until the JIT would replace them
        public void AddRow(int y, int x0, ReadOnlySpan<float> coverage)
        {
            Span<byte> row = PixelsAndMask(y, x0, coverage.Length, out ReadOnlySpan<byte> mask);
            int i = 0;
            while (i < coverage.Length)
            {
                int run = EqualRun(MemoryMarshal.Cast<float, int>(coverage[i..])); // a search for a float is not vectorized
                if (run > 0)
                {
                    PaintEqualCoverage(row, coverage, mask, Color, Opacity, i, i + run);
                    i += run;
                }
                else
                {
                    Blend(row, i * 3, Color, PixelAlpha(coverage, Opacity, mask, i));
                    i++;
                }
            }
        }

        /// <summary>Paints a row in which every pixel but the first and the last has the same coverage.</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)] // loops over pixels, slow until the JIT would replace them
        public void AddRectangleRow(int y, int x0, ReadOnlySpan<float> coverage)
        {
            Span<byte> row = PixelsAndMask(y, x0, coverage.Length, out ReadOnlySpan<byte> mask);
            int last = coverage.Length - 1;
            Blend(row, 0, Color, PixelAlpha(coverage, Opacity, mask, 0));
            if (last > 0)
            {
                PaintEqualCoverage(row, coverage, mask, Color, Opacity, 1, last);
                Blend(row, last * 3, Color, PixelAlpha(coverage, Opacity, mask, last));
            }
        }

        /// <summary>The pixels of a row from <paramref name="x0"/> on, and the clip mask for them, which is empty when there is none.</summary>
        private Span<byte> PixelsAndMask(int y, int x0, int count, out ReadOnlySpan<byte> mask)
        {
            mask = Clip.MaskRow(y);
            if (!mask.IsEmpty)
            {
                mask = mask.Slice(x0 - Clip.Bounds.X0, count);
            }

            return Canvas.GetRowSpan(y).Slice(x0 * 3, count * 3);
        }

        /// <summary>Paints the pixels from <paramref name="start"/> up to <paramref name="end"/>, which all have the same coverage.</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)] // loops over pixels, slow until the JIT would replace them
        private static void PaintEqualCoverage(
            Span<byte> row, ReadOnlySpan<float> coverage, ReadOnlySpan<byte> mask, RgbColor color, float opacity, int start, int end)
        {
            int i = start;
            while (i < end)
            {
                int run = mask.IsEmpty ? end - i : EqualRun(mask[i..end]); // not clipped at all, or clipped away
                if (run > 0)
                {
                    BlendRun(row.Slice(i * 3, run * 3), color, PixelAlpha(coverage, opacity, mask, i));
                    i += run;
                    continue;
                }

                float inside = coverage[i] * opacity;
                int unclipped = ToAlpha(inside);
                for (int next = Math.Min(i + MinRun, end); i < next; i++)
                {
                    byte visible = mask[i];
                    if (visible != 0)
                    {
                        Blend(row, i * 3, color, visible == 255 ? unclipped : ToAlpha(inside * (visible / 255f)));
                    }
                }
            }
        }

        /// <summary>How many values at the start of <paramref name="values"/> are the same, or 0 when they are too few to paint as a run.</summary>
        private static int EqualRun<T>(ReadOnlySpan<T> values)
            where T : unmanaged, IEquatable<T>
        {
            if (values.Length < MinRun || !values[MinRun - 1].Equals(values[0]))
            {
                return 0;
            }

            int different = values.IndexOfAnyExcept(values[0]);
            int run = different < 0 ? values.Length : different;
            return run < MinRun ? 0 : run;
        }

        private static int PixelAlpha(ReadOnlySpan<float> coverage, float opacity, ReadOnlySpan<byte> mask, int index)
        {
            float a = coverage[index] * opacity;
            return ToAlpha(mask.IsEmpty ? a : a * (mask[index] / 255f));
        }

        private static int ToAlpha(float alpha) => (int)((alpha * 255) + 0.5f);

        /// <summary>The same sums as <see cref="Blend"/>, 16 pixels at a time.</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)] // loops over pixels, slow until the JIT would replace them
        private static void BlendTranslucentRun(Span<byte> pixels, RgbColor color, int alpha)
        {
            const int Block = 48; // the colour repeats every 3 bytes, so three vectors hold 16 whole pixels
            if (alpha <= 0)
            {
                return;
            }

            int offset = 0;
            if (Vector128.IsHardwareAccelerated && pixels.Length >= Block)
            {
                Span<ushort> added = stackalloc ushort[Block];
                for (int i = 0; i < Block; i += 3)
                {
                    added[i] = (ushort)((color.R * alpha) + 127);
                    added[i + 1] = (ushort)((color.G * alpha) + 127);
                    added[i + 2] = (ushort)((color.B * alpha) + 127);
                }

                var inverse = Vector128.Create((ushort)(255 - alpha));
                for (; offset <= pixels.Length - Block; offset += Block)
                {
                    for (int i = 0; i < Block; i += Vector128<byte>.Count)
                    {
                        Span<byte> target = pixels.Slice(offset + i, Vector128<byte>.Count);
                        (Vector128<ushort> low, Vector128<ushort> high) = Vector128.Widen(Vector128.Create<byte>(target));
                        low = DivideBy255((low * inverse) + Vector128.Create<ushort>(added[i..]));
                        high = DivideBy255((high * inverse) + Vector128.Create<ushort>(added[(i + Vector128<ushort>.Count)..]));
                        Vector128.Narrow(low, high).CopyTo(target);
                    }
                }
            }

            for (; offset < pixels.Length; offset += 3)
            {
                Blend(pixels, offset, color, alpha);
            }
        }

        /// <summary>Exact for every value below 65,535; the largest sum here is 255 * 255 + 127.</summary>
        private static Vector128<ushort> DivideBy255(Vector128<ushort> value) => (value + Vector128<ushort>.One + (value >>> 8)) >>> 8;

        /// <summary><see cref="Blend"/> for every pixel of <paramref name="pixels"/>.</summary>
        private static void BlendRun(Span<byte> pixels, RgbColor color, int alpha)
        {
            if (alpha < 255)
            {
                BlendTranslucentRun(pixels, color, alpha);
                return;
            }

            if (pixels.IsEmpty)
            {
                return;
            }

            Blend(pixels, 0, color, alpha);
            for (int filled = 3; filled < pixels.Length; filled *= 2)
            {
                pixels[..Math.Min(filled, pixels.Length - filled)].CopyTo(pixels[filled..]);
            }
        }

        private static int Quantize(float a) => (int)((a * 255) + 0.5f);
    }

    private readonly record struct ImagePaint(ImageSampler Sampler, PdfMatrix Inverse, bool IsStencil, RgbColor Fill, double Opacity);
}
