using System.Text;
using TestPdfGenerator;

// Usage: TestPdfGenerator [<output-dir>] [--corrupt <corrupt-output-dir>]
// With no arguments, writes the valid fixtures to test-data/pdfs and the damaged ones to test-data/pdfs-corrupt.
string testData = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "test-data"));
string outputDir = Path.Combine(testData, "pdfs");
string corruptDir = Path.Combine(testData, "pdfs-corrupt");
int corruptFlag = Array.IndexOf(args, "--corrupt");
if (corruptFlag >= 0 && corruptFlag + 1 < args.Length)
{
    corruptDir = Path.GetFullPath(args[corruptFlag + 1]);
}

if (args.Length > 0 && corruptFlag != 0)
{
    outputDir = Path.GetFullPath(args[0]);
}

Directory.CreateDirectory(outputDir);

WriteFixture(outputDir, "01-minimal-uncompressed.pdf", BuildMinimalUncompressed());
WriteFixture(outputDir, "02-flate-compressed-stream.pdf", BuildFlateCompressed());
WriteFixture(outputDir, "03-chained-stream-filters.pdf", BuildChainedStreamFilters());
WriteFixture(outputDir, "04-multipage-text-and-state.pdf", BuildMultiPageTextAndState());
WriteFixture(outputDir, "05-embedded-images.pdf", BuildEmbeddedImages());
WriteFixture(outputDir, "06-incremental-update.pdf", BuildIncrementalUpdate());
WriteFixture(outputDir, "07-xref-stream-pdf15.pdf", BuildXrefStreamPdf15());
Console.WriteLine($"Generated 7 test PDFs in: {outputDir}");

Directory.CreateDirectory(corruptDir);
int corruptCount = 0;
foreach ((string fileName, byte[] bytes) in CorruptFixtures.All())
{
    WriteFixture(corruptDir, fileName, bytes);
    corruptCount++;
}

Console.WriteLine($"Generated {corruptCount} corrupted test PDFs in: {corruptDir}");
return;

static void WriteFixture(string directory, string fileName, byte[] bytes)
{
    string path = Path.Combine(directory, fileName);
    File.WriteAllBytes(path, bytes);
    Console.WriteLine($"  {fileName,-50} {bytes.Length,6:N0} bytes");
}

// -----------------------------------------------------------------------------
// 1. Minimal Uncompressed PDF 1.4
//    Open this in any text editor to see the raw PDF object & stream structure.
// -----------------------------------------------------------------------------
static byte[] BuildMinimalUncompressed()
{
    var pdf = new PdfBuilder("1.4", includeBinaryComment: false);

    string content = """
        % Filled blue rectangle
        0.15 0.45 0.85 rg
        72 580 200 120 re f

        % Stroked red triangle
        0.85 0.20 0.20 RG
        4 w
        320 580 m
        420 700 l
        520 580 l
        s

        % Thick green baseline
        0.15 0.65 0.30 RG
        6 w
        72 520 m
        520 520 l
        S
        """;

    int contentId = pdf.AddStreamObject("", Encoding.ASCII.GetBytes(content));
    int pageId = pdf.ReserveObjectId();
    int pagesId = pdf.AddObject($"<< /Type /Pages /Kids [{pageId} 0 R] /Count 1 >>");
    pdf.WriteObject(pageId, $"<< /Type /Page /Parent {pagesId} 0 R /MediaBox [0 0 612 792] /Contents {contentId} 0 R >>");
    int catalogId = pdf.AddObject($"<< /Type /Catalog /Pages {pagesId} 0 R >>");

    return pdf.FinishWithXrefTable(catalogId);
}

// -----------------------------------------------------------------------------
// 2. FlateDecode Compressed Stream (zlib / RFC 1950)
//    Tests zlib stream decompression, paths, and cubic Bezier curves.
// -----------------------------------------------------------------------------
static byte[] BuildFlateCompressed()
{
    var pdf = new PdfBuilder("1.4");

    string content = """
        % Background panel
        0.95 0.96 0.98 rg
        36 36 540 720 re f

        % Color swatch bars
        0.90 0.25 0.25 rg 72 640 100 60 re f
        0.25 0.75 0.35 rg 192 640 100 60 re f
        0.20 0.45 0.90 rg 312 640 100 60 re f
        0.95 0.75 0.15 rg 432 640 100 60 re f

        % Cubic Bezier wave (operator 'c')
        0.15 0.15 0.25 RG
        3 w
        72 480 m
        180 600 300 360 520 480 c
        S
        """;

    byte[] compressed = PdfBuilder.FlateEncode(Encoding.ASCII.GetBytes(content));
    int contentId = pdf.AddStreamObject("/Filter /FlateDecode", compressed);
    int pageId = pdf.ReserveObjectId();
    int pagesId = pdf.AddObject($"<< /Type /Pages /Kids [{pageId} 0 R] /Count 1 >>");
    pdf.WriteObject(pageId, $"<< /Type /Page /Parent {pagesId} 0 R /MediaBox [0 0 612 792] /Contents {contentId} 0 R >>");
    int catalogId = pdf.AddObject($"<< /Type /Catalog /Pages {pagesId} 0 R >>");

    return pdf.FinishWithXrefTable(catalogId);
}

// -----------------------------------------------------------------------------
// 3. Chained Stream Filters + Multiple Content Streams per Page
//    Tests /ASCIIHexDecode, /ASCII85Decode, and [/ASCII85Decode /FlateDecode]
//    plus /Contents as an array of 3 separate stream objects.
// -----------------------------------------------------------------------------
static byte[] BuildChainedStreamFilters()
{
    var pdf = new PdfBuilder("1.4");

    // Stream A: /ASCIIHexDecode
    byte[] streamA = PdfBuilder.AsciiHexEncode(Encoding.ASCII.GetBytes("0.85 0.25 0.25 rg 72 600 140 100 re f\n"));
    int idA = pdf.AddStreamObject("/Filter /ASCIIHexDecode", streamA);

    // Stream B: /ASCII85Decode
    byte[] streamB = PdfBuilder.Ascii85Encode(Encoding.ASCII.GetBytes("0.20 0.70 0.35 rg 236 600 140 100 re f\n"));
    int idB = pdf.AddStreamObject("/Filter /ASCII85Decode", streamB);

    // Stream C: Chained filters [/ASCII85Decode /FlateDecode]
    // Encoding order is Flate first, then ASCII85; PDF reader decodes left-to-right (ASCII85 -> Flate).
    byte[] rawC = Encoding.ASCII.GetBytes("0.20 0.45 0.85 rg 400 600 140 100 re f\n");
    byte[] streamC = PdfBuilder.Ascii85Encode(PdfBuilder.FlateEncode(rawC));
    int idC = pdf.AddStreamObject("/Filter [/ASCII85Decode /FlateDecode]", streamC);

    int pageId = pdf.ReserveObjectId();
    int pagesId = pdf.AddObject($"<< /Type /Pages /Kids [{pageId} 0 R] /Count 1 >>");
    pdf.WriteObject(pageId, $"<< /Type /Page /Parent {pagesId} 0 R /MediaBox [0 0 612 792] /Contents [{idA} 0 R {idB} 0 R {idC} 0 R] >>");
    int catalogId = pdf.AddObject($"<< /Type /Catalog /Pages {pagesId} 0 R >>");

    return pdf.FinishWithXrefTable(catalogId);
}

// -----------------------------------------------------------------------------
// 4. Multi-Page PDF with Standard 14 Fonts, Text Operators, and Graphics State
//    Tests multiple page sizes/orientations, q/Q state stack, cm transforms,
//    and text operators (BT, ET, Tf, Td, Tj, TJ).
// -----------------------------------------------------------------------------
static byte[] BuildMultiPageTextAndState()
{
    var pdf = new PdfBuilder("1.4");

    int fontHelv = pdf.AddObject("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
    int fontBold = pdf.AddObject("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold >>");
    int fontMono = pdf.AddObject("<< /Type /Font /Subtype /Type1 /BaseFont /Courier >>");
    string resources = $"<< /Font << /F1 {fontHelv} 0 R /F2 {fontBold} 0 R /F3 {fontMono} 0 R >> >>";

    // Page 1: US Letter Portrait (612 x 792)
    string page1Content = """
        BT
          /F2 24 Tf
          72 720 Td
          (DocuNet Multi-Page Test) Tj
          /F1 12 Tf
          0 -32 Td
          (Page 1: US Letter Portrait - 612 x 792 pt) Tj
          /F3 11 Tf
          0 -24 Td
          [(Kerning ) -80 (test ) 120 (with TJ operator)] TJ
        ET
        q
          0.10 0.50 0.80 rg
          1 0 0 1 72 560 cm
          0 0 180 60 re f
        Q
        """;

    // Page 2: US Letter Landscape (792 x 612)
    string page2Content = """
        BT
          /F2 22 Tf
          72 540 Td
          (Page 2: Landscape Orientation - 792 x 612 pt) Tj
          /F1 12 Tf
          0 -28 Td
          (Testing graphics state save/restore with rotated transform:) Tj
        ET
        q
          0.85 0.35 0.15 rg
          0.866 0.5 -0.5 0.866 220 260 cm
          0 0 160 80 re f
        Q
        """;

    // Page 3: A4 Portrait (595 x 842)
    string page3Content = """
        BT
          /F2 22 Tf
          72 770 Td
          (Page 3: A4 Portrait - 595 x 842 pt) Tj
          /F3 11 Tf
          0 -30 Td
          (Escaped parens: \(hello\) and backslash: \\) Tj
        ET
        """;

    int c1 = pdf.AddStreamObject("/Filter /FlateDecode", PdfBuilder.FlateEncode(Encoding.ASCII.GetBytes(page1Content)));
    int c2 = pdf.AddStreamObject("/Filter /FlateDecode", PdfBuilder.FlateEncode(Encoding.ASCII.GetBytes(page2Content)));
    int c3 = pdf.AddStreamObject("/Filter /FlateDecode", PdfBuilder.FlateEncode(Encoding.ASCII.GetBytes(page3Content)));

    int p1 = pdf.ReserveObjectId();
    int p2 = pdf.ReserveObjectId();
    int p3 = pdf.ReserveObjectId();
    int pagesId = pdf.AddObject($"<< /Type /Pages /Kids [{p1} 0 R {p2} 0 R {p3} 0 R] /Count 3 >>");

    pdf.WriteObject(p1, $"<< /Type /Page /Parent {pagesId} 0 R /MediaBox [0 0 612 792] /Resources {resources} /Contents {c1} 0 R >>");
    pdf.WriteObject(p2, $"<< /Type /Page /Parent {pagesId} 0 R /MediaBox [0 0 792 612] /Resources {resources} /Contents {c2} 0 R >>");
    pdf.WriteObject(p3, $"<< /Type /Page /Parent {pagesId} 0 R /MediaBox [0 0 595 842] /Resources {resources} /Contents {c3} 0 R >>");

    int catalogId = pdf.AddObject($"<< /Type /Catalog /Pages {pagesId} 0 R >>");
    return pdf.FinishWithXrefTable(catalogId);
}

// -----------------------------------------------------------------------------
// 5. Embedded Image XObjects (RGB Flate, Grayscale Flate, 1-bit Mono, JPEG DCTDecode)
//    Tests /Subtype /Image streams across color spaces, bit depths, and codecs.
// -----------------------------------------------------------------------------
static byte[] BuildEmbeddedImages()
{
    var pdf = new PdfBuilder("1.4");

    // 16x16 RGB888 gradient (FlateDecode)
    byte[] rgbRaw = new byte[16 * 16 * 3];
    for (int y = 0; y < 16; y++)
    {
        for (int x = 0; x < 16; x++)
        {
            int idx = (y * 16 + x) * 3;
            rgbRaw[idx] = (byte)(x * 17);
            rgbRaw[idx + 1] = (byte)(y * 17);
            rgbRaw[idx + 2] = 160;
        }
    }

    int imRgb = pdf.AddStreamObject(
        "/Type /XObject /Subtype /Image /Width 16 /Height 16 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /FlateDecode",
        PdfBuilder.FlateEncode(rgbRaw));

    // 16x16 8-bit Grayscale ramp (FlateDecode)
    byte[] grayRaw = new byte[16 * 16];
    for (int y = 0; y < 16; y++)
    {
        for (int x = 0; x < 16; x++)
        {
            grayRaw[y * 16 + x] = (byte)(((x + y) * 255) / 30);
        }
    }

    int imGray = pdf.AddStreamObject(
        "/Type /XObject /Subtype /Image /Width 16 /Height 16 /ColorSpace /DeviceGray /BitsPerComponent 8 /Filter /FlateDecode",
        PdfBuilder.FlateEncode(grayRaw));

    // 16x16 1-bit Monochrome checkerboard (2 bytes per row, 16 rows = 32 bytes)
    byte[] monoRaw = new byte[16 * 2];
    for (int y = 0; y < 16; y++)
    {
        byte pattern = (y % 2 == 0) ? (byte)0b10101010 : (byte)0b01010101;
        monoRaw[y * 2] = pattern;
        monoRaw[y * 2 + 1] = pattern;
    }

    int imMono = pdf.AddStreamObject(
        "/Type /XObject /Subtype /Image /Width 16 /Height 16 /ColorSpace /DeviceGray /BitsPerComponent 1",
        monoRaw);

    // 16x16 JPEG embedded via /DCTDecode
    byte[] jpegBytes = MinimalJpeg.Create16x16ColorQuadrants();
    int imJpeg = pdf.AddStreamObject(
        "/Type /XObject /Subtype /Image /Width 16 /Height 16 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode",
        jpegBytes);

    int fontId = pdf.AddObject("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");

    string content = """
        BT /F1 14 Tf 72 740 Td (Embedded Image XObject Fixtures) Tj ET

        BT /F1 10 Tf 72 700 Td (1. RGB888 FlateDecode) Tj ET
        q 160 0 0 160 72 520 cm /ImRgb Do Q

        BT /F1 10 Tf 320 700 Td (2. Gray8 FlateDecode) Tj ET
        q 160 0 0 160 320 520 cm /ImGray Do Q

        BT /F1 10 Tf 72 470 Td (3. 1-bit Monochrome Raw) Tj ET
        q 160 0 0 160 72 290 cm /ImMono Do Q

        BT /F1 10 Tf 320 470 Td (4. JPEG DCTDecode) Tj ET
        q 160 0 0 160 320 290 cm /ImJpeg Do Q
        """;

    int contentId = pdf.AddStreamObject("/Filter /FlateDecode", PdfBuilder.FlateEncode(Encoding.ASCII.GetBytes(content)));
    string resources = $"<< /Font << /F1 {fontId} 0 R >> /XObject << /ImRgb {imRgb} 0 R /ImGray {imGray} 0 R /ImMono {imMono} 0 R /ImJpeg {imJpeg} 0 R >> >>";

    int pageId = pdf.ReserveObjectId();
    int pagesId = pdf.AddObject($"<< /Type /Pages /Kids [{pageId} 0 R] /Count 1 >>");
    pdf.WriteObject(pageId, $"<< /Type /Page /Parent {pagesId} 0 R /MediaBox [0 0 612 792] /Resources {resources} /Contents {contentId} 0 R >>");
    int catalogId = pdf.AddObject($"<< /Type /Catalog /Pages {pagesId} 0 R >>");

    return pdf.FinishWithXrefTable(catalogId);
}

// -----------------------------------------------------------------------------
// 6. Incremental Update PDF (multiple xref sections + /Prev chain)
//    Tests that a parser reads the LATEST trailer first and follows /Prev,
//    shadowing object 1 (the original content stream) with a newer revision.
// -----------------------------------------------------------------------------
static byte[] BuildIncrementalUpdate()
{
    var pdf = new PdfBuilder("1.4", includeBinaryComment: false);

    // Original revision: red box
    int contentId = pdf.AddStreamObject("", Encoding.ASCII.GetBytes("0.9 0.1 0.1 rg 100 500 200 150 re f\n"));
    int pageId = pdf.ReserveObjectId();
    int pagesId = pdf.AddObject($"<< /Type /Pages /Kids [{pageId} 0 R] /Count 1 >>");
    pdf.WriteObject(pageId, $"<< /Type /Page /Parent {pagesId} 0 R /MediaBox [0 0 612 792] /Contents {contentId} 0 R >>");
    int catalogId = pdf.AddObject($"<< /Type /Catalog /Pages {pagesId} 0 R >>");

    byte[] v1 = pdf.FinishWithXrefTable(catalogId);
    long prevXref = PdfBuilder.FindLastStartXref(v1);

    // Incremental update: replaces object 1 with a green box + border
    byte[] updatedContent = Encoding.ASCII.GetBytes(
        "0.15 0.70 0.30 rg 100 500 200 150 re f\n0 0 0 RG 3 w 100 500 200 150 re S\n");

    return PdfBuilder.AppendIncrementalUpdate(
        v1,
        prevXref,
        catalogId,
        newTotalSize: catalogId + 1,
        new Dictionary<int, (string DictEntries, byte[]? StreamBytes, string? RawBody)>
        {
            [contentId] = ("", updatedContent, null)
        });
}

// -----------------------------------------------------------------------------
// 7. PDF 1.5+ Cross-Reference Stream (/Type /XRef) + Object Stream (/Type /ObjStm)
//    Modern PDFs omit the ASCII xref table entirely and pack non-stream objects
//    inside compressed /ObjStm containers.
// -----------------------------------------------------------------------------
static byte[] BuildXrefStreamPdf15()
{
    var pdf = new PdfBuilder("1.5");

    // Object 1: compressed page content stream (stream objects cannot live inside /ObjStm)
    string pageContent = "0.25 0.35 0.75 rg 72 600 468 100 re f\n";
    int contentId = pdf.AddStreamObject("/Filter /FlateDecode", PdfBuilder.FlateEncode(Encoding.ASCII.GetBytes(pageContent)));

    // Reserve IDs 2, 3, 4 for objects that will live inside Object Stream 5
    int catalogId = pdf.ReserveObjectId(); // 2
    int pagesId = pdf.ReserveObjectId();   // 3
    int pageId = pdf.ReserveObjectId();    // 4

    string obj2 = $"<< /Type /Catalog /Pages {pagesId} 0 R >>";
    string obj3 = $"<< /Type /Pages /Kids [{pageId} 0 R] /Count 1 >>";
    string obj4 = $"<< /Type /Page /Parent {pagesId} 0 R /MediaBox [0 0 612 792] /Contents {contentId} 0 R >>";

    // Build /ObjStm payload: header "<id> <relativeOffset> ..." followed by object bodies
    int offset2 = 0;
    int offset3 = obj2.Length + 1;
    int offset4 = offset3 + obj3.Length + 1;
    string header = $"{catalogId} {offset2} {pagesId} {offset3} {pageId} {offset4}\n";
    string body = $"{obj2}\n{obj3}\n{obj4}\n";

    byte[] objStmBytes = PdfBuilder.FlateEncode(Encoding.ASCII.GetBytes(header + body));
    int objStmId = pdf.AddStreamObject(
        $"/Type /ObjStm /N 3 /First {header.Length} /Filter /FlateDecode",
        objStmBytes);

    var compressedMap = new Dictionary<int, (int ObjStmId, int IndexInStream)>
    {
        [catalogId] = (objStmId, 0),
        [pagesId] = (objStmId, 1),
        [pageId] = (objStmId, 2)
    };

    return pdf.FinishWithXrefStream(catalogId, compressedMap);
}
