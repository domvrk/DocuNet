using System.Buffers.Binary;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Tiff;
using Xunit;

namespace DocuNet.Imaging.Tests;

/// <summary>
/// Strip-table validation cost for multi-page TIFFs whose pages point at the same (or overlapping) large
/// <c>StripOffsets</c>/<c>StripByteCounts</c> tables: validation must stay linear in the file, not pages × strips.
/// </summary>
public sealed class TiffSharedStripTableTests
{
    private const int Strips = 50_000;

    [Fact]
    public void Pages_Sharing_One_Large_Strip_Table_Validate_It_Once()
    {
        // 2,000 pages × 50,000 strips would be 100 million strip checks if every page re-validated the shared table,
        // far past the document-wide validation budget (about twice the file size): only deduplication lets this decode.
        const int pageCount = 2_000;
        byte[] tiff = BuildTiff(pageCount, tableShift: 0);
        var limits = ImageDecodeLimits.Default with { MaxPages = pageCount };

        Document document = new TiffCodec(limits).Decode(new MemoryStream(tiff));

        Assert.Equal(pageCount, document.Pages.Count);

        // The shared strips still decode: every pixel is the single stored sample.
        RasterImage last = document.Pages[^1].RenderToRaster();
        Assert.Equal(1, last.Width);
        Assert.Equal(Strips, last.Height);
        Assert.Equal(new RgbaColor(0x5A, 0x5A, 0x5A, 255), last.GetPixel(0, Strips - 1));
    }

    [Fact]
    public void Pages_With_Overlapping_Shifted_Strip_Tables_Exceed_The_Validation_Budget()
    {
        // Each page's tables start one entry later, so no two pages share a table, yet together they reference far more
        // strip entries than the file could hold without overlapping: rejected before pages × strips work is done.
        const int pageCount = 200;
        byte[] tiff = BuildTiff(pageCount, tableShift: 1);
        var limits = ImageDecodeLimits.Default with { MaxPages = pageCount };

        ImageCodecException error = Assert.Throws<ImageCodecException>(
            () => new TiffCodec(limits).Decode(new MemoryStream(tiff)));
        Assert.Contains("strip tables", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Subset_Of_Pages_Sharing_A_Table_Decodes()
    {
        byte[] tiff = BuildTiff(pageCount: 3, tableShift: 0);

        Document document = new TiffCodec().Decode(new MemoryStream(tiff), new DecodeOptions { StartPage = 1, PageCount = 2 });

        Assert.Equal(2, document.Pages.Count);
        Assert.Equal(Strips, document.Pages[0].RenderToRaster().Height);
    }

    /// <summary>
    /// A little-endian TIFF of <paramref name="pageCount"/> 1 × <see cref="Strips"/> uncompressed gray pages with one
    /// row per strip. All strips point at the same one-byte sample. The pages' StripOffsets/StripByteCounts tables live
    /// in one shared run of <c>Strips + pageCount × tableShift</c> entries; page <c>i</c>'s tables start
    /// <c>i × tableShift</c> entries in (so 0 shares one table between all pages).
    /// </summary>
    private static byte[] BuildTiff(int pageCount, int tableShift)
    {
        const int entries = 10;
        int tableLength = Strips + (pageCount * tableShift);
        const int sampleOffset = 8;
        int offsetsTable = 12;
        int countsTable = offsetsTable + (tableLength * 4);
        int firstIfd = countsTable + (tableLength * 4);
        int ifdSize = 2 + (entries * 12) + 4;
        byte[] file = new byte[firstIfd + (pageCount * ifdSize)];

        "II"u8.CopyTo(file);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(4), (uint)firstIfd);
        file[sampleOffset] = 0x5A;
        for (int i = 0; i < tableLength; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(offsetsTable + (i * 4)), sampleOffset);
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(countsTable + (i * 4)), 1);
        }

        for (int page = 0; page < pageCount; page++)
        {
            int ifd = firstIfd + (page * ifdSize);
            int shift = page * tableShift * 4;
            Span<byte> span = file.AsSpan(ifd);
            BinaryPrimitives.WriteUInt16LittleEndian(span, entries);
            int pos = 2;
            void Entry(Span<byte> s, ushort tag, ushort type, uint count, uint value)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(s[pos..], tag);
                BinaryPrimitives.WriteUInt16LittleEndian(s[(pos + 2)..], type);
                BinaryPrimitives.WriteUInt32LittleEndian(s[(pos + 4)..], count);
                BinaryPrimitives.WriteUInt32LittleEndian(s[(pos + 8)..], value);
                pos += 12;
            }

            Entry(span, 256, 4, 1, 1);                                      // ImageWidth
            Entry(span, 257, 4, 1, Strips);                                 // ImageLength
            Entry(span, 258, 3, 1, 8);                                      // BitsPerSample
            Entry(span, 259, 3, 1, 1);                                      // Compression: none
            Entry(span, 262, 3, 1, 1);                                      // Photometric: BlackIsZero
            Entry(span, 273, 4, Strips, (uint)(offsetsTable + shift));      // StripOffsets
            Entry(span, 277, 3, 1, 1);                                      // SamplesPerPixel
            Entry(span, 278, 4, 1, 1);                                      // RowsPerStrip
            Entry(span, 279, 4, Strips, (uint)(countsTable + shift));       // StripByteCounts
            Entry(span, 284, 3, 1, 1);                                      // PlanarConfiguration: chunky
            BinaryPrimitives.WriteUInt32LittleEndian(span[pos..], page + 1 < pageCount ? (uint)(ifd + ifdSize) : 0);
        }

        return file;
    }
}
