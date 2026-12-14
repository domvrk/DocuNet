using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Jpeg;
using DocuNet.Imaging.Png;
using DocuNet.Pdf.Html;
using DocuNet.Pdf.Writing;
using Xunit;

namespace DocuNet.Pdf.Tests;

/// <summary>A text-showing operation of a generated page: font resource, size, baseline origin (PDF points) and text.</summary>
internal sealed record TextRun(string Font, double Size, double X, double Y, string Text, double R, double G, double B);

/// <summary>Helpers for the HTML-to-PDF tests.</summary>
internal static class HtmlTestHelpers
{
    private static readonly Regex TextPattern = new(
        @"(?<r>[\d.]+) (?<g>[\d.]+) (?<b>[\d.]+) rg\nBT /(?<font>F\d+) (?<size>[\d.]+) Tf [\d.]+ TL (?<x>-?[\d.]+) (?<y>-?[\d.]+) Td\n\((?<text>(?:[^\\)]|\\.|\\[0-7]{1,3})*)\) Tj",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(10));

    /// <summary>Converts <paramref name="html"/> and opens the result in strict mode.</summary>
    public static PdfDocument Open(string html, HtmlToPdfOptions? options = null) =>
        PdfDocument.Open(HtmlToPdfConverter.Convert(html, options), PdfOpenOptions.Strict);

    /// <summary>Options for a small page without margins, so flow coordinates equal page coordinates (y from the top).</summary>
    public static HtmlToPdfOptions SmallPage(double width = 300, double height = 400, double margin = 0) => new()
    {
        PageSize = new PdfPageSize(width, height),
        MarginTop = margin,
        MarginRight = margin,
        MarginBottom = margin,
        MarginLeft = margin,
    };

    public static string Content(PdfPage page) => Encoding.Latin1.GetString(page.GetDecodedContentBytes());

    /// <summary>Every text run drawn on <paramref name="page"/>, in content order.</summary>
    public static List<TextRun> TextRuns(PdfPage page)
    {
        var runs = new List<TextRun>();
        foreach (Match match in TextPattern.Matches(Content(page)))
        {
            runs.Add(new TextRun(
                match.Groups["font"].Value,
                Number(match.Groups["size"].Value),
                Number(match.Groups["x"].Value),
                Number(match.Groups["y"].Value),
                Unescape(match.Groups["text"].Value),
                Number(match.Groups["r"].Value),
                Number(match.Groups["g"].Value),
                Number(match.Groups["b"].Value)));
        }

        return runs;
    }

    /// <summary>The single run whose (trimmed) text is <paramref name="text"/>, else the single run containing it.</summary>
    public static TextRun Run(PdfPage page, string text)
    {
        List<TextRun> runs = TextRuns(page);
        List<TextRun> exact = [.. runs.Where(r => r.Text.Trim() == text)];
        return exact.Count == 1 ? exact[0] : Assert.Single(runs, r => r.Text.Contains(text, StringComparison.Ordinal));
    }

    /// <summary>The text of all runs on the page, joined by spaces.</summary>
    public static string AllText(PdfPage page) => string.Join(" ", TextRuns(page).Select(r => r.Text));

    public static double Number(string text) => double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);

    private static string Unescape(string literal)
    {
        var bytes = new List<byte>();
        int i = -1;
        while (++i < literal.Length)
        {
            char c = literal[i];
            if (c != '\\')
            {
                bytes.Add((byte)c);
                continue;
            }

            i++;
            if (char.IsAsciiDigit(literal[i]))
            {
                int value = 0;
                int digits = 0;
                while (digits < 3 && i < literal.Length && literal[i] is >= '0' and <= '7')
                {
                    value = (value * 8) + (literal[i] - '0');
                    i++;
                    digits++;
                }

                i--;
                bytes.Add((byte)value);
            }
            else
            {
                bytes.Add(literal[i] switch { 'n' => (byte)'\n', 'r' => (byte)'\r', 't' => (byte)'\t', _ => (byte)literal[i] });
            }
        }

        return Encoding.Latin1.GetString([.. bytes]);
    }

    /// <summary>A solid-color RGB test image.</summary>
    public static RasterImage SolidImage(int width, int height, RgbaColor color, PixelFormat format = PixelFormat.Rgb24)
    {
        var image = new RasterImage(width, height, format);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                image.SetPixel(x, y, color);
            }
        }

        return image;
    }

    public static string PngDataUri(RasterImage image)
    {
        using var stream = new MemoryStream();
        new PngCodec().Encode(Document.FromRaster(image), stream);
        return "data:image/png;base64," + Convert.ToBase64String(stream.ToArray());
    }

    public static string JpegDataUri(RasterImage image)
    {
        using var stream = new MemoryStream();
        new JpegCodec().Encode(Document.FromRaster(image), stream);
        return "data:image/jpeg;base64," + Convert.ToBase64String(stream.ToArray());
    }

    /// <summary>Renders <paramref name="page"/> at 72 DPI (one pixel per point).</summary>
    public static RasterImage Render(PdfPage page)
    {
        PdfRenderResult result = page.RenderWithDiagnostics(new PdfRenderOptions { Dpi = 72, Lenient = false });
        Assert.Empty(result.Warnings);
        return result.Image;
    }

    /// <summary>The pixel at (<paramref name="x"/>, <paramref name="yFromTop"/>) in page points from the top-left corner.</summary>
    public static RgbaColor PixelFromTop(RasterImage raster, double x, double yFromTop) => raster.GetPixel((int)x, (int)yFromTop);

    /// <summary>Counts pixels matching <paramref name="predicate"/> in a rectangle given from the top-left corner (points at 72 DPI).</summary>
    public static int CountFromTop(RasterImage raster, double x0, double y0, double x1, double y1, Func<RgbaColor, bool> predicate)
    {
        int count = 0;
        for (int y = Math.Max(0, (int)y0); y < Math.Min(raster.Height, (int)y1); y++)
        {
            for (int x = Math.Max(0, (int)x0); x < Math.Min(raster.Width, (int)x1); x++)
            {
                if (predicate(raster.GetPixel(x, y)))
                {
                    count++;
                }
            }
        }

        return count;
    }

    public static bool Near(RgbaColor actual, RgbaColor expected, int tolerance = 12) =>
        Math.Abs(actual.R - expected.R) <= tolerance && Math.Abs(actual.G - expected.G) <= tolerance && Math.Abs(actual.B - expected.B) <= tolerance;

    /// <summary>Parses <paramref name="html"/> with generous limits.</summary>
    public static HtmlDocument Parse(string html) => HtmlParser.Parse(html, 256, 100_000);

    /// <summary>The element with <c>id</c> = <paramref name="id"/>.</summary>
    public static HtmlElement ById(HtmlDocument document, string id) => Find(document.Root, e => e.Id == id)
        ?? throw new InvalidOperationException("No element with id " + id);

    public static HtmlElement? Find(HtmlElement root, Func<HtmlElement, bool> predicate)
    {
        var stack = new Stack<HtmlElement>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            HtmlElement element = stack.Pop();
            if (predicate(element))
            {
                return element;
            }

            for (int i = element.Children.Count - 1; i >= 0; i--)
            {
                if (element.Children[i] is HtmlElement child)
                {
                    stack.Push(child);
                }
            }
        }

        return null;
    }

    public static List<HtmlElement> ChildElements(HtmlElement element) => [.. element.Children.OfType<HtmlElement>()];

    /// <summary>The concatenated text of an element's descendants.</summary>
    public static string TextOf(HtmlElement element)
    {
        var builder = new StringBuilder();
        foreach (HtmlNode node in element.Children)
        {
            builder.Append(node switch
            {
                HtmlTextNode text => text.Text,
                HtmlElement child => TextOf(child),
                _ => string.Empty,
            });
        }

        return builder.ToString();
    }

    /// <summary>The computed style of the element with <paramref name="id"/>, cascading through its ancestors.</summary>
    public static ComputedStyle StyleOf(string html, string id, HtmlToPdfOptions? options = null)
    {
        HtmlDocument document = Parse(html);
        var resolver = new StyleResolver(document, options ?? new HtmlToPdfOptions());
        HtmlElement target = ById(document, id);
        var chain = new Stack<HtmlElement>();
        for (HtmlElement? e = target; e is not null; e = e.Parent)
        {
            chain.Push(e);
        }

        ComputedStyle style = resolver.RootParent;
        while (chain.Count > 0)
        {
            style = resolver.Compute(chain.Pop(), style);
        }

        return style;
    }
}
