using System.Globalization;
using System.Text;
using DocuNet.Imaging.Ccitt;

namespace TestPdfGenerator;

/// <summary>
/// Builds realistically damaged PDFs for the lenient-mode resilience tests (<c>test-data/pdfs-corrupt</c>). Each
/// fixture is damaged in one specific way, the way files are damaged in the wild: interrupted downloads, broken
/// writers, mail gateways that prepend banners, and buggy incremental savers.
/// </summary>
internal static class CorruptFixtures
{
    /// <summary>Every fixture, by file name.</summary>
    public static IEnumerable<(string FileName, byte[] Bytes)> All()
    {
        yield return ("corrupt-01-truncated-eof-and-xref.pdf", TruncatedEofAndXref());
        yield return ("corrupt-02-garbage-prefix-and-suffix.pdf", GarbagePrefixAndSuffix());
        yield return ("corrupt-03-wrong-stream-length.pdf", WrongStreamLength());
        yield return ("corrupt-04-truncated-flate-content.pdf", TruncatedFlateContent());
        yield return ("corrupt-05-truncated-embedded-jpeg.pdf", TruncatedEmbeddedJpeg());
        yield return ("corrupt-06-broken-image-with-valid-content.pdf", BrokenImageWithValidContent());
        yield return ("corrupt-07-generation-mismatch.pdf", GenerationMismatch());
        yield return ("corrupt-08-truncated-ccitt-fax.pdf", TruncatedCcittFax());
    }

    // A 200 x 200 pt page with a blue rectangle at (40, 40)-(160, 160): the shape most fixtures must recover.
    private const string BlueRectangle = "0 0 1 rg 40 40 120 120 re f\n";

    /// <summary>
    /// 1. A valid one-page file (blue rectangle) cut off after its last object: the <c>xref</c> table, trailer,
    /// <c>startxref</c> and <c>%%EOF</c> are gone, as after an interrupted download.
    /// </summary>
    private static byte[] TruncatedEofAndXref()
    {
        var pdf = new PdfBuilder("1.4");
        int contentId = pdf.AddStreamObject("", Ascii(BlueRectangle));
        AddSinglePage(pdf, contentId, resources: null);
        return pdf.ToArrayWithoutXref();
    }

    /// <summary>
    /// 2. 2 KiB of junk (a mail-gateway banner) before <c>%PDF-</c>, garbage after <c>%%EOF</c>, and a
    /// <c>startxref</c> that points nowhere.
    /// </summary>
    private static byte[] GarbagePrefixAndSuffix()
    {
        var pdf = new PdfBuilder("1.4");
        int contentId = pdf.AddStreamObject("", Ascii(BlueRectangle));
        int catalogId = AddSinglePage(pdf, contentId, resources: null);
        byte[] body = pdf.FinishWithXrefTable(catalogId);

        // Point startxref at a bogus offset (past the end of the file).
        long realXref = PdfBuilder.FindLastStartXref(body);
        string text = Encoding.Latin1.GetString(body);
        int marker = text.LastIndexOf("startxref", StringComparison.Ordinal);
        string fixedTail = string.Create(CultureInfo.InvariantCulture, $"startxref\n{realXref}\n%%EOF\n");
        string brokenTail = string.Create(CultureInfo.InvariantCulture, $"startxref\n{realXref + 987_654}\n%%EOF\n");
        if (!text[marker..].Equals(fixedTail, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Unexpected file tail.");
        }

        byte[] broken = [.. body.AsSpan(0, marker), .. Encoding.Latin1.GetBytes(brokenTail)];

        var prefix = new StringBuilder();
        while (prefix.Length < 2048)
        {
            prefix.Append("X-Gateway-Notice: this attachment was scanned and rewrapped by a mail relay. ");
        }

        byte[] junkPrefix = Ascii(prefix.ToString(0, 2048));
        byte[] junkSuffix = [.. Ascii("\r\n--boundary-0123456789--\r\n"), 0x00, 0xFF, 0x13, 0x37, .. Ascii("trailing junk")];
        return [.. junkPrefix, .. broken, .. junkSuffix];
    }

    /// <summary>
    /// 3. Two vector content streams with wildly wrong <c>/Length</c> values: one far too short (blue rectangle),
    /// one far too long, past the end of the file (green rectangle).
    /// </summary>
    private static byte[] WrongStreamLength()
    {
        var pdf = new PdfBuilder("1.4");
        int tooShort = pdf.ReserveObjectId();
        pdf.WriteRawStreamObject(tooShort, "", Ascii(BlueRectangle), declaredLength: 7);
        int tooLong = pdf.ReserveObjectId();
        pdf.WriteRawStreamObject(tooLong, "", Ascii("0 1 0 rg 60 170 80 20 re f\n"), declaredLength: 9_999_999);

        int pageId = pdf.ReserveObjectId();
        int pagesId = pdf.AddObject($"<< /Type /Pages /Kids [{pageId} 0 R] /Count 1 >>");
        pdf.WriteObject(pageId, $"<< /Type /Page /Parent {pagesId} 0 R /MediaBox [0 0 200 200] /Contents [{tooShort} 0 R {tooLong} 0 R] >>");
        int catalogId = pdf.AddObject($"<< /Type /Catalog /Pages {pagesId} 0 R >>");
        return pdf.FinishWithXrefTable(catalogId);
    }

    /// <summary>
    /// 4. A Flate-compressed content stream whose compressed data is cut in half: the blue rectangle at its start
    /// survives, the red rectangle drawn at its end is lost.
    /// </summary>
    private static byte[] TruncatedFlateContent()
    {
        var content = new StringBuilder(BlueRectangle);
        for (int i = 0; i < 400; i++)
        {
            // Varied filler so the compressed stream is long enough to cut well after the first operators.
            content.Append(CultureInfo.InvariantCulture, $"% filler {i * 7919 % 10007} {i * 104729 % 99991:X} padding operand line\n");
        }

        content.Append("1 0 0 rg 0 0 30 30 re f\n");
        byte[] compressed = PdfBuilder.FlateEncode(Ascii(content.ToString()));
        byte[] truncated = compressed[..(compressed.Length / 2)];

        var pdf = new PdfBuilder("1.4");
        int contentId = pdf.AddStreamObject("/Filter /FlateDecode", truncated);
        int catalogId = AddSinglePage(pdf, contentId, resources: null);
        return pdf.FinishWithXrefTable(catalogId);
    }

    /// <summary>
    /// 5. A blue vector strip plus an embedded 16x16 four-quadrant JPEG (red, green / blue, yellow) whose scan is cut
    /// after the top two MCUs, with no <c>EOI</c> marker. The image is drawn at (20, 40)-(180, 200).
    /// </summary>
    private static byte[] TruncatedEmbeddedJpeg()
    {
        var pdf = new PdfBuilder("1.4");
        byte[] jpeg = MinimalJpeg.Create16x16ColorQuadrants(mcuCount: 2, writeEoi: false);
        int imageId = pdf.AddStreamObject(
            "/Type /XObject /Subtype /Image /Width 16 /Height 16 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode",
            jpeg);
        int contentId = pdf.AddStreamObject("", Ascii("0 0 1 rg 0 0 200 30 re f\nq 160 0 0 160 20 40 cm /Im0 Do Q\n"));
        int catalogId = AddSinglePage(pdf, contentId, $"<< /XObject << /Im0 {imageId} 0 R >> >>");
        return pdf.FinishWithXrefTable(catalogId);
    }

    /// <summary>
    /// 6. A green rectangle and, on the same page, an image XObject whose <c>/FlateDecode</c> data is garbage. The
    /// image must be skipped while the rectangles before and after it still render.
    /// </summary>
    private static byte[] BrokenImageWithValidContent()
    {
        var pdf = new PdfBuilder("1.4");
        byte[] garbage = new byte[256];
        for (int i = 0; i < garbage.Length; i++)
        {
            garbage[i] = (byte)((i * 73) + 41); // deterministic, not a zlib stream
        }

        int imageId = pdf.AddStreamObject(
            "/Type /XObject /Subtype /Image /Width 32 /Height 32 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /FlateDecode",
            garbage);
        string content = "0 1 0 rg 20 20 160 60 re f\nq 160 0 0 80 20 100 cm /Broken Do Q\n0 1 0 rg 20 185 160 10 re f\n";
        int contentId = pdf.AddStreamObject("", Ascii(content));
        int catalogId = AddSinglePage(pdf, contentId, $"<< /XObject << /Broken {imageId} 0 R >> >>");
        return pdf.FinishWithXrefTable(catalogId);
    }

    /// <summary>
    /// 7. The page's <c>/Contents 1 0 R</c> names generation 0, but object 1 was written (and listed in the xref)
    /// as <c>1 2 obj</c>. Strict readers resolve the reference to null; viewers use the object anyway.
    /// </summary>
    private static byte[] GenerationMismatch()
    {
        var pdf = new PdfBuilder("1.4");
        int contentId = pdf.ReserveObjectId();
        pdf.WriteRawStreamObject(contentId, "", Ascii(BlueRectangle), generation: 2);
        int catalogId = AddSinglePage(pdf, contentId, resources: null);
        return pdf.FinishWithXrefTable(catalogId);
    }

    /// <summary>
    /// 8. A 64x64 fax image (<c>/CCITTFaxDecode /K -1 /EndOfBlock true</c>) holding a black vertical bar in columns
    /// 16-47, whose data stops after the first 24 rows without the EOFB marker. Drawn 1:1 on a 64 x 64 pt page.
    /// </summary>
    private static byte[] TruncatedCcittFax()
    {
        const int Size = 64;
        const int EncodedRows = 24;
        const int RowBytes = Size / 8;
        byte[] rows = new byte[EncodedRows * RowBytes];
        for (int y = 0; y < EncodedRows; y++)
        {
            // Columns 16-47 black: bytes 2..5 of each row, with 1 = black.
            rows.AsSpan((y * RowBytes) + 2, 4).Fill(0xFF);
        }

        byte[] encoded = CcittGroup4.Encode(rows, Size, EncodedRows, new CcittGroup4Options { BlackIs1 = true, EndOfBlock = false });

        var pdf = new PdfBuilder("1.4");
        int imageId = pdf.AddStreamObject(
            "/Type /XObject /Subtype /Image /Width 64 /Height 64 /ColorSpace /DeviceGray /BitsPerComponent 1 " +
            "/Filter /CCITTFaxDecode /DecodeParms << /K -1 /Columns 64 /Rows 64 /EndOfBlock true >>",
            encoded);
        int contentId = pdf.AddStreamObject("", Ascii("q 64 0 0 64 0 0 cm /Fax Do Q\n"));
        int pageId = pdf.ReserveObjectId();
        int pagesId = pdf.AddObject($"<< /Type /Pages /Kids [{pageId} 0 R] /Count 1 >>");
        pdf.WriteObject(
            pageId,
            $"<< /Type /Page /Parent {pagesId} 0 R /MediaBox [0 0 64 64] /Resources << /XObject << /Fax {imageId} 0 R >> >> /Contents {contentId} 0 R >>");
        int catalogId = pdf.AddObject($"<< /Type /Catalog /Pages {pagesId} 0 R >>");
        return pdf.FinishWithXrefTable(catalogId);
    }

    /// <summary>Adds a 200 x 200 pt page, its page tree and catalog; returns the catalog's object number.</summary>
    private static int AddSinglePage(PdfBuilder pdf, int contentId, string? resources)
    {
        int pageId = pdf.ReserveObjectId();
        int pagesId = pdf.AddObject($"<< /Type /Pages /Kids [{pageId} 0 R] /Count 1 >>");
        string resourceEntry = resources is null ? string.Empty : $" /Resources {resources}";
        pdf.WriteObject(pageId, $"<< /Type /Page /Parent {pagesId} 0 R /MediaBox [0 0 200 200]{resourceEntry} /Contents {contentId} 0 R >>");
        return pdf.AddObject($"<< /Type /Catalog /Pages {pagesId} 0 R >>");
    }

    private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);
}
