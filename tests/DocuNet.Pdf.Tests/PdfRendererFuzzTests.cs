using System.Globalization;
using System.Text;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;
using static DocuNet.Pdf.Tests.RenderTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>
/// Deterministic, seed-reproducible fuzz tests that throw random and malformed content streams at
/// <see cref="PdfPage.Render"/>. A render may succeed or fail with <see cref="ImageCodecException"/> (a limit was
/// hit); any other exception fails the test.
/// </summary>
public sealed class PdfRendererFuzzTests
{
    private const int Seed = 20261212;

    /// <summary>Tight limits so that runaway work is cut off quickly.</summary>
    private static readonly ImageDecodeLimits Limits = new()
    {
        MaxWidth = 4096,
        MaxHeight = 4096,
        MaxPixelBufferBytes = 16L * 1024 * 1024,
        MaxTotalPixelBytes = 64L * 1024 * 1024,
    };

    private static readonly string[] Operators =
    [
        "q", "Q", "cm", "w", "J", "j", "M", "d", "ri", "i", "gs", "m", "l", "c", "v", "y", "h", "re", "S", "s", "f", "F",
        "f*", "B", "B*", "b", "b*", "n", "W", "W*", "BT", "ET", "Tc", "Tw", "Tz", "TL", "Tf", "Tr", "Ts", "Td", "TD",
        "Tm", "T*", "Tj", "TJ", "'", "\"", "d0", "d1", "CS", "cs", "SC", "SCN", "sc", "scn", "G", "g", "RG", "rg", "K",
        "k", "sh", "Do", "BI", "ID", "EI", "MP", "DP", "BMC", "BDC", "EMC", "BX", "EX", "true", "null", "xyz",
    ];

    private static readonly string[] Names =
    [
        "/F1", "/F2", "/F3", "/F4", "/Im0", "/Fm0", "/Fm1", "/GS0", "/GS1", "/CS0", "/CS1", "/CS2", "/CS3", "/CS4",
        "/Pattern", "/DeviceRGB", "/DeviceCMYK", "/DeviceGray", "/Missing", "/W", "/H", "/BPC", "/CS", "/IM", "/F", "/G",
    ];

    [Fact]
    public void Random_Token_Soup_Never_Throws_Unexpected_Exceptions()
    {
        var rng = new Random(Seed);
        int rendered = 0;
        for (int iteration = 0; iteration < 300; iteration++)
        {
            string content = RandomContent(rng, rng.Next(1, 400));
            if (AssertRendersSafely(PagePdf(content, FuzzResources, 120, 90), $"soup #{iteration}: {Preview(content)}"))
            {
                rendered++;
            }
        }

        Assert.True(rendered > 150, $"only {rendered} of 300 soups rendered");
    }

    [Fact]
    public void Random_Well_Formed_Operators_With_Extreme_Operands_Never_Throw_Unexpected_Exceptions()
    {
        var rng = new Random(Seed + 1);
        int rendered = 0;
        for (int iteration = 0; iteration < 250; iteration++)
        {
            var builder = new StringBuilder();
            int count = rng.Next(1, 120);
            for (int i = 0; i < count; i++)
            {
                builder.Append(RandomOperation(rng)).Append('\n');
            }

            string content = builder.ToString();
            if (AssertRendersSafely(PagePdf(content, FuzzResources, 100, 100), $"ops #{iteration}: {Preview(content)}"))
            {
                rendered++;
            }
        }

        Assert.True(rendered > 125, $"only {rendered} of 250 operator sequences rendered");
    }

    [Fact]
    public void Mutated_Fixture_Content_Never_Throws_Unexpected_Exceptions()
    {
        var rng = new Random(Seed + 2);
        foreach (string fixture in Directory.GetFiles(Path.GetDirectoryName(TestHelpers.FixturePath("x"))!, "*.pdf").Order(StringComparer.Ordinal))
        {
            foreach (PdfPage page in PdfDocument.OpenFile(fixture).Pages)
            {
                byte[] baseline = page.GetDecodedContentBytes();
                for (int iteration = 0; iteration < 25; iteration++)
                {
                    byte[] mutated = Mutate(baseline, rng);
                    string content = Encoding.Latin1.GetString(mutated);
                    AssertRendersSafely(PagePdf(content, FuzzResources, 612, 792), $"{Path.GetFileName(fixture)} p{page.Index + 1} #{iteration}");
                }
            }
        }
    }

    [Fact]
    public void Pathological_But_Small_Content_Is_Bounded()
    {
        string[] cases =
        [
            string.Concat(Enumerable.Repeat("q ", 257)),                                       // q nesting limit
            "[0.0001 0.0001] 0 d 1 w 0 0 m 100000 100000 l S",                                 // dense dash pattern
            "[0 0] 0 d 0 0 m 100 100 l S [-1 2] 0 d 0 0 m 50 50 l S",                         // degenerate dashes
            "1 0 0 1 0 0 cm " + string.Concat(Enumerable.Repeat("0 0 m 100 100 1 1 100 0 c ", 3000)) + "f*",
            "0.00001 0 0 0.00001 0 0 cm 100000 w 0 0 m 10000000 0 l S",                        // huge width in tiny space
            "BT /F1 1000000 Tf 0 0 Td (WWWW) Tj ET",                                           // enormous glyphs
            "BT /F1 12 Tf 1e9 Tz (AB) Tj 0 0 0 0 0 0 Tm (CD) Tj ET",
            "/Fm0 Do /Fm0 Do /Fm1 Do",                                                         // self-recursive forms
            "BI /W 100000 /H 100000 /BPC 8 /CS /RGB ID \0\0\0 EI",                             // inline image over the limits
            "BI /W 2 /H 2 ID",                                                                 // unterminated inline image
            "q 1 0 0 1 0 0 cm W n Q W* n 0 0 m h W n f",
        ];

        foreach (string content in cases)
        {
            AssertRendersSafely(PagePdf(content, FuzzResources, 100, 100), Preview(content));
        }
    }

    [Fact]
    public async Task Huge_Dash_Entry_With_Negative_Phase_Does_Not_Hang()
    {
        // [1e308] repeats with a period of 2e308, which overflows: the pattern used to spin forever on the phase.
        string huge = "1" + new string('0', 308);
        string[] contents =
        [
            $"[{huge}] -1 d 10 w 0 50 m 100 50 l S",
            $"[{huge}] -1 d 0.1 w 0 50 m 100 50 l S",                         // hairline: the dash is scaled to device space
            $"[{huge} 1] -1 d 10 w 0 50 m 100 50 l S",
            $"1000000 0 0 1000000 0 0 cm [{huge[..^10]}] -1 d 0 w 0 0 m 0.0001 0 l S",
        ];

        RasterImage[] rasters = await Task.Run(() => contents.Select(c => RenderContent(c)).ToArray()).WaitAsync(TimeSpan.FromSeconds(60));
        AssertBlack(At(rasters[0], 50, 50)); // an unusable pattern strokes solid
    }

    [Fact]
    public void Image_Under_An_Overflowing_Matrix_Is_Skipped_Not_Thrown()
    {
        // The inverse matrix maps pixel centres to NaN, which used to index the image with a negative sample.
        string big = "1" + new string('0', 306);
        string tiny = "0." + new string('0', 305) + "1";
        string content = $"q {big} {big} 0 {tiny} 0 0 cm /Im0 Do Q q {big} 0 {big} {tiny} 0 0 cm /Im0 Do Q 1 0 0 rg 0 0 10 10 re f";
        AssertRendersSafely(PagePdf(content, FuzzResources, 100, 100), "NaN image mapping");
        AssertNear(new RgbaColor(255, 0, 0), At(Render(PagePdf(content, FuzzResources, 100, 100)), 5, 5));
    }

    [Fact]
    public void Repeated_Overlapping_CMap_Ranges_Are_Bounded()
    {
        // ~45,000 ranges of 32,768 codes each: over a billion writes unless the parser counts writes, not entries.
        var cmap = new StringBuilder("1 begincodespacerange <0000> <FFFF> endcodespacerange 45000 beginbfrange\n");
        for (int i = 0; i < 45_000; i++)
        {
            cmap.Append("<0000><7FFF><0041>\n");
        }

        cmap.Append("endbfrange");
        byte[] pdf = PagePdf("BT /F9 12 Tf 10 40 Td (AB) Tj /F8 12 Tf <00010002> Tj ET", writer =>
        {
            PdfIndirectReference toUnicode = writer.WriteObject(new PdfStream(PdfDictionary.Empty, Encoding.ASCII.GetBytes(cmap.ToString())));

            // The same for /W: 20,000 ranges of 30,001 CIDs each.
            PdfArray wArray = A([.. Enumerable.Range(0, 20_000).SelectMany(_ => new PdfObject[] { I(0), I(30_000), I(500) })]);
            PdfDictionary type0 = D(
                ("Type", N("Font")), ("Subtype", N("Type0")), ("BaseFont", N("Wide")),
                ("DescendantFonts", A(D(("Type", N("Font")), ("Subtype", N("CIDFontType2")), ("W", wArray)))));
            PdfDictionary simple = D(("Type", N("Font")), ("Subtype", N("Type1")), ("BaseFont", N("Helvetica")), ("ToUnicode", toUnicode));
            return [("Font", D(("F9", simple), ("F8", type0)))];
        });

        // Termination is what is tested: the parsers charge every write against the work budget, so this renders in
        // well under a second, whereas an unbounded parser would perform over a billion writes. No wall-clock
        // threshold is asserted, so slow or heavily loaded CI machines cannot make the test flaky.
        RasterImage raster = Render(pdf);
        Assert.True(Count(raster, IsInk) > 0);
    }

    [Fact]
    public void Nested_Clip_Masks_Count_Against_The_Total_Buffer_Budget()
    {
        // Every nested non-rectangular clip allocates a mask of up to 100 x 100 bytes.
        var limits = new ImageDecodeLimits { MaxTotalPixelBytes = 500_000 };
        const string Triangle = "q 0 0 m 100 0 l 0 100 l h W n ";
        byte[] deep = PagePdf(string.Concat(Enumerable.Repeat(Triangle, 200)) + "0 0 100 100 re f");
        Assert.Throws<ImageCodecException>(() => Render(deep, 72, limits));

        byte[] shallow = PagePdf(string.Concat(Enumerable.Repeat(Triangle, 5)) + "0 0 100 100 re f");
        AssertBlack(At(Render(shallow, 72, limits), 10, 10));
    }

    /// <summary>Renders the page; returns whether a raster was produced (false when a limit was hit).</summary>
    private static bool AssertRendersSafely(byte[] pdf, string context)
    {
        PdfPage page;
        try
        {
            page = PdfDocument.Open(pdf).Pages[0];
        }
        catch (Exception ex) when (ex is Parsing.PdfParseException or Filters.PdfFilterException)
        {
            return false; // not a renderer concern
        }

        try
        {
            RasterImage raster = page.Render(36, Limits);
            Assert.True(raster.Width > 0 && raster.Height > 0, context);
            return true;
        }
        catch (ImageCodecException)
        {
            return false; // A limit was hit: the documented, clean failure.
        }
        catch (Exception ex) when (ex is not Xunit.Sdk.XunitException)
        {
            Assert.Fail($"{context}: unexpected {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
            return false;
        }
    }

    /// <summary>Fonts (simple, composite, Type 3), graphics states, color spaces, an image and recursive forms.</summary>
    private static (string Key, PdfObject Value)[] FuzzResources(PdfWriter writer)
    {
        PdfIndirectReference toUnicode = writer.WriteObject(new PdfStream(PdfDictionary.Empty,
            "1 begincodespacerange <0000> <FFFF> endcodespacerange 2 beginbfchar <0001> <0041> <0002> endbfchar 1 beginbfrange <0010> <FFFF> <0061> endbfrange <0000> <0001> [<0041>"u8.ToArray()));
        PdfDictionary type0 = D(
            ("Type", N("Font")), ("Subtype", N("Type0")), ("BaseFont", N("ABCDEF+Mono-Bold")), ("ToUnicode", toUnicode),
            ("DescendantFonts", A(D(("Type", N("Font")), ("Subtype", N("CIDFontType2")), ("DW", I(-500)),
                ("W", A(I(1), A(I(500), new PdfReal(1e30)), I(10), I(2_000_000_000), I(700), I(-5)))))));
        PdfDictionary type3 = D(
            ("Type", N("Font")), ("Subtype", N("Type3")), ("FontMatrix", A(new PdfReal(0.001), I(0), I(0), new PdfReal(0.001), I(0), I(0))),
            ("FirstChar", I(250)), ("Widths", A(I(1000), I(2000), I(3000), I(4000), I(5000), I(6000), I(7000), I(8000))),
            ("Encoding", D(("Differences", A(I(65), N("B"), N("uni0043"), N("bullet"), N("nonsense"), I(-4), N("space"))))));

        PdfIndirectReference image = writer.WriteObject(new PdfStream(D([.. ImageHeader(2, 2, N("DeviceRGB"), 8)]), new byte[12]));
        PdfIndirectReference fm0 = writer.Allocate();
        PdfIndirectReference fm1 = writer.Allocate();
        PdfDictionary formResources = D(("XObject", D(("Fm0", fm0), ("Fm1", fm1), ("Im0", image))), ("Font", D(("F1", StandardFont("Helvetica")))));
        writer.WriteObject(fm0, new PdfStream(
            D(("Type", N("XObject")), ("Subtype", N("Form")), ("BBox", A(I(0), I(0), I(50), I(50))), ("Matrix", A(I(1), I(0), I(0), I(1), I(5), I(5))), ("Resources", formResources)),
            "0 0 1 rg 0 0 50 50 re f q 0.5 0 0 0.5 0 0 cm /Fm0 Do /Fm1 Do Q BT /F1 9 Tf (x) Tj ET"u8.ToArray()));
        writer.WriteObject(fm1, new PdfStream(
            D(("Type", N("XObject")), ("Subtype", N("Form")), ("BBox", A(I(0), I(0))), ("Matrix", A(I(0), I(0), I(0), I(0), I(0), I(0))), ("Filter", N("FlateDecode"))),
            "not deflate data"u8.ToArray()));

        PdfDictionary type2 = D(("FunctionType", I(2)), ("Domain", A(I(0), I(1))), ("C0", A(I(1), I(1), I(1))), ("C1", A(I(1), I(0), I(0))), ("N", I(1)));
        return
        [
            ("Font", D(("F1", StandardFont("Helvetica")), ("F2", type0), ("F3", type3), ("F4", StandardFont("Courier-BoldOblique")))),
            ("ExtGState", D(
                ("GS0", D(("ca", new PdfReal(0.5)), ("CA", I(2)), ("LW", I(-3)), ("LC", I(7)), ("LJ", I(1)), ("ML", new PdfReal(0.5)),
                    ("D", A(A(I(3), I(-1)), I(0))), ("Font", A(StandardFont("Times-Bold"), I(14))))),
                ("GS1", D(("ca", I(0)), ("D", A(A(I(2), I(2)), I(1))))))),
            ("ColorSpace", D(
                ("CS0", A(N("Indexed"), N("DeviceRGB"), I(1), new PdfString(new byte[] { 255, 0, 0, 0, 0, 255 }))),
                ("CS1", A(N("Separation"), N("Spot"), N("DeviceRGB"), type2)),
                ("CS2", A(N("Lab"), D(("WhitePoint", A(new PdfReal(0.95), I(1), new PdfReal(1.09)))))),
                ("CS3", A(N("DeviceN"), A(N("C"), N("M")), N("DeviceCMYK"), D(("FunctionType", I(4))))),
                ("CS4", A(N("Indexed"), A(N("Indexed"), N("DeviceRGB"), I(0), new PdfString(new byte[3])), I(300), new PdfString(new byte[1]))))),
            ("XObject", D(("Im0", image), ("Fm0", fm0), ("Fm1", fm1))),
        ];
    }

    private static string RandomContent(Random rng, int tokens)
    {
        var builder = new StringBuilder();
        for (int i = 0; i < tokens; i++)
        {
            builder.Append(rng.Next(12) switch
            {
                0 or 1 or 2 => Operators[rng.Next(Operators.Length)],
                3 => Names[rng.Next(Names.Length)],
                4 => "(" + RandomText(rng) + ")",
                5 => "<" + System.Convert.ToHexString(RandomBytes(rng, rng.Next(0, 6))) + ">",
                6 => "[" + RandomNumber(rng) + " (" + RandomText(rng) + ") " + RandomNumber(rng) + "]",
                7 => rng.Next(4) == 0 ? "] >> << /Type /X >> {" : "[" + RandomNumber(rng) + " " + RandomNumber(rng) + "]",
                8 => "BI /W " + rng.Next(-1, 5) + " /H " + rng.Next(-1, 5) + " /CS /" + (rng.Next(2) == 0 ? "G" : "RGB") + " /BPC 8 ID "
                     + Encoding.Latin1.GetString(RandomBytes(rng, rng.Next(0, 40))) + " EI",
                _ => RandomNumber(rng),
            });
            builder.Append(rng.Next(10) == 0 ? '\n' : ' ');
        }

        return builder.ToString();
    }

    private static string RandomOperation(Random rng)
    {
        string N() => RandomNumber(rng);
        return rng.Next(26) switch
        {
            0 => $"{N()} {N()} {N()} {N()} {N()} {N()} cm",
            1 => $"{N()} {N()} m {N()} {N()} l {N()} {N()} {N()} {N()} {N()} {N()} c {N()} {N()} {N()} {N()} v {N()} {N()} {N()} {N()} y",
            2 => $"{N()} {N()} {N()} {N()} re",
            3 => new[] { "S", "s", "f", "F", "f*", "B", "B*", "b", "b*", "n" }[rng.Next(10)],
            4 => new[] { "W n", "W* n", "W f", "W* S" }[rng.Next(4)],
            5 => $"{N()} w {rng.Next(-1, 4)} J {rng.Next(-1, 4)} j {N()} M",
            6 => $"[{N()} {N()} {N()}] {N()} d",
            7 => rng.Next(2) == 0 ? "q" : "Q",
            8 => $"{N()} {N()} {N()} rg {N()} G {N()} {N()} {N()} {N()} K",
            9 => $"/CS{rng.Next(5)} cs {N()} {N()} scn /CS{rng.Next(5)} CS {N()} SC",
            10 => "/Pattern cs /P0 scn 0 0 50 50 re f",
            11 => $"/GS{rng.Next(2)} gs",
            12 => $"BT /F{rng.Next(1, 5)} {N()} Tf {N()} {N()} Td ({RandomText(rng)}) Tj ET",
            13 => $"BT {N()} Tc {N()} Tw {N()} Tz {N()} TL {rng.Next(-1, 9)} Tr {N()} Ts /F2 12 Tf [({RandomText(rng)}) {N()} <{System.Convert.ToHexString(RandomBytes(rng, 6))}>] TJ T* ET",
            14 => $"BT /F3 {N()} Tf {N()} {N()} {N()} {N()} {N()} {N()} Tm ({RandomText(rng)}) ' {N()} {N()} ({RandomText(rng)}) \" ET",
            15 => $"q {N()} 0 0 {N()} {N()} {N()} cm /Im0 Do Q",
            16 => "/Fm0 Do",
            17 => "/Fm1 Do",
            18 => $"q {N()} 0 0 {N()} 0 0 cm BI /W 2 /H 1 /CS /RGB /BPC 8 ID ÿ\0\0\0\0ÿ EI Q",
            19 => "q 10 0 0 10 0 0 cm BI /W 3 /H 3 /IM true /D [1 0] ID \0\0\0 EI Q",
            20 => $"{N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} sc",
            21 => $"{N()} {N()} m h h {N()} {N()} l h S",
            22 => "/Missing Do /Missing gs /Missing cs BT /Missing 12 Tf (x) Tj ET",
            23 => $"{N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} {N()} sh BMC EMC BX EX",
            24 => $"[{N()}] {N()} d {N()} {N()} m {N()} {N()} l S",
            _ => $"{N()} {N()} {N()} {N()} k {N()} {N()} {N()} {N()} re W* B*",
        };
    }

    private static string RandomNumber(Random rng) => rng.Next(10) switch
    {
        0 => "0",
        1 => rng.Next(-1_000_000_000, 1_000_000_000).ToString(CultureInfo.InvariantCulture),
        2 => "99999999999999999999",
        3 => "-0.000001",
        4 => (rng.NextDouble() * 2).ToString("0.###", CultureInfo.InvariantCulture),
        _ => ((rng.NextDouble() * 220) - 60).ToString("0.##", CultureInfo.InvariantCulture),
    };

    private static string RandomText(Random rng)
    {
        const string Alphabet = "ABCabc xyz019!\\()é\u0001\u0095ÿ";
        int length = rng.Next(0, 12);
        var builder = new StringBuilder(length);
        for (int i = 0; i < length; i++)
        {
            char c = Alphabet[rng.Next(Alphabet.Length)];
            builder.Append(c is '(' or ')' or '\\' ? "\\" + c : c);
        }

        return builder.ToString();
    }

    private static byte[] RandomBytes(Random rng, int count)
    {
        byte[] bytes = new byte[count];
        rng.NextBytes(bytes);
        return bytes;
    }

    private static byte[] Mutate(byte[] data, Random rng)
    {
        var bytes = new List<byte>(data);
        int mutations = rng.Next(1, 12);
        for (int m = 0; m < mutations && bytes.Count > 0; m++)
        {
            int position = rng.Next(bytes.Count);
            switch (rng.Next(5))
            {
                case 0:
                    bytes[position] = (byte)rng.Next(256);
                    break;
                case 1:
                    bytes.RemoveRange(position, Math.Min(rng.Next(1, 20), bytes.Count - position));
                    break;
                case 2:
                    bytes.InsertRange(position, Encoding.Latin1.GetBytes(" " + Operators[rng.Next(Operators.Length)] + " "));
                    break;
                case 3:
                    bytes.InsertRange(position, Encoding.Latin1.GetBytes(" " + RandomNumber(rng) + " "));
                    break;
                default:
                    bytes.InsertRange(position, Encoding.Latin1.GetBytes(" " + Names[rng.Next(Names.Length)] + " "));
                    break;
            }
        }

        return [.. bytes];
    }

    private static string Preview(string content) => content.Length <= 200 ? content : content[..200] + "...";
}
