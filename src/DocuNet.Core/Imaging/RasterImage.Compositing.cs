using DocuNet.Core.Internal;

namespace DocuNet.Core.Imaging;

/// <content>
/// Compositing and drawing: <see cref="DrawImage(RasterImage, int, int, double, BlendMode, AlphaCompositionMode)"/>
/// layers another image with a <see cref="BlendMode"/> and a Porter–Duff <see cref="AlphaCompositionMode"/>, and
/// <see cref="Draw"/> runs a sequence of anti-aliased <see cref="RasterCanvas"/> drawing operations on one copy.
/// </content>
public sealed partial class RasterImage
{
    /// <summary>
    /// Returns this image with <paramref name="overlay"/> composited onto it, the overlay's top-left pixel at
    /// (<paramref name="x"/>, <paramref name="y"/>), using the W3C compositing model: the overlay's colors are mixed with
    /// <paramref name="blendMode"/>, then combined with <paramref name="alphaMode"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Channels are normalized to <c>[0, 1]</c>. Each overlay pixel <c>(Cs, αs)</c>, with <c>αs</c> multiplied by
    /// <paramref name="opacity"/>, meets the pixel below <c>(Cb, αb)</c>: the source color becomes
    /// <c>Cs' = (1 − αb) · Cs + αb · B(Cb, Cs)</c> (see <see cref="BlendMode"/>), and the operator's fractions
    /// <c>Fa</c>, <c>Fb</c> (see <see cref="AlphaCompositionMode"/>) give <c>αo = αs · Fa + αb · Fb</c> and the color
    /// <c>(αs · Fa · Cs' + αb · Fb · Cb) / αo</c>, rounded to 8 bits.
    /// </para>
    /// <para>
    /// Formats without alpha are opaque: <see cref="PixelFormat.Rgb24"/>, <see cref="PixelFormat.Gray8"/> and
    /// <see cref="PixelFormat.Mono1"/> pixels (of either image) have <c>α = 1</c>. When this image has no alpha channel
    /// and the result is not opaque (for example with <see cref="AlphaCompositionMode.Clear"/>, or
    /// <see cref="AlphaCompositionMode.Src"/> with a translucent overlay), it is flattened onto white, the library's
    /// default background for those formats. Gray images are composited as <c>R = G = B = gray</c> and reduced back with
    /// the weights of <see cref="RgbaColor.ToGray8"/>; <see cref="PixelFormat.Mono1"/> stores white where that gray is at
    /// least 128. On <see cref="PixelFormat.Rgba32"/> a result whose rounded alpha is 0 is stored as transparent black.
    /// </para>
    /// <para>
    /// Placement is clipped: the overlay may lie partly or entirely outside this image (negative coordinates included),
    /// which never throws. Compositing is <b>bounded</b>: only the pixels of this image covered by the clipped overlay
    /// rectangle are composited; pixels outside it are kept unchanged by every operator, including those (such as
    /// <see cref="AlphaCompositionMode.Src"/>, <see cref="AlphaCompositionMode.SrcIn"/>,
    /// <see cref="AlphaCompositionMode.DestIn"/> or <see cref="AlphaCompositionMode.Clear"/>) that would clear the
    /// backdrop where the source is absent in unbounded Porter–Duff compositing.
    /// </para>
    /// <para>
    /// <see cref="AlphaCompositionMode.Dest"/> returns an exact copy of this image: no pixel is rewritten, so the pixel
    /// bytes stay identical, including any color stored in fully transparent <see cref="PixelFormat.Rgba32"/> pixels
    /// (for <see cref="PixelFormat.Mono1"/>, trailing row padding bits are still zeroed). Every
    /// other operator rewrites each pixel under the overlay, and a result with zero alpha there is stored as
    /// transparent black (for example <see cref="AlphaCompositionMode.SrcOver"/> with a fully transparent overlay pixel
    /// over a transparent pixel clears its hidden color).
    /// </para>
    /// <para>
    /// The result has a newly allocated buffer and keeps <see cref="Format"/>, <see cref="DpiX"/>, <see cref="DpiY"/> and
    /// the ICC, EXIF and XMP profiles of this image (the overlay's resolution and profiles are ignored, and its pixels
    /// are not resampled); for <see cref="PixelFormat.Mono1"/> the padding bits at the end of each row are zero.
    /// </para>
    /// </remarks>
    /// <param name="overlay">The image to composite onto this one (any format).</param>
    /// <param name="x">The column of the overlay's left edge (any value).</param>
    /// <param name="y">The row of the overlay's top edge (any value).</param>
    /// <param name="opacity">The overlay's opacity, from 0 to 1.</param>
    /// <param name="blendMode">How colors mix.</param>
    /// <param name="alphaMode">The Porter–Duff operator.</param>
    /// <returns>The composited image.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="overlay"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="opacity"/> is not a finite number from 0 to 1, or <paramref name="blendMode"/> or
    /// <paramref name="alphaMode"/> is not a defined value.
    /// </exception>
    public RasterImage DrawImage(
        RasterImage overlay,
        int x = 0,
        int y = 0,
        double opacity = 1.0,
        BlendMode blendMode = BlendMode.Normal,
        AlphaCompositionMode alphaMode = AlphaCompositionMode.SrcOver)
    {
        ValidateDrawImage(overlay, opacity, blendMode, alphaMode);
        RasterImage result = CopyImageWithZeroPadding();
        CompositeImage(result, overlay, x, y, opacity, blendMode, alphaMode);
        return result;
    }

    /// <summary>
    /// Returns this image with <paramref name="overlay"/> composited onto it at <paramref name="anchor"/> (for example
    /// <see cref="AnchorPosition.BottomRight"/> for a watermark); see
    /// <see cref="DrawImage(RasterImage, int, int, double, BlendMode, AlphaCompositionMode)"/>.
    /// </summary>
    /// <remarks>
    /// The anchor places the overlay as <see cref="Pad"/> places an image: on an axis the anchor does not name, the
    /// overlay is centered, with an odd leftover pixel after it. An overlay larger than this image is clipped, its
    /// centered window starting at <c>floor(overflow / 2)</c>, as <see cref="Resize(ResizeOptions)"/> crops.
    /// </remarks>
    /// <param name="overlay">The image to composite onto this one (any format).</param>
    /// <param name="anchor">Where the overlay sits on this image.</param>
    /// <param name="opacity">The overlay's opacity, from 0 to 1.</param>
    /// <param name="blendMode">How colors mix.</param>
    /// <param name="alphaMode">The Porter–Duff operator.</param>
    /// <returns>The composited image.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="overlay"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="opacity"/> is not a finite number from 0 to 1, or <paramref name="anchor"/>,
    /// <paramref name="blendMode"/> or <paramref name="alphaMode"/> is not a defined value.
    /// </exception>
    public RasterImage DrawImage(
        RasterImage overlay,
        AnchorPosition anchor,
        double opacity = 1.0,
        BlendMode blendMode = BlendMode.Normal,
        AlphaCompositionMode alphaMode = AlphaCompositionMode.SrcOver)
    {
        ValidateDrawImage(overlay, opacity, blendMode, alphaMode);
        Guard.ThrowIfUndefined(anchor, nameof(anchor));
        (int x, int y) = AnchorOffset(overlay, anchor);
        return DrawImage(overlay, x, y, opacity, blendMode, alphaMode);
    }

    /// <summary>
    /// Returns a copy of this image after running <paramref name="draw"/> on a <see cref="RasterCanvas"/> over that
    /// copy: every drawing call of the canvas changes the copy in place, and the copy is returned when
    /// <paramref name="draw"/> finishes.
    /// </summary>
    /// <remarks>
    /// Exactly one image is allocated: a copy with <see cref="Format"/>, <see cref="DpiX"/>, <see cref="DpiY"/> and the
    /// ICC, EXIF and XMP profiles kept, and with zero <see cref="PixelFormat.Mono1"/> row padding (drawing never sets
    /// padding bits). This image is not modified. When <paramref name="draw"/> returns or throws, the canvas is sealed:
    /// any later call on it (for example through a reference kept by the callback) throws
    /// <see cref="ObjectDisposedException"/>, so the returned image can never change afterwards.
    /// </remarks>
    /// <param name="draw">The drawing operations.</param>
    /// <returns>The drawn image.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="draw"/> is null.</exception>
    public RasterImage Draw(Action<RasterCanvas> draw)
    {
        ArgumentNullException.ThrowIfNull(draw);
        RasterImage result = CopyImageWithZeroPadding();
        var canvas = new RasterCanvas(result);
        try
        {
            draw(canvas);
        }
        finally
        {
            canvas.Seal();
        }

        return result;
    }

    /// <summary>The top-left position of <paramref name="overlay"/> anchored at <paramref name="anchor"/> on this image.</summary>
    internal (int X, int Y) AnchorOffset(RasterImage overlay, AnchorPosition anchor) =>
        (anchor.OffsetX(Width - overlay.Width), anchor.OffsetY(Height - overlay.Height));

    internal static void ValidateDrawImage(RasterImage overlay, double opacity, BlendMode blendMode, AlphaCompositionMode alphaMode)
    {
        ArgumentNullException.ThrowIfNull(overlay);
        if (!double.IsFinite(opacity) || opacity < 0 || opacity > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(opacity), opacity, "The opacity must be a finite number from 0 to 1.");
        }

        Guard.ThrowIfUndefined(blendMode, nameof(blendMode));
        Guard.ThrowIfUndefined(alphaMode, nameof(alphaMode));
    }

    /// <summary>
    /// Composites <paramref name="overlay"/> onto <paramref name="target"/> in place at (<paramref name="x"/>,
    /// <paramref name="y"/>), clipped to the target, as described at
    /// <see cref="DrawImage(RasterImage, int, int, double, BlendMode, AlphaCompositionMode)"/>.
    /// </summary>
    internal static void CompositeImage(
        RasterImage target, RasterImage overlay, int x, int y, double opacity, BlendMode blendMode, AlphaCompositionMode alphaMode)
    {
        int left = (int)Math.Max(0L, x);
        int top = (int)Math.Max(0L, y);
        int right = (int)Math.Min(target.Width, (long)x + overlay.Width);
        int bottom = (int)Math.Min(target.Height, (long)y + overlay.Height);
        if (left >= right || top >= bottom || alphaMode == AlphaCompositionMode.Dest)
        {
            return;
        }

        PixelFormat dstFormat = target.Format;
        PixelFormat srcFormat = overlay.Format;
        int spanWidth = right - left;
        int spanHeight = bottom - top;
        ParallelRows.ForRange(spanWidth, spanHeight, (startOffset, endOffset) =>
        {
            for (int row = top + startOffset; row < top + endOffset; row++)
            {
                Span<byte> dst = target.GetRowSpan(row);
                ReadOnlySpan<byte> src = overlay.GetReadOnlyRowSpan(row - y);
                for (int col = left; col < right; col++)
                {
                    RasterCompositor.Read(src, srcFormat, col - x, out double sr, out double sg, out double sb, out double sa);
                    RasterCompositor.CompositePixel(dst, dstFormat, col, sr, sg, sb, sa * opacity, blendMode, alphaMode);
                }
            }
        });
    }

    /// <summary>
    /// Sets every pixel to <paramref name="color"/>, converted as <see cref="SetPixel"/> converts it (a color with zero
    /// alpha is stored as transparent black on <see cref="PixelFormat.Rgba32"/>), keeping <see cref="PixelFormat.Mono1"/>
    /// row padding zero.
    /// </summary>
    internal void FillInPlace(RgbaColor color)
    {
        if (color.A == 0)
        {
            color = Format.HasAlpha() ? RgbaColor.Transparent : color with { A = 255 };
        }

        if (Format == PixelFormat.Mono1)
        {
            _pixels.AsSpan(0, Format.CalculateBufferSize(Width, Height)).Clear();
        }

        FillCanvas(this, color);
    }
}
