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

    private readonly RasterImage _canvas;
    private readonly PdfMatrix _pageToDevice;
    private readonly RenderBudget _budget;
    private readonly PdfWarnings _warnings;
    private readonly ScanlineRasterizer _rasterizer = new();
    private readonly Dictionary<PdfStream, RasterImage?> _images = new(ReferenceEqualityComparer.Instance);
    private readonly PdfIccProfileCache _iccProfiles;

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
        if (m.IsFinite)
        {
            Paint(path.Flatten(m, Tolerance, _budget), rule, state.FillColor, state.FillAlpha, state.Clip!);
        }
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
        var paint = new ImagePaint(rgba, inverse, image.IsImageMask, state.FillColor, state.FillAlpha);
        for (int y = area.Y0; y < area.Y1; y++)
        {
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

        var polygons = glyph.Polygons.ConvertAll(p => p.Transform(m));
        _budget.AddWork(polygons.Count);
        Paint(polygons, FillRule.NonZero, useStrokeColor ? state.StrokeColor : state.FillColor, alpha, state.Clip!);
    }

    private static bool CanPaint(GraphicsState state, double alpha) => alpha > 0 && state.Clip is { IsEmpty: false };

    private static int Round(double value) => (int)Math.Clamp(Math.Round(value, MidpointRounding.AwayFromZero), -1e9, 1e9);

    private static bool IsNearInteger(double value) => Math.Abs(value - Math.Round(value)) <= 0.01;

    /// <summary>Scan-converts device-space polygons and blends the color through the coverage and the clip.</summary>
    private void Paint(List<Polyline> polygons, FillRule rule, RgbColor color, double alpha, ClipRegion clip)
    {
        float opacity = (float)Math.Clamp(alpha, 0, 1);
        _rasterizer.Fill(polygons, rule, clip.Bounds, _budget, (y, x0, coverage) =>
        {
            Span<byte> row = _canvas.GetRowSpan(y);
            ReadOnlySpan<byte> mask = clip.MaskRow(y);
            int maskOffset = x0 - clip.Bounds.X0;
            for (int i = 0; i < coverage.Length; i++)
            {
                float a = coverage[i] * opacity;
                if (!mask.IsEmpty)
                {
                    a *= mask[maskOffset + i] / 255f;
                }

                Blend(row, (x0 + i) * 3, color, (int)((a * 255) + 0.5f));
            }
        });
    }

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
    /// Paints one canvas row of an image: every pixel whose centre maps into the unit square takes the nearest image
    /// sample (stencil masks paint the fill color where the sample is black).
    /// </summary>
    private void PaintImageRow(ImagePaint paint, ClipRegion clip, int y, int x0, int x1)
    {
        RasterImage image = paint.Image;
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

            // Image row 0 is the top of the unit square (v = 1).
            int sx = Math.Clamp((int)(u * image.Width), 0, image.Width - 1);
            int sy = Math.Clamp((int)((1 - v) * image.Height), 0, image.Height - 1);
            ReadOnlySpan<byte> sample = image.GetReadOnlyRowSpan(sy).Slice(sx * 4, 4);

            int alpha = sample[3];
            if (paint.IsStencil)
            {
                alpha = sample[0] < 128 ? 255 : 0;
            }

            if (paint.Opacity < 1)
            {
                alpha = (int)((alpha * paint.Opacity) + 0.5);
            }

            if (!mask.IsEmpty)
            {
                alpha = ((alpha * mask[x - clip.Bounds.X0]) + 127) / 255;
            }

            RgbColor color = paint.IsStencil ? paint.Fill : new RgbColor(sample[0], sample[1], sample[2]);
            Blend(row, x * 3, color, alpha);
        }
    }

    private RasterImage? CachedDecode(PdfImageXObject image)
    {
        if (!_images.TryGetValue(image.Stream, out RasterImage? rgba))
        {
            rgba = Decode(image);
            _images[image.Stream] = rgba;
        }

        return rgba;
    }

    /// <summary>
    /// Decodes an image and converts it to RGBA, checking the RGBA buffer size before converting. A malformed image
    /// is skipped (null), as is corrupt image data in lenient mode; exceeding a limit throws in every mode.
    /// </summary>
    private RasterImage? Decode(PdfImageXObject image)
    {
        ImageDecodeLimits limits = _budget.Limits;
        if (image.Width > 0 && image.Height > 0)
        {
            RenderBudget.CheckBuffer((long)image.Width * image.Height * 4, limits); // fail before decoding anything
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
        return decoded.Format == PixelFormat.Rgba32 ? decoded : decoded.ConvertTo(PixelFormat.Rgba32);
    }

    private readonly record struct ImagePaint(RasterImage Image, PdfMatrix Inverse, bool IsStencil, RgbColor Fill, double Opacity);
}
