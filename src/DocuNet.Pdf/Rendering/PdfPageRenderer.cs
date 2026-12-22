using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Pdf.Filters;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;

namespace DocuNet.Pdf.Rendering;

/// <summary>
/// Renders a PDF page to a <see cref="RasterImage"/>: interprets the page's content stream (paths, text, images,
/// form XObjects, clipping, transparency constants) and its annotations' appearances and rasterizes it with anti-aliasing onto a white RGB canvas.
/// </summary>
/// <remarks>
/// <para>
/// A page that paints a single unclipped, opaque, non-stencil image covering the whole visible box as its last
/// operation (as written by <see cref="Writing.PdfDocumentBuilder"/> and most scanners) is returned at the image's
/// native resolution and pixel format instead, so an image → PDF → image round trip is lossless (an <c>/SMask</c>
/// keeps its alpha channel). A first, paint-free pass over the content (<see cref="ProbeDevice"/>) detects such pages
/// before any canvas is allocated.
/// </para>
/// <para>
/// Color management: on a composited page, <c>/ICCBased</c> images and colors with a Matrix/TRC RGB or gray TRC profile
/// are converted to sRGB (other profiles fall back to their device or <c>/Alternate</c> space). A native full-page image
/// keeps its device values and instead carries its ICC profile (<see cref="RasterImage.HasIccProfile"/>), so the round
/// trip stays lossless; <see cref="DocuNet.Imaging.Color.IccColorConverter"/> converts it to sRGB on demand.
/// </para>
/// <para>
/// A <c>/UserUnit</c> scales the page; <c>/Rotate</c> is applied to the finished raster. All work is bounded by <see cref="RenderBudget"/> and the
/// caller's <see cref="ImageDecodeLimits"/>.
/// </para>
/// </remarks>
internal static class PdfPageRenderer
{
    /// <summary>How far (in points) an image may be off the visible box and still count as covering it.</summary>
    private const double Tolerance = 0.01;

    /// <summary>The page's visible box in points, before <c>/Rotate</c> is applied.</summary>
    public static PdfRectangle VisibleBox(PdfPage page)
    {
        if (IsUsable(page.CropBox))
        {
            return page.CropBox;
        }

        return IsUsable(page.MediaBox) ? page.MediaBox : PdfRectangle.Letter;
    }

    /// <summary>Renders <paramref name="page"/> (see the class remarks).</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="dpi"/> is not a positive finite number.</exception>
    /// <exception cref="ImageCodecException">
    /// The output, an image, the content or the amount of drawing work exceeds <paramref name="limits"/> or the render
    /// budget, or embedded JPEG data is corrupt.
    /// </exception>
    public static RasterImage Render(PdfPage page, double dpi, ImageDecodeLimits limits) => Render(page, dpi, limits, PdfWarnings.Strict);

    /// <summary>
    /// Renders <paramref name="page"/>; in lenient mode (<paramref name="warnings"/>) corrupt elements are skipped and
    /// recorded instead of failing the page. Limit violations throw in every mode.
    /// </summary>
    public static RasterImage Render(PdfPage page, double dpi, ImageDecodeLimits limits, PdfWarnings warnings)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(limits);
        if (!double.IsFinite(dpi) || dpi <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(dpi), dpi, "DPI must be a positive, finite number.");
        }

        try
        {
            return RenderCore(page, dpi, limits, warnings);
        }
        catch (PdfFilterException ex) when (ex.IsLimitExceeded)
        {
            // A font, color space, form or image stream over its decode budget: a limit violation in every mode.
            throw ex.ToLimitException($"a stream on page {page.Index + 1} exceeds its decode budget");
        }
    }

    private static RasterImage RenderCore(PdfPage page, double dpi, ImageDecodeLimits limits, PdfWarnings warnings)
    {
        PdfRectangle box = VisibleBox(page);
        double scale = dpi / 72.0 * page.UserUnit; // canvas pixels per user space unit
        IReadOnlyList<byte[]> content = DecodeContent(page, warnings);

        // Fonts and form XObject contents parsed by the probe pass are reused by the composite pass.
        var cache = new RenderCache(page.Document, warnings, limits);
        RasterImage? native = TryRenderNative(page, content, box, limits, TargetPixels(box, scale, limits), cache);
        RasterImage unrotated;
        if (native is not null)
        {
            unrotated = native;
        }
        else
        {
            (int width, int height) = CanvasSize(box, scale, limits);
            unrotated = Composite(page, content, box, scale, width, height, dpi, limits, cache);
        }

        return Rotate(unrotated, page.Rotation, limits);
    }

    private static bool IsUsable(PdfRectangle box) =>
        double.IsFinite(box.Width) && double.IsFinite(box.Height) && box.Width > 0 && box.Height > 0;

    /// <summary>
    /// The decoded page content: one part per content stream in lenient mode (each lexed on its own, sharing the
    /// graphics state), the streams joined into one part in strict mode. Empty for unparsable content, an exception
    /// for content over its budget.
    /// </summary>
    private static IReadOnlyList<byte[]> DecodeContent(PdfPage page, PdfWarnings warnings)
    {
        try
        {
            return warnings.Lenient
                ? page.GetDecodedContentSegments(page.Document.MaxDecodedStreamBytes, warnings)
                : [page.GetDecodedContentBytes(page.Document.MaxDecodedStreamBytes, warnings)];
        }
        catch (PdfParseException)
        {
            return [];
        }
        catch (PdfFilterException ex)
        {
            throw new ImageCodecException($"PDF: the content of page {page.Index + 1} cannot be decoded: {ex.Message}", ex)
            {
                IsLimitExceeded = ex.IsLimitExceeded,
            };
        }
    }

    /// <summary>
    /// The pixel count of the composite canvas at <paramref name="scale"/> pixels per unit when it fits <paramref name="limits"/>, or 0
    /// otherwise so an oversized target never inflates the optional native-image probe's work allowance.
    /// </summary>
    private static long TargetPixels(PdfRectangle box, double scale, ImageDecodeLimits limits)
    {
        double widthPx = Math.Round(box.Width * scale);
        double heightPx = Math.Round(box.Height * scale);
        if (!double.IsFinite(widthPx) || !double.IsFinite(heightPx)
            || widthPx > limits.MaxWidth || heightPx > limits.MaxHeight)
        {
            return 0;
        }

        long w = Math.Max(1, (long)widthPx);
        long h = Math.Max(1, (long)heightPx);
        if (w > long.MaxValue / h)
        {
            return 0;
        }

        long pixels = w * h;
        long maxPixels = Math.Min(limits.MaxPixelBufferBytes, limits.MaxTotalPixelBytes) / 3;
        return pixels <= maxPixels ? pixels : 0;
    }

    private static (int Width, int Height) CanvasSize(PdfRectangle box, double scale, ImageDecodeLimits limits)
    {
        double widthPx = Math.Round(box.Width * scale);
        double heightPx = Math.Round(box.Height * scale);
        if (!(widthPx <= limits.MaxWidth && heightPx <= limits.MaxHeight))
        {
            throw ImageCodecException.LimitExceeded(
                $"PDF: a page of {box.Width}x{box.Height} units at {scale} pixels per unit exceeds the {limits.MaxWidth}x{limits.MaxHeight} pixel limit");
        }

        return (Math.Max(1, (int)widthPx), Math.Max(1, (int)heightPx));
    }

    /// <summary>
    /// Runs the content through a <see cref="ProbeDevice"/>; when the page is one full-page image, decodes and returns
    /// it at its native resolution. Otherwise (or when that image cannot be decoded) returns null.
    /// </summary>
    private static RasterImage? TryRenderNative(
        PdfPage page,
        IReadOnlyList<byte[]> content,
        PdfRectangle box,
        ImageDecodeLimits limits,
        long targetPixels,
        RenderCache cache)
    {
        // Image and form XObjects are both named in the page's /XObject resources: without any, no image XObject can
        // be painted, so text-only and vector-only pages skip the probe pass entirely.
        if (!HasXObjects(page))
        {
            return null;
        }

        var probe = new ProbeDevice();
        // The probe gets the same work allowance as the composite pass it may precede: the base floor at ordinary
        // resolutions, scaled with the canvas for high-DPI renders (so a page the composite pass can render does not
        // fail in this optional probe first).
        var context = new RenderContext(cache, probe, new RenderBudget(limits, targetPixels, cache.Warnings.CancellationToken));
        Paint(page, content, context, new GraphicsState());

        if (probe.LastImage is not { } draw || draw.IsClipped || draw.FillAlpha < 1 || draw.HasNonDefaultBlendMode || draw.HasSoftMask
            || draw.Image.IsImageMask || !CoversBox(draw.Matrix, box, page.UserUnit))
        {
            return null;
        }

        // Anything painted before the image is hidden by it only when the image is opaque.
        bool opaque = !draw.Image.Stream.Dictionary.ContainsKey("SMask") && !draw.Image.Stream.Dictionary.ContainsKey("Mask");
        if (probe.PaintCount > 1 && !opaque)
        {
            return null;
        }

        // Cap single-image decoding at MaxTotalPixelBytes so the native path never allocates past the total budget.
        ImageDecodeLimits nativeLimits = limits.MaxTotalPixelBytes < limits.MaxPixelBufferBytes
            ? limits with { MaxPixelBufferBytes = limits.MaxTotalPixelBytes }
            : limits;

        RasterImage decoded;
        try
        {
            decoded = PdfImageExtractor.DecodeImage(draw.Image, nativeLimits, cache.Warnings, cache.IccProfiles);
        }
        catch (Exception ex) when (IsSkippable(ex, cache.Warnings))
        {
            return null; // the composite renderer skips (and reports) the malformed image
        }

        // The native output is the page's whole pixel output: it must fit the total budget, not just one buffer.
        long outputBytes = (long)decoded.Stride * decoded.Height;
        if (outputBytes > limits.MaxTotalPixelBytes)
        {
            throw ImageCodecException.LimitExceeded(
                $"PDF: the {decoded.Width}x{decoded.Height} page image of {outputBytes} bytes exceeds the {limits.MaxTotalPixelBytes} byte total pixel limit");
        }

        // A degenerate (tiny but positive) page box can imply a non-finite DPI: render such a page normally instead.
        double dpiX = decoded.Width * 72.0 / (box.Width * page.UserUnit);
        double dpiY = decoded.Height * 72.0 / (box.Height * page.UserUnit);
        if (!double.IsFinite(dpiX) || dpiX <= 0 || !double.IsFinite(dpiY) || dpiY <= 0)
        {
            return null;
        }

        // Tag the freshly decoded (so owned) full-page image with the DPI implied by the page size, without copying it.
        // PDF ignores an EXIF orientation inside a JPEG: the page shows the pixels as stored, so the result must not state
        // another one (a codec that honors it would turn the page).
        return decoded.WithResolutionSharingBuffer(dpiX, dpiY).WithReorientedMetadataSharingBuffer();
    }

    /// <summary>True when the page's resources name at least one XObject.</summary>
    private static bool HasXObjects(PdfPage page) =>
        page.Resources.TryGetDictionary("XObject", out PdfDictionary xobjects, page.Document) && xobjects.Count > 0;

    /// <summary>
    /// True for an error that skips just the element that raised it: malformed syntax or stream data in any mode, and
    /// corrupt image data in lenient mode. A limit violation is never skippable.
    /// </summary>
    public static bool IsSkippable(Exception ex, PdfWarnings warnings) => ex switch
    {
        PdfParseException => true,
        PdfFilterException filter => !filter.IsLimitExceeded,
        ImageCodecException codec => warnings.Lenient && !codec.IsLimitExceeded,
        _ => false,
    };

    /// <summary>
    /// True when the image's unit square maps exactly (upright, unflipped) onto <paramref name="box"/>. The tolerance is
    /// physical: a large <paramref name="userUnit"/> tightens it in user space (a small one does not loosen it, which
    /// could make an image that leaves much of a tiny page uncovered pass).
    /// </summary>
    private static bool CoversBox(PdfMatrix m, PdfRectangle box, double userUnit)
    {
        double tolerance = Tolerance / Math.Max(1, userUnit);
        return m.A > 0 && m.D > 0
            && Math.Abs(m.B) < tolerance && Math.Abs(m.C) < tolerance
            && Math.Abs(m.A - box.Width) < tolerance && Math.Abs(m.D - box.Height) < tolerance
            && Math.Abs(m.E - box.Left) < tolerance && Math.Abs(m.F - box.Bottom) < tolerance;
    }

    private static RasterImage Composite(
        PdfPage page,
        IReadOnlyList<byte[]> content,
        PdfRectangle box,
        double scale,
        int width,
        int height,
        double dpi,
        ImageDecodeLimits limits,
        RenderCache cache)
    {
        long canvasBytes = (long)width * height * 3;
        var budget = new RenderBudget(limits, (long)width * height, cache.Warnings.CancellationToken);
        budget.Allocate(canvasBytes);

        byte[] pixels = new byte[canvasBytes];
        Array.Fill(pixels, (byte)255);
        var canvas = new RasterImage(width, height, PixelFormat.Rgb24, pixels, dpi, dpi);

        // Page space (points, y up) → canvas pixels (y down), with the visible box's top-left corner at the origin.
        var pageToDevice = new PdfMatrix(scale, 0, 0, -scale, -box.Left * scale, box.Top * scale);
        var device = new RasterDevice(canvas, pageToDevice, budget, cache.Warnings, cache.IccProfiles);
        var context = new RenderContext(cache, device, budget);
        var state = new GraphicsState { Clip = device.FullClip };
        Paint(page, content, context, state);
        return canvas;
    }

    /// <summary>Paints the page content, then its annotations, each starting from <paramref name="initial"/>.</summary>
    private static void Paint(PdfPage page, IReadOnlyList<byte[]> content, RenderContext context, GraphicsState initial)
    {
        new ContentInterpreter(context, page.Resources, initial.Clone(), formDepth: 0).Run(content);
        new ContentInterpreter(context, page.Resources, initial, formDepth: 0).PaintAnnotations(page.Dictionary, page.Rotation);
    }

    /// <summary>Rotates the image clockwise by <paramref name="rotation"/> degrees (a multiple of 90), as <c>/Rotate</c> requires.</summary>
    private static RasterImage Rotate(RasterImage image, int rotation, ImageDecodeLimits limits)
    {
        int turns = ((rotation / 90 % 4) + 4) % 4;
        if (turns == 0)
        {
            return image;
        }

        bool swap = turns % 2 == 1;
        int width = swap ? image.Height : image.Width;
        int height = swap ? image.Width : image.Height;
        if (width > limits.MaxWidth || height > limits.MaxHeight)
        {
            throw ImageCodecException.LimitExceeded($"PDF: rotated page size {width}x{height} exceeds the {limits.MaxWidth}x{limits.MaxHeight} limit");
        }

        // Packed formats can grow when rotated (an 8x1 Mono1 image is 1 byte, its 1x8 rotation 8 bytes), and both
        // source and rotated buffers are live simultaneously during the copy.
        long rotatedBytes = (long)image.Format.CalculateStride(width) * height;
        RenderBudget.CheckBuffer(rotatedBytes, limits);
        if ((long)image.ReadOnlyData.Length + rotatedBytes > limits.MaxTotalPixelBytes)
        {
            throw ImageCodecException.LimitExceeded(
                $"PDF: rotating a {image.Width}x{image.Height} image exceeds the {limits.MaxTotalPixelBytes} byte total pixel limit");
        }

        return image.Rotate((RotationAngle)(turns * 90));
    }
}
