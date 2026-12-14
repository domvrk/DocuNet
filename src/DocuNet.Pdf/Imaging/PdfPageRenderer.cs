using System.Text;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Pdf.Filters;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;

namespace DocuNet.Pdf;

/// <summary>
/// A minimal, image-only page rasterizer: it follows the graphics-state operators of the content stream
/// (<c>q</c>, <c>Q</c>, <c>cm</c>, rectangular clipping with <c>re</c> + <c>W</c>/<c>W*</c>, and the fill color set by
/// <c>g</c>/<c>rg</c>/<c>k</c>) and paints every image XObject drawn with <c>Do</c>. Text and vector paths are not
/// rendered yet; they leave the page white.
/// </summary>
/// <remarks>
/// <para>
/// A page that consists of exactly one unclipped, non-stencil image covering the whole visible area (as written by
/// <see cref="Writing.PdfDocumentBuilder"/> and most scanners) is returned at the image's native resolution and
/// pixel format, so an image → PDF → image round trip is lossless (an <c>/SMask</c> keeps its alpha channel).
/// Every other page is composited onto a white <see cref="PixelFormat.Rgb24"/> canvas at the requested DPI.
/// </para>
/// <para>
/// Clipping paths are approximated by the bounding box of the path in page space, which is exact for the common
/// axis-aligned <c>x y w h re W n</c> clip. Stencil masks (<c>/ImageMask true</c>) paint only their marked samples,
/// in the current fill color.
/// </para>
/// </remarks>
internal static class PdfPageRenderer
{
    private const double Tolerance = 0.01;
    private const int MaxGraphicsStateDepth = 256;
    private const int MaxImageDraws = 4096;
    private const int MaxOperands = 6;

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
    /// <exception cref="PdfParseException">An image on the page is malformed or unsupported.</exception>
    /// <exception cref="ImageCodecException">
    /// The output, an image, the content or the amount of drawing work exceeds <paramref name="limits"/>.
    /// </exception>
    public static RasterImage Render(PdfPage page, double dpi, ImageDecodeLimits limits)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(limits);
        if (!double.IsFinite(dpi) || dpi <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(dpi), dpi, "DPI must be a positive, finite number.");
        }

        PdfRectangle box = VisibleBox(page);
        List<ImageDraw> draws = CollectImageDraws(page);

        RasterImage unrotated = draws is [{ Clip: null } only] && !only.Image.IsImageMask && CoversBox(only.Matrix, box)
            ? Native(only.Image.ToRasterImage(limits), box)
            : Composite(draws, box, dpi, limits);

        return Rotate(unrotated, page.Rotation, limits);
    }

    private static bool IsUsable(PdfRectangle box) =>
        double.IsFinite(box.Width) && double.IsFinite(box.Height) && box.Width > 0 && box.Height > 0;

    /// <summary>True when the image's unit square maps exactly (upright, unflipped) onto <paramref name="box"/>.</summary>
    private static bool CoversBox(Matrix m, PdfRectangle box) =>
        Math.Abs(m.B) < Tolerance && Math.Abs(m.C) < Tolerance
        && Math.Abs(m.A - box.Width) < Tolerance && Math.Abs(m.D - box.Height) < Tolerance
        && Math.Abs(m.E - box.Left) < Tolerance && Math.Abs(m.F - box.Bottom) < Tolerance;

    /// <summary>Tags a full-page image with the DPI implied by the page size.</summary>
    private static RasterImage Native(RasterImage image, PdfRectangle box) =>
        new(image.Width, image.Height, image.Format, image.Data.ToArray(), image.Width * 72.0 / box.Width, image.Height * 72.0 / box.Height);

    private static RasterImage Composite(List<ImageDraw> draws, PdfRectangle box, double dpi, ImageDecodeLimits limits)
    {
        double scale = dpi / 72.0;
        double widthPx = Math.Round(box.Width * scale);
        double heightPx = Math.Round(box.Height * scale);
        if (widthPx > limits.MaxWidth || heightPx > limits.MaxHeight)
        {
            throw new ImageCodecException(
                $"PDF: a page of {box.Width}x{box.Height} points at {dpi} DPI exceeds the {limits.MaxWidth}x{limits.MaxHeight} pixel limit");
        }

        int width = Math.Max(1, (int)widthPx);
        int height = Math.Max(1, (int)heightPx);
        long canvasBytes = (long)width * height * 3;
        CheckBuffer(canvasBytes, limits);

        byte[] pixels = new byte[canvasBytes];
        Array.Fill(pixels, (byte)255);
        var canvas = new RasterImage(width, height, PixelFormat.Rgb24, pixels, dpi, dpi);

        // Each image is decoded (and converted to RGBA) once per render, however often it is drawn.
        var decoded = new Dictionary<PdfStream, RasterImage>(ReferenceEqualityComparer.Instance);
        long decodedBytes = canvasBytes;
        long paintedPixels = 0;
        long maxPaintedPixels = Math.Max(64L * 1024 * 1024, (long)canvas.Width * canvas.Height * 16L);

        foreach (ImageDraw draw in draws)
        {
            if (!draw.Matrix.TryInvert(out Matrix inverse))
            {
                continue; // a degenerate matrix paints nothing
            }

            if (!decoded.TryGetValue(draw.Image.Stream, out RasterImage? rgba))
            {
                rgba = DecodeRgba(draw.Image, limits);
                decodedBytes += (long)rgba.Stride * rgba.Height;
                if (decodedBytes > limits.MaxTotalPixelBytes)
                {
                    throw new ImageCodecException($"PDF: the images of one page exceed the {limits.MaxTotalPixelBytes} byte total limit");
                }

                decoded[draw.Image.Stream] = rgba;
            }

            if (draw.Image.IsImageMask)
            {
                PaintStencil(canvas, rgba, draw, inverse, box, scale, ref paintedPixels, maxPaintedPixels);
            }
            else
            {
                Paint(canvas, rgba, draw, inverse, box, scale, ref paintedPixels, maxPaintedPixels);
            }
        }

        return canvas;
    }

    /// <summary>Decodes an image and converts it to RGBA, checking the RGBA buffer size before converting.</summary>
    private static RasterImage DecodeRgba(PdfImageXObject xobject, ImageDecodeLimits limits)
    {
        if (xobject.Width > 0 && xobject.Height > 0)
        {
            CheckBuffer((long)xobject.Width * xobject.Height * 4, limits); // fail before decoding anything
        }

        RasterImage image = xobject.ToRasterImage(limits);
        if (image.Format == PixelFormat.Rgba32)
        {
            return image;
        }

        CheckBuffer((long)image.Width * image.Height * 4, limits);
        return image.ConvertTo(PixelFormat.Rgba32);
    }

    /// <summary>Paints <paramref name="image"/> (nearest neighbour, alpha-blended) through the draw's matrix and clip.</summary>
    private static void Paint(
        RasterImage canvas,
        RasterImage image,
        ImageDraw draw,
        Matrix inverse,
        PdfRectangle box,
        double scale,
        ref long paintedPixels,
        long maxPaintedPixels)
    {
        ForEachCoveredPixel(canvas, image, draw, inverse, box, scale, ref paintedPixels, maxPaintedPixels, (row, x, source) =>
        {
            int alpha = source[3];
            int d = x * 3;
            for (int c = 0; c < 3; c++)
            {
                row[d + c] = (byte)(((source[c] * alpha) + (row[d + c] * (255 - alpha)) + 127) / 255);
            }
        });
    }

    /// <summary>
    /// Paints a stencil mask: samples decoded as black (the painted ones) take the current fill color, every other
    /// sample leaves the canvas untouched.
    /// </summary>
    private static void PaintStencil(
        RasterImage canvas,
        RasterImage mask,
        ImageDraw draw,
        Matrix inverse,
        PdfRectangle box,
        double scale,
        ref long paintedPixels,
        long maxPaintedPixels)
    {
        RgbColor fill = draw.Fill;
        ForEachCoveredPixel(canvas, mask, draw, inverse, box, scale, ref paintedPixels, maxPaintedPixels, (row, x, source) =>
        {
            if (source[0] < 128)
            {
                int d = x * 3;
                row[d] = fill.R;
                row[d + 1] = fill.G;
                row[d + 2] = fill.B;
            }
        });
    }

    private delegate void PixelAction(Span<byte> canvasRow, int x, ReadOnlySpan<byte> sourcePixel);

    /// <summary>
    /// Calls <paramref name="action"/> for every canvas pixel whose centre lies inside the transformed unit square and
    /// inside the draw's clip, with the nearest RGBA source pixel.
    /// </summary>
    private static void ForEachCoveredPixel(
        RasterImage canvas,
        RasterImage image,
        ImageDraw draw,
        Matrix inverse,
        PdfRectangle box,
        double scale,
        ref long paintedPixels,
        long maxPaintedPixels,
        PixelAction action)
    {
        // Device-space bounding box of the transformed unit square, clipped to the canvas and the clip rectangle.
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach ((double u, double v) in (ReadOnlySpan<(double, double)>)[(0, 0), (1, 0), (0, 1), (1, 1)])
        {
            (double px, double py) = draw.Matrix.Apply(u, v);
            double dx = (px - box.Left) * scale;
            double dy = (box.Top - py) * scale;
            minX = Math.Min(minX, dx);
            maxX = Math.Max(maxX, dx);
            minY = Math.Min(minY, dy);
            maxY = Math.Max(maxY, dy);
        }

        if (draw.Clip is { } clip)
        {
            minX = Math.Max(minX, (clip.MinX - box.Left) * scale);
            maxX = Math.Min(maxX, (clip.MaxX - box.Left) * scale);
            minY = Math.Max(minY, (box.Top - clip.MaxY) * scale);
            maxY = Math.Min(maxY, (box.Top - clip.MinY) * scale);
        }

        if (!double.IsFinite(minX) || !double.IsFinite(maxX) || !double.IsFinite(minY) || !double.IsFinite(maxY) || minX >= maxX || minY >= maxY)
        {
            return;
        }

        int x0 = (int)Math.Clamp(Math.Floor(minX), 0, canvas.Width);
        int x1 = (int)Math.Clamp(Math.Ceiling(maxX), 0, canvas.Width);
        int y0 = (int)Math.Clamp(Math.Floor(minY), 0, canvas.Height);
        int y1 = (int)Math.Clamp(Math.Ceiling(maxY), 0, canvas.Height);

        long area = (long)(x1 - x0) * (y1 - y0);
        paintedPixels += area;
        if (paintedPixels > maxPaintedPixels)
        {
            throw new ImageCodecException($"PDF: cumulative page render area exceeds the {maxPaintedPixels} pixel work budget");
        }

        for (int y = y0; y < y1; y++)
        {
            Span<byte> row = canvas.GetRowSpan(y);
            double pdfY = box.Top - ((y + 0.5) / scale);
            if (draw.Clip is { } rowClip && (pdfY < rowClip.MinY || pdfY >= rowClip.MaxY))
            {
                continue;
            }

            for (int x = x0; x < x1; x++)
            {
                double pdfX = box.Left + ((x + 0.5) / scale);
                if (draw.Clip is { } columnClip && (pdfX < columnClip.MinX || pdfX >= columnClip.MaxX))
                {
                    continue;
                }

                (double u, double v) = inverse.Apply(pdfX, pdfY);
                if (u is < 0 or >= 1 || v is < 0 or >= 1)
                {
                    continue;
                }

                // Image row 0 is the top of the unit square (v = 1).
                int sx = Math.Min((int)(u * image.Width), image.Width - 1);
                int sy = Math.Min((int)((1 - v) * image.Height), image.Height - 1);
                action(row, x, image.GetReadOnlyRowSpan(sy).Slice(sx * 4, 4));
            }
        }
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
            throw new ImageCodecException($"PDF: rotated page size {width}x{height} exceeds the {limits.MaxWidth}x{limits.MaxHeight} limit");
        }

        // Packed formats can grow when rotated (an 8x1 Mono1 image is 1 byte, its 1x8 rotation 8 bytes).
        CheckBuffer((long)image.Format.CalculateStride(width) * height, limits);

        var result = new RasterImage(width, height, image.Format, swap ? image.DpiY : image.DpiX, swap ? image.DpiX : image.DpiY);
        for (int y = 0; y < image.Height; y++)
        {
            for (int x = 0; x < image.Width; x++)
            {
                (int tx, int ty) = turns switch
                {
                    1 => (image.Height - 1 - y, x),
                    2 => (image.Width - 1 - x, image.Height - 1 - y),
                    _ => (y, image.Width - 1 - x),
                };
                result.SetPixel(tx, ty, image.GetPixel(x, y));
            }
        }

        return result;
    }

    /// <summary>
    /// Scans the page content for the operators this renderer understands and returns each image drawn with the
    /// graphics state in effect. Malformed syntax ends the scan (what was found before is still rendered); exceeding a
    /// work limit throws.
    /// </summary>
    /// <exception cref="ImageCodecException">
    /// The content cannot be decoded within its budget, draws more than 4096 images, or nests <c>q</c> too deeply.
    /// </exception>
    private static List<ImageDraw> CollectImageDraws(PdfPage page)
    {
        var draws = new List<ImageDraw>();
        IReadOnlyList<PdfImageXObject> images = page.GetImageXObjects();
        if (images.Count == 0)
        {
            return draws;
        }

        var byName = new Dictionary<string, PdfImageXObject>(StringComparer.Ordinal);
        foreach (PdfImageXObject image in images)
        {
            byName.TryAdd(image.Name, image);
        }

        byte[] content;
        try
        {
            content = page.GetDecodedContentBytes(page.Document.MaxDecodedStreamBytes);
        }
        catch (PdfParseException)
        {
            return draws;
        }
        catch (PdfFilterException ex)
        {
            throw new ImageCodecException($"PDF: the content of page {page.Index + 1} cannot be decoded: {ex.Message}", ex);
        }

        var scanner = new ContentScanner(byName, draws);
        try
        {
            scanner.Run(new PdfLexer(content));
        }
        catch (PdfParseException)
        {
            // Best effort: keep the images found before the malformed content.
        }

        return draws;
    }

    private static void CheckBuffer(long bytes, ImageDecodeLimits limits)
    {
        if (bytes > limits.MaxPixelBufferBytes || bytes > Array.MaxLength)
        {
            throw new ImageCodecException($"PDF: rendered page buffer of {bytes} bytes exceeds the {limits.MaxPixelBufferBytes} byte limit");
        }
    }

    /// <summary>Follows the graphics state through a content stream and records image draws.</summary>
    private sealed class ContentScanner(Dictionary<string, PdfImageXObject> byName, List<ImageDraw> draws)
    {
        private readonly Stack<GraphicsState> _stack = new();
        private readonly double[] _operands = new double[MaxOperands]; // only the operands of the current operator
        private int _operandCount;
        private string? _lastName;
        private GraphicsState _state = new(Matrix.Identity, null, new RgbColor(0, 0, 0));
        private Rect? _path; // bounding box of the current path, in page space
        private bool _clipPending;
        private bool _inInlineImage;

        public void Run(PdfLexer lexer)
        {
            while (true)
            {
                PdfToken token = lexer.NextToken();
                switch (token.Kind)
                {
                    case PdfTokenKind.EndOfInput:
                        return;
                    case PdfTokenKind.Integer:
                        PushOperand(token.IntegerValue);
                        continue;
                    case PdfTokenKind.Real:
                        PushOperand(token.RealValue);
                        continue;
                    case PdfTokenKind.Name:
                        _lastName = Encoding.Latin1.GetString(token.Bytes);
                        _operandCount = 0;
                        continue;
                    case PdfTokenKind.Keyword:
                        Execute(token, lexer);
                        _operandCount = 0;
                        _lastName = null;
                        continue;
                    default:
                        _operandCount = 0;
                        _lastName = null;
                        continue;
                }
            }
        }

        /// <summary>Keeps at most the last <see cref="MaxOperands"/> numbers (no operator handled here takes more).</summary>
        private void PushOperand(double value)
        {
            if (_operandCount == MaxOperands)
            {
                Array.Copy(_operands, 1, _operands, 0, MaxOperands - 1);
                _operandCount--;
            }

            _operands[_operandCount++] = value;
        }

        private ReadOnlySpan<double> Operands(int count) =>
            _operandCount >= count ? _operands.AsSpan(_operandCount - count, count) : [];

        private void Execute(PdfToken token, PdfLexer lexer)
        {
            ReadOnlySpan<byte> op = token.Raw.Span;
            if (op.SequenceEqual("q"u8))
            {
                if (_stack.Count >= MaxGraphicsStateDepth)
                {
                    throw new ImageCodecException($"PDF: graphics state nesting (q) exceeds the limit of {MaxGraphicsStateDepth}");
                }

                _stack.Push(_state);
            }
            else if (op.SequenceEqual("Q"u8))
            {
                if (_stack.Count > 0)
                {
                    _state = _stack.Pop(); // an unbalanced Q is ignored
                }
            }
            else if (op.SequenceEqual("cm"u8))
            {
                if (Operands(6) is { Length: 6 } m)
                {
                    _state = _state with { Ctm = new Matrix(m[0], m[1], m[2], m[3], m[4], m[5]).Multiply(_state.Ctm) };
                }
            }
            else if (op.SequenceEqual("Do"u8))
            {
                if (_lastName is not null && byName.TryGetValue(_lastName, out PdfImageXObject? xobject))
                {
                    if (draws.Count >= MaxImageDraws)
                    {
                        throw new ImageCodecException($"PDF: the page draws more than {MaxImageDraws} images");
                    }

                    draws.Add(new ImageDraw(xobject, _state.Ctm, _state.Clip, _state.Fill));
                }
            }
            else if (!ExecutePathOrColor(op))
            {
                ExecuteInlineImage(op, lexer);
            }
        }

        private void ExecuteInlineImage(ReadOnlySpan<byte> op, PdfLexer lexer)
        {
            if (op.SequenceEqual("BI"u8))
            {
                _inInlineImage = true;
            }
            else if (op.SequenceEqual("ID"u8) && _inInlineImage)
            {
                SkipInlineImageData(lexer);
                _inInlineImage = false;
            }
        }

        /// <summary>Handles path construction, clipping, path painting and fill color operators.</summary>
        private bool ExecutePathOrColor(ReadOnlySpan<byte> op)
        {
            switch (op)
            {
                case [(byte)'r', (byte)'e']:
                    if (Operands(4) is { Length: 4 } r)
                    {
                        AddPoint(r[0], r[1]);
                        AddPoint(r[0] + r[2], r[1]);
                        AddPoint(r[0], r[1] + r[3]);
                        AddPoint(r[0] + r[2], r[1] + r[3]);
                    }

                    return true;
                case [(byte)'m'] or [(byte)'l']:
                    AddPoints(2);
                    return true;
                case [(byte)'c']:
                    AddPoints(6);
                    return true;
                case [(byte)'v'] or [(byte)'y']:
                    AddPoints(4);
                    return true;
                case [(byte)'h']:
                    return true;
                case [(byte)'W'] or [(byte)'W', (byte)'*']:
                    _clipPending = true;
                    return true;
                case [(byte)'n'] or [(byte)'f'] or [(byte)'F'] or [(byte)'f', (byte)'*'] or [(byte)'S'] or [(byte)'s']
                    or [(byte)'B'] or [(byte)'B', (byte)'*'] or [(byte)'b'] or [(byte)'b', (byte)'*']:
                    EndPath();
                    return true;
                case [(byte)'g']:
                    if (Operands(1) is { Length: 1 } g)
                    {
                        byte gray = ToByte(g[0]);
                        _state = _state with { Fill = new RgbColor(gray, gray, gray) };
                    }

                    return true;
                case [(byte)'r', (byte)'g']:
                    if (Operands(3) is { Length: 3 } rgb)
                    {
                        _state = _state with { Fill = new RgbColor(ToByte(rgb[0]), ToByte(rgb[1]), ToByte(rgb[2])) };
                    }

                    return true;
                case [(byte)'k']:
                    if (Operands(4) is { Length: 4 } cmyk)
                    {
                        double k = 1 - Math.Clamp(cmyk[3], 0, 1);
                        _state = _state with
                        {
                            Fill = new RgbColor(
                                ToByte((1 - Math.Clamp(cmyk[0], 0, 1)) * k),
                                ToByte((1 - Math.Clamp(cmyk[1], 0, 1)) * k),
                                ToByte((1 - Math.Clamp(cmyk[2], 0, 1)) * k)),
                        };
                    }

                    return true;
                default:
                    return false;
            }
        }

        private void AddPoints(int count)
        {
            ReadOnlySpan<double> points = Operands(count);
            for (int i = 0; i + 1 < points.Length; i += 2)
            {
                AddPoint(points[i], points[i + 1]);
            }
        }

        private void AddPoint(double x, double y)
        {
            (double px, double py) = _state.Ctm.Apply(x, y);
            if (!double.IsFinite(px) || !double.IsFinite(py))
            {
                return;
            }

            _path = _path is { } p
                ? new Rect(Math.Min(p.MinX, px), Math.Min(p.MinY, py), Math.Max(p.MaxX, px), Math.Max(p.MaxY, py))
                : new Rect(px, py, px, py);
        }

        /// <summary>Ends the current path; a pending <c>W</c>/<c>W*</c> intersects the clip with the path's bounds.</summary>
        private void EndPath()
        {
            if (_clipPending)
            {
                Rect path = _path ?? new Rect(0, 0, 0, 0); // clipping to an empty path hides everything
                _state = _state with { Clip = _state.Clip is { } clip ? clip.Intersect(path) : path };
            }

            _path = null;
            _clipPending = false;
        }

        /// <summary>Moves the lexer past inline image data, to just after the <c>EI</c> that ends it.</summary>
        private static void SkipInlineImageData(PdfLexer lexer)
        {
            ReadOnlySpan<byte> data = lexer.Data.Span;
            int pos = lexer.Position + 1; // a single whitespace byte follows ID
            for (int i = pos; i + 1 < data.Length; i++)
            {
                // EI must be a whole token: preceded by whitespace and followed by whitespace, a delimiter or the end.
                bool before = PdfLexer.IsWhitespace(data[i - 1]);
                bool after = i + 2 >= data.Length || !PdfLexer.IsRegular(data[i + 2]);
                if (data[i] == (byte)'E' && data[i + 1] == (byte)'I' && before && after)
                {
                    lexer.Position = i + 2;
                    return;
                }
            }

            lexer.Position = data.Length;
        }

        private static byte ToByte(double unit) => (byte)Math.Round(Math.Clamp(unit, 0, 1) * 255);
    }

    private readonly record struct ImageDraw(PdfImageXObject Image, Matrix Matrix, Rect? Clip, RgbColor Fill);

    private readonly record struct GraphicsState(Matrix Ctm, Rect? Clip, RgbColor Fill);

    private readonly record struct RgbColor(byte R, byte G, byte B);

    /// <summary>An axis-aligned rectangle in page space.</summary>
    private readonly record struct Rect(double MinX, double MinY, double MaxX, double MaxY)
    {
        public Rect Intersect(Rect other)
        {
            double minX = Math.Max(MinX, other.MinX);
            double minY = Math.Max(MinY, other.MinY);
            return new Rect(minX, minY, Math.Max(minX, Math.Min(MaxX, other.MaxX)), Math.Max(minY, Math.Min(MaxY, other.MaxY)));
        }
    }

    /// <summary>A PDF transformation matrix <c>[a b c d e f]</c> (§8.3.4).</summary>
    private readonly record struct Matrix(double A, double B, double C, double D, double E, double F)
    {
        public static Matrix Identity { get; } = new(1, 0, 0, 1, 0, 0);

        /// <summary>Returns <c>this × other</c> (apply this first, then <paramref name="other"/>).</summary>
        public Matrix Multiply(Matrix other) => new(
            (A * other.A) + (B * other.C),
            (A * other.B) + (B * other.D),
            (C * other.A) + (D * other.C),
            (C * other.B) + (D * other.D),
            (E * other.A) + (F * other.C) + other.E,
            (E * other.B) + (F * other.D) + other.F);

        public (double X, double Y) Apply(double x, double y) => ((A * x) + (C * y) + E, (B * x) + (D * y) + F);

        public bool TryInvert(out Matrix inverse)
        {
            double det = (A * D) - (B * C);
            if (Math.Abs(det) < 1e-12 || !double.IsFinite(det))
            {
                inverse = Identity;
                return false;
            }

            inverse = new Matrix(
                D / det,
                -B / det,
                -C / det,
                A / det,
                ((C * F) - (D * E)) / det,
                ((B * E) - (A * F)) / det);
            return true;
        }
    }
}
