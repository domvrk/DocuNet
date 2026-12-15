using DocuNet.Core.Imaging;
using DocuNet.Imaging.Ccitt;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;
using static DocuNet.Pdf.Tests.RenderTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary><c>/CCITTFaxDecode</c> Group 3 image XObjects: one-dimensional (<c>/K 0</c>) and two-dimensional (<c>/K &gt; 0</c>).</summary>
public sealed class PdfCcittGroup3Tests
{
    private const int Size = 50;
    private const string Eol = "000000000001";

    private static readonly RasterImage Scan = BuildScan();

    public static TheoryData<int> Ks => [0, 1, 2, 4, 100];

    [Theory]
    [MemberData(nameof(Ks))]
    public void Group3_Image_Extracts_To_Mono1(int k)
    {
        // The PDF default is /EndOfLine false: data with or without EOL codes decodes.
        foreach (bool eol in new[] { false, true })
        {
            byte[] data = CcittGroup3.Encode(Scan, Options(k) with { EndOfLine = eol });
            RasterImage image = Extract(Entries(k), data);
            Assert.Equal(PixelFormat.Mono1, image.Format);
            AssertPixelsEqual(Scan, image);

            // Declaring /EndOfLine true requires them.
            if (eol)
            {
                AssertPixelsEqual(Scan, Extract(Entries(k, ("EndOfLine", PdfBoolean.True)), data));
            }
            else
            {
                AssertRejected(Entries(k, ("EndOfLine", PdfBoolean.True)), data, "EOL");
            }
        }
    }

    [Theory]
    [MemberData(nameof(Ks))]
    public void BlackIs1_EncodedByteAlign_And_EndOfBlock_False_With_Rows(int k)
    {
        // /BlackIs1 true inverts the samples.
        byte[] data = CcittGroup3.Encode(Scan, Options(k));
        AssertPixelsEqual(Invert(Scan), Extract(Entries(k, ("BlackIs1", PdfBoolean.True)), data));

        // Byte-aligned rows, with and without EOL codes.
        foreach (bool eol in new[] { false, true })
        {
            byte[] aligned = CcittGroup3.Encode(Scan, Options(k) with { EncodedByteAlign = true, EndOfLine = eol });
            AssertPixelsEqual(Scan, Extract(Entries(k, ("EncodedByteAlign", PdfBoolean.True), ("EndOfLine", eol ? PdfBoolean.True : PdfBoolean.False)), aligned));
        }

        // With /EndOfBlock false, /Rows caps the decoded rows; the rest is white.
        RasterImage top = Crop(Scan, Size / 2);
        byte[] partial = CcittGroup3.Encode(top, Options(k) with { EndOfBlock = false });
        AssertTopRowsThenWhite(Scan, Size / 2, Extract(Entries(k, ("Rows", I(Size / 2)), ("EndOfBlock", PdfBoolean.False)), partial));

        // An early RTC ends the image (with /EndOfBlock true, the default), leaving the remaining rows white.
        AssertTopRowsThenWhite(Scan, Size / 2, Extract(Entries(k), CcittGroup3.Encode(top, Options(k))));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void Group3_Image_Renders_Pixel_Exact(int k)
    {
        byte[] data = CcittGroup3.Encode(Scan, Options(k));
        List<(string Key, PdfObject Value)> entries = Entries(k);
        byte[] pdf = PagePdf("q 50 0 0 50 25 25 cm /Im0 Do Q", writer =>
            [("XObject", D(("Im0", writer.WriteObject(new PdfStream(D([.. entries]), data)))))]);

        RasterImage page = Render(pdf);
        for (int y = 0; y < 100; y++)
        {
            for (int x = 0; x < 100; x++)
            {
                bool inside = x is >= 25 and < 75 && y is >= 25 and < 75;
                RgbaColor expected = inside && Scan.GetPixel(x - 25, y - 25) == RgbaColor.Black ? RgbaColor.Black : RgbaColor.White;
                if (page.GetPixel(x, y) != expected)
                {
                    Assert.Fail($"page pixel ({x},{y}): expected {expected}, got {page.GetPixel(x, y)}");
                }
            }
        }

        // As an /ImageMask stencil, painting the black pixels red.
        entries.RemoveAll(e => e.Key is "ColorSpace" or "BitsPerComponent");
        entries.Add(("ImageMask", PdfBoolean.True));
        AssertPixelsEqual(Scan, Extract(entries, data));
    }

    [Fact]
    public void Missing_Rtc_Is_Rejected_Strictly_And_Recovered_Leniently()
    {
        // Half the rows, no RTC, /EndOfBlock true (the default): the data ends early without its marker.
        byte[] data = CcittGroup3.Encode(Crop(Scan, Size / 2), Options(2) with { EndOfBlock = false });
        AssertRejected(Entries(2), data, "RTC");

        PdfRenderResult result = Lenient(Entries(2), data);
        Assert.Contains(result.Warnings, w => w.Contains("RTC", StringComparison.Ordinal));
        AssertTopRowsThenWhite(Scan, Size / 2, RenderedImage(result.Image));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void Corrupt_Data_Is_Rejected_Strictly_And_Keeps_The_Rows_Before_It_Leniently(int k)
    {
        // Ten good rows, then a row whose first white code is invalid.
        string tag = k > 0 ? "1" : string.Empty;
        byte[] data = [.. CcittGroup3.Encode(Crop(Scan, 10), Options(k) with { EndOfBlock = false }), .. Bits(Eol + tag + "000000001" + "1111111")];

        AssertRejected(Entries(k), data, "corrupt CCITT");

        PdfRenderResult result = Lenient(Entries(k), data);
        string warning = Assert.Single(result.Warnings);
        Assert.Contains("after 10 of 50 rows", warning, StringComparison.Ordinal);
        AssertTopRowsThenWhite(Scan, 10, RenderedImage(result.Image));
    }

    [Fact]
    public void Truncated_Rtc_Is_Missing_Rtc_And_Full_Rtc_Before_Row_0_Is_A_White_Image()
    {
        // One row, then only two EOL codes: not an RTC, so the data ended early without its marker.
        foreach (int k in new[] { 0, 2 })
        {
            string tagged = k > 0 ? "1" : string.Empty;
            byte[] data = [.. CcittGroup3.Encode(Crop(Scan, 1), Options(k) with { EndOfBlock = false }), .. Bits(Eol + tagged + Eol + tagged)];
            AssertRejected(Entries(k), data, "RTC");

            PdfRenderResult result = Lenient(Entries(k), data);
            Assert.Contains(result.Warnings, w => w.Contains("after 1 of 50 rows without an RTC", StringComparison.Ordinal));
            AssertTopRowsThenWhite(Scan, 1, RenderedImage(result.Image));

            // A full RTC before the first row ends the image cleanly: every row is white.
            string rtc = string.Concat(Enumerable.Repeat(Eol + tagged, 6));
            AssertTopRowsThenWhite(Scan, 0, Extract(Entries(k), Bits(rtc)));
            AssertTopRowsThenWhite(Scan, 0, Extract(Entries(k, ("EndOfLine", PdfBoolean.True)), Bits(rtc)));
        }
    }

    [Fact]
    public void DamagedRowsBeforeError_Tolerates_Damaged_Rows_Between_Eol_Codes()
    {
        // Rows 0-9, a damaged row (a white run overflowing the 50-pixel row), then rows 11-49, all with EOL codes. The
        // damaged row repeats row 9.
        var expected = new RasterImage(Size, Size, PixelFormat.Mono1, Scan.ReadOnlyData.ToArray());
        for (int x = 0; x < Size; x++)
        {
            expected.SetPixel(x, 10, Scan.GetPixel(x, 9));
        }

        byte[] head = CcittGroup3.Encode(Crop(Scan, 10), Options(0) with { EndOfBlock = false, FillBitsBeforeEol = true });
        byte[] damaged = Bits("0000" + Eol + "11011" + "00110101"); // white 64 + 0: overflows the row
        byte[] tail = CcittGroup3.Encode(Scan.ReadOnlyData[(Scan.Stride * 11)..].ToArray(), Size, Size - 11, Options(0) with { FillBitsBeforeEol = true });
        byte[] data = [.. head, .. damaged, .. tail];

        AssertRejected(Entries(0, ("EndOfLine", PdfBoolean.True)), data, "overflows");
        AssertPixelsEqual(expected, Extract(Entries(0, ("EndOfLine", PdfBoolean.True), ("DamagedRowsBeforeError", I(1))), data));

        PdfRenderResult result = Lenient(Entries(0, ("EndOfLine", PdfBoolean.True), ("DamagedRowsBeforeError", I(3))), data);
        Assert.Contains(result.Warnings, w => w.Contains("1 damaged CCITT fax row(s) were repaired by repeating the preceding good row (or with white for the first row or consecutive damaged rows)", StringComparison.Ordinal));

        // /DamagedRowsBeforeError applies only with /EndOfLine true (ISO 32000-1 Table 11).
        AssertRejected(Entries(0, ("DamagedRowsBeforeError", I(5))), data, "overflows");
        AssertRejected(Entries(0, ("EndOfLine", PdfBoolean.False), ("DamagedRowsBeforeError", I(5))), data, "overflows");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void A_Damaged_Row_Repeats_The_Row_Above_And_A_Damaged_First_Row_Is_White(int k)
    {
        Assert.True(Enumerable.Range(0, Size).All(x => Scan.GetPixel(x, 47) == RgbaColor.Black), "row 47 is solid black");
        string tag = k > 0 ? "1" : string.Empty;
        byte[] damaged = Bits("0000" + Eol + tag + "11011" + "00110101"); // white 64 + 0: overflows the row
        CcittGroup3Options options = Options(k) with { FillBitsBeforeEol = true };
        List<(string Key, PdfObject Value)> entries = Entries(k, ("EndOfLine", PdfBoolean.True), ("DamagedRowsBeforeError", I(1)));

        // Row 48 is damaged right after the black row 47: it is black too.
        byte[] head = CcittGroup3.Encode(Crop(Scan, 48), options with { EndOfBlock = false });
        byte[] tail = CcittGroup3.Encode(Scan.ReadOnlyData[(Scan.Stride * 49)..].ToArray(), Size, 1, options);
        var expected = new RasterImage(Size, Size, PixelFormat.Mono1, Scan.ReadOnlyData.ToArray());
        for (int x = 0; x < Size; x++)
        {
            expected.SetPixel(x, 48, RgbaColor.Black);
        }

        AssertPixelsEqual(expected, Extract(entries, [.. head, .. damaged, .. tail]));

        // Row 0 is damaged: with no row above it, it is white.
        byte[] rest = CcittGroup3.Encode(Scan.ReadOnlyData[Scan.Stride..].ToArray(), Size, Size - 1, options);
        expected = new RasterImage(Size, Size, PixelFormat.Mono1, Scan.ReadOnlyData.ToArray());
        for (int x = 0; x < Size; x++)
        {
            expected.SetPixel(x, 0, RgbaColor.White);
        }

        AssertPixelsEqual(expected, Extract(entries, [.. damaged, .. rest]));
    }

    [Fact]
    public void Fuzzed_Group3_Data_Only_Fails_With_Pdf_Exceptions()
    {
        var rng = new Random(707);
        foreach (int k in new[] { 0, 2 })
        {
            byte[] seed = CcittGroup3.Encode(Scan, Options(k));
            for (int i = 0; i < 300; i++)
            {
                byte[] data = (byte[])seed.Clone();
                for (int e = rng.Next(1, 4); e > 0; e--)
                {
                    data[rng.Next(data.Length)] = (byte)rng.Next(256);
                }

                (string Key, PdfObject Value)[] extra =
                [
                    ("BlackIs1", rng.Next(2) == 0 ? PdfBoolean.True : PdfBoolean.False),
                    ("EndOfLine", rng.Next(2) == 0 ? PdfBoolean.True : PdfBoolean.False),
                    ("DamagedRowsBeforeError", I(rng.Next(3))),
                ];

                try
                {
                    RasterImage image = Extract(Entries(k, extra), data[..rng.Next(1, data.Length + 1)]);
                    Assert.Equal((Size, Size, PixelFormat.Mono1), (image.Width, image.Height, image.Format));
                }
                catch (PdfParseException)
                {
                    // a clean rejection
                }
            }
        }
    }

    // ---------------------------------------------------------------------------------------------------------

    private static CcittGroup3Options Options(int k) => k == 0
        ? new CcittGroup3Options { Mode = CcittGroup3Mode.OneDimensional }
        : new CcittGroup3Options { Mode = CcittGroup3Mode.TwoDimensional, K = k };

    private static List<(string Key, PdfObject Value)> Entries(int k, params (string Key, PdfObject Value)[] extra)
    {
        var parms = new List<(string Key, PdfObject Value)> { ("K", I(k)), ("Columns", I(Size)), ("Rows", I(Size)) };
        foreach ((string key, PdfObject value) in extra)
        {
            parms.RemoveAll(p => p.Key == key);
            parms.Add((key, value));
        }

        List<(string Key, PdfObject Value)> entries = ImageHeader(Size, Size, N("DeviceGray"), 1);
        entries.Add(("Filter", N("CCITTFaxDecode")));
        entries.Add(("DecodeParms", D([.. parms])));
        return entries;
    }

    /// <summary>Renders the image as a full page of a lenient document (50 x 50 points at 72 DPI).</summary>
    private static PdfRenderResult Lenient(List<(string Key, PdfObject Value)> entries, byte[] data)
    {
        byte[] pdf = ImagePdfBytes(writer => writer.WriteObject(new PdfStream(D([.. entries]), data)), "q 50 0 0 50 0 0 cm /Im0 Do Q");
        return PdfDocument.Open(pdf, PdfOpenOptions.LenientMode).Pages[0].RenderWithDiagnostics(new PdfRenderOptions { Dpi = 72 });
    }

    /// <summary>The 50 x 50 image area (bottom-left of the 100 x 100 page) of a lenient render, as Mono1.</summary>
    private static RasterImage RenderedImage(RasterImage page)
    {
        var image = new RasterImage(Size, Size, PixelFormat.Mono1);
        for (int y = 0; y < Size; y++)
        {
            for (int x = 0; x < Size; x++)
            {
                image.SetPixel(x, y, IsDark(page.GetPixel(x, y + (page.Height - Size))) ? RgbaColor.Black : RgbaColor.White);
            }
        }

        return image;
    }

    private static void AssertRejected(List<(string Key, PdfObject Value)> entries, byte[] data, string messagePart)
    {
        var ex = Assert.Throws<PdfParseException>(() => Extract(entries, data));
        Assert.Contains(messagePart, ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static RasterImage BuildScan()
    {
        var image = new RasterImage(Size, Size, PixelFormat.Mono1);
        for (int y = 0; y < Size; y++)
        {
            for (int x = 0; x < Size; x++)
            {
                bool glyph = y % 12 is >= 2 and <= 9 && x % 9 is >= 1 and <= 6
                    && (x % 9 == 1 || x % 9 == 6 || y % 12 == 2 || (x + y) % 7 == 0);
                bool ink = glyph || y == 47 || x == 2;
                image.SetPixel(x, y, ink ? RgbaColor.Black : RgbaColor.White);
            }
        }

        return image;
    }

    private static RasterImage Invert(RasterImage image)
    {
        var result = new RasterImage(image.Width, image.Height, PixelFormat.Mono1);
        for (int y = 0; y < image.Height; y++)
        {
            for (int x = 0; x < image.Width; x++)
            {
                result.SetPixel(x, y, image.GetPixel(x, y) == RgbaColor.White ? RgbaColor.Black : RgbaColor.White);
            }
        }

        return result;
    }

    private static void AssertTopRowsThenWhite(RasterImage source, int rows, RasterImage actual)
    {
        for (int y = 0; y < source.Height; y++)
        {
            for (int x = 0; x < source.Width; x++)
            {
                Assert.Equal(y < rows ? source.GetPixel(x, y) : RgbaColor.White, actual.GetPixel(x, y));
            }
        }
    }

    private static RasterImage Crop(RasterImage image, int rows) =>
        new(image.Width, rows, PixelFormat.Mono1, image.ReadOnlyData[..(image.Stride * rows)].ToArray());

    private static byte[] Bits(string bits)
    {
        byte[] bytes = new byte[(bits.Length + 7) / 8];
        for (int i = 0; i < bits.Length; i++)
        {
            if (bits[i] == '1')
            {
                bytes[i >> 3] |= (byte)(0x80 >> (i & 7));
            }
        }

        return bytes;
    }
}
