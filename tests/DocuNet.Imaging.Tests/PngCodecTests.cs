using System.Buffers.Binary;
using System.IO.Compression;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Png;
using Xunit;
using static DocuNet.Imaging.Tests.TestImages;

namespace DocuNet.Imaging.Tests;

public sealed class PngCodecTests
{
    private readonly PngCodec _codec = new();

    [Theory]
    [InlineData(PixelFormat.Rgba32, 6)]
    [InlineData(PixelFormat.Rgb24, 2)]
    [InlineData(PixelFormat.Gray8, 0)]
    [InlineData(PixelFormat.Mono1, 0)]
    public void RoundTrip_Preserves_Every_Pixel_Format_Exactly(PixelFormat format, byte expectedColorType)
    {
        RasterImage source = Pattern(37, 23, format, 96, 96);

        byte[] png = Encode(_codec, source);

        Assert.True(_codec.CanDecode(png));
        Assert.Equal(expectedColorType, png[25]); // IHDR color type
        Assert.Equal(format == PixelFormat.Mono1 ? 1 : 8, png[24]); // IHDR bit depth
        AssertSameImage(source, DecodeSingle(_codec, png));
    }

    [Fact]
    public void RoundTrip_Preserves_Dpi_Including_Anisotropic()
    {
        RasterImage source = Pattern(8, 8, PixelFormat.Rgb24, dpiX: 300, dpiY: 150);

        RasterImage decoded = DecodeSingle(_codec, Encode(_codec, source));

        Assert.Equal(300.0, decoded.DpiX, DpiTolerance);
        Assert.Equal(150.0, decoded.DpiY, DpiTolerance);
    }

    [Fact]
    public void Decoded_Dpi_Is_Not_Rounded()
    {
        // 96 DPI is stored as 3780 pixels per metre, which is exactly 96.012 DPI: no 0.1 rounding is applied.
        RasterImage decoded = DecodeSingle(_codec, Encode(_codec, Pattern(2, 2, PixelFormat.Gray8, 96, 96)));

        Assert.Equal(3780 * 0.0254, decoded.DpiX);
        Assert.Equal(3780 * 0.0254, decoded.DpiY);
    }

    [Fact]
    public void Tiny_Physical_Resolution_Stays_Positive()
    {
        // 1 pixel per metre = 0.0254 DPI, which must not round down to an invalid 0 DPI.
        byte[] png = Encode(_codec, Pattern(2, 2, PixelFormat.Gray8));
        int phys = png.AsSpan().IndexOf("pHYs"u8) + 4;
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(phys), 1);
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(phys + 4), 1);
        FixPngCrcs(png);

        RasterImage image = DecodeSingle(_codec, png);

        Assert.Equal(0.0254, image.DpiX, 6);
    }

    [Fact]
    public void Encode_Uses_Vector_Page_Rasterizer_At_RenderDpi()
    {
        double requestedDpi = 0;
        var page = DocumentPage.FromVector(72, 72, dpi =>
        {
            requestedDpi = dpi;
            return Pattern(10, 10, PixelFormat.Gray8, dpi, dpi);
        });

        byte[] png = Encode(_codec, new Document([page]), new Core.Codecs.EncodeOptions { RenderDpi = 200 });

        Assert.Equal(200, requestedDpi);
        Assert.Equal(200.0, DecodeSingle(_codec, png).DpiX, DpiTolerance);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    public void Decodes_Indexed_Palette_With_tRNS(byte bitDepth)
    {
        int entries = 1 << bitDepth;
        byte[] palette = new byte[entries * 3];
        for (int i = 0; i < entries; i++)
        {
            palette[i * 3] = (byte)(i * 40);
            palette[(i * 3) + 1] = (byte)(255 - (i * 30));
            palette[(i * 3) + 2] = (byte)(i * 7);
        }

        byte[] trns = [0, 128]; // entry 0 transparent, entry 1 half, the rest opaque
        byte[] png = PngTestWriter.Write(11, 5, 3, bitDepth, (x, y) => [(x + y) % entries], palette: palette, transparency: trns);

        RasterImage image = DecodeSingle(_codec, png);

        Assert.Equal(PixelFormat.Rgba32, image.Format);
        for (int y = 0; y < 5; y++)
        {
            for (int x = 0; x < 11; x++)
            {
                int index = (x + y) % entries;
                byte alpha = index < trns.Length ? trns[index] : (byte)255;
                Assert.Equal(new RgbaColor(palette[index * 3], palette[(index * 3) + 1], palette[(index * 3) + 2], alpha), image.GetPixel(x, y));
            }
        }
    }

    [Fact]
    public void Decodes_Indexed_Palette_Without_tRNS_As_Rgb24()
    {
        byte[] palette = [255, 0, 0, 0, 255, 0, 0, 0, 255];
        byte[] png = PngTestWriter.Write(6, 2, 3, 8, (x, _) => [x % 3], palette: palette);

        RasterImage image = DecodeSingle(_codec, png);

        Assert.Equal(PixelFormat.Rgb24, image.Format);
        Assert.Equal(new RgbaColor(0, 255, 0), image.GetPixel(4, 1));
    }

    [Theory]
    [InlineData(0, 8)]
    [InlineData(2, 8)]
    [InlineData(3, 4)]
    [InlineData(4, 16)]
    [InlineData(6, 8)]
    [InlineData(6, 16)]
    public void Decodes_Adam7_Interlaced_Images(byte colorType, byte bitDepth)
    {
        int max = (1 << bitDepth) - 1;
        byte[]? palette = colorType == 3 ? Enumerable.Range(0, 48).Select(i => (byte)(i * 5)).ToArray() : null;
        int[] Samples(int x, int y)
        {
            int channels = colorType switch { 2 => 3, 4 => 2, 6 => 4, _ => 1 };
            return [.. Enumerable.Range(0, channels).Select(c => ((x * 31) + (y * 17) + (c * 50)) % (colorType == 3 ? 16 : max + 1))];
        }

        // Odd sizes leave some passes empty or partial; 1x1 has only the first pass.
        foreach ((int width, int height) in new[] { (13, 11), (1, 1), (3, 2), (9, 1) })
        {
            byte[] interlaced = PngTestWriter.Write(width, height, colorType, bitDepth, Samples, interlaced: true, palette: palette);
            byte[] progressive = PngTestWriter.Write(width, height, colorType, bitDepth, Samples, interlaced: false, palette: palette);

            RasterImage a = DecodeSingle(_codec, interlaced);
            RasterImage b = DecodeSingle(_codec, progressive);
            AssertSameImage(b, a);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(16)]
    public void Decodes_Grayscale_Bit_Depths(byte bitDepth)
    {
        int max = (1 << bitDepth) - 1;
        byte[] png = PngTestWriter.Write(19, 7, 0, bitDepth, (x, y) => [((x * 3) + y) % (max + 1)]);

        RasterImage image = DecodeSingle(_codec, png);

        Assert.Equal(bitDepth == 1 ? PixelFormat.Mono1 : PixelFormat.Gray8, image.Format);
        for (int y = 0; y < 7; y++)
        {
            for (int x = 0; x < 19; x++)
            {
                int sample = ((x * 3) + y) % (max + 1);
                byte expected = bitDepth == 16 ? (byte)(sample >> 8) : (byte)(sample * 255 / max);
                Assert.Equal(expected, image.GetPixel(x, y).R);
            }
        }
    }

    [Fact]
    public void Decodes_16_Bit_Rgb_And_GrayAlpha_And_Color_Key_tRNS()
    {
        byte[] rgb16 = PngTestWriter.Write(5, 3, 2, 16, (x, y) => [x * 10000, y * 20000, 65535]);
        RasterImage rgb = DecodeSingle(_codec, rgb16);
        Assert.Equal(PixelFormat.Rgb24, rgb.Format);
        Assert.Equal(new RgbaColor((byte)(40000 >> 8), (byte)(40000 >> 8), 255), rgb.GetPixel(4, 2));

        byte[] grayAlpha = PngTestWriter.Write(3, 1, 4, 8, (x, _) => [x * 100, 255 - x]);
        RasterImage ga = DecodeSingle(_codec, grayAlpha);
        Assert.Equal(new RgbaColor(200, 200, 200, 253), ga.GetPixel(2, 0));

        // RGB color key: (1, 2, 3) is fully transparent.
        byte[] keyed = PngTestWriter.Write(2, 1, 2, 8, (x, _) => x == 0 ? [1, 2, 3] : [4, 5, 6], transparency: [0, 1, 0, 2, 0, 3]);
        RasterImage k = DecodeSingle(_codec, keyed);
        Assert.Equal(new RgbaColor(1, 2, 3, 0), k.GetPixel(0, 0));
        Assert.Equal(new RgbaColor(4, 5, 6, 255), k.GetPixel(1, 0));

        // Gray key on a 1-bit image forces RGBA output.
        byte[] grayKey = PngTestWriter.Write(2, 1, 0, 1, (x, _) => [x], transparency: [0, 0]);
        RasterImage gk = DecodeSingle(_codec, grayKey);
        Assert.Equal(new RgbaColor(0, 0, 0, 0), gk.GetPixel(0, 0));
        Assert.Equal(new RgbaColor(255, 255, 255, 255), gk.GetPixel(1, 0));
    }

    [Fact]
    public void Decodes_All_Five_Filter_Types()
    {
        // The test writer cycles filters 0..4 by row, with each filter type covering several rows.
        RasterImage source = Pattern(17, 15, PixelFormat.Rgba32);
        byte[] png = PngTestWriter.Write(17, 15, 6, 8, (x, y) =>
        {
            RgbaColor c = source.GetPixel(x, y);
            return [c.R, c.G, c.B, c.A];
        });

        AssertSameImage(source, DecodeSingle(_codec, png));
    }

    [Fact]
    public void Rejects_Crc_Mismatch()
    {
        byte[] png = Encode(_codec, Pattern(4, 4, PixelFormat.Rgb24));
        png[20] ^= 0x01; // flip a bit inside IHDR data

        var ex = Assert.Throws<ImageCodecException>(() => Decode(_codec, png));
        Assert.Contains("CRC", ex.Message);
    }

    [Fact]
    public void Rejects_Truncated_And_Malformed_Files()
    {
        byte[] png = Encode(_codec, Pattern(16, 16, PixelFormat.Rgb24));

        Assert.Throws<ImageCodecException>(() => Decode(_codec, png[..^20]));
        Assert.Throws<ImageCodecException>(() => Decode(_codec, png[..8]));
        Assert.Throws<ImageCodecException>(() => Decode(_codec, [0x89, 0x50, 0x4E, 0x47]));
        Assert.Throws<ImageCodecException>(() => Decode(_codec, new byte[100]));
    }

    [Fact]
    public void Rejects_Images_Beyond_The_Dimension_And_Buffer_Limits()
    {
        // 60000 x 60000 RGBA claims 14 GB: rejected before anything is allocated.
        byte[] huge = PngTestWriter.Write(1, 1, 6, 8, (_, _) => [0, 0, 0, 0]);
        BinaryPrimitives.WriteInt32BigEndian(huge.AsSpan(16), 60000);
        BinaryPrimitives.WriteInt32BigEndian(huge.AsSpan(20), 60000);
        FixPngCrcs(huge);
        var ex = Assert.Throws<ImageCodecException>(() => Decode(_codec, huge));
        Assert.Contains("limit", ex.Message);

        var tight = new PngCodec(new ImageDecodeLimits { MaxWidth = 10, MaxHeight = 10 });
        Assert.Throws<ImageCodecException>(() => Decode(tight, Encode(_codec, Pattern(11, 4, PixelFormat.Gray8))));
    }

    [Fact]
    public void Decompression_Bomb_Is_Rejected_After_One_Extra_Byte()
    {
        // A 1x1 image whose IDAT inflates to 20 MB of zeros: inflation stops one byte past the expected 2 bytes.
        byte[] bomb = TestImages.Zlib(new byte[20_000_000], CompressionLevel.SmallestSize);
        byte[] png = WithIdat(bomb);

        var ex = Assert.Throws<ImageCodecException>(() => Decode(_codec, png));
        Assert.Contains("more data", ex.Message);
    }

    [Fact]
    public void Rejects_Overlong_Truncated_Or_Corrupt_Zlib_Streams()
    {
        byte[] exact = TestImages.Zlib([0, 7]); // filter byte + one gray pixel
        Assert.Equal(7, DecodeSingle(_codec, WithIdat(exact)).GetPixel(0, 0).R);

        Assert.Contains("more data", Assert.Throws<ImageCodecException>(() => Decode(_codec, WithIdat(TestImages.Zlib([0, 7, 9])))).Message);
        Assert.Throws<ImageCodecException>(() => Decode(_codec, WithIdat(TestImages.Zlib([0]))));    // short output
        Assert.Throws<ImageCodecException>(() => Decode(_codec, WithIdat(exact[..^4])));            // no Adler-32 trailer
        Assert.Throws<ImageCodecException>(() => Decode(_codec, WithIdat(exact[..^1])));            // partial trailer

        byte[] badChecksum = (byte[])exact.Clone();
        badChecksum[^1] ^= 0x01;
        Assert.Throws<ImageCodecException>(() => Decode(_codec, WithIdat(badChecksum))); // inflater or Adler-32 check
    }

    [Fact]
    public void Preset_Dictionary_Zlib_Streams_Reject_The_Image_Data_But_Only_Drop_The_Profile()
    {
        Assert.Throws<ImageCodecException>(() => new PngCodec().Decode(new MemoryStream(WithIdat(PresetDictionaryZlib))).Dispose());

        byte[] iccp = InsertBefore(WithIdat(TestImages.Zlib([0, 0x80])), "IDAT", ("iCCP", [(byte)'p', 0, 0, .. PresetDictionaryZlib]));
        using Document doc = new PngCodec().Decode(new MemoryStream(iccp));
        Assert.Equal(1, doc.PageCount);
        Assert.False(doc.Pages[0].RenderToRaster().HasIccProfile);
    }

    [Fact]
    public void Rejects_Duplicate_And_Misplaced_Chunks()
    {
        byte[] palette = [255, 0, 0, 0, 255, 0];
        byte[] png = PngTestWriter.Write(4, 2, 3, 8, (x, _) => [x % 2], palette: palette, transparency: [0]);
        Assert.Equal(4, DecodeSingle(_codec, png).Width);

        byte[] phys = [0, 0, 0x0B, 0x13, 0, 0, 0x0B, 0x13, 1];
        AssertRejected(InsertBefore(png, "IDAT", ("PLTE", palette)), "duplicate");
        AssertRejected(InsertBefore(png, "IDAT", ("tRNS", [0])), "duplicate");
        AssertRejected(InsertBefore(InsertBefore(png, "IDAT", ("pHYs", phys)), "IDAT", ("pHYs", phys)), "duplicate");
        AssertRejected(InsertBefore(png, "IEND", ("pHYs", phys)), "before the image data");
        AssertRejected(InsertBefore(png, "IEND", ("PLTE", palette)), "before the image data");
        AssertRejected(InsertBefore(png, "IEND", ("tRNS", [0])), "before the image data");

        // Another chunk between the two IDAT chunks the test writer emits.
        List<(string Type, byte[] Data)> chunks = SplitChunks(png);
        int secondIdat = chunks.FindLastIndex(c => c.Type == "IDAT");
        chunks.Insert(secondIdat, ("tEXt", "a\0b"u8.ToArray()));
        AssertRejected(Assemble(chunks), "consecutive");

        // tRNS before PLTE in an indexed image.
        chunks = SplitChunks(png);
        int plte = chunks.FindIndex(c => c.Type == "PLTE");
        int trns = chunks.FindIndex(c => c.Type == "tRNS");
        (chunks[plte], chunks[trns]) = (chunks[trns], chunks[plte]);
        AssertRejected(Assemble(chunks), "PLTE");

        // Duplicate IHDR.
        chunks = SplitChunks(png);
        chunks.Insert(1, chunks[0]);
        AssertRejected(Assemble(chunks), "IHDR");
    }

    [Fact]
    public void Truecolor_Png_Rejects_Trns_Before_Plte_And_Accepts_Plte_Before_Trns()
    {
        var codec = new PngCodec();

        // 1x1 Truecolor RGB (color type 2) with 1-entry suggested PLTE and 6-byte tRNS.
        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4, 4), 1);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 2; // color type 2 (Truecolor RGB)

        byte[] plte = [255, 0, 0];
        byte[] trns = [0, 10, 0, 20, 0, 30];
        byte[] idat = TestImages.Zlib([0, 10, 20, 30]); // filter 0 + transparent RGB pixel

        // Invalid order: tRNS before PLTE
        byte[] invalidPng = Assemble([
            ("IHDR", ihdr),
            ("tRNS", trns),
            ("PLTE", plte),
            ("IDAT", idat),
            ("IEND", [])]);

        var ex = Assert.Throws<ImageCodecException>(() => codec.Decode(new MemoryStream(invalidPng)));
        Assert.Contains("PLTE", ex.Message, StringComparison.OrdinalIgnoreCase);

        // Valid order: PLTE before tRNS
        byte[] validPng = Assemble([
            ("IHDR", ihdr),
            ("PLTE", plte),
            ("tRNS", trns),
            ("IDAT", idat),
            ("IEND", [])]);

        Document doc = codec.Decode(new MemoryStream(validPng));
        RasterImage img = doc.Pages[0].RenderToRaster();
        Assert.Equal(PixelFormat.Rgba32, img.Format);
        Assert.Equal(0, img.GetPixel(0, 0).A);
    }

    [Theory]
    [InlineData(4)] // gray + alpha
    [InlineData(6)] // RGBA
    public void Alpha_Png_Ignores_Duplicate_Or_Misordered_Trns(byte colorType)
    {
        var codec = new PngCodec();
        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4, 4), 1);
        ihdr[8] = 8;
        ihdr[9] = colorType;

        byte[] pixel = colorType == 4 ? [0, 200, 128] : [0, 10, 20, 30, 128]; // filter 0 + one pixel, alpha 128
        byte[] idat = TestImages.Zlib(pixel);
        byte[] plte = [255, 0, 0];
        byte[] trns = [0, 1];

        var variants = new List<byte[]>
        {
            Assemble([("IHDR", ihdr), ("tRNS", trns), ("tRNS", trns), ("IDAT", idat), ("IEND", [])]), // duplicate
        };
        if (colorType == 6)
        {
            // A suggested palette is allowed only with truecolor images (PLTE is prohibited for gray + alpha).
            variants.Add(Assemble([("IHDR", ihdr), ("tRNS", trns), ("PLTE", plte), ("IDAT", idat), ("IEND", [])]));               // before PLTE
            variants.Add(Assemble([("IHDR", ihdr), ("tRNS", trns), ("PLTE", plte), ("tRNS", trns), ("IDAT", idat), ("IEND", [])])); // both
        }

        foreach (byte[] png in variants)
        {
            RasterImage img = codec.Decode(new MemoryStream(png)).Pages[0].RenderToRaster();
            Assert.Equal(128, img.GetPixel(0, 0).A);
        }

        // Still before the image data only.
        byte[] late = Assemble([("IHDR", ihdr), ("IDAT", idat), ("tRNS", trns), ("IEND", [])]);
        Assert.Throws<ImageCodecException>(() => codec.Decode(new MemoryStream(late)));
    }

    [Theory]
    [InlineData((byte)4)]
    [InlineData((byte)6)]
    public void Png_tRNS_In_An_Image_With_An_Alpha_Channel_Is_Ignored(byte colorType)
    {
        int channels = colorType == 4 ? 2 : 4;
        byte[] png = PngTestWriter.Write(3, 2, colorType, 8, (x, y) => [.. Enumerable.Repeat(x * 40 + y, channels - 1), 128],
            transparency: [0, 0]);

        RasterImage decoded = DecodeSingle(new PngCodec(), png);
        Assert.Equal(PixelFormat.Rgba32, decoded.Format);
        Assert.Equal(128, decoded.GetPixel(2, 1).A); // the image's own alpha, untouched
        Assert.Equal(2 * 40 + 1, decoded.GetPixel(2, 1).R);
    }

    [Fact]
    public void Png_Malformed_tRNS_For_Gray_And_Rgb_Is_Still_Rejected()
    {
        byte[] gray = PngTestWriter.Write(2, 2, 0, 8, (x, _) => [x], transparency: [0, 0, 0]);
        Assert.Contains("tRNS", Assert.Throws<ImageCodecException>(() => Decode(new PngCodec(), gray)).Message);
        byte[] rgb = PngTestWriter.Write(2, 2, 2, 8, (x, _) => [x, x, x], transparency: [0, 0]);
        Assert.Contains("tRNS", Assert.Throws<ImageCodecException>(() => Decode(new PngCodec(), rgb)).Message);
    }

    [Fact]
    public void Rejects_NonEmpty_Iend()
    {
        List<(string Type, byte[] Data)> chunks = SplitChunks(Encode(_codec, Pattern(2, 2, PixelFormat.Gray8)));
        chunks[^1] = ("IEND", [0]);

        AssertRejected(Assemble(chunks), "IEND");
    }

    [Fact]
    public void Rejects_Oversized_Palette_And_Out_Of_Range_Indices()
    {
        // A 1-bit image can address 2 entries; a 3-entry palette is invalid.
        byte[] tooBig = PngTestWriter.Write(2, 1, 3, 1, (x, _) => [x], palette: [1, 1, 1, 2, 2, 2, 3, 3, 3]);
        AssertRejected(tooBig, "PLTE");

        // Index 5 into a 2-entry palette must not silently render as black.
        byte[] outOfRange = PngTestWriter.Write(2, 1, 3, 8, (x, _) => [x == 0 ? 1 : 5], palette: [1, 1, 1, 2, 2, 2]);
        AssertRejected(outOfRange, "palette index 5");
    }

    [Fact]
    public void Rejects_Unknown_Critical_Chunk_But_Skips_Ancillary()
    {
        byte[] png = Encode(_codec, Pattern(2, 2, PixelFormat.Gray8));
        using var output = new MemoryStream();
        output.Write(png.AsSpan(0, 33));
        WriteChunk(output, "abCd"u8, [1, 2, 3]);
        output.Write(png.AsSpan(33));
        Assert.Equal(2, DecodeSingle(_codec, output.ToArray()).Width);

        output.SetLength(0);
        output.Write(png.AsSpan(0, 33));
        WriteChunk(output, "ABCD"u8, [1, 2, 3]);
        output.Write(png.AsSpan(33));
        Assert.Throws<ImageCodecException>(() => Decode(_codec, output.ToArray()));
    }

    [Fact]
    public void Png_Ancillary_Chunks_With_A_Bad_Crc_Are_Ignored_But_Critical_Ones_Are_Rejected()
    {
        var codec = new PngCodec();
        RasterImage image = Pattern(5, 4, PixelFormat.Rgba32);
        byte[] png = Encode(codec, image);

        // A damaged tEXt, and a damaged second pHYs (which would otherwise be a duplicate), are discarded as if absent.
        Assert.True(FindChunk(png, "pHYs") > 0);
        byte[] phys = [0, 0, 0, 40, 0, 0, 0, 40, 1];
        byte[] damaged = InsertChunkWithCrc(InsertChunkWithCrc(png, "IDAT", "pHYs", phys, corruptCrc: true), "IEND", "tEXt", "Comment\0hello"u8.ToArray(), corruptCrc: true);
        RasterImage decoded = DecodeSingle(codec, damaged);
        AssertSameImage(image, decoded);

        // The same pHYs with a valid CRC is read, and rejected as a duplicate.
        Assert.Contains("duplicate", Assert.Throws<ImageCodecException>(() => Decode(codec, InsertChunkWithCrc(png, "IDAT", "pHYs", phys, corruptCrc: false))).Message);

        // A damaged critical chunk still rejects the file.
        byte[] badIdat = (byte[])png.Clone();
        int idat = FindChunk(badIdat, "IDAT");
        badIdat[idat + 8] ^= 0x01;
        Assert.Contains("CRC", Assert.Throws<ImageCodecException>(() => Decode(codec, badIdat)).Message);

        // An ancillary chunk with a bad CRC before IHDR is still a misplaced IHDR, not silently skipped past.
        byte[] text = InsertChunkWithCrc(png, "IHDR", "tEXt", "a\0b"u8.ToArray(), corruptCrc: true);
        Assert.Throws<ImageCodecException>(() => Decode(codec, text));
    }

    [Fact]
    public void Codec_Metadata()
    {
        Assert.Equal(DocumentFormat.Png, _codec.Format);
        Assert.Equal([".png"], _codec.FileExtensions);
        Assert.True(_codec.CanEncode);
        Assert.False(_codec.CanDecode([0xFF, 0xD8, 0xFF]));
    }

    private void AssertRejected(byte[] png, string messagePart)
    {
        var ex = Assert.Throws<ImageCodecException>(() => Decode(_codec, png));
        Assert.Contains(messagePart, ex.Message);
    }

    /// <summary>A 1x1 8-bit gray PNG whose single IDAT holds <paramref name="zlib"/>.</summary>
    private static byte[] WithIdat(byte[] zlib)
    {
        byte[] png = PngTestWriter.Write(1, 1, 0, 8, (_, _) => [0]);
        using var output = new MemoryStream();
        output.Write(png.AsSpan(0, 33)); // signature + IHDR
        WriteChunk(output, "IDAT"u8, zlib);
        WriteChunk(output, "IEND"u8, []);
        return output.ToArray();
    }

    private static List<(string Type, byte[] Data)> SplitChunks(byte[] png)
    {
        var chunks = new List<(string, byte[])>();
        int pos = 8;
        while (pos < png.Length)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos));
            chunks.Add((System.Text.Encoding.ASCII.GetString(png, pos + 4, 4), png.AsSpan(pos + 8, length).ToArray()));
            pos += 12 + length;
        }

        return chunks;
    }

    private static byte[] Assemble(List<(string Type, byte[] Data)> chunks)
    {
        using var output = new MemoryStream();
        output.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        foreach ((string type, byte[] data) in chunks)
        {
            WriteChunk(output, System.Text.Encoding.ASCII.GetBytes(type), data);
        }

        return output.ToArray();
    }

    /// <summary>Inserts <paramref name="chunk"/> before the first chunk of type <paramref name="before"/>.</summary>
    private static byte[] InsertBefore(byte[] png, string before, (string Type, byte[] Data) chunk)
    {
        List<(string Type, byte[] Data)> chunks = SplitChunks(png);
        chunks.Insert(chunks.FindIndex(c => c.Type == before), chunk);
        return Assemble(chunks);
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, byte[] data)
    {
        byte[] length = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        output.Write(length);
        output.Write(type);
        output.Write(data);
        byte[] crc = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, ReferenceCrc32([.. type, .. data]));
        output.Write(crc);
    }

    /// <summary>Inserts a chunk before the first chunk of type <paramref name="before"/>, optionally with a wrong CRC.</summary>
    private static byte[] InsertChunkWithCrc(byte[] png, string before, string type, byte[] data, bool corruptCrc)
    {
        int at = FindChunk(png, before);
        byte[] chunk = new byte[12 + data.Length];
        BinaryPrimitives.WriteUInt32BigEndian(chunk, (uint)data.Length);
        System.Text.Encoding.ASCII.GetBytes(type, chunk.AsSpan(4));
        data.CopyTo(chunk, 8);
        uint crc = ReferenceCrc32(chunk.AsSpan(4, 4 + data.Length));
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + data.Length), corruptCrc ? ~crc : crc);
        return [.. png[..at], .. chunk, .. png[at..]];
    }

    private static int FindChunk(byte[] png, string type)
    {
        int pos = 8;
        while (pos + 8 <= png.Length)
        {
            int length = (int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(pos));
            if (System.Text.Encoding.ASCII.GetString(png, pos + 4, 4) == type)
            {
                return pos;
            }

            pos += 12 + length;
        }

        throw new InvalidOperationException($"No {type} chunk.");
    }
}
