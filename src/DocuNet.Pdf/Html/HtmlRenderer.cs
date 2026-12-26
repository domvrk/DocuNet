using System.Globalization;
using System.Text;
using DocuNet.Core.Imaging;
using DocuNet.Pdf.Writing;

namespace DocuNet.Pdf.Html;

/// <summary>The pages produced from an HTML document, and its title.</summary>
internal sealed record HtmlRenderResult(IReadOnlyList<PdfDocumentBuilder.DrawnPage> Pages, string? Title);

/// <summary>
/// Runs the HTML-to-PDF pipeline: parse (<see cref="HtmlParser"/>), style (<see cref="StyleResolver"/>), build boxes
/// (<see cref="BoxBuilder"/>), lay out and paginate (<see cref="LayoutEngine"/>) and paint each page with
/// <see cref="PdfPageBuilder"/>.
/// </summary>
internal static class HtmlRenderer
{
    /// <summary>The largest page dimension accepted from <c>@page { size }</c> (200 inches, the PDF viewer limit).</summary>
    private const double MaxPageDimension = 14_400;

    /// <summary>The largest absolute coordinate or size (in points) a painted item may have.</summary>
    private const double MaxCoordinate = 1e9;

    /// <summary>Rectangle slices this thin (in points) at a page boundary are moved to the neighbouring page.</summary>
    private const double SliverHeight = 1.0;

    private static readonly Dictionary<string, PdfPageSize> NamedSizes = new(StringComparer.Ordinal)
    {
        ["a3"] = new PdfPageSize(841.89, 1190.55),
        ["a4"] = PdfPageSize.A4,
        ["a5"] = PdfPageSize.A5,
        ["b4"] = new PdfPageSize(708.66, 1000.63),
        ["b5"] = new PdfPageSize(498.9, 708.66),
        ["letter"] = PdfPageSize.Letter,
        ["legal"] = PdfPageSize.Legal,
        ["ledger"] = PdfPageSize.Tabloid,
        ["tabloid"] = PdfPageSize.Tabloid,
    };

    /// <summary>Converts <paramref name="html"/> to pages (the options must already be validated).</summary>
    /// <param name="html">The HTML text.</param>
    /// <param name="options">The validated options.</param>
    /// <param name="cancellationToken">Checked throughout parsing, styling, layout and painting.</param>
    /// <param name="checkUtf8Size">
    /// Whether to check the UTF-8 size of <paramref name="html"/> against <see cref="HtmlToPdfOptions.MaxHtmlBytes"/>:
    /// true for string input; false for stream input, whose raw byte count was already checked while reading.
    /// </param>
    /// <param name="onItemPainted">Optional internal test hook invoked after each display item is painted on a page.</param>
    /// <exception cref="HtmlToPdfException">A resource limit of <paramref name="options"/> is exceeded.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static HtmlRenderResult Render(
        string html,
        HtmlToPdfOptions options,
        CancellationToken cancellationToken = default,
        bool checkUtf8Size = true,
        Action? onItemPainted = null)
    {
        if (checkUtf8Size && (html.Length > options.MaxHtmlBytes || Encoding.UTF8.GetByteCount(html) > options.MaxHtmlBytes))
        {
            throw TooLarge(options.MaxHtmlBytes);
        }

        var budget = new HtmlConversionBudget(options, cancellationToken);
        budget.ThrowIfCancellationRequested();
        try
        {
            HtmlDocument document = HtmlParser.Parse(html, options.MaxDomDepth, options.MaxDomNodes, cancellationToken);
            var resolver = new StyleResolver(document, options, budget);
            PageSetup page = ResolvePage(resolver.PageDeclarations, options);
            BlockBox root = new BoxBuilder(resolver, new HtmlImageLoader(options, budget)).Build(document);

            var context = new LayoutContext(page.ContentHeight, options.MaxPages, cancellationToken);
            double bottom = new LayoutEngine(context).LayoutRoot(root, page.ContentWidth);
            List<PdfDocumentBuilder.DrawnPage> pages = Paint(context, bottom, page, options, onItemPainted);
            string? title = options.Title ?? CollapseWhitespace(document.Title);
            return new HtmlRenderResult(pages, string.IsNullOrEmpty(title) ? null : title);
        }
        catch (InsufficientExecutionStackException ex)
        {
            // Box building and layout recurse once per nesting level, checking the stack as they go: nesting that the
            // calling thread's stack cannot hold is a resource limit like MaxDomDepth, not a crash.
            throw new HtmlToPdfException(
                "The HTML nests elements too deeply for the stack of the calling thread; lower HtmlToPdfOptions.MaxDomDepth or convert on a thread with a larger stack.",
                ex);
        }
    }

    internal static HtmlToPdfException TooLarge(int maxBytes) => new(string.Create(
        CultureInfo.InvariantCulture, $"The HTML is larger than the limit of {maxBytes} bytes (HtmlToPdfOptions.MaxHtmlBytes)."));

    private static string? CollapseWhitespace(string? text) =>
        text is null ? null : string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    // ---- @page ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// The page size and margins: the options, overridden by valid <c>@page</c> <c>size</c> and <c>margin</c>
    /// declarations (<c>!important</c> declarations win over normal ones, then the last valid one wins).
    /// </summary>
    internal static PageSetup ResolvePage(IReadOnlyList<CssDeclaration> pageDeclarations, HtmlToPdfOptions options)
    {
        // Stable: normal declarations in source order, then the important ones in source order, so a later one wins.
        CssDeclaration[] declarations = [.. pageDeclarations.Where(d => !d.Important), .. pageDeclarations.Where(d => d.Important)];
        // The winning valid size declaration alone decides the size: 'auto' and a bare orientation resolve against the
        // options' page size, never against a size set by a declaration it overrides.
        PdfPageSize size = options.PageSize;
        foreach (CssDeclaration declaration in declarations)
        {
            if (declaration.Property == "size" && ParsePageSize(declaration.Value, options.PageSize, options.DefaultFontSize) is { } parsed)
            {
                size = parsed;
            }
        }

        double[] margins = [options.MarginTop, options.MarginRight, options.MarginBottom, options.MarginLeft];
        string[] names = ["margin-top", "margin-right", "margin-bottom", "margin-left"];
        var declared = (double[])margins.Clone();
        foreach (CssDeclaration declaration in declarations)
        {
            int side = Array.IndexOf(names, declaration.Property);
            if (side >= 0
                && CssValues.TryParseLength(declaration.Value.ToLowerInvariant(), options.DefaultFontSize, options.DefaultFontSize, out CssLength length)
                && length.Kind is CssLengthKind.Points or CssLengthKind.Percent)
            {
                double value = length.Resolve(side % 2 == 0 ? size.Height : size.Width);
                if (value >= 0)
                {
                    declared[side] = value;
                }
            }
        }

        // Margins that leave no room for content are ignored.
        if (declared[1] + declared[3] < size.Width - 1 && declared[0] + declared[2] < size.Height - 1)
        {
            margins = declared;
        }
        else if (margins[1] + margins[3] >= size.Width - 1 || margins[0] + margins[2] >= size.Height - 1)
        {
            margins = [0, 0, 0, 0];
        }

        return new PageSetup(size, margins[0], margins[1], margins[2], margins[3]);
    }

    private static PdfPageSize? ParsePageSize(string value, PdfPageSize current, double fontSize)
    {
        List<string> tokens = CssValues.SplitTokens(value.ToLowerInvariant());
        PdfPageSize? size = null;
        bool? landscape = null;
        var lengths = new List<double>();
        foreach (string token in tokens)
        {
            if (NamedSizes.TryGetValue(token, out PdfPageSize named))
            {
                size = named;
            }
            else if (token is "landscape" or "portrait")
            {
                landscape = token == "landscape";
            }
            else if (token == "auto")
            {
                size = current;
            }
            else if (CssValues.TryParseLength(token, fontSize, fontSize, out CssLength length) && length.Kind == CssLengthKind.Points)
            {
                lengths.Add(length.Value);
            }
            else
            {
                return null;
            }
        }

        if (lengths.Count > 0)
        {
            if (lengths.Count > 2 || size is not null || landscape is not null)
            {
                return null;
            }

            double width = lengths[0];
            double height = lengths.Count == 2 ? lengths[1] : lengths[0];
            if (width < 1 || height < 1 || width > MaxPageDimension || height > MaxPageDimension)
            {
                return null;
            }

            return new PdfPageSize(width, height);
        }

        PdfPageSize result = size ?? current;
        return landscape switch
        {
            true => result.Landscape(),
            false => result.Portrait(),
            _ => result,
        };
    }

    // ---- Painting -------------------------------------------------------------------------------------------------

    private static List<PdfDocumentBuilder.DrawnPage> Paint(LayoutContext context, double bottom, PageSetup page, HtmlToPdfOptions options, Action? onItemPainted)
    {
        double pageHeight = page.ContentHeight;
        int pageCount = context.LastPageIndex(bottom) + 1;
        var buckets = new List<List<IDisplayItem>>();
        void AddToPage(int index, IDisplayItem item)
        {
            context.EnsurePageAllowed(index);
            while (buckets.Count <= index)
            {
                buckets.Add([]);
            }

            buckets[index].Add(item);
        }

        foreach (IDisplayItem item in context.Items)
        {
            context.ThrowIfCancellationRequested();
            IEnumerable<IDisplayItem> parts = item is BoxDecorationDisplay decoration ? decoration.ToRectangles() : [item];
            foreach (IDisplayItem part in parts)
            {
                if (part is RectDisplay rect)
                {
                    SliceRectangle(rect, context, pageHeight, AddToPage);
                }
                else
                {
                    AddToPage(context.PageIndex(Math.Max(0, part.Top)), part);
                }
            }
        }

        pageCount = Math.Max(pageCount, buckets.Count);
        context.EnsurePageAllowed(pageCount - 1);
        var images = new Dictionary<RasterImage, PdfDocumentBuilder.ImageEntry>(ReferenceEqualityComparer.Instance);
        var pages = new List<PdfDocumentBuilder.DrawnPage>(pageCount);
        for (int p = 0; p < pageCount; p++)
        {
            context.ThrowIfCancellationRequested();
            var builder = new PdfPageBuilder(page.Size);
            if (p < buckets.Count)
            {
                var painter = new PagePainter(builder, page, p * pageHeight, images, options.ImageEncodingOptions);
                foreach (IDisplayItem item in buckets[p])
                {
                    context.ThrowIfCancellationRequested(); // a page may hold many items, or images slow to encode
                    painter.Draw(item);
                    onItemPainted?.Invoke();
                }
            }

            pages.Add(builder.Complete());
        }

        return pages;
    }

    /// <summary>Adds the parts of <paramref name="rect"/> that fall on each page it spans.</summary>
    private static void SliceRectangle(RectDisplay rect, LayoutContext context, double pageHeight, Action<int, IDisplayItem> add)
    {
        if (rect.Width < PdfPageSize.MinimumDimension || rect.Height < PdfPageSize.MinimumDimension || rect.Color.A == 0)
        {
            return;
        }

        double top = Math.Max(0, rect.Y);
        double bottom = rect.Y + rect.Height;
        if (bottom <= top)
        {
            return;
        }

        // A sliver of at most a point on one side of a page boundary (half of a collapsed border, a hairline) goes with
        // the rest of the rectangle rather than leaving a stray line at the edge of the other page.
        double topPageEnd = (context.PageIndex(top) + 1) * pageHeight;
        if (topPageEnd - top <= SliverHeight && bottom > topPageEnd + LayoutContext.Epsilon)
        {
            top = topPageEnd;
        }

        double bottomPageStart = context.PageIndex(Math.Max(top, bottom - LayoutContext.Epsilon)) * pageHeight;
        if (bottom - bottomPageStart <= SliverHeight && bottomPageStart - top > SliverHeight)
        {
            bottom = bottomPageStart;
        }

        int first = context.PageIndex(top);
        int last = Math.Max(first, context.LastPageIndex(bottom));
        for (int p = first; p <= last; p++)
        {
            double sliceTop = Math.Max(top, p * pageHeight);
            double sliceBottom = Math.Min(bottom, (p + 1) * pageHeight);
            if (sliceBottom - sliceTop >= PdfPageSize.MinimumDimension)
            {
                add(p, new RectDisplay(rect.X, sliceTop, rect.Width, sliceBottom - sliceTop, rect.Color));
            }
        }
    }

    /// <summary>Converts flow coordinates of one page to PDF coordinates and draws items on its <see cref="PdfPageBuilder"/>.</summary>
    private sealed class PagePainter(
        PdfPageBuilder builder,
        PageSetup page,
        double pageOffset,
        Dictionary<RasterImage, PdfDocumentBuilder.ImageEntry> images,
        PdfImageEncodingOptions? encoding)
    {
        private double X(double x) => page.MarginLeft + x;

        private double Y(double flowY) => page.Size.Height - page.MarginTop - (flowY - pageOffset);

        public void Draw(IDisplayItem item)
        {
            ValidateGeometry(item);
            switch (item)
            {
                case TextDisplay text:
                    builder.DrawText(text.Text, X(text.X), Y(text.Baseline), text.FontSize, text.Font, text.Color);
                    break;
                case RectDisplay rect:
                    builder.DrawRectangle(X(rect.X), Y(rect.Y + rect.Height), rect.Width, rect.Height, fillColor: rect.Color);
                    break;
                case ImageDisplay image:
                    builder.DrawImageEntry(image.Image.Jpeg ?? Encode(image.Image.Raster!), X(image.X), Y(image.Y + image.Height), image.Width, image.Height);
                    break;
                case EllipseDisplay ellipse when ellipse.Radius >= PdfPageSize.MinimumDimension:
                    builder.DrawEllipse(X(ellipse.CenterX), Y(ellipse.CenterY), ellipse.Radius, ellipse.Color, ellipse.Filled);
                    break;
            }
        }

        /// <summary>The encoded form of <paramref name="raster"/>, made once per conversion.</summary>
        private PdfDocumentBuilder.ImageEntry Encode(RasterImage raster)
        {
            if (!images.TryGetValue(raster, out PdfDocumentBuilder.ImageEntry? entry))
            {
                entry = PdfDocumentBuilder.EncodeImage(raster, encoding);
                images[raster] = entry;
            }

            return entry;
        }

        /// <summary>Rejects items whose layout produced non-finite or absurdly large coordinates or sizes.</summary>
        private static void ValidateGeometry(IDisplayItem item)
        {
            bool valid = item switch
            {
                TextDisplay text => IsSafe(text.X) && IsSafe(text.Baseline) && IsSafe(text.FontSize),
                RectDisplay rect => IsSafe(rect.X) && IsSafe(rect.Y) && IsSafe(rect.Width) && IsSafe(rect.Height),
                ImageDisplay image => IsSafe(image.X) && IsSafe(image.Y) && IsSafe(image.Width) && IsSafe(image.Height),
                EllipseDisplay ellipse => IsSafe(ellipse.CenterX) && IsSafe(ellipse.CenterY) && IsSafe(ellipse.Radius),
                _ => true,
            };

            if (!valid)
            {
                throw new HtmlToPdfException("The HTML layout produces coordinates or sizes outside the range a PDF page can hold.");
            }
        }

        private static bool IsSafe(double value) => double.IsFinite(value) && Math.Abs(value) <= MaxCoordinate;
    }
}

/// <summary>The page size and margins used for a conversion.</summary>
internal sealed record PageSetup(PdfPageSize Size, double MarginTop, double MarginRight, double MarginBottom, double MarginLeft)
{
    public double ContentWidth => Size.Width - MarginLeft - MarginRight;

    public double ContentHeight => Size.Height - MarginTop - MarginBottom;
}
