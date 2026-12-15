using System.IO.Compression;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Ccitt;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;
using static DocuNet.Pdf.Tests.RenderTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary><c>/CCITTFaxDecode</c> (Group 4) image XObjects: extraction and rendering. Group 3 is covered by <see cref="PdfCcittGroup3Tests"/>.</summary>
public sealed class PdfCcittFaxDecodeTests
{
    private const int Size = 50;

    /// <summary>A 50 x 50 scanned-text-like page: glyph strokes, a rule and a margin line (Mono1, 1 = white).</summary>
    private static readonly RasterImage Scan = BuildScan();

    [Fact]
    public void Group4_Image_Extracts_To_Mono1()
    {
        RasterImage image = Extract(CcittEntries(), CcittGroup4.Encode(Scan));
        Assert.Equal(PixelFormat.Mono1, image.Format);
        AssertPixelsEqual(Scan, image);
    }

    [Fact]
    public void BlackIs1_Inverts_The_Samples_And_Decode_1_0_Restores_Them()
    {
        byte[] data = CcittGroup4.Encode(Scan);

        RasterImage inverted = Extract(CcittEntries(blackIs1: true), data);
        AssertPixelsEqual(Invert(Scan), inverted);

        RasterImage restored = Extract([.. CcittEntries(blackIs1: true), ("Decode", A(I(1), I(0)))], data);
        AssertPixelsEqual(Scan, restored);
    }

    [Fact]
    public void Image_Mask_Stencil_Paints_The_Black_Pixels()
    {
        List<(string Key, PdfObject Value)> entries = CcittEntries();
        entries.RemoveAll(e => e.Key is "ColorSpace" or "BitsPerComponent");
        entries.Add(("ImageMask", PdfBoolean.True));
        byte[] data = CcittGroup4.Encode(Scan);

        AssertPixelsEqual(Scan, Extract(entries, data)); // 0 = paint (black), 1 = leave (white)

        // Rendered through the general rasterizer (not the full-page fast path): red where the scan is black.
        byte[] pdf = PagePdf("1 0 0 rg q 50 0 0 50 25 25 cm /Im0 Do Q", writer =>
            [("XObject", D(("Im0", writer.WriteObject(new PdfStream(D([.. entries]), data)))))]);
        RasterImage page = Render(pdf);
        AssertPlacedAt(page, Scan, RgbaColor.White, new RgbaColor(255, 0, 0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Group4_Image_Renders_Pixel_Exact(bool blackIs1)
    {
        List<(string Key, PdfObject Value)> entries = CcittEntries(blackIs1);
        if (blackIs1)
        {
            entries.Add(("Decode", A(I(1), I(0))));
        }

        byte[] data = CcittGroup4.Encode(Scan);
        byte[] pdf = PagePdf("q 50 0 0 50 25 25 cm /Im0 Do Q", writer =>
            [("XObject", D(("Im0", writer.WriteObject(new PdfStream(D([.. entries]), data)))))]);

        RasterImage page = Render(pdf);
        Assert.Equal((100, 100), (page.Width, page.Height));
        AssertPlacedAt(page, Scan, RgbaColor.White, RgbaColor.Black);

        // A full-page image takes the native fast path and comes back as the decoded Mono1 image itself.
        RasterImage full = Render(ImagePdfBytes(writer => writer.WriteObject(new PdfStream(D([.. entries]), data))), dpi: 36);
        AssertPixelsEqual(Scan, full.Format == PixelFormat.Mono1 ? full : full.ConvertTo(PixelFormat.Mono1));
    }

    [Fact]
    public void Parameters_Columns_Rows_EncodedByteAlign_And_A_Filter_Chain()
    {
        // With /EndOfBlock false, /Rows shorter than /Height caps the decoded rows; the remaining rows are white.
        RasterImage top = Crop(Scan, Size / 2);
        List<(string Key, PdfObject Value)> entries = CcittEntries();
        entries.RemoveAll(e => e.Key == "DecodeParms");
        entries.Add(("DecodeParms", D(("K", I(-1)), ("Columns", I(Size)), ("Rows", I(Size / 2)), ("EndOfBlock", PdfBoolean.False))));
        RasterImage partial = Extract(entries, CcittGroup4.Encode(top, new CcittGroup4Options { EndOfBlock = false }));
        AssertTopRowsThenWhite(Scan, Size / 2, partial);

        // An early EOFB also ends the image, leaving the remaining rows white.
        RasterImage early = Extract(CcittEntries(), CcittGroup4.Encode(top));
        AssertTopRowsThenWhite(Scan, Size / 2, early);

        // Byte-aligned rows.
        byte[] aligned = CcittGroup4.Encode(Scan, new CcittGroup4Options { EncodedByteAlign = true });
        AssertPixelsEqual(Scan, Extract(CcittEntries(extra: ("EncodedByteAlign", PdfBoolean.True)), aligned));

        // [/FlateDecode /CCITTFaxDecode] with a parallel /DecodeParms array, and no /BitsPerComponent at all.
        entries = CcittEntries();
        entries.RemoveAll(e => e.Key is "Filter" or "DecodeParms" or "BitsPerComponent");
        entries.Add(("Filter", A(N("FlateDecode"), N("CCITTFaxDecode"))));
        entries.Add(("DecodeParms", A(PdfNull.Instance, D(("K", I(-1)), ("Columns", I(Size))))));
        AssertPixelsEqual(Scan, Extract(entries, Zlib(CcittGroup4.Encode(Scan))));

        // The abbreviated filter name of inline-image syntax.
        entries = CcittEntries();
        entries.RemoveAll(e => e.Key == "Filter");
        entries.Add(("Filter", N("CCF")));
        AssertPixelsEqual(Scan, Extract(entries, CcittGroup4.Encode(Scan)));
    }

    [Fact]
    public void EndOfBlock_True_Ignores_Rows_And_Decodes_Up_To_Height()
    {
        // ISO 32000-1 Table 11: with /EndOfBlock true (here explicit, and by default) the data ends with EOFB and
        // /Rows is not used, so all four encoded rows decode even though /Rows says 2.
        RasterImage four = Crop(Scan, 4);
        byte[] data = CcittGroup4.Encode(four); // four rows + EOFB
        foreach (bool explicitFlag in new[] { true, false })
        {
            var parms = new List<(string Key, PdfObject Value)> { ("K", I(-1)), ("Columns", I(Size)), ("Rows", I(2)) };
            if (explicitFlag)
            {
                parms.Add(("EndOfBlock", PdfBoolean.True));
            }

            List<(string Key, PdfObject Value)> entries = ImageHeader(Size, 4, N("DeviceGray"), 1);
            entries.Add(("Filter", N("CCITTFaxDecode")));
            entries.Add(("DecodeParms", D([.. parms])));
            AssertPixelsEqual(four, Extract(entries, data));
        }
    }

    [Fact]
    public void Columns_Defaults_To_1728()
    {
        const int FaxWidth = 1728;
        var line = new RasterImage(FaxWidth, 3, PixelFormat.Mono1);
        for (int y = 0; y < 3; y++)
        {
            for (int x = 0; x < FaxWidth; x++)
            {
                line.SetPixel(x, y, (x / 13 + y) % 3 == 0 ? RgbaColor.Black : RgbaColor.White);
            }
        }

        List<(string Key, PdfObject Value)> entries = ImageHeader(FaxWidth, 3, N("DeviceGray"), 1);
        entries.Add(("Filter", N("CCITTFaxDecode")));
        entries.Add(("DecodeParms", D(("K", I(-1)))));
        AssertPixelsEqual(line, Extract(entries, CcittGroup4.Encode(line)));

        // A /Width other than 1728 without /Columns no longer silently borrows /Width.
        List<(string Key, PdfObject Value)> noColumns = CcittEntries();
        noColumns.RemoveAll(e => e.Key == "DecodeParms");
        noColumns.Add(("DecodeParms", D(("K", I(-1)))));
        AssertRejected(noColumns, CcittGroup4.Encode(Scan), "Columns 1728");
    }

    [Theory]
    [InlineData("Rows", "name")]
    [InlineData("Rows", "negative")]
    [InlineData("Rows", "real")]
    [InlineData("Columns", "negative")]
    [InlineData("K", "name")]
    [InlineData("DamagedRowsBeforeError", "negative")]
    [InlineData("DamagedRowsBeforeError", "boolean")]
    [InlineData("EndOfBlock", "integer")]
    [InlineData("BlackIs1", "name")]
    [InlineData("EncodedByteAlign", "integer")]
    [InlineData("EndOfLine", "name")]
    public void Wrongly_Typed_Parameters_Are_Rejected(string key, string kind)
    {
        PdfObject value = kind switch
        {
            "name" => N("true"),
            "negative" => I(-3),
            "real" => new PdfReal(2.5),
            "boolean" => PdfBoolean.True,
            _ => I(1),
        };

        AssertRejected(CcittEntries(extra: (key, value)), CcittGroup4.Encode(Scan), "/" + key);
    }

    [Fact]
    public void Valid_Optional_Parameters_Are_Accepted()
    {
        List<(string Key, PdfObject Value)> entries = CcittEntries();
        entries.RemoveAll(e => e.Key == "DecodeParms");
        entries.Add(("DecodeParms", D(
            ("K", I(-1)), ("Columns", I(Size)), ("Rows", I(0)), ("EndOfLine", PdfBoolean.False),
            ("DamagedRowsBeforeError", I(0)), ("EncodedByteAlign", PdfBoolean.False), ("EndOfBlock", PdfBoolean.True))));
        AssertPixelsEqual(Scan, Extract(entries, CcittGroup4.Encode(Scan)));
    }

    [Fact]
    public void Group4_Image_With_An_SMask_Extracts_And_Renders_Its_Alpha()
    {
        // Alpha: transparent in the left half, opaque in the right half.
        byte[] alpha = new byte[Size * Size];
        for (int y = 0; y < Size; y++)
        {
            alpha.AsSpan((y * Size) + (Size / 2), Size / 2).Fill(255);
        }

        PdfIndirectReference WriteImage(PdfWriter writer)
        {
            PdfIndirectReference mask = writer.WriteObject(new PdfStream(D([.. ImageHeader(Size, Size, N("DeviceGray"), 8)]), alpha));
            List<(string Key, PdfObject Value)> entries = CcittEntries();
            entries.Add(("SMask", mask));
            return writer.WriteObject(new PdfStream(D([.. entries]), CcittGroup4.Encode(Scan)));
        }

        RasterImage extracted = SingleImage(ImagePdf(WriteImage)).ToRasterImage();
        Assert.Equal(PixelFormat.Rgba32, extracted.Format);
        for (int y = 0; y < Size; y++)
        {
            for (int x = 0; x < Size; x++)
            {
                RgbaColor scan = Scan.GetPixel(x, y);
                Assert.Equal(new RgbaColor(scan.R, scan.G, scan.B, x < Size / 2 ? (byte)0 : (byte)255), extracted.GetPixel(x, y));
            }
        }

        // Rendered over a red page: red shows through the transparent half, the scan covers the opaque half.
        byte[] pdf = PagePdf("1 0 0 rg 0 0 100 100 re f q 50 0 0 50 25 25 cm /Im0 Do Q", writer =>
            [("XObject", D(("Im0", WriteImage(writer))))]);
        RasterImage page = Render(pdf);
        var red = new RgbaColor(255, 0, 0);
        for (int y = 25; y < 75; y++)
        {
            for (int x = 25; x < 75; x++)
            {
                RgbaColor expected = x - 25 < Size / 2 ? red : Scan.GetPixel(x - 25, y - 25);
                if (page.GetPixel(x, y) != expected)
                {
                    Assert.Fail($"page pixel ({x},{y}): expected {expected}, got {page.GetPixel(x, y)}");
                }
            }
        }

        Assert.Equal(red, page.GetPixel(10, 10));
    }

    [Fact]
    public void Unsupported_Or_Corrupt_Fax_Images_Are_Rejected_And_Skipped_By_The_Renderer()
    {
        byte[] data = CcittGroup4.Encode(Scan);

        AssertRejected(CcittEntries(extra: ("EndOfLine", PdfBoolean.True)), data, "EndOfLine");
        AssertRejected(CcittEntries(extra: ("Columns", I(Size + 1))), data, "Columns");

        List<(string Key, PdfObject Value)> eightBit = CcittEntries();
        eightBit.RemoveAll(e => e.Key == "BitsPerComponent");
        eightBit.Add(("BitsPerComponent", I(8)));
        AssertRejected(eightBit, data, "1-bit");

        List<(string Key, PdfObject Value)> trailing = CcittEntries();
        trailing.RemoveAll(e => e.Key is "Filter" or "DecodeParms");
        trailing.Add(("Filter", A(N("CCITTFaxDecode"), N("FlateDecode"))));
        trailing.Add(("DecodeParms", A(D(("K", I(-1))), PdfNull.Instance)));
        AssertRejected(trailing, data, "follow");

        byte[] corrupt = [0x02, 0x13, 0x37]; // the uncompressed-mode extension code
        AssertRejected(CcittEntries(), corrupt, "CCITT");

        // The renderer skips the broken image and still renders the page.
        byte[] pdf = PagePdf("q 50 0 0 50 25 25 cm /Im0 Do Q", writer =>
            [("XObject", D(("Im0", writer.WriteObject(new PdfStream(D([.. CcittEntries()]), corrupt)))))]);
        RasterImage page = Render(pdf);
        Assert.Equal(RgbaColor.White, page.GetPixel(50, 50));
    }

    [Fact]
    public void Fuzzed_Fax_Data_Only_Fails_With_Pdf_Or_Image_Exceptions()
    {
        var rng = new Random(606);
        byte[] seed = CcittGroup4.Encode(Scan);
        for (int i = 0; i < 400; i++)
        {
            byte[] data = (byte[])seed.Clone();
            for (int e = rng.Next(1, 4); e > 0; e--)
            {
                data[rng.Next(data.Length)] = (byte)rng.Next(256);
            }

            try
            {
                RasterImage image = Extract(CcittEntries(blackIs1: rng.Next(2) == 0), data[..rng.Next(1, data.Length + 1)]);
                Assert.Equal((Size, Size, PixelFormat.Mono1), (image.Width, image.Height, image.Format));
            }
            catch (PdfParseException)
            {
                // a clean rejection
            }
        }
    }

    // ---------------------------------------------------------------------------------------------------------

    private static List<(string Key, PdfObject Value)> CcittEntries(bool blackIs1 = false, int k = -1, (string Key, PdfObject Value)? extra = null)
    {
        var parms = new List<(string Key, PdfObject Value)> { ("K", I(k)), ("Columns", I(Size)), ("Rows", I(Size)), ("BlackIs1", blackIs1 ? PdfBoolean.True : PdfBoolean.False) };
        if (extra is { } e)
        {
            parms.RemoveAll(p => p.Key == e.Key);
            parms.Add(e);
        }

        List<(string Key, PdfObject Value)> entries = ImageHeader(Size, Size, N("DeviceGray"), 1);
        entries.Add(("Filter", N("CCITTFaxDecode")));
        entries.Add(("DecodeParms", D([.. parms])));
        return entries;
    }

    private static void AssertRejected(List<(string Key, PdfObject Value)> entries, byte[] data, string messagePart)
    {
        var ex = Assert.Throws<PdfParseException>(() => Extract(entries, data));
        Assert.Contains(messagePart, ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Asserts that <paramref name="image"/> appears 1:1 at (25, 25) of a 100 x 100 render, white elsewhere.</summary>
    private static void AssertPlacedAt(RasterImage page, RasterImage image, RgbaColor white, RgbaColor black)
    {
        for (int y = 0; y < page.Height; y++)
        {
            for (int x = 0; x < page.Width; x++)
            {
                bool inside = x is >= 25 and < 75 && y is >= 25 and < 75;
                RgbaColor expected = inside && image.GetPixel(x - 25, y - 25) == RgbaColor.Black ? black : white;
                if (page.GetPixel(x, y) != expected)
                {
                    Assert.Fail($"page pixel ({x},{y}): expected {expected}, got {page.GetPixel(x, y)}");
                }
            }
        }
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

    private static byte[] Zlib(byte[] data)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(data);
        }

        return output.ToArray();
    }
}
