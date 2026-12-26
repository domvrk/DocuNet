using System.Text;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>Builds small synthetic pages for renderer tests and inspects the rendered pixels in page coordinates.</summary>
internal static class RenderTestHelpers
{
    /// <summary>A one-page PDF of <paramref name="width"/> × <paramref name="height"/> points with the given content.</summary>
    /// <param name="content">The content stream (Latin-1).</param>
    /// <param name="resources">Writes extra objects and returns the entries of the page's <c>/Resources</c>.</param>
    /// <param name="width">Page width in points.</param>
    /// <param name="height">Page height in points.</param>
    /// <param name="pageEntries">Extra page dictionary entries (e.g. <c>/Rotate</c>).</param>
    public static byte[] PagePdf(
        string content,
        Func<PdfWriter, (string Key, PdfObject Value)[]>? resources = null,
        double width = 100,
        double height = 100,
        params (string Key, PdfObject Value)[] pageEntries)
    {
        using var output = new MemoryStream();
        var writer = new PdfWriter(output);
        PdfIndirectReference catalog = writer.Allocate();
        PdfIndirectReference pages = writer.Allocate();
        (string Key, PdfObject Value)[] resourceEntries = resources?.Invoke(writer) ?? [];
        PdfIndirectReference contents = writer.WriteObject(new PdfStream(PdfDictionary.Empty, Encoding.Latin1.GetBytes(content)));
        PdfIndirectReference page = writer.WriteObject(D(
        [
            ("Type", N("Page")),
            ("Parent", pages),
            ("MediaBox", A(I(0), I(0), new PdfReal(width), new PdfReal(height))),
            ("Resources", D(resourceEntries)),
            ("Contents", contents),
            .. pageEntries,
        ]));
        writer.WriteObject(pages, D(("Type", N("Pages")), ("Kids", A(page)), ("Count", I(1))));
        writer.WriteObject(catalog, D(("Type", N("Catalog")), ("Pages", pages)));
        writer.Finish(catalog);
        return output.ToArray();
    }

    /// <summary>Renders the first page of <paramref name="pdf"/> (72 DPI: one pixel per point).</summary>
    public static RasterImage Render(byte[] pdf, double dpi = 72, ImageDecodeLimits? limits = null) =>
        PdfDocument.Open(pdf).Pages[0].Render(dpi, limits);

    /// <summary>Renders a 100 × 100 pt page with <paramref name="content"/> at 72 DPI.</summary>
    public static RasterImage RenderContent(string content, Func<PdfWriter, (string Key, PdfObject Value)[]>? resources = null) =>
        Render(PagePdf(content, resources));

    /// <summary>The standard 14 font dictionary for <paramref name="baseFont"/>.</summary>
    public static PdfDictionary StandardFont(string baseFont) =>
        D(("Type", N("Font")), ("Subtype", N("Type1")), ("BaseFont", N(baseFont)));

    /// <summary>Resources with <c>/F1</c> Helvetica, <c>/F2</c> Helvetica-Bold and <c>/F3</c> Courier.</summary>
    public static (string Key, PdfObject Value)[] StandardFonts(PdfWriter writer) =>
    [
        ("Font", D(("F1", StandardFont("Helvetica")), ("F2", StandardFont("Helvetica-Bold")), ("F3", StandardFont("Courier")))),
    ];

    /// <summary>The pixel under page point <c>(x, y)</c> (y up, as in PDF).</summary>
    public static RgbaColor At(RasterImage raster, double x, double y, double dpi = 72)
    {
        double scale = dpi / 72;
        return raster.GetPixel((int)(x * scale), (int)(raster.Height - (y * scale)));
    }

    /// <summary>Counts pixels matching <paramref name="predicate"/> inside the page-space rectangle (whole page by default).</summary>
    public static int Count(RasterImage raster, Func<RgbaColor, bool> predicate, double dpi = 72, (double X0, double Y0, double X1, double Y1)? region = null)
    {
        double scale = dpi / 72;
        (double x0, double y0, double x1, double y1) = region ?? (0, 0, raster.Width / scale, raster.Height / scale);
        int px0 = Math.Max(0, (int)(x0 * scale)), px1 = Math.Min(raster.Width, (int)(x1 * scale));
        int py0 = Math.Max(0, (int)(raster.Height - (y1 * scale))), py1 = Math.Min(raster.Height, (int)(raster.Height - (y0 * scale)));
        int count = 0;
        for (int y = py0; y < py1; y++)
        {
            for (int x = px0; x < px1; x++)
            {
                if (predicate(raster.GetPixel(x, y)))
                {
                    count++;
                }
            }
        }

        return count;
    }

    /// <summary>The largest x (in pixels) of a pixel matching <paramref name="predicate"/> in rows <paramref name="rowFrom"/>..<paramref name="rowTo"/>; −1 if none.</summary>
    public static int RightmostInk(RasterImage raster, int rowFrom, int rowTo, Func<RgbaColor, bool>? predicate = null)
    {
        predicate ??= IsInk;
        int rightmost = -1;
        for (int y = Math.Max(0, rowFrom); y < Math.Min(raster.Height, rowTo); y++)
        {
            for (int x = raster.Width - 1; x > rightmost; x--)
            {
                if (predicate(raster.GetPixel(x, y)))
                {
                    rightmost = x;
                    break;
                }
            }
        }

        return rightmost;
    }

    public static bool IsDark(RgbaColor c) => c.R < 100 && c.G < 100 && c.B < 100;

    /// <summary>Any visible mark (thin anti-aliased glyph strokes are gray, not black).</summary>
    public static bool IsInk(RgbaColor c) => c.R < 200 || c.G < 200 || c.B < 200;

    public static bool IsWhite(RgbaColor c) => c.R > 245 && c.G > 245 && c.B > 245;

    public static bool IsRed(RgbaColor c) => c.R > 180 && c.G < 100 && c.B < 100;

    public static void AssertNear(RgbaColor expected, RgbaColor actual, int tolerance = 3) =>
        AssertColorNear(expected, actual, tolerance);

    /// <summary>Constructs an opaque <see cref="RgbaColor"/> from normalized <c>[0, 1]</c> PDF color components.</summary>
    public static RgbaColor Rgb(double r, double g, double b) =>
        new((byte)Math.Round(r * 255), (byte)Math.Round(g * 255), (byte)Math.Round(b * 255));

    public static void AssertWhite(RgbaColor actual) => Assert.True(IsWhite(actual), $"expected white, got {actual}");

    public static void AssertBlack(RgbaColor actual) => Assert.True(IsDark(actual), $"expected black, got {actual}");
}
