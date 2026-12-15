using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Ccitt;
using DocuNet.Imaging.Png;
using DocuNet.Imaging.Tiff;
using Xunit;
using static DocuNet.Imaging.Tests.TestImages;

namespace DocuNet.Imaging.Tests;

public sealed class TiffCodecTests
{
    private const ushort Short = 3;
    private const ushort Long = 4;
    private const ushort Rational = 5;

    private readonly TiffCodec _codec = new();

    private static Document MixedDocument() => new(
    [
        DocumentPage.FromRaster(Pattern(31, 17, PixelFormat.Rgb24, 300, 300)),
        DocumentPage.FromRaster(Pattern(12, 40, PixelFormat.Gray8, 200, 100)),
        DocumentPage.FromRaster(Pattern(45, 9, PixelFormat.Mono1, 72, 72)),
        DocumentPage.FromRaster(Pattern(7, 7, PixelFormat.Rgba32, 96, 96)),
    ]);

    [Theory]
    [InlineData(TiffCompression.Deflate)]
    [InlineData(TiffCompression.Lzw)]
    [InlineData(TiffCompression.PackBits)]
    [InlineData(TiffCompression.None)]
    public void MultiPage_RoundTrip_With_Mixed_Formats_Sizes_And_Dpi(TiffCompression compression)
    {
        var codec = new TiffCodec(compression: compression);
        Document source = MixedDocument();

        byte[] tiff = Encode(codec, source);
        Document decoded = Decode(codec, tiff);

        Assert.Equal("II*\0"u8.ToArray(), tiff[..4]);
        Assert.Equal(DocumentFormat.Tiff, decoded.SourceFormat);
        Assert.Equal(source.PageCount, decoded.PageCount);
        for (int i = 0; i < source.PageCount; i++)
        {
            AssertSameImage(source.Pages[i].RenderToRaster(), decoded.Pages[i].RenderToRaster());
        }
    }

    [Fact]
    public void Encoder_Writes_Sorted_Tags_And_Linked_Ifds()
    {
        byte[] tiff = Encode(_codec, MixedDocument());

        int pages = 0;
        uint offset = BitConverter.ToUInt32(tiff, 4);
        while (offset != 0)
        {
            Assert.Equal(0u, offset % 2); // word aligned
            int count = BitConverter.ToUInt16(tiff, (int)offset);
            ushort previous = 0;
            for (int i = 0; i < count; i++)
            {
                ushort tag = BitConverter.ToUInt16(tiff, (int)offset + 2 + (i * 12));
                Assert.True(tag > previous, $"tag {tag} after {previous}");
                previous = tag;
            }

            pages++;
            offset = BitConverter.ToUInt32(tiff, (int)offset + 2 + (count * 12));
        }

        Assert.Equal(4, pages);
    }

    [Fact]
    public void Large_Pages_Are_Split_Into_Several_Strips()
    {
        RasterImage big = Pattern(300, 400, PixelFormat.Rgb24); // 360 KB raw: several 64 KB strips
        AssertSameImage(big, DecodeSingle(_codec, Encode(_codec, big)));
    }

    [Theory]
    [InlineData(0, 2, 0, 2)]
    [InlineData(1, 2, 1, 2)]
    [InlineData(2, null, 2, 2)]
    [InlineData(3, 10, 3, 1)]
    [InlineData(null, 1, 0, 1)]
    public void DecodeOptions_Select_A_Page_Range(int? start, int? count, int expectedFirst, int expectedCount)
    {
        Document source = MixedDocument();
        byte[] tiff = Encode(_codec, source);

        Document decoded = Decode(_codec, tiff, new DecodeOptions { StartPage = start, PageCount = count });

        Assert.Equal(expectedCount, decoded.PageCount);
        for (int i = 0; i < expectedCount; i++)
        {
            AssertSameImage(source.Pages[expectedFirst + i].RenderToRaster(), decoded.Pages[i].RenderToRaster());
        }
    }

    [Fact]
    public void DecodeOptions_Out_Of_Range_Throw()
    {
        byte[] tiff = Encode(_codec, MixedDocument());
        Assert.Throws<ArgumentOutOfRangeException>(() => Decode(_codec, tiff, new DecodeOptions { StartPage = 4 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Decode(_codec, tiff, new DecodeOptions { StartPage = -1 }));
    }

    public static TheoryData<bool, string> Compressions => new()
    {
        { false, "none" }, { true, "none" },
        { false, "packbits" }, { true, "packbits" },
        { false, "lzw" }, { true, "lzw" },
        { false, "deflate" }, { true, "deflate" },
    };

    [Theory]
    [MemberData(nameof(Compressions))]
    public void Decodes_Independently_Written_Files_In_Both_Byte_Orders(bool bigEndian, string compression)
    {
        // An 8x6 RGB image in two strips of 3 rows.
        RasterImage expected = Pattern(8, 6, PixelFormat.Rgb24, 150, 150);
        byte[] raw = expected.ReadOnlyData.ToArray();
        byte[][] strips = [raw[..72], raw[72..]];
        (ushort code, Func<byte[], byte[]> compress) = compression switch
        {
            "packbits" => ((ushort)32773, (Func<byte[], byte[]>)(b => PackBitsLiteral(b, 24))),
            "lzw" => ((ushort)5, LzwEncode),
            "deflate" => ((ushort)8, b => Zlib(b)),
            _ => ((ushort)1, b => b),
        };

        var page = new TiffTestPage { Strips = [.. strips.Select(compress)] }
            .Field(256, Long, 8)
            .Field(257, Short, 6)
            .Field(258, Short, 8, 8, 8)
            .Field(259, Short, code)
            .Field(262, Short, 2)
            .Field(277, Short, 3)
            .Field(278, Long, 3)
            .Field(282, Rational, 150, 1)
            .Field(283, Rational, 300, 2)
            .Field(296, Short, 2);
        byte[] tiff = TiffTestWriter.Write(bigEndian, page);

        Assert.True(_codec.CanDecode(tiff));
        AssertSameImage(expected, DecodeSingle(_codec, tiff));
    }

    [Fact]
    public void Decodes_The_Classic_PackBits_Example()
    {
        // From the TIFF 6.0 specification, section 9.
        byte[] packed = [0xFE, 0xAA, 0x02, 0x80, 0x00, 0x2A, 0xFD, 0xAA, 0x03, 0x80, 0x00, 0x2A, 0x22, 0xF7, 0xAA];
        byte[] unpacked = [0xAA, 0xAA, 0xAA, 0x80, 0x00, 0x2A, 0xAA, 0xAA, 0xAA, 0xAA, 0x80, 0x00, 0x2A, 0x22, 0xAA, 0xAA, 0xAA, 0xAA, 0xAA, 0xAA, 0xAA, 0xAA, 0xAA, 0xAA];
        var page = GrayPage(24, 1, packed, 32773);

        RasterImage image = DecodeSingle(_codec, TiffTestWriter.Write(false, page));

        Assert.Equal(unpacked, image.ReadOnlyData.ToArray());
    }

    [Fact]
    public void Decodes_WhiteIsZero_Bilevel_And_Gray()
    {
        // WhiteIsZero 1-bit: bit 1 = black.
        var mono = new TiffTestPage { Strips = [[0b1010_0000]] }
            .Field(256, Long, 4).Field(257, Long, 1).Field(258, Short, 1).Field(259, Short, 1).Field(262, Short, 0);
        RasterImage m = DecodeSingle(_codec, TiffTestWriter.Write(true, mono));
        Assert.Equal(PixelFormat.Mono1, m.Format);
        Assert.Equal([RgbaColor.Black, RgbaColor.White, RgbaColor.Black, RgbaColor.White], [.. Enumerable.Range(0, 4).Select(x => m.GetPixel(x, 0))]);

        var gray = GrayPage(3, 1, [0, 100, 255], 1);
        gray.Fields.RemoveAll(f => f.Tag == 262);
        gray.Field(262, Short, 0);
        RasterImage g = DecodeSingle(_codec, TiffTestWriter.Write(false, gray));
        Assert.Equal([255, 155, 0], g.ReadOnlyData.ToArray());
    }

    [Fact]
    public void Decodes_Palette_Images()
    {
        // 2-bit palette, 16-bit ColorMap: R entries, then G, then B.
        uint[] colorMap = [65535, 0, 0, 32768, /* G */ 0, 65535, 0, 32768, /* B */ 0, 0, 65535, 32768];
        var page = new TiffTestPage { Strips = [[0b00_01_10_11]] }
            .Field(256, Long, 4).Field(257, Long, 1).Field(258, Short, 2).Field(259, Short, 1).Field(262, Short, 3)
            .Field(320, Short, colorMap);

        RasterImage image = DecodeSingle(_codec, TiffTestWriter.Write(true, page));

        Assert.Equal(PixelFormat.Rgb24, image.Format);
        Assert.Equal(
            [new RgbaColor(255, 0, 0), new RgbaColor(0, 255, 0), new RgbaColor(0, 0, 255), new RgbaColor(128, 128, 128)],
            [.. Enumerable.Range(0, 4).Select(x => image.GetPixel(x, 0))]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Decodes_16_Bit_Samples_With_Predictor(bool bigEndian)
    {
        // Two 16-bit gray pixels 0x1234, 0x5678 stored with horizontal differencing (0x5678 - 0x1234 = 0x4444).
        byte[] data = bigEndian ? [0x12, 0x34, 0x44, 0x44] : [0x34, 0x12, 0x44, 0x44];
        var page = GrayPage(2, 1, data, 1);
        page.Fields.RemoveAll(f => f.Tag == 258);
        page.Field(258, Short, 16).Field(317, Short, 2);

        RasterImage image = DecodeSingle(_codec, TiffTestWriter.Write(bigEndian, page));

        Assert.Equal([0x12, 0x56], image.ReadOnlyData.ToArray());
    }

    [Fact]
    public void Decodes_Planar_Rgb_With_Associated_Alpha()
    {
        // PlanarConfiguration 2: separate strips for R, G, B and A; premultiplied alpha is un-premultiplied.
        var page = new TiffTestPage { Strips = [[100, 50], [0, 25], [0, 0], [255, 128]] }
            .Field(256, Long, 2).Field(257, Long, 1).Field(258, Short, 8, 8, 8, 8).Field(259, Short, 1)
            .Field(262, Short, 2).Field(277, Short, 4).Field(284, Short, 2).Field(338, Short, 1);

        RasterImage image = DecodeSingle(_codec, TiffTestWriter.Write(false, page));

        Assert.Equal(PixelFormat.Rgba32, image.Format);
        Assert.Equal(new RgbaColor(100, 0, 0, 255), image.GetPixel(0, 0));
        Assert.Equal(new RgbaColor(100, 50, 0, 128), image.GetPixel(1, 0));
    }

    [Fact]
    public void Sixteen_Bit_Associated_Alpha_Is_Unpremultiplied_At_Full_Precision()
    {
        // Stored (premultiplied) red 128 with alpha 384 of 65535: straight red = 128 * 65535 / 384 = 21845 -> 85.
        // Scaling to 8 bits first would give red 0 / alpha 1 -> 0.
        byte[] pixel = [0x00, 0x80, 0x00, 0x00, 0x01, 0x80, 0x01, 0x80]; // R=128, G=0, B=384, A=384 (big-endian)
        var page = new TiffTestPage { Strips = [pixel] }
            .Field(256, Long, 1).Field(257, Long, 1).Field(258, Short, 16, 16, 16, 16).Field(259, Short, 1)
            .Field(262, Short, 2).Field(277, Short, 4).Field(338, Short, 1);

        RasterImage image = DecodeSingle(_codec, TiffTestWriter.Write(true, page));

        Assert.Equal(new RgbaColor(85, 0, 255, 1), image.GetPixel(0, 0));
    }

    [Fact]
    public void Alpha_Is_Found_After_An_Unspecified_Extra_Sample()
    {
        // RGB + ExtraSamples [0 (unspecified), 2 (unassociated alpha)]: alpha is sample 4, not sample 3.
        var page = new TiffTestPage { Strips = [[10, 20, 30, 99, 200]] }
            .Field(256, Long, 1).Field(257, Long, 1).Field(258, Short, 8, 8, 8, 8, 8).Field(259, Short, 1)
            .Field(262, Short, 2).Field(277, Short, 5).Field(338, Short, 0, 2);

        RasterImage image = DecodeSingle(_codec, TiffTestWriter.Write(false, page));

        Assert.Equal(PixelFormat.Rgba32, image.Format);
        Assert.Equal(new RgbaColor(10, 20, 30, 200), image.GetPixel(0, 0));
    }

    [Fact]
    public void Rejects_Tags_With_Wrong_Counts_Or_Invalid_Values()
    {
        Assert.Equal(2, DecodeSingle(_codec, TiffTestWriter.Write(false, GrayPage(2, 2, [1, 2, 3, 4], 1))).Width);

        AssertRejected(Replace(GrayPage(2, 2, [1, 2, 3, 4], 1), 256, Long, 2, 2), "exactly one value");   // scalar with 2 values
        AssertRejected(Replace(GrayPage(2, 2, [1, 2, 3, 4], 1), 258, Short, 8, 8), "must hold 1 values"); // BitsPerSample count
        AssertRejected(GrayPage(2, 2, [1, 2, 3, 4], 1).Field(284, Short, 3), "PlanarConfiguration");
        AssertRejected(GrayPage(2, 2, [1, 2, 3, 4], 1).Field(278, Long, 0), "RowsPerStrip");

        // RowsPerStrip 1 implies two strips, but only one is listed.
        AssertRejected(GrayPage(2, 2, [1, 2, 3, 4], 1).Field(278, Long, 1), "must hold 2 values");

        // Two strips listed for an image that fits in one.
        var extraStrip = new TiffTestPage { Strips = [[1, 2, 3, 4], [5, 6]] }
            .Field(256, Long, 2).Field(257, Long, 2).Field(258, Short, 8).Field(259, Short, 1).Field(262, Short, 1);
        AssertRejected(extraStrip, "must hold 1 values");

        // ExtraSamples must describe exactly SamplesPerPixel - color samples.
        var extra = new TiffTestPage { Strips = [[1, 2]] }
            .Field(256, Long, 1).Field(257, Long, 1).Field(258, Short, 8, 8).Field(259, Short, 1)
            .Field(262, Short, 1).Field(277, Short, 2).Field(338, Short, 2, 2);
        AssertRejected(extra, "must hold 1 values");

        // A 2-bit palette needs exactly 3 * 4 ColorMap entries.
        var palette = new TiffTestPage { Strips = [[0]] }
            .Field(256, Long, 1).Field(257, Long, 1).Field(258, Short, 2).Field(259, Short, 1).Field(262, Short, 3)
            .Field(320, Short, new uint[13]);
        AssertRejected(palette, "must hold 12 values");
    }

    [Fact]
    public void Per_Page_Pixel_Budget_Is_Checked_Before_A_Page_Is_Decoded()
    {
        // Page 2 uses an unsupported compression: the budget error must come first, before its strips are touched.
        var small = GrayPage(10, 10, new byte[100], 1);
        var large = GrayPage(40, 40, [0], 7);
        byte[] tiff = TiffTestWriter.Write(false, small, large);
        var codec = new TiffCodec(new ImageDecodeLimits { MaxTotalPixelBytes = 1000 });

        Assert.Contains("per-page pixel limit", Assert.Throws<ImageCodecException>(() => Decode(codec, tiff)).Message);
        Assert.Contains("compression", Assert.Throws<ImageCodecException>(() => Decode(_codec, tiff)).Message);
    }

    [Fact]
    public void Rejects_Compressed_Strips_That_Do_Not_Decode_To_The_Exact_Size()
    {
        // LZW: "7777" encodes as 7, 258 ("77"), 7, so a 2-byte strip would need to clip the string 258.
        AssertRejectedOnRender(GrayPage(2, 1, LzwEncode([7, 7, 7, 7]), 5), "LZW");
        Assert.Equal([7, 7, 7, 7], DecodeSingle(_codec, TiffTestWriter.Write(false, GrayPage(4, 1, LzwEncode([7, 7, 7, 7]), 5))).ReadOnlyData.ToArray());

        // PackBits: a literal longer than the remaining input, and a run crossing from row 0 into row 1.
        AssertRejectedOnRender(GrayPage(6, 1, [5, 1, 2], 32773), "remaining data");
        AssertRejectedOnRender(GrayPage(2, 2, [0xFD, 9], 32773), "row boundary");
        AssertRejectedOnRender(GrayPage(2, 1, [0xFF], 32773), "value byte");

        // Deflate: overlong output, missing Adler-32 trailer.
        AssertRejectedOnRender(GrayPage(2, 1, Zlib([1, 2, 3]), 8), "more data");
        AssertRejectedOnRender(GrayPage(2, 1, Zlib([1, 2])[..^4], 8), "TIFF");
    }

    [Fact]
    public void Encoder_Writes_Directly_To_A_Seekable_Stream_At_Any_Position()
    {
        Document source = MixedDocument();
        byte[] reference = Encode(_codec, source);

        using var output = new MemoryStream();
        output.Write("prefix"u8);
        _codec.Encode(source, output);

        // Offsets are relative to where the TIFF starts, so the bytes match a stand-alone encoding exactly.
        Assert.Equal(reference, output.ToArray()[6..]);
        Assert.Equal(6 + reference.Length, output.Position);
    }

    [Fact]
    public void Encoder_Supports_NonSeekable_Streams()
    {
        Document source = MixedDocument();
        using var output = new WriteOnlyStream();
        _codec.Encode(source, output);

        Assert.Equal(Encode(_codec, source), output.ToArray());
    }

    [Fact]
    public void Resolution_In_Centimetres_Is_Converted_To_Dpi()
    {
        var page = GrayPage(1, 1, [7], 1)
            .Field(282, Rational, 100, 1) // 100 dots/cm = 254 dpi
            .Field(283, Rational, 100, 1)
            .Field(296, Short, 3);

        RasterImage image = DecodeSingle(_codec, TiffTestWriter.Write(false, page));

        Assert.Equal(254.0, image.DpiX, DpiTolerance);
    }

    [Fact]
    public void Ifd_Cycles_Are_Detected()
    {
        byte[] tiff = Encode(_codec, MixedDocument());

        // Point the last IFD's next pointer back at the first IFD.
        uint first = BitConverter.ToUInt32(tiff, 4);
        uint offset = first;
        int last = 0;
        while (offset != 0)
        {
            int count = BitConverter.ToUInt16(tiff, (int)offset);
            last = (int)offset + 2 + (count * 12);
            offset = BitConverter.ToUInt32(tiff, last);
        }

        BitConverter.GetBytes(first).CopyTo(tiff, last);
        Assert.Equal(4, Decode(_codec, tiff).PageCount);
    }

    [Fact]
    public void Rejects_Malformed_And_Unsupported_Files()
    {
        byte[] valid = Encode(_codec, MixedDocument());

        Assert.Throws<ImageCodecException>(() => Decode(_codec, valid[..100]));
        Assert.Throws<ImageCodecException>(() => Decode(_codec, "II*\0\0\0\0\0"u8.ToArray()));     // no IFD
        Assert.Throws<ImageCodecException>(() => Decode(_codec, "II+\0\x10\0\0\0"u8.ToArray()));   // BigTIFF
        Assert.Throws<ImageCodecException>(() => Decode(_codec, "XX*\0"u8.ToArray()));

        var jpegInTiff = GrayPage(1, 1, [0], 7);
        Assert.Contains("compression", Assert.Throws<ImageCodecException>(() => Decode(_codec, TiffTestWriter.Write(false, jpegInTiff))).Message);

        var tiled = GrayPage(1, 1, [0], 1).Field(322, Short, 16);
        Assert.Throws<ImageCodecException>(() => Decode(_codec, TiffTestWriter.Write(false, tiled)));

        var tight = new TiffCodec(new ImageDecodeLimits { MaxTotalPixelBytes = 1000 });
        Assert.Throws<ImageCodecException>(() => Decode(tight, valid));
    }

    [Fact]
    public void Codec_Metadata()
    {
        Assert.Equal(DocumentFormat.Tiff, _codec.Format);
        Assert.Equal([".tif", ".tiff"], _codec.FileExtensions);
        Assert.True(_codec.CanDecode("MM\0*"u8));
        Assert.False(_codec.CanDecode("MM*\0"u8));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TiffCodec(compression: (TiffCompression)7));
    }

    [Fact]
    public void CcittGroup4_ThreePage_Fax_RoundTrip_At_200_Dpi()
    {
        var codec = new TiffCodec(compression: TiffCompression.CcittGroup4);
        RasterImage[] pages = [FaxPage(1728, 2200, 0), FaxPage(1728, 2200, 1), FaxPage(1728, 1100, 2)];

        byte[] tiff = Encode(codec, new Document(pages.Select(DocumentPage.FromRaster)));
        long raw = pages.Sum(p => (long)p.Stride * p.Height);
        Assert.True(tiff.Length < raw / 3, $"{tiff.Length} bytes for {raw} raw bytes");

        // Every IFD declares Group 4, WhiteIsZero, one 1-bit sample, T6Options 0 and a single strip.
        uint offset = BitConverter.ToUInt32(tiff, 4);
        while (offset != 0)
        {
            Assert.Equal(4u, ReadTag(tiff, offset, 259));
            Assert.Equal(0u, ReadTag(tiff, offset, 262));
            Assert.Equal(1u, ReadTag(tiff, offset, 258));
            Assert.Equal(1u, ReadTag(tiff, offset, 277));
            Assert.Equal(0u, ReadTag(tiff, offset, 293));
            Assert.Equal(ReadTag(tiff, offset, 257), ReadTag(tiff, offset, 278));
            int count = BitConverter.ToUInt16(tiff, (int)offset);
            offset = BitConverter.ToUInt32(tiff, (int)offset + 2 + (count * 12));
        }

        Document decoded = Decode(codec, tiff);
        Assert.Equal(3, decoded.PageCount);
        for (int i = 0; i < 3; i++)
        {
            RasterImage page = decoded.Pages[i].RenderToRaster();
            Assert.Equal((PixelFormat.Mono1, 1728, pages[i].Height), (page.Format, page.Width, page.Height));
            Assert.Equal(200.0, page.DpiX, DpiTolerance);
            Assert.Equal(200.0, page.DpiY, DpiTolerance);
            Assert.True(pages[i].ReadOnlyData.SequenceEqual(page.ReadOnlyData), $"page {i} pixels differ");
        }
    }

    [Theory]
    [InlineData(PixelFormat.Rgb24)]
    [InlineData(PixelFormat.Rgba32)]
    [InlineData(PixelFormat.Gray8)]
    [InlineData(PixelFormat.Mono1)]
    public void CcittGroup4_Encoder_Thresholds_Any_Page_To_Mono1(PixelFormat format)
    {
        RasterImage source = Pattern(45, 23, format, 300, 300);
        byte[] tiff = Encode(new TiffCodec(compression: TiffCompression.CcittGroup4), source);
        AssertSameImage(source.ConvertTo(PixelFormat.Mono1), DecodeSingle(_codec, tiff));
    }

    [Theory]
    [InlineData(0, 1, 1)] // WhiteIsZero, MSB-first, one strip
    [InlineData(1, 1, 1)] // BlackIsZero
    [InlineData(0, 2, 1)] // FillOrder 2 (LSB-first)
    [InlineData(1, 2, 7)] // BlackIsZero + LSB-first + 7-row strips
    [InlineData(0, 1, 5)] // several strips, each an independent T.6 stream
    public void Decodes_Independently_Written_Ccitt_Files(int photometric, int fillOrder, int rowsPerStrip)
    {
        const int Width = 61;
        const int Height = 30;
        RasterImage image = Pattern(Width, Height, PixelFormat.Mono1);
        int stride = image.Stride;

        // TIFF samples: the code's white is sample 0. With WhiteIsZero (0) sample 0 displays white, so the samples
        // are the Mono1 bits inverted; with BlackIsZero (1) sample 1 displays white, so they are the Mono1 bits.
        var options = new CcittGroup4Options { BlackIs1 = photometric == 1, ReverseBitOrder = fillOrder == 2 };
        var strips = new List<byte[]>();
        for (int first = 0; first < Height; first += rowsPerStrip)
        {
            int rows = Math.Min(rowsPerStrip, Height - first);
            byte[] samples = image.ReadOnlyData.Slice(first * stride, rows * stride).ToArray();
            if (photometric == 0)
            {
                samples = [.. samples.Select(b => (byte)~b)];
            }

            strips.Add(CcittGroup4.Encode(samples, Width, rows, options with { BlackIs1 = true }));
        }

        var page = new TiffTestPage { Strips = strips }
            .Field(256, Long, Width).Field(257, Long, Height).Field(258, Short, 1).Field(259, Short, 4)
            .Field(262, Short, (uint)photometric).Field(266, Short, (uint)fillOrder).Field(278, Long, (uint)rowsPerStrip)
            .Field(293, Long, 0);
        foreach (bool bigEndian in new[] { false, true })
        {
            AssertSameImage(image, DecodeSingle(_codec, TiffTestWriter.Write(bigEndian, page)));
        }
    }

    [Fact]
    public void Decodes_A_Ccitt_Group4_File_Written_By_Windows_Gdiplus()
    {
        // A 2550 x 300 text/graphics page written by GDI+ (an independent T.6 encoder); the expected pixels are what
        // GDI+ itself decodes from it.
        byte[] tiff = File.ReadAllBytes(TestDataPath("tiff", "gdiplus-ccitt-g4.tif"));
        RasterImage expected = DecodeSingle(new PngCodec(), File.ReadAllBytes(TestDataPath("tiff", "gdiplus-ccitt-g4.expected.png")));

        RasterImage decoded = DecodeSingle(_codec, tiff);
        Assert.Equal((PixelFormat.Mono1, 2550, 300), (decoded.Format, decoded.Width, decoded.Height));
        Assert.True(expected.ReadOnlyData.SequenceEqual(decoded.ReadOnlyData), "pixels differ from the GDI+ decode");

        // Our encoder compresses the same page about as well as GDI+ does, and decodes back exactly.
        byte[] ours = Encode(new TiffCodec(compression: TiffCompression.CcittGroup4), decoded);
        Assert.InRange(ours.Length, tiff.Length * 0.9, tiff.Length * 1.1);
        Assert.True(decoded.ReadOnlyData.SequenceEqual(DecodeSingle(_codec, ours).ReadOnlyData));
    }

    [Fact]
    public void FillOrder_2_Applies_To_Uncompressed_Bilevel_Data()
    {
        // 0b0000_0101 read LSB-first is 1010 0000: WhiteIsZero black, white, black, white.
        var mono = new TiffTestPage { Strips = [[0b0000_0101]] }
            .Field(256, Long, 4).Field(257, Long, 1).Field(258, Short, 1).Field(259, Short, 1).Field(262, Short, 0).Field(266, Short, 2);
        RasterImage m = DecodeSingle(_codec, TiffTestWriter.Write(false, mono));
        Assert.Equal([RgbaColor.Black, RgbaColor.White, RgbaColor.Black, RgbaColor.White], [.. Enumerable.Range(0, 4).Select(x => m.GetPixel(x, 0))]);

        AssertRejected(Replace(GrayPage(1, 1, [0], 1), 266, Short, 3), "FillOrder");
    }

    [Fact]
    public void Rejects_Unsupported_Or_Corrupt_Ccitt_Files()
    {
        byte[] strip = CcittGroup4.Encode(Pattern(16, 4, PixelFormat.Mono1));
        TiffTestPage Fax() => new TiffTestPage { Strips = [strip] }
            .Field(256, Long, 16).Field(257, Long, 4).Field(258, Short, 1).Field(259, Short, 4).Field(262, Short, 0);

        DecodeSingle(_codec, TiffTestWriter.Write(false, Fax())); // the baseline decodes
        AssertRejected(Fax().Field(293, Long, 2), "uncompressed");
        AssertRejected(Replace(Fax(), 258, Short, 8), "CCITT Group 4 needs");
        AssertRejected(Replace(Fax(), 262, Short, 3), "CCITT Group 4 needs");
        AssertRejected(Replace(Fax(), 259, Short, 3).Field(292, Long, 2), "uncompressed"); // Group 3 uncompressed mode (T4Options bit 1)
        AssertRejectedOnRender(new TiffTestPage { Strips = [strip[..2]] } // cut mid-row or at a row end: either way rejected
            .Field(256, Long, 16).Field(257, Long, 4).Field(258, Short, 1).Field(259, Short, 4).Field(262, Short, 0), "TIFF");
        AssertRejectedOnRender(new TiffTestPage { Strips = [[0x02, 0x13, 0x37, 0x00]] }
            .Field(256, Long, 16).Field(257, Long, 4).Field(258, Short, 1).Field(259, Short, 4).Field(262, Short, 0), "CCITT");

        // A stream that runs out of data before the strip's rows, without EOFB, is a truncated strip.
        byte[] twoRows = CcittGroup4.Encode(Pattern(16, 2, PixelFormat.Mono1), new CcittGroup4Options { EndOfBlock = false });
        AssertRejectedOnRender(new TiffTestPage { Strips = [twoRows] }
            .Field(256, Long, 16).Field(257, Long, 4).Field(258, Short, 1).Field(259, Short, 4).Field(262, Short, 0), "truncated");

        // ... and so is one cut in the middle of the EOFB marker.
        byte[] withEofb = CcittGroup4.Encode(Pattern(16, 2, PixelFormat.Mono1));
        AssertRejectedOnRender(new TiffTestPage { Strips = [withEofb[..^2]] }
            .Field(256, Long, 16).Field(257, Long, 4).Field(258, Short, 1).Field(259, Short, 4).Field(262, Short, 0), "TIFF");
    }

    [Theory]
    [InlineData(0, 1)] // WhiteIsZero: the missing rows are 0 samples
    [InlineData(1, 1)] // BlackIsZero: the missing rows are 1 samples
    [InlineData(0, 2)] // FillOrder 2
    [InlineData(1, 2)]
    public void A_Ccitt_Strip_Ending_With_An_Early_Eofb_Is_Filled_With_White(int photometric, int fillOrder)
    {
        const int Width = 21;
        RasterImage top = Pattern(Width, 2, PixelFormat.Mono1);
        byte[] samples = top.ReadOnlyData.ToArray();
        if (photometric == 0)
        {
            samples = [.. samples.Select(b => (byte)~b)]; // see Decodes_Independently_Written_Ccitt_Files
        }

        // Two 5-row strips; the first holds only two coded rows and then EOFB, the second is complete.
        var options = new CcittGroup4Options { BlackIs1 = true, ReverseBitOrder = fillOrder == 2 };
        byte[] shortStrip = CcittGroup4.Encode(samples, Width, 2, options);
        RasterImage bottom = Pattern(Width, 5, PixelFormat.Mono1);
        byte[] bottomSamples = bottom.ReadOnlyData.ToArray();
        if (photometric == 0)
        {
            bottomSamples = [.. bottomSamples.Select(b => (byte)~b)];
        }

        byte[] fullStrip = CcittGroup4.Encode(bottomSamples, Width, 5, options);
        var page = new TiffTestPage { Strips = [shortStrip, fullStrip] }
            .Field(256, Long, Width).Field(257, Long, 10).Field(258, Short, 1).Field(259, Short, 4)
            .Field(262, Short, (uint)photometric).Field(266, Short, (uint)fillOrder).Field(278, Long, 5);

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

    /// <summary>A text-like fax page: lines of glyph blobs with ruled lines and a solid block, built bytewise.</summary>
    private static RasterImage FaxPage(int width, int height, int seed)
    {
        var image = new RasterImage(width, height, PixelFormat.Mono1, 200, 200);
        image.Data.Fill(0xFF);
        for (int y = 0; y < height; y++)
        {
            Span<byte> row = image.GetRowSpan(y);
            if (y % 400 == 399)
            {
                row[10..^10].Clear(); // a horizontal rule
                continue;
            }

            int line = y / 40;
            int glyphRow = (y % 40) - 8;
            if (glyphRow is >= 0 and < 22)
            {
                // One "character" per byte, picked per text line, drawn the same way on every row of its band:
                // vertically coherent strokes, as in real text.
                var glyphs = new Random((seed * 1000) + line);
                for (int b = 12; b < row.Length - 12; b++)
                {
                    int glyph = glyphs.Next(12);
                    int bar = glyphRow % (glyph + 3) == 0 ? 0x7E : 0; // a horizontal bar every few rows
                    row[b] = glyph == 0 ? (byte)0xFF : (byte)~((0x18 << (glyph % 4)) | bar);
                }
            }

            row[5] = 0x00; // a vertical margin line
        }

        return image;
    }

    private static uint ReadTag(byte[] tiff, uint ifd, ushort tag)
    {
        int count = BitConverter.ToUInt16(tiff, (int)ifd);
        for (int i = 0; i < count; i++)
        {
            int entry = (int)ifd + 2 + (i * 12);
            if (BitConverter.ToUInt16(tiff, entry) == tag)
            {
                ushort type = BitConverter.ToUInt16(tiff, entry + 2);
                return type == Short ? BitConverter.ToUInt16(tiff, entry + 8) : BitConverter.ToUInt32(tiff, entry + 8);
            }
        }

        throw new Xunit.Sdk.XunitException($"tag {tag} not found");
    }

    /// <summary>Asserts that the file is rejected by <c>Decode</c> itself (header, IFD or page structure errors).</summary>
    private void AssertRejected(TiffTestPage page, string messagePart)
    {
        var ex = Assert.Throws<ImageCodecException>(() => Decode(_codec, TiffTestWriter.Write(false, page)));
        Assert.Contains(messagePart, ex.Message);
    }

    /// <summary>
    /// Asserts that the file's structure is accepted by <c>Decode</c> but its compressed strip data is rejected when the
    /// page is rendered: TIFF pages are decoded lazily, so corrupt pixel data surfaces from <c>RenderToRaster</c>.
    /// </summary>
    private void AssertRejectedOnRender(TiffTestPage page, string messagePart)
    {
        using Document document = Decode(_codec, TiffTestWriter.Write(false, page));
        DocumentPage single = Assert.Single(document.Pages);
        var ex = Assert.Throws<ImageCodecException>(() => single.RenderToRaster());
        Assert.Contains(messagePart, ex.Message);
    }

    private static TiffTestPage Replace(TiffTestPage page, ushort tag, ushort type, params uint[] values)
    {
        page.Fields.RemoveAll(f => f.Tag == tag);
        return page.Field(tag, type, values);
    }

    private sealed class WriteOnlyStream : MemoryStream
    {
        public override bool CanSeek => false;
    }

    private static TiffTestPage GrayPage(int width, int height, byte[] strip, ushort compression) =>
        new TiffTestPage { Strips = [strip] }
            .Field(256, Long, (uint)width)
            .Field(257, Long, (uint)height)
            .Field(258, Short, 8)
            .Field(259, Short, compression)
            .Field(262, Short, 1);

    /// <summary>PackBits using only literal runs, packing each row separately (a valid, if unambitious, encoding).</summary>
    private static byte[] PackBitsLiteral(byte[] data, int rowBytes)
    {
        var output = new List<byte>();
        for (int row = 0; row < data.Length; row += rowBytes)
        {
            for (int i = row; i < row + rowBytes; i += 128)
            {
                int n = Math.Min(128, row + rowBytes - i);
                output.Add((byte)(n - 1));
                output.AddRange(data.AsSpan(i, n).ToArray());
            }
        }

        output.Add(0x80); // a no-op header, which decoders must skip
        return [.. output];
    }
}
