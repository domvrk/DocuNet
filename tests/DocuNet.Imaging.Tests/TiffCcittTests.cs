using System.Buffers.Binary;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Ccitt;
using DocuNet.Imaging.Tiff;
using Xunit;
using static DocuNet.Imaging.Tests.TestImages;

namespace DocuNet.Imaging.Tests;

/// <summary>
/// TIFF <c>Compression</c> 2 (CCITT Modified Huffman RLE), 3 (CCITT Group 3, T.4 1D and 2D) and 4 (CCITT Group 4, T.6).
/// Further Group 4 files (a GDI+ sample, corrupt strips, a fax round trip) are covered by <see cref="TiffCodecTests"/>.
/// </summary>
public sealed class TiffCcittTests
{
    private const ushort Short = 3;
    private const ushort Long = 4;

    private readonly TiffCodec _codec = new();

    [Theory]
    [InlineData(TiffCompression.CcittGroup3, PixelFormat.Mono1)]
    [InlineData(TiffCompression.CcittGroup3, PixelFormat.Gray8)]
    [InlineData(TiffCompression.CcittGroup3, PixelFormat.Rgb24)]
    [InlineData(TiffCompression.CcittGroup3, PixelFormat.Rgba32)]
    [InlineData(TiffCompression.CcittRle, PixelFormat.Mono1)]
    [InlineData(TiffCompression.CcittRle, PixelFormat.Gray8)]
    [InlineData(TiffCompression.CcittRle, PixelFormat.Rgb24)]
    [InlineData(TiffCompression.CcittGroup4, PixelFormat.Mono1)]
    [InlineData(TiffCompression.CcittGroup4, PixelFormat.Gray8)]
    [InlineData(TiffCompression.CcittGroup4, PixelFormat.Rgb24)]
    [InlineData(TiffCompression.CcittGroup4, PixelFormat.Rgba32)]
    public void Encoder_Writes_WhiteIsZero_Fax_Pages_That_Decode_Back(TiffCompression compression, PixelFormat format)
    {
        RasterImage source = Pattern(45, 23, format, 300, 200);
        byte[] tiff = Encode(new TiffCodec(compression: compression), source);

        Assert.Equal((uint)compression, ReadTag(tiff, 259));
        Assert.Equal(0u, ReadTag(tiff, 262)); // WhiteIsZero
        Assert.Equal(1u, ReadTag(tiff, 258));
        Assert.Equal(compression == TiffCompression.CcittGroup3 ? 0u : null, ReadTag(tiff, 292)); // T4Options
        Assert.Equal(compression == TiffCompression.CcittGroup4 ? 0u : null, ReadTag(tiff, 293)); // T6Options

        RasterImage decoded = DecodeSingle(_codec, tiff);
        AssertSameImage(OverWhite(source).ConvertTo(PixelFormat.Mono1), decoded);
        Assert.Equal((300.0, 200.0), (decoded.DpiX, decoded.DpiY));
    }

    [Fact]
    public void Group3_Strip_Is_T4_One_Dimensional_With_Eol_And_Rtc_And_Rle_Strip_Is_Byte_Aligned_Runs()
    {
        RasterImage page = CcittGroup3Tests.Build(8, 2, (x, _) => x is < 2 or >= 6);

        // TIFF stores sample 0 as the code's white: with WhiteIsZero, Mono1's 1 (white) bits become 0 samples.
        byte[] g3 = Encode(new TiffCodec(compression: TiffCompression.CcittGroup3), page);
        byte[] expectedG3 = CcittGroup3.Encode(page, new CcittGroup3Options { Mode = CcittGroup3Mode.OneDimensional });
        Assert.Equal(expectedG3, Strip(g3));

        byte[] rle = Encode(new TiffCodec(compression: TiffCompression.CcittRle), page);
        Assert.Equal(CcittGroup3Tests.Bits("0111" + "011" + "0111" + "00000" + "0111" + "011" + "0111" + "00000"), Strip(rle));
    }

    [Theory]
    [InlineData(2, 0, 0, 1, 30)] // Modified Huffman RLE, WhiteIsZero
    [InlineData(2, 0, 1, 2, 7)] // RLE, BlackIsZero, FillOrder 2, several strips
    [InlineData(3, 0, 0, 1, 30)] // T.4 1D
    [InlineData(3, 4, 1, 1, 5)] // T.4 1D with fill bits before EOL
    [InlineData(3, 0, 0, 2, 11)] // T.4 1D, FillOrder 2
    [InlineData(3, 1, 0, 1, 30)] // T.4 2D
    [InlineData(3, 5, 1, 2, 7)] // T.4 2D with fill bits, BlackIsZero, FillOrder 2
    [InlineData(3, 1, 1, 1, 4)] // T.4 2D, several strips
    [InlineData(4, 0, 0, 1, 30)] // T.6 (Group 4), WhiteIsZero
    [InlineData(4, 0, 1, 1, 30)] // T.6, BlackIsZero
    [InlineData(4, 0, 0, 2, 30)] // T.6, FillOrder 2
    [InlineData(4, 0, 1, 2, 7)] // T.6, BlackIsZero, FillOrder 2, several strips
    [InlineData(4, 0, 0, 1, 5)] // T.6, several strips, each an independent stream
    [InlineData(4, 0, 0, 1, 1)] // T.6, one-row strips
    [InlineData(4, 0, 1, 1, 1)]
    [InlineData(4, 0, 0, 2, 1)]
    public void Decodes_Independently_Written_Ccitt_Files(int compression, int t4Options, int photometric, int fillOrder, int rowsPerStrip)
    {
        const int Width = 61;
        const int Height = 30;
        RasterImage image = Pattern(Width, Height, PixelFormat.Mono1);
        int stride = image.Stride;

        var strips = new List<byte[]>();
        for (int first = 0; first < Height; first += rowsPerStrip)
        {
            int rows = Math.Min(rowsPerStrip, Height - first);
            byte[] samples = image.ReadOnlyData.Slice(first * stride, rows * stride).ToArray();
            if (photometric == 0)
            {
                samples = [.. samples.Select(b => (byte)~b)]; // WhiteIsZero: sample 0 displays white
            }

            strips.Add(EncodeStrip(samples, Width, rows, compression, t4Options, fillOrder));
        }

        var page = new TiffTestPage { Strips = strips }
            .Field(256, Long, Width).Field(257, Long, Height).Field(258, Short, 1).Field(259, Short, (uint)compression)
            .Field(262, Short, (uint)photometric).Field(266, Short, (uint)fillOrder).Field(278, Long, (uint)rowsPerStrip);
        if (compression == 3)
        {
            page.Field(292, Long, (uint)t4Options);
        }
        else if (compression == 4)
        {
            page.Field(293, Long, 0);
        }

        foreach (bool bigEndian in new[] { false, true })
        {
            AssertSameImage(image, DecodeSingle(_codec, TiffTestWriter.Write(bigEndian, page)));
        }
    }

    /// <summary>
    /// Strips packed bit by bit from the ITU-T T.4 code tables (not by <see cref="CcittGroup3.Encode(RasterImage, CcittGroup3Options?)"/>)
    /// for a 16 x 2 WhiteIsZero page. Row 0 is black at 2-3 and 8-11; row 1 is black at 8-10 and 13-14.
    /// </summary>
    [Theory]
    [InlineData(2, null, 1)] // Modified Huffman RLE
    [InlineData(2, null, 2)] // ... FillOrder 2
    [InlineData(3, 0u, 1)] // T.4 1D, EOL before every row, RTC
    [InlineData(3, 4u, 1)] // T.4 1D with fill bits so every EOL ends on a byte boundary
    [InlineData(3, 1u, 1)] // T.4 2D: 1D first row, 2D second row (pass, V(0), VL(1), horizontal, V(0)), tagged RTC
    [InlineData(3, 5u, 2)] // T.4 2D with fill bits, FillOrder 2
    public void Decodes_Hand_Packed_Group3_Strips(int compression, uint? t4Options, int fillOrder)
    {
        const string Eol = "000000000001";
        // Row 0 one-dimensionally: white 2, black 2, white 4, black 4, white 4 (17 bits).
        const string Row0 = "0111" + "11" + "1011" + "011" + "1011";
        // Row 1 one-dimensionally: white 8, black 3, white 2, black 2, white 1 (19 bits).
        const string Row1 = "10011" + "10" + "0111" + "11" + "000111";
        // Row 1 two-dimensionally against row 0 (reference changes 2, 4, 8, 12): pass (b2 = 4 < a1 = 8), V(0) at 8,
        // VL(1) at 11, horizontal white 2 + black 2 (13, 15), V(0) at the row end (18 bits).
        const string Row1TwoD = "0001" + "1" + "010" + "001" + "0111" + "11" + "1";

        string bits = (compression, t4Options) switch
        {
            // Byte-aligned rows without EOL codes or RTC: 17 + 7 padding bits, 19 + 5 padding bits.
            (2, _) => Row0 + "0000000" + Row1 + "00000",
            (_, 0u) => Eol + Row0 + Eol + Row1 + Repeat(Eol, 6),
            // EOLs end at bits 16, 48 and 80: 4, 3 and 1 fill bits.
            (_, 4u) => "0000" + Eol + Row0 + "000" + Eol + Row1 + "0" + Eol + Repeat(Eol, 5),
            (_, 1u) => Eol + "1" + Row0 + Eol + "0" + Row1TwoD + Repeat(Eol + "1", 6),
            // EOLs end at bits 16, 48 and 80: 4, 2 and 1 fill bits.
            _ => "0000" + Eol + "1" + Row0 + "00" + Eol + "0" + Row1TwoD + "0" + Eol + "1" + Repeat(Eol + "1", 5),
        };

        byte[] strip = CcittGroup3Tests.Bits(bits);
        if (fillOrder == 2)
        {
            strip = [.. strip.Select(ReverseBits)];
        }

        var page = new TiffTestPage { Strips = [strip] }
            .Field(256, Long, 16).Field(257, Long, 2).Field(258, Short, 1).Field(259, Short, (uint)compression)
            .Field(262, Short, 0).Field(266, Short, (uint)fillOrder).Field(278, Long, 2);
        if (t4Options is { } options)
        {
            page.Field(292, Long, options);
        }

        RasterImage expected = CcittGroup3Tests.Build(16, 2, (x, y) => y == 0
            ? x is not (2 or 3 or (>= 8 and <= 11))
            : x is not ((>= 8 and <= 10) or 13 or 14));
        RasterImage decoded = DecodeSingle(_codec, TiffTestWriter.Write(false, page));
        Assert.Equal((PixelFormat.Mono1, 16, 2), (decoded.Format, decoded.Width, decoded.Height));
        Assert.Equal(expected.ReadOnlyData.ToArray(), decoded.ReadOnlyData.ToArray());
    }

    [Fact]
    public void Compression_2_And_3_Framing_Is_Not_Interchangeable()
    {
        RasterImage image = Pattern(16, 4, PixelFormat.Mono1);
        byte[] samples = Samples(image, 0);
        byte[] rle = CcittGroup3.Encode(samples, 16, 4, new CcittGroup3Options { Mode = CcittGroup3Mode.ModifiedHuffman, BlackIs1 = true });
        byte[] t4 = CcittGroup3.Encode(samples, 16, 4, new CcittGroup3Options { BlackIs1 = true });
        TiffTestPage Fax(uint compression, byte[] data) => new TiffTestPage { Strips = [data] }
            .Field(256, Long, 16).Field(257, Long, 4).Field(258, Short, 1).Field(259, Short, compression).Field(262, Short, 0);

        AssertSameImage(image, DecodeSingle(_codec, TiffTestWriter.Write(false, Fax(2, rle))));
        AssertSameImage(image, DecodeSingle(_codec, TiffTestWriter.Write(false, Fax(3, t4))));

        // Compression 2 has no EOL codes; Compression 3 requires them.
        AssertRejectedOnRender(Fax(2, t4), "Modified Huffman");
        AssertRejectedOnRender(Fax(3, rle), "EOL");

        // An RTC is not an end of block in a Modified Huffman strip.
        byte[] twoRle = CcittGroup3.Encode(samples[..4], 16, 2, new CcittGroup3Options { Mode = CcittGroup3Mode.ModifiedHuffman, BlackIs1 = true });
        AssertRejectedOnRender(Fax(2, [.. twoRle, .. CcittGroup3Tests.Bits(Repeat("000000000001", 6))]), "Modified Huffman");

        // T.4 2D: the first row of a strip must be one-dimensionally coded (tag bit 1).
        AssertRejectedOnRender(Fax(3, CcittGroup3Tests.Bits("000000000001" + "0" + "1")).Field(292, Long, 1), "first row");
    }

    [Fact]
    public void Only_A_Full_Six_Eol_Rtc_Ends_A_Group3_Strip_Early()
    {
        const string Eol = "000000000001";
        const string White = "101010"; // white 16: an all-white 16-pixel row
        TiffTestPage Fax(string bits, uint t4Options = 0) => new TiffTestPage { Strips = [CcittGroup3Tests.Bits(bits)] }
            .Field(256, Long, 16).Field(257, Long, 3).Field(258, Short, 1).Field(259, Short, 3).Field(262, Short, 0)
            .Field(292, Long, t4Options);

        // One row and only two EOL codes: truncated, not padded with white.
        AssertRejectedOnRender(Fax(Eol + White + Eol + Eol), "truncated");
        AssertRejectedOnRender(Fax(Eol + "1" + White + Eol + "1" + Eol + "1", 1), "truncated");

        // A full RTC, even before the first row, ends the strip; the missing rows are white.
        foreach ((string bits, uint options) in new[] { (Eol + White + Repeat(Eol, 6), 0u), (Repeat(Eol, 6), 0u), (Repeat(Eol + "1", 6), 1u) })
        {
            RasterImage decoded = DecodeSingle(_codec, TiffTestWriter.Write(false, Fax(bits, options)));
            Assert.All(Enumerable.Range(0, 3 * 16), i => Assert.Equal(RgbaColor.White, decoded.GetPixel(i % 16, i / 16)));
        }
    }

    [Theory]
    [InlineData(TiffCompression.CcittGroup3)]
    [InlineData(TiffCompression.CcittRle)]
    public void Multi_Page_Fax_Files_RoundTrip_Page_By_Page(TiffCompression compression)
    {
        RasterImage[] pages =
        [
            Pattern(61, 30, PixelFormat.Mono1, 204, 196),
            Pattern(1728, 12, PixelFormat.Mono1, 204, 98),
            Pattern(13, 5, PixelFormat.Gray8, 100, 100).ConvertTo(PixelFormat.Mono1),
        ];

        using var document = new Document(pages.Select(DocumentPage.FromRaster));
        byte[] tiff = Encode(new TiffCodec(compression: compression), document);

        using Document decoded = Decode(_codec, tiff);
        Assert.Equal(3, decoded.PageCount);
        for (int i = 0; i < pages.Length; i++)
        {
            RasterImage page = decoded.Pages[i].RenderToRaster();
            AssertSameImage(pages[i], page);
            Assert.Equal((pages[i].DpiX, pages[i].DpiY), (page.DpiX, page.DpiY));
        }
    }

    [Theory]
    [InlineData(3, 0, 1, 0)] // WhiteIsZero: the missing rows are 0 samples
    [InlineData(3, 1, 1, 0)] // BlackIsZero: the missing rows are 1 samples
    [InlineData(3, 0, 2, 1)] // FillOrder 2, 2D
    [InlineData(3, 1, 2, 5)] // 2D with fill bits
    [InlineData(4, 0, 1, 0)] // Group 4: EOFB instead of RTC
    [InlineData(4, 1, 1, 0)]
    [InlineData(4, 0, 2, 0)]
    [InlineData(4, 1, 2, 0)]
    public void A_Ccitt_Strip_Ending_With_An_Early_End_Of_Block_Is_Filled_With_White(int compression, int photometric, int fillOrder, int t4Options)
    {
        const int Width = 21;
        RasterImage top = Pattern(Width, 2, PixelFormat.Mono1);
        RasterImage bottom = Pattern(Width, 5, PixelFormat.Mono1);

        // Two 5-row strips; the first holds only two coded rows and then RTC or EOFB, the second is complete.
        byte[] shortStrip = EncodeStrip(Samples(top, photometric), Width, 2, compression, t4Options, fillOrder);
        byte[] fullStrip = EncodeStrip(Samples(bottom, photometric), Width, 5, compression, t4Options, fillOrder);
        var page = new TiffTestPage { Strips = [shortStrip, fullStrip] }
            .Field(256, Long, Width).Field(257, Long, 10).Field(258, Short, 1).Field(259, Short, (uint)compression)
            .Field(262, Short, (uint)photometric).Field(266, Short, (uint)fillOrder).Field(278, Long, 5);
        if (compression == 3)
        {
            page.Field(292, Long, (uint)t4Options);
        }

        RasterImage decoded = DecodeSingle(_codec, TiffTestWriter.Write(false, page));
        for (int y = 0; y < 10; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                RgbaColor expected = y switch
                {
                    < 2 => top.GetPixel(x, y),
                    < 5 => RgbaColor.White,
                    _ => bottom.GetPixel(x, y - 5),
                };
                Assert.Equal(expected, decoded.GetPixel(x, y));
            }
        }
    }

    [Fact]
    public void Rejects_Unsupported_Or_Corrupt_Group3_Files()
    {
        RasterImage image = Pattern(16, 4, PixelFormat.Mono1);
        byte[] strip = CcittGroup3.Encode(Samples(image, 0), 16, 4, new CcittGroup3Options { BlackIs1 = true });
        TiffTestPage Fax(uint compression = 3, byte[]? data = null) => new TiffTestPage { Strips = [data ?? strip] }
            .Field(256, Long, 16).Field(257, Long, 4).Field(258, Short, 1).Field(259, Short, compression).Field(262, Short, 0);

        AssertSameImage(image, DecodeSingle(_codec, TiffTestWriter.Write(false, Fax()))); // the baseline decodes
        AssertRejected(Fax().Field(292, Long, 2), "uncompressed");
        AssertRejected(Fax().Field(292, Long, 3), "uncompressed");
        AssertRejected(Replace(Fax(), 258, Short, 8), "CCITT Group 3 needs");
        AssertRejected(Replace(Fax(), 262, Short, 3), "CCITT Group 3 needs");
        AssertRejected(Replace(Fax(2), 258, Short, 4), "Modified Huffman RLE needs");

        // Corrupt data is reported when the page is rendered.
        AssertRejectedOnRender(Fax(data: [0x00, 0x13, 0x37, 0x00, 0xFF]), "CCITT Group 3");
        AssertRejectedOnRender(Fax(2, [0x00, 0x13, 0x37, 0x00, 0xFF]), "Modified Huffman");

        // A strip whose data runs out before its rows, without RTC, is truncated.
        byte[] twoRows = CcittGroup3.Encode(Samples(Pattern(16, 2, PixelFormat.Mono1), 0), 16, 2, new CcittGroup3Options { BlackIs1 = true, EndOfBlock = false });
        AssertRejectedOnRender(Fax(data: twoRows), "truncated");
        byte[] twoRle = CcittGroup3.Encode(Samples(Pattern(16, 2, PixelFormat.Mono1), 0), 16, 2, new CcittGroup3Options { Mode = CcittGroup3Mode.ModifiedHuffman, BlackIs1 = true });
        AssertRejectedOnRender(Fax(2, twoRle), "truncated");

        // Two-dimensional data needs T4Options bit 0.
        byte[] twoD = CcittGroup3.Encode(Samples(image, 0), 16, 4, new CcittGroup3Options { Mode = CcittGroup3Mode.TwoDimensional, BlackIs1 = true });
        AssertSameImage(image, DecodeSingle(_codec, TiffTestWriter.Write(false, Fax(data: twoD).Field(292, Long, 1))));
    }

    [Fact]
    public void Ccitt_Scratch_Buffers_Are_Charged_Against_The_Limits_For_Compressions_2_And_3()
    {
        // A 1-row page of 100 000 pixels needs 12.5 KB of pixels but 800 KB of change-position buffers.
        var codec = new TiffCodec(new ImageDecodeLimits { MaxWidth = 200_000, MaxPixelBufferBytes = 100_000 });
        foreach (uint compression in new uint[] { 2, 3, 4 })
        {
            var page = new TiffTestPage { Strips = [[0x80, 0x00]] }
                .Field(256, Long, 100_000).Field(257, Long, 1).Field(258, Short, 1).Field(259, Short, compression).Field(262, Short, 0);
            var ex = Assert.Throws<ImageCodecException>(() => Decode(codec, TiffTestWriter.Write(false, page)));
            Assert.Contains("change-position", ex.Message, StringComparison.Ordinal);
        }
    }

    // ---------------------------------------------------------------------------------------------------------

    private static string Repeat(string value, int count) => string.Concat(Enumerable.Repeat(value, count));

    private static byte ReverseBits(byte value)
    {
        int result = 0;
        for (int i = 0; i < 8; i++)
        {
            result |= ((value >> i) & 1) << (7 - i);
        }

        return (byte)result;
    }

    /// <summary>Encodes raw TIFF samples (the code's white is sample 0) as one strip of <c>Compression</c> 2, 3 or 4.</summary>
    private static byte[] EncodeStrip(byte[] samples, int width, int rows, int compression, int t4Options, int fillOrder)
    {
        if (compression == 4)
        {
            return CcittGroup4.Encode(samples, width, rows, new CcittGroup4Options { BlackIs1 = true, ReverseBitOrder = fillOrder == 2 });
        }

        return CcittGroup3.Encode(samples, width, rows, new CcittGroup3Options
        {
            Mode = (compression, t4Options & 1) switch
            {
                (2, _) => CcittGroup3Mode.ModifiedHuffman,
                (_, 1) => CcittGroup3Mode.TwoDimensional,
                _ => CcittGroup3Mode.OneDimensional,
            },
            K = 3,
            FillBitsBeforeEol = (t4Options & 4) != 0,
            BlackIs1 = true,
            ReverseBitOrder = fillOrder == 2,
        });
    }

    /// <summary>The TIFF samples of a Mono1 image: inverted for WhiteIsZero (photometric 0), as-is for BlackIsZero.</summary>
    private static byte[] Samples(RasterImage image, int photometric) =>
        photometric == 0 ? [.. image.ReadOnlyData.ToArray().Select(b => (byte)~b)] : image.ReadOnlyData.ToArray();

    /// <summary>The value of a single-valued tag of the first IFD of a little-endian TIFF, or null when absent.</summary>
    private static uint? ReadTag(byte[] tiff, ushort tag)
    {
        int ifd = (int)BinaryPrimitives.ReadUInt32LittleEndian(tiff.AsSpan(4));
        int count = BinaryPrimitives.ReadUInt16LittleEndian(tiff.AsSpan(ifd));
        for (int i = 0; i < count; i++)
        {
            int entry = ifd + 2 + (i * 12);
            if (BinaryPrimitives.ReadUInt16LittleEndian(tiff.AsSpan(entry)) == tag)
            {
                ushort type = BinaryPrimitives.ReadUInt16LittleEndian(tiff.AsSpan(entry + 2));
                return type == Short
                    ? BinaryPrimitives.ReadUInt16LittleEndian(tiff.AsSpan(entry + 8))
                    : BinaryPrimitives.ReadUInt32LittleEndian(tiff.AsSpan(entry + 8));
            }
        }

        return null;
    }

    /// <summary>The single strip of the first page of a little-endian TIFF.</summary>
    private static byte[] Strip(byte[] tiff)
    {
        uint offset = ReadTag(tiff, 273) ?? throw new Xunit.Sdk.XunitException("no StripOffsets");
        uint length = ReadTag(tiff, 279) ?? throw new Xunit.Sdk.XunitException("no StripByteCounts");
        return tiff.AsSpan((int)offset, (int)length).ToArray();
    }

    private void AssertRejected(TiffTestPage page, string messagePart)
    {
        var ex = Assert.Throws<ImageCodecException>(() => Decode(_codec, TiffTestWriter.Write(false, page)));
        Assert.Contains(messagePart, ex.Message, StringComparison.Ordinal);
    }

    private void AssertRejectedOnRender(TiffTestPage page, string messagePart)
    {
        using Document document = Decode(_codec, TiffTestWriter.Write(false, page));
        DocumentPage single = Assert.Single(document.Pages);
        var ex = Assert.Throws<ImageCodecException>(() => single.RenderToRaster());
        Assert.Contains(messagePart, ex.Message, StringComparison.Ordinal);
    }

    private static TiffTestPage Replace(TiffTestPage page, ushort tag, ushort type, params uint[] values)
    {
        page.Fields.RemoveAll(f => f.Tag == tag);
        return page.Field(tag, type, values);
    }
}
