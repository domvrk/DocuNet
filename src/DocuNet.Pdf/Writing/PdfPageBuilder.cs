using System.Globalization;
using System.Text;
using DocuNet.Core.Imaging;

namespace DocuNet.Pdf.Writing;

/// <summary>
/// Draws text, lines, rectangles and images on one page of a <see cref="PdfDocumentBuilder"/> (see
/// <see cref="PdfDocumentBuilder.AddPage"/>). Every method returns the builder (except <see cref="DrawParagraph"/>,
/// which returns where the paragraph ended) so calls can be chained.
/// </summary>
/// <remarks>
/// <para>
/// <b>Coordinates</b> are PDF points (1/72 inch) with the origin at the <b>bottom-left</b> corner of the page and
/// <c>y</c> growing upwards, exactly like <see cref="PdfRectangle"/> and <see cref="PdfPage.MediaBox"/>. A point
/// 1 inch from the left and 1 inch from the top of a page is therefore <c>(72, Size.Height - 72)</c>.
/// <see cref="DrawParagraph"/> and <see cref="PdfDocumentBuilder.AddTextPage"/> handle the top-to-bottom flow of
/// text for you, so ordinary text pages need no coordinate math.
/// </para>
/// <para>
/// Text uses the <see cref="PdfStandardFont"/> fonts (Helvetica by default), which every PDF viewer provides: no font
/// files are embedded and no system fonts are needed on Linux, Windows or macOS. Text is measured with the fonts'
/// built-in metrics (<see cref="PdfStandardFontMetrics.MeasureText"/>).
/// </para>
/// <para>
/// Colors default to opaque black. A color with alpha below 255 is drawn semi-transparently through an
/// <c>/ExtGState</c> (<c>/ca</c> for fills and text, <c>/CA</c> for strokes); identical states are shared by every
/// page of the document. All numbers are written with the invariant culture, so the output does not depend on the
/// current locale.
/// </para>
/// <para>
/// Every drawing method validates all of its arguments and formats all of its operators before it changes the page,
/// so a method that throws leaves the content stream and resources exactly as they were (no unbalanced <c>q</c>/<c>Q</c>
/// and no unused fonts or graphics states). Sizes, widths and font sizes must be 0 (where allowed) or at least
/// <see cref="PdfPageSize.MinimumDimension"/>, so they are never written as <c>0</c> by accident.
/// </para>
/// </remarks>
public sealed class PdfPageBuilder
{
    /// <summary>The default line height of <see cref="DrawText"/>, as a multiple of the font size.</summary>
    public const double DefaultTextLineHeight = 1.2;

    /// <summary>The default line height of <see cref="DrawParagraph"/>, as a multiple of the font size.</summary>
    public const double DefaultParagraphLineHeight = 1.25;

    private readonly StringBuilder _content = new();
    private readonly SortedSet<PdfStandardFont> _fonts = [];
    private readonly SortedDictionary<string, AlphaState> _extGStates = new(StringComparer.Ordinal);
    private readonly List<(string Name, PdfDocumentBuilder.ImageEntry Image)> _images = [];
    private readonly PdfDocumentBuilder.ImageEntryCache _imageCache;
    private bool _completed;

    /// <param name="size">The page size.</param>
    /// <param name="imageCache">The images already drawn in the document this page belongs to (null for a page of its own).</param>
    internal PdfPageBuilder(PdfPageSize size, PdfDocumentBuilder.ImageEntryCache? imageCache = null)
    {
        Size = size;
        _imageCache = imageCache ?? new PdfDocumentBuilder.ImageEntryCache();
    }

    /// <summary>The page size; its <see cref="PdfPageSize.Width"/> and <see cref="PdfPageSize.Height"/> bound the drawing area.</summary>
    public PdfPageSize Size { get; }

    /// <summary>The page width in points.</summary>
    public double Width => Size.Width;

    /// <summary>The page height in points.</summary>
    public double Height => Size.Height;

    /// <summary>The width of <paramref name="text"/> in points (see <see cref="PdfStandardFontMetrics.MeasureText"/>).</summary>
    public static double MeasureText(string text, double fontSize = 12, PdfStandardFont font = PdfStandardFont.Helvetica) =>
        PdfStandardFontMetrics.MeasureText(text, fontSize, font);

    /// <summary>
    /// Draws <paramref name="text"/> with its first baseline starting at (<paramref name="x"/>, <paramref name="y"/>).
    /// Line breaks (<c>\n</c>, <c>\r\n</c> or <c>\r</c>) start a new line <c>1.2 × fontSize</c> lower; the text is not
    /// wrapped (use <see cref="DrawParagraph"/> for that).
    /// </summary>
    /// <param name="text">The text. Characters the font cannot show are drawn as <c>?</c>.</param>
    /// <param name="x">The left edge of the text, in points from the left of the page.</param>
    /// <param name="y">The baseline of the first line, in points from the bottom of the page.</param>
    /// <param name="fontSize">The font size in points.</param>
    /// <param name="font">The font (default Helvetica).</param>
    /// <param name="color">The text color (default opaque black).</param>
    /// <exception cref="ArgumentOutOfRangeException">A coordinate is not finite, or the font size is not finite and at least <see cref="PdfPageSize.MinimumDimension"/>.</exception>
    public PdfPageBuilder DrawText(
        string text, double x, double y, double fontSize = 12, PdfStandardFont font = PdfStandardFont.Helvetica, RgbaColor? color = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        EnsureOpen();
        ValidateCoordinate(x, nameof(x));
        ValidateCoordinate(y, nameof(y));
        PdfStandardFontMetrics.ValidateFontSize(fontSize, nameof(fontSize));
        PdfStandardFontMetrics.EnsureDefined(font);

        WriteTextLines(SplitLines(text), x, y, fontSize, fontSize * DefaultTextLineHeight, font, color ?? RgbaColor.Black);
        return this;
    }

    /// <summary>
    /// Draws <paramref name="text"/> word-wrapped to <paramref name="maxWidth"/>, flowing downwards from
    /// <paramref name="topY"/>, and returns the <c>y</c> just below the paragraph (pass it as the next paragraph's
    /// <paramref name="topY"/> to continue the flow).
    /// </summary>
    /// <remarks>
    /// The first baseline is <c>fontSize</c> below <paramref name="topY"/>, and each further line is
    /// <c>fontSize × lineHeightMultiplier</c> lower; the returned value is <c>topY - lines × lineHeight</c>. Explicit
    /// line breaks are kept (an empty line leaves a blank line), runs of spaces between words collapse to one, and a
    /// single word wider than <paramref name="maxWidth"/> is broken across lines. Text below the bottom of the page
    /// is clipped by the viewer; check the returned value to start a new page.
    /// </remarks>
    /// <param name="text">The paragraph text.</param>
    /// <param name="x">The left edge of the paragraph, in points from the left of the page.</param>
    /// <param name="topY">The top of the paragraph, in points from the bottom of the page.</param>
    /// <param name="maxWidth">The widest a line may be, in points.</param>
    /// <param name="fontSize">The font size in points.</param>
    /// <param name="font">The font (default Helvetica).</param>
    /// <param name="color">The text color (default opaque black).</param>
    /// <param name="lineHeightMultiplier">The distance between baselines as a multiple of the font size (default 1.25).</param>
    /// <returns>The <c>y</c> coordinate of the bottom of the paragraph's last line.</returns>
    /// <exception cref="ArgumentOutOfRangeException">An argument is not finite or out of range.</exception>
    public double DrawParagraph(
        string text,
        double x,
        double topY,
        double maxWidth,
        double fontSize = 12,
        PdfStandardFont font = PdfStandardFont.Helvetica,
        RgbaColor? color = null,
        double lineHeightMultiplier = DefaultParagraphLineHeight)
    {
        ArgumentNullException.ThrowIfNull(text);
        EnsureOpen();
        ValidateCoordinate(x, nameof(x));
        ValidateCoordinate(topY, nameof(topY));
        ValidateSize(maxWidth, nameof(maxWidth));
        PdfStandardFontMetrics.ValidateFontSize(fontSize, nameof(fontSize));
        PdfStandardFontMetrics.EnsureDefined(font);
        ValidatePositive(lineHeightMultiplier, nameof(lineHeightMultiplier));
        double lineHeight = fontSize * lineHeightMultiplier;
        ValidateLineHeight(lineHeight, nameof(lineHeightMultiplier));
        double firstBaseline = topY - fontSize;
        ValidateCoordinate(firstBaseline, nameof(topY));

        List<string> lines = WrapText(text, maxWidth, fontSize, font);
        double endY = topY - (lines.Count * lineHeight);
        ValidateCoordinate(endY, nameof(lineHeightMultiplier));
        WriteTextLines(lines, x, firstBaseline, fontSize, lineHeight, font, color ?? RgbaColor.Black);
        return endY;
    }

    /// <summary>Draws a straight line from (<paramref name="x1"/>, <paramref name="y1"/>) to (<paramref name="x2"/>, <paramref name="y2"/>).</summary>
    /// <param name="x1">Start x, in points.</param>
    /// <param name="y1">Start y, in points from the bottom of the page.</param>
    /// <param name="x2">End x, in points.</param>
    /// <param name="y2">End y, in points from the bottom of the page.</param>
    /// <param name="lineWidth">The line width in points: 0 (the thinnest visible line) or at least <see cref="PdfPageSize.MinimumDimension"/>.</param>
    /// <param name="color">The line color (default opaque black).</param>
    /// <exception cref="ArgumentOutOfRangeException">A coordinate is not finite, or the width is not 0 or a finite number of at least <see cref="PdfPageSize.MinimumDimension"/>.</exception>
    public PdfPageBuilder DrawLine(double x1, double y1, double x2, double y2, double lineWidth = 1, RgbaColor? color = null)
    {
        EnsureOpen();
        ValidateCoordinate(x1, nameof(x1));
        ValidateCoordinate(y1, nameof(y1));
        ValidateCoordinate(x2, nameof(x2));
        ValidateCoordinate(y2, nameof(y2));
        ValidateZeroOrSize(lineWidth, nameof(lineWidth));

        RgbaColor stroke = color ?? RgbaColor.Black;
        var ops = new Operators();
        ops.Add("q");
        ops.AddAlpha(fill: null, stroke: stroke.A);
        ops.Add($"{N(lineWidth)} w {Rgb(stroke)} RG");
        ops.Add($"{N(x1)} {N(y1)} m {N(x2)} {N(y2)} l S");
        ops.Add("Q");
        Commit(ops);
        return this;
    }

    /// <summary>
    /// Draws a rectangle whose bottom-left corner is (<paramref name="x"/>, <paramref name="y"/>): filled with
    /// <paramref name="fillColor"/>, outlined with <paramref name="strokeColor"/>, or both. With neither color the
    /// rectangle is outlined in black.
    /// </summary>
    /// <param name="x">The left edge, in points.</param>
    /// <param name="y">The bottom edge, in points from the bottom of the page.</param>
    /// <param name="width">The width in points (0, or at least <see cref="PdfPageSize.MinimumDimension"/>).</param>
    /// <param name="height">The height in points (0, or at least <see cref="PdfPageSize.MinimumDimension"/>).</param>
    /// <param name="fillColor">The fill color, or null for no fill.</param>
    /// <param name="strokeColor">The outline color, or null for no outline.</param>
    /// <param name="strokeWidth">The outline width in points (0, or at least <see cref="PdfPageSize.MinimumDimension"/>).</param>
    /// <exception cref="ArgumentOutOfRangeException">An argument is not finite, or a size or width is negative or between 0 and <see cref="PdfPageSize.MinimumDimension"/>.</exception>
    public PdfPageBuilder DrawRectangle(
        double x, double y, double width, double height, RgbaColor? fillColor = null, RgbaColor? strokeColor = null, double strokeWidth = 1)
    {
        EnsureOpen();
        ValidateCoordinate(x, nameof(x));
        ValidateCoordinate(y, nameof(y));
        ValidateZeroOrSize(width, nameof(width));
        ValidateZeroOrSize(height, nameof(height));
        ValidateZeroOrSize(strokeWidth, nameof(strokeWidth));

        if (fillColor is null && strokeColor is null)
        {
            strokeColor = RgbaColor.Black;
        }

        var ops = new Operators();
        ops.Add("q");
        ops.AddAlpha(fillColor?.A, strokeColor?.A);
        if (fillColor is { } fill)
        {
            ops.Add($"{Rgb(fill)} rg");
        }

        if (strokeColor is { } stroke)
        {
            ops.Add($"{N(strokeWidth)} w {Rgb(stroke)} RG");
        }

        string paint = (fillColor, strokeColor) switch
        {
            (not null, not null) => "B",
            (not null, null) => "f",
            _ => "S",
        };
        ops.Add($"{N(x)} {N(y)} {N(width)} {N(height)} re {paint}");
        ops.Add("Q");
        Commit(ops);
        return this;
    }

    /// <summary>
    /// Draws <paramref name="image"/> stretched to the rectangle whose bottom-left corner is
    /// (<paramref name="x"/>, <paramref name="y"/>). The image is embedded like <see cref="PdfDocumentBuilder.AddImagePage"/>
    /// does: <c>Rgba32</c> alpha becomes an <c>/SMask</c> and a matching ICC profile an <c>/ICCBased</c> color space
    /// (each distinct profile embedded once per document). Drawing the same <see cref="RasterImage"/> again, on this or
    /// another page of the document, embeds it only once. Its pixels are drawn as stored: call
    /// <see cref="RasterImage.AutoOrient"/> first for an image with an EXIF orientation.
    /// </summary>
    /// <param name="image">The image; it is encoded now, so later changes to it do not affect the page.</param>
    /// <param name="x">The left edge, in points.</param>
    /// <param name="y">The bottom edge, in points from the bottom of the page.</param>
    /// <param name="width">The drawn width in points (at least <see cref="PdfPageSize.MinimumDimension"/>).</param>
    /// <param name="height">The drawn height in points (at least <see cref="PdfPageSize.MinimumDimension"/>).</param>
    /// <param name="options">How to compress the image (default lossless Flate).</param>
    /// <exception cref="ArgumentOutOfRangeException">A coordinate is not finite, a size is below <see cref="PdfPageSize.MinimumDimension"/>, or the JPEG quality is outside 1..100.</exception>
    public PdfPageBuilder DrawImage(RasterImage image, double x, double y, double width, double height, PdfImageEncodingOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        EnsureOpen();
        ValidateCoordinate(x, nameof(x));
        ValidateCoordinate(y, nameof(y));
        ValidateSize(width, nameof(width));
        ValidateSize(height, nameof(height));

        return DrawImageEntry(_imageCache.GetOrEncode(image, options), x, y, width, height);
    }

    /// <summary>
    /// Draws an already encoded image (see <see cref="PdfDocumentBuilder.EncodeImage"/>). The same entry drawn several
    /// times on a page shares one resource name, and the document writes each entry once.
    /// </summary>
    internal PdfPageBuilder DrawImageEntry(PdfDocumentBuilder.ImageEntry entry, double x, double y, double width, double height)
    {
        EnsureOpen();
        ValidateCoordinate(x, nameof(x));
        ValidateCoordinate(y, nameof(y));
        ValidateSize(width, nameof(width));
        ValidateSize(height, nameof(height));

        (string Name, PdfDocumentBuilder.ImageEntry Image)? existing = null;
        foreach ((string Name, PdfDocumentBuilder.ImageEntry Image) image in _images)
        {
            if (ReferenceEquals(image.Image, entry))
            {
                existing = image;
                break;
            }
        }

        string name = existing?.Name ?? string.Create(CultureInfo.InvariantCulture, $"Im{_images.Count + 1}");
        var ops = new Operators();
        ops.Add($"q {N(width)} 0 0 {N(height)} {N(x)} {N(y)} cm /{name} Do Q");
        Commit(ops, image: existing is null ? (name, entry) : null);
        return this;
    }

    /// <summary>Draws a circle centred on (<paramref name="centerX"/>, <paramref name="centerY"/>): filled, or stroked as a ring.</summary>
    internal PdfPageBuilder DrawEllipse(double centerX, double centerY, double radius, RgbaColor color, bool filled)
    {
        EnsureOpen();
        ValidateCoordinate(centerX, nameof(centerX));
        ValidateCoordinate(centerY, nameof(centerY));
        ValidateSize(radius, nameof(radius));

        // Four cubic Bézier arcs; k is the standard control-point distance for a quarter circle.
        const double Kappa = 0.5522847498;
        double k = radius * Kappa;
        double r = filled ? radius : radius * 0.85;
        k = filled ? k : r * Kappa;
        double x0 = centerX - r;
        double x1 = centerX + r;
        double y0 = centerY - r;
        double y1 = centerY + r;
        var ops = new Operators();
        ops.Add("q");
        ops.AddAlpha(filled ? color.A : null, filled ? null : color.A);
        ops.Add(filled ? $"{Rgb(color)} rg" : $"{N(radius * 0.3)} w {Rgb(color)} RG");
        ops.Add($"{N(x1)} {N(centerY)} m");
        ops.Add($"{N(x1)} {N(centerY + k)} {N(centerX + k)} {N(y1)} {N(centerX)} {N(y1)} c");
        ops.Add($"{N(centerX - k)} {N(y1)} {N(x0)} {N(centerY + k)} {N(x0)} {N(centerY)} c");
        ops.Add($"{N(x0)} {N(centerY - k)} {N(centerX - k)} {N(y0)} {N(centerX)} {N(y0)} c");
        ops.Add($"{N(centerX + k)} {N(y0)} {N(x1)} {N(centerY - k)} {N(x1)} {N(centerY)} c");
        ops.Add(filled ? "f" : "s");
        ops.Add("Q");
        Commit(ops);
        return this;
    }

    /// <summary>Closes the page builder: no further drawing is allowed (safe to call more than once).</summary>
    internal void Close() => _completed = true;

    /// <summary>Closes the page builder and returns the finished page.</summary>
    internal PdfDocumentBuilder.DrawnPage Complete()
    {
        Close();
        return new PdfDocumentBuilder.DrawnPage(
            Size,
            Encoding.ASCII.GetBytes(_content.ToString()),
            [.. _fonts],
            [.. _extGStates.Select(kv => (kv.Key, kv.Value))],
            [.. _images]);
    }

    /// <summary>
    /// Wraps <paramref name="text"/> into lines no wider than <paramref name="maxWidth"/> (except that a single
    /// character wider than the limit still gets a line of its own).
    /// </summary>
    internal static List<string> WrapText(string text, double maxWidth, double fontSize, PdfStandardFont font)
    {
        var lines = new List<string>();
        double spaceWidth = PdfStandardFontMetrics.MeasureText(" ", fontSize, font);
        foreach (string paragraph in SplitLines(text))
        {
            string[] words = paragraph.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0)
            {
                lines.Add(string.Empty);
                continue;
            }

            var line = new StringBuilder();
            double lineWidth = 0;
            foreach (string word in words)
            {
                double wordWidth = PdfStandardFontMetrics.MeasureText(word, fontSize, font);
                if (line.Length > 0 && lineWidth + spaceWidth + wordWidth <= maxWidth)
                {
                    line.Append(' ').Append(word);
                    lineWidth += spaceWidth + wordWidth;
                    continue;
                }

                if (line.Length > 0)
                {
                    lines.Add(line.ToString());
                    line.Clear();
                }

                if (wordWidth <= maxWidth)
                {
                    line.Append(word);
                    lineWidth = wordWidth;
                    continue;
                }

                // A word wider than the line: break it between characters (never inside a surrogate pair).
                lineWidth = 0;
                foreach (Rune rune in word.EnumerateRunes())
                {
                    string piece = rune.ToString();
                    double pieceWidth = PdfStandardFontMetrics.MeasureText(piece, fontSize, font);
                    if (line.Length > 0 && lineWidth + pieceWidth > maxWidth)
                    {
                        lines.Add(line.ToString());
                        line.Clear();
                        lineWidth = 0;
                    }

                    line.Append(piece);
                    lineWidth += pieceWidth;
                }
            }

            lines.Add(line.ToString());
        }

        return lines;
    }

    /// <summary>
    /// Writes lines of text with the first baseline at (<paramref name="x"/>, <paramref name="y"/>). Every operand is
    /// validated and formatted before the page changes, so a failure leaves the content and resources untouched.
    /// </summary>
    internal void WriteTextLines(
        IReadOnlyList<string> lines, double x, double y, double fontSize, double lineHeight, PdfStandardFont font, RgbaColor color)
    {
        EnsureOpen();
        ValidateCoordinate(x, nameof(x));
        ValidateCoordinate(y, nameof(y));
        PdfStandardFontMetrics.ValidateFontSize(fontSize, nameof(fontSize));
        ValidateLineHeight(lineHeight, nameof(lineHeight));
        PdfStandardFontMetrics.EnsureDefined(font);
        if (lines.All(line => line.Length == 0))
        {
            return;
        }

        var ops = new Operators();
        ops.Add("q");
        ops.AddAlpha(color.A, stroke: null);
        ops.Add($"{Rgb(color)} rg");
        ops.Add($"BT /{FontResourceName(font)} {N(fontSize)} Tf {N(lineHeight)} TL {N(x)} {N(y)} Td");
        for (int i = 0; i < lines.Count; i++)
        {
            if (i > 0)
            {
                ops.Add("T*");
            }

            byte[] encoded = PdfStandardFontMetrics.Encode(font, lines[i]);
            if (encoded.Length > 0)
            {
                ops.Add(LiteralString(encoded) + " Tj");
            }
        }

        ops.Add("ET");
        ops.Add("Q");
        Commit(ops, font);
    }

    /// <summary>The page resource name of <paramref name="font"/> (<c>F1</c> for Helvetica ... <c>F14</c> for ZapfDingbats).</summary>
    internal static string FontResourceName(PdfStandardFont font) => string.Create(CultureInfo.InvariantCulture, $"F{(int)font + 1}");

    /// <summary>Writes a PDF literal string <c>(...)</c>, escaping <c>\</c>, parentheses, control and non-ASCII bytes (§7.3.4.2).</summary>
    internal static string LiteralString(ReadOnlySpan<byte> bytes)
    {
        var builder = new StringBuilder(bytes.Length + 2);
        builder.Append('(');
        foreach (byte b in bytes)
        {
            switch (b)
            {
                case (byte)'(' or (byte)')' or (byte)'\\':
                    builder.Append('\\').Append((char)b);
                    break;
                case (byte)'\n':
                    builder.Append("\\n");
                    break;
                case (byte)'\r':
                    builder.Append("\\r");
                    break;
                case (byte)'\t':
                    builder.Append("\\t");
                    break;
                case < 0x20 or > 0x7E:
                    builder.Append('\\')
                        .Append((char)('0' + ((b >> 6) & 7)))
                        .Append((char)('0' + ((b >> 3) & 7)))
                        .Append((char)('0' + (b & 7)));
                    break;
                default:
                    builder.Append((char)b);
                    break;
            }
        }

        return builder.Append(')').ToString();
    }

    private static string[] SplitLines(string text) => text.ReplaceLineEndings("\n").Split('\n');

    /// <summary>
    /// Adds a finished, fully formatted group of operators and the resources it uses to the page. Nothing here can
    /// fail on bad input, so a drawing call either changes the page completely or not at all.
    /// </summary>
    private void Commit(Operators ops, PdfStandardFont? font = null, (string Name, PdfDocumentBuilder.ImageEntry Image)? image = null)
    {
        if (font is { } usedFont)
        {
            _fonts.Add(usedFont);
        }

        if (ops.Alpha is { } alpha)
        {
            _extGStates[alpha.ResourceName] = alpha;
        }

        if (image is { } usedImage)
        {
            _images.Add(usedImage);
        }

        _content.Append(ops.Text);
    }

    private void EnsureOpen()
    {
        if (_completed)
        {
            throw new InvalidOperationException("The page has already been added to the document; draw inside the AddPage callback.");
        }
    }

    private static string Rgb(RgbaColor color) => $"{N(color.R / 255.0)} {N(color.G / 255.0)} {N(color.B / 255.0)}";

    private static string N(double value) => PdfWriter.FormatReal(value);

    private static void ValidateCoordinate(double value, string paramName)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(paramName, value, "Coordinates must be finite numbers.");
        }
    }

    /// <summary>A size that must be written as a non-zero number: finite and at least <see cref="PdfPageSize.MinimumDimension"/>.</summary>
    private static void ValidateSize(double value, string paramName)
    {
        if (!double.IsFinite(value) || value < PdfPageSize.MinimumDimension)
        {
            throw new ArgumentOutOfRangeException(paramName, value, "The value must be a finite number of at least 0.001 points.");
        }
    }

    /// <summary>A size where 0 is meaningful: exactly 0, or finite and at least <see cref="PdfPageSize.MinimumDimension"/>.</summary>
    private static void ValidateZeroOrSize(double value, string paramName)
    {
        if (!double.IsFinite(value) || value < 0 || (value > 0 && value < PdfPageSize.MinimumDimension))
        {
            throw new ArgumentOutOfRangeException(paramName, value, "The value must be 0 or a finite number of at least 0.001 points.");
        }
    }

    /// <summary>The distance between baselines (<c>TL</c>): finite and at least <see cref="PdfPageSize.MinimumDimension"/>.</summary>
    private static void ValidateLineHeight(double lineHeight, string paramName)
    {
        if (!double.IsFinite(lineHeight) || lineHeight < PdfPageSize.MinimumDimension)
        {
            throw new ArgumentOutOfRangeException(
                paramName, lineHeight, "The line height (font size × multiplier) must be a finite number of at least 0.001 points.");
        }
    }

    private static void ValidatePositive(double value, string paramName)
    {
        if (!double.IsFinite(value) || value <= 0)
        {
            throw new ArgumentOutOfRangeException(paramName, value, "The value must be a positive, finite number.");
        }
    }

    /// <summary>The operators of one drawing call, collected before any of them is added to the page.</summary>
    private sealed class Operators
    {
        public StringBuilder Text { get; } = new();

        /// <summary>The transparency state the operators select, if any.</summary>
        public AlphaState? Alpha { get; private set; }

        public void Add(string operators) => Text.Append(operators).Append('\n');

        /// <summary>Selects a constant-alpha <c>/ExtGState</c> when either alpha is below 255.</summary>
        public void AddAlpha(byte? fill, byte? stroke)
        {
            var state = new AlphaState(fill is < 255 ? fill : null, stroke is < 255 ? stroke : null);
            if (state.Fill is null && state.Stroke is null)
            {
                return;
            }

            Alpha = state;
            Add($"/{state.ResourceName} gs");
        }
    }

    /// <summary>A constant-alpha graphics state: fill (<c>/ca</c>) and stroke (<c>/CA</c>) opacity, null when opaque/unchanged.</summary>
    internal readonly record struct AlphaState(byte? Fill, byte? Stroke)
    {
        /// <summary>A deterministic resource name, e.g. <c>GSf80</c>, <c>GSs40</c> or <c>GSf80s40</c>.</summary>
        public string ResourceName =>
            "GS" + (Fill is { } f ? "f" + f.ToString("X2", CultureInfo.InvariantCulture) : string.Empty)
                 + (Stroke is { } s ? "s" + s.ToString("X2", CultureInfo.InvariantCulture) : string.Empty);
    }
}
