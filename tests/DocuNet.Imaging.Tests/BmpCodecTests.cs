using System.Buffers.Binary;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Bmp;
using Xunit;
using static DocuNet.Imaging.Tests.TestImages;

namespace DocuNet.Imaging.Tests;

public sealed class BmpCodecTests
{
    private readonly BmpCodec _codec = new();

    [Theory]
    [InlineData(PixelFormat.Rgba32, 32)]
    [InlineData(PixelFormat.Rgb24, 24)]
    [InlineData(PixelFormat.Gray8, 8)]
    [InlineData(PixelFormat.Mono1, 1)]
    public void RoundTrip_Keeps_Format_Pixels_And_Dpi(PixelFormat format, int expectedBits)
    {
        foreach (int width in new[] { 1, 3, 5, 31, 33 })
        {
            RasterImage source = Pattern(width, 9, format, 300, 150);
            byte[] bmp = Encode(_codec, source);

            Assert.Equal("BM"u8.ToArray(), bmp[..2]);
            Assert.Equal((uint)bmp.Length, BinaryPrimitives.ReadUInt32LittleEndian(bmp.AsSpan(2)));
            bool alpha = format == PixelFormat.Rgba32;
            Assert.Equal(alpha ? 108 : 40, BinaryPrimitives.ReadInt32LittleEndian(bmp.AsSpan(14))); // BITMAPV4HEADER for alpha
            Assert.Equal(9, BinaryPrimitives.ReadInt32LittleEndian(bmp.AsSpan(22))); // positive height: bottom-up
            Assert.Equal(expectedBits, BinaryPrimitives.ReadUInt16LittleEndian(bmp.AsSpan(28)));
            Assert.Equal(alpha ? 3u : 0u, BinaryPrimitives.ReadUInt32LittleEndian(bmp.AsSpan(30))); // BI_BITFIELDS or BI_RGB
            Assert.Equal(11811, BinaryPrimitives.ReadInt32LittleEndian(bmp.AsSpan(38))); // 300 DPI in pixels per metre

            AssertSameImage(source, DecodeSingle(_codec, bmp));
        }
    }

    [Fact]
    public void Rgba32_Is_Written_With_A_V4_Header_And_Explicit_Bgra_Masks()
    {
        byte[] bmp = Encode(_codec, Pattern(3, 2, PixelFormat.Rgba32));

        Assert.Equal(14 + 108, BinaryPrimitives.ReadInt32LittleEndian(bmp.AsSpan(10))); // pixel data right after the header
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(bmp.AsSpan(26))); // planes
        Assert.Equal(0x00FF0000u, BinaryPrimitives.ReadUInt32LittleEndian(bmp.AsSpan(54))); // red
        Assert.Equal(0x0000FF00u, BinaryPrimitives.ReadUInt32LittleEndian(bmp.AsSpan(58))); // green
        Assert.Equal(0x000000FFu, BinaryPrimitives.ReadUInt32LittleEndian(bmp.AsSpan(62))); // blue
        Assert.Equal(0xFF000000u, BinaryPrimitives.ReadUInt32LittleEndian(bmp.AsSpan(66))); // alpha
        Assert.Equal(0x73524742u, BinaryPrimitives.ReadUInt32LittleEndian(bmp.AsSpan(70))); // LCS_sRGB
    }

    [Fact]
    public void A_Fully_Transparent_Rgba32_Image_Round_Trips_With_Zero_Alpha()
    {
        var image = new RasterImage(5, 3, PixelFormat.Rgba32);
        for (int y = 0; y < 3; y++)
        {
            for (int x = 0; x < 5; x++)
            {
                image.SetPixel(x, y, new RgbaColor((byte)(x * 40), (byte)(y * 70), 200, 0));
            }
        }

        RasterImage decoded = DecodeSingle(_codec, Encode(_codec, image));

        Assert.Equal(PixelFormat.Rgba32, decoded.Format);
        AssertSameImage(image, decoded);
        Assert.All(Enumerable.Range(0, 15), i => Assert.Equal(0, decoded.GetPixel(i % 5, i / 5).A));
    }

    [Fact]
    public void Rows_Are_Padded_To_Four_Bytes_And_Stored_Bottom_Up()
    {
        var image = new RasterImage(1, 2, PixelFormat.Rgb24);
        image.SetPixel(0, 0, new RgbaColor(1, 2, 3));
        image.SetPixel(0, 1, new RgbaColor(4, 5, 6));
        byte[] bmp = Encode(_codec, image);

        Assert.Equal(54 + 8, bmp.Length);
        Assert.Equal(new byte[] { 6, 5, 4, 0, 3, 2, 1, 0 }, bmp[54..]); // bottom row first, BGR, 1 padding byte
    }

    [Fact]
    public void Decodes_One_Bit_Palettes()
    {
        // 10 pixels: 1100110011; rows are 4 bytes.
        byte[] row = [0b1100_1100, 0b1100_0000, 0, 0];

        RasterImage blackWhite = DecodeSingle(_codec, Bmp(10, 1, 1, [row], palette: [0, 0, 0, 0, 255, 255, 255, 0]));
        Assert.Equal(PixelFormat.Mono1, blackWhite.Format);
        Assert.Equal("1100110011", Pixels(blackWhite, 0, c => c == RgbaColor.White ? '1' : '0'));

        RasterImage whiteBlack = DecodeSingle(_codec, Bmp(10, 1, 1, [row], palette: [255, 255, 255, 0, 0, 0, 0, 0]));
        Assert.Equal(PixelFormat.Mono1, whiteBlack.Format);
        Assert.Equal("0011001100", Pixels(whiteBlack, 0, c => c == RgbaColor.White ? '1' : '0'));

        RasterImage colored = DecodeSingle(_codec, Bmp(10, 1, 1, [row], palette: [255, 0, 0, 0, 0, 0, 255, 0])); // blue, red
        Assert.Equal(PixelFormat.Rgb24, colored.Format);
        Assert.Equal(new RgbaColor(255, 0, 0), colored.GetPixel(0, 0));
        Assert.Equal(new RgbaColor(0, 0, 255), colored.GetPixel(2, 0));
    }

    [Fact]
    public void Decodes_Four_And_Eight_Bit_Palettes_Bottom_Up_And_Top_Down()
    {
        byte[] palette16 = [.. Enumerable.Range(0, 16).SelectMany(i => new byte[] { (byte)(i * 3), (byte)(i * 2), (byte)(i * 1), 0 })];
        byte[][] rows = [[0x01, 0x23, 0x40, 0], [0xFE, 0xDC, 0xB0, 0]]; // stored order: bottom row first
        RasterImage four = DecodeSingle(_codec, Bmp(5, 2, 4, rows, palette: palette16));
        Assert.Equal(PixelFormat.Rgb24, four.Format);
        Assert.Equal(new RgbaColor(15, 30, 45), four.GetPixel(0, 0)); // top row = second stored row, index 15
        Assert.Equal(new RgbaColor(0, 0, 0), four.GetPixel(0, 1)); // index 0
        Assert.Equal(new RgbaColor(4, 8, 12), four.GetPixel(4, 1)); // index 4

        RasterImage topDown = DecodeSingle(_codec, Bmp(5, -2, 4, rows, palette: palette16));
        Assert.Equal(new RgbaColor(0, 0, 0), topDown.GetPixel(0, 0));
        Assert.Equal(new RgbaColor(15, 30, 45), topDown.GetPixel(0, 1));

        // 8-bit gray palette with biClrUsed = 3: Gray8.
        byte[] gray3 = [10, 10, 10, 0, 128, 128, 128, 0, 250, 250, 250, 0];
        RasterImage eight = DecodeSingle(_codec, Bmp(4, 1, 8, [[0, 1, 2, 1]], palette: gray3, colorsUsed: 3));
        Assert.Equal(PixelFormat.Gray8, eight.Format);
        Assert.Equal(new byte[] { 10, 128, 250, 128 }, eight.ReadOnlyData.ToArray());

        // An index past the color table is corrupt data, not black.
        AssertRejected(Bmp(4, 1, 8, [[0, 1, 2, 200]], palette: gray3, colorsUsed: 3), "color index");
    }

    [Fact]
    public void Decodes_Direct_Color_Variants()
    {
        // 24-bit BGR, top-down.
        RasterImage bgr = DecodeSingle(_codec, Bmp(2, -1, 24, [[1, 2, 3, 4, 5, 6, 0, 0]]));
        Assert.Equal(PixelFormat.Rgb24, bgr.Format);
        Assert.Equal(new byte[] { 3, 2, 1, 6, 5, 4 }, bgr.ReadOnlyData.ToArray());

        // 32-bit BI_RGB with an all-zero fourth byte is BGRX: opaque Rgb24.
        RasterImage bgrx = DecodeSingle(_codec, Bmp(2, 1, 32, [[1, 2, 3, 0, 4, 5, 6, 0]]));
        Assert.Equal(PixelFormat.Rgb24, bgrx.Format);

        // ... and so it is with a non-zero fourth byte: BI_RGB has no alpha (the byte is unused).
        RasterImage bgrxUsed = DecodeSingle(_codec, Bmp(2, 1, 32, [[1, 2, 3, 0, 4, 5, 6, 128]]));
        Assert.Equal(PixelFormat.Rgb24, bgrxUsed.Format);
        Assert.Equal(new byte[] { 3, 2, 1, 6, 5, 4 }, bgrxUsed.ReadOnlyData.ToArray());

        // 32-bit BI_BITFIELDS after a 40-byte header has no alpha mask: opaque.
        RasterImage bitfields = DecodeSingle(_codec, Bmp(1, 1, 32, [[1, 2, 3, 99]], palette: Masks(0xFF0000, 0xFF00, 0xFF), compression: 3));
        Assert.Equal(PixelFormat.Rgb24, bitfields.Format);

        // BI_ALPHABITFIELDS (6) carries an alpha mask; an all-zero alpha channel stays fully transparent.
        RasterImage alphaFields = DecodeSingle(_codec, Bmp(1, 1, 32, [[1, 2, 3, 0]], palette: Masks(0xFF0000, 0xFF00, 0xFF, 0xFF000000), compression: 6));
        Assert.Equal(PixelFormat.Rgba32, alphaFields.Format);
        Assert.Equal(new RgbaColor(3, 2, 1, 0), alphaFields.GetPixel(0, 0));

        // 16-bit BI_RGB is X1R5G5B5: 0x7FFF = white, 0x7C00 = red.
        RasterImage rgb555 = DecodeSingle(_codec, Bmp(2, 1, 16, [[0xFF, 0x7F, 0x00, 0x7C]]));
        Assert.Equal(new RgbaColor(255, 255, 255), rgb555.GetPixel(0, 0));
        Assert.Equal(new RgbaColor(255, 0, 0), rgb555.GetPixel(1, 0));

        // 16-bit BI_BITFIELDS R5G6B5 after a 40-byte header: 0x07E0 = green, 0x001F = blue.
        byte[] masks565 = Masks(0xF800, 0x07E0, 0x001F);
        RasterImage rgb565 = DecodeSingle(_codec, Bmp(2, 1, 16, [[0xE0, 0x07, 0x1F, 0x00]], palette: masks565, compression: 3));
        Assert.Equal(new RgbaColor(0, 255, 0), rgb565.GetPixel(0, 0));
        Assert.Equal(new RgbaColor(0, 0, 255), rgb565.GetPixel(1, 0));
    }

    [Theory]
    [InlineData(56)]
    [InlineData(108)]
    [InlineData(124)]
    public void Decodes_V3_V4_V5_Headers_With_An_Alpha_Mask(int headerSize)
    {
        // A0R8G8B8 masks inside the header (bytes 40..55); pixel 0xAARRGGBB little-endian.
        byte[] masks = Masks(0x00FF0000, 0x0000FF00, 0x000000FF, 0xFF000000);
        byte[] bmp = Bmp(2, 1, 32, [[0x30, 0x20, 0x10, 0x80, 0x03, 0x02, 0x01, 0xFF]], compression: 3, headerSize: headerSize, headerMasks: masks);
        RasterImage image = DecodeSingle(_codec, bmp);
        Assert.Equal(PixelFormat.Rgba32, image.Format);
        Assert.Equal(new RgbaColor(0x10, 0x20, 0x30, 0x80), image.GetPixel(0, 0));
        Assert.Equal(new RgbaColor(1, 2, 3, 255), image.GetPixel(1, 0));
    }

    [Fact]
    public void Decodes_The_Os2_Core_Header()
    {
        // BITMAPCOREHEADER: 16-bit width/height, 3-byte palette entries.
        var bmp = new List<byte>();
        bmp.AddRange("BM"u8.ToArray());
        bmp.AddRange(BitConverter.GetBytes(14 + 12 + 6 + 4));
        bmp.AddRange(new byte[4]);
        bmp.AddRange(BitConverter.GetBytes(14 + 12 + 6));
        bmp.AddRange(BitConverter.GetBytes(12));
        bmp.AddRange(BitConverter.GetBytes((ushort)3)); // width
        bmp.AddRange(BitConverter.GetBytes((ushort)1)); // height
        bmp.AddRange(BitConverter.GetBytes((ushort)1)); // planes
        bmp.AddRange(BitConverter.GetBytes((ushort)1)); // bits
        bmp.AddRange(new byte[] { 0, 0, 0, 255, 255, 255 }); // black, white
        bmp.AddRange(new byte[] { 0b1010_0000, 0, 0, 0 });

        RasterImage image = DecodeSingle(_codec, [.. bmp]);
        Assert.Equal(PixelFormat.Mono1, image.Format);
        Assert.Equal("101", Pixels(image, 0, c => c == RgbaColor.White ? '1' : '0'));
        Assert.Equal(72.0, image.DpiX);
    }

    [Fact]
    public void Resolution_Comes_From_Pixels_Per_Metre()
    {
        RasterImage image = DecodeSingle(_codec, Bmp(1, 1, 24, [[0, 0, 0, 0]], ppmX: 3780, ppmY: 7874));
        Assert.Equal(96.012, image.DpiX, 3);
        Assert.Equal(199.9996, image.DpiY, 3);

        RasterImage onlyX = DecodeSingle(_codec, Bmp(1, 1, 24, [[0, 0, 0, 0]], ppmX: 3780, ppmY: 0));
        Assert.Equal(onlyX.DpiX, onlyX.DpiY);
    }

    [Fact]
    public void Rejects_Malformed_And_Unsupported_Files()
    {
        byte[] valid = Encode(_codec, Pattern(7, 5, PixelFormat.Rgb24));

        AssertRejected([], "signature");
        AssertRejected("BM"u8.ToArray(), "truncated");
        AssertRejected("XX"u8.ToArray(), "signature");
        AssertRejected(valid[..60], "outside");
        AssertRejected(WithU32(valid, 14, 20), "header size");
        AssertRejected(WithU32(valid, 14, 4000), "truncated");
        AssertRejected(WithU32(valid, 10, 0xFFFFFF00), "outside");
        AssertRejected(WithU16(valid, 28, 2), "bit depth");
        AssertRejected(WithU32(valid, 30, 1), "RLE");
        AssertRejected(WithU32(valid, 30, 4), "compression");
        AssertRejected(WithU32(valid, 30, 3), "BI_BITFIELDS"); // 24-bit bitfields
        AssertRejected(WithU32(valid, 18, 0), "size");
        AssertRejected(WithU32(valid, 18, unchecked((uint)-7)), "size");
        AssertRejected(WithU32(valid, 22, 0x80000000), "size"); // height int.MinValue
        AssertRejected(Bmp(16, 1, 8, [new byte[16]]), "color table"); // 256 palette entries would overlap the end
        AssertRejected(Bmp(1, 1, 32, [new byte[4]], palette: Masks(0, 0, 0), compression: 3), "mask");
        var tight = new BmpCodec(new ImageDecodeLimits { MaxWidth = 4 });
        Assert.Throws<ImageCodecException>(() => Decode(tight, valid));
        var small = new BmpCodec(new ImageDecodeLimits { MaxPixelBufferBytes = 50 });
        Assert.Throws<ImageCodecException>(() => Decode(small, valid));
    }

    [Fact]
    public void Rejects_Invalid_Headers_Palettes_And_Offsets()
    {
        byte[] valid = Encode(_codec, Pattern(7, 5, PixelFormat.Rgb24));
        AssertRejected(WithU16(valid, 26, 0), "planes");
        AssertRejected(WithU16(valid, 26, 2), "planes");

        // The pixel data may not overlap the headers, masks or color table.
        AssertRejected(WithU32(valid, 10, 14), "overlaps");
        AssertRejected(WithU32(valid, 10, 53), "overlaps");
        byte[] palette8 = Encode(_codec, Pattern(7, 5, PixelFormat.Gray8)); // 256-entry table at 54
        AssertRejected(WithU32(palette8, 10, 54 + 1020), "color table");
        AssertRejected(Bmp(1, 1, 16, [new byte[4]], palette: Masks(0xF800, 0x07E0), compression: 3), "overlaps"); // masks cut short

        // biClrUsed larger than the bit depth can index.
        AssertRejected(Bmp(8, 1, 1, [new byte[4]], palette: new byte[12], colorsUsed: 3), "colors used");
    }

    [Theory]
    [InlineData(16, 0x1F0000u, 0x07E0u, 0x001Fu, 0u, 3u, "outside")] // red mask past bit 15 of a 16-bit pixel
    [InlineData(32, 0xFF0000u, 0x0000u, 0x00FFu, 0u, 3u, "zero")] // no green mask
    [InlineData(32, 0xFF0000u, 0xFF00u, 0x0F0Fu, 0u, 3u, "contiguous")]
    [InlineData(32, 0xFF0000u, 0x1FF00u, 0x00FFu, 0u, 3u, "overlap")]
    [InlineData(32, 0xFF0000u, 0xFF00u, 0x00FFu, 0x01FFu, 6u, "overlap")] // alpha overlaps blue
    [InlineData(32, 0xFF0000u, 0xFF00u, 0x00FFu, 0u, 6u, "alpha")] // BI_ALPHABITFIELDS without an alpha mask
    public void Rejects_Invalid_Channel_Masks(int bpp, uint red, uint green, uint blue, uint alpha, uint compression, string message)
    {
        byte[] masks = compression == 6 ? Masks(red, green, blue, alpha) : Masks(red, green, blue);
        AssertRejected(Bmp(1, 1, bpp, [new byte[4]], palette: masks, compression: compression), message);
    }

    [Fact]
    public void Fuzz_Mutated_Bmp_Files_Only_Throw_ImageCodecException()
    {
        var rng = new Random(77);
        var limits = new ImageDecodeLimits { MaxPixelBufferBytes = 1 << 20 };
        var codec = new BmpCodec(limits);
        byte[][] seeds =
        [
            Encode(_codec, Pattern(13, 7, PixelFormat.Rgba32)),
            Encode(_codec, Pattern(13, 7, PixelFormat.Rgb24)),
            Encode(_codec, Pattern(13, 7, PixelFormat.Gray8)),
            Encode(_codec, Pattern(13, 7, PixelFormat.Mono1)),
            Bmp(5, -2, 4, [[0x01, 0x23, 0x40, 0], [0xFE, 0xDC, 0xB0, 0]], palette: new byte[64]),
            Bmp(2, 1, 32, [[1, 2, 3, 4, 5, 6, 7, 8]], compression: 3, headerSize: 124, headerMasks: Masks(0xFF0000, 0xFF00, 0xFF, 0xFF000000)),
        ];

        for (int i = 0; i < 4000; i++)
        {
            byte[] data = (byte[])seeds[i % seeds.Length].Clone();
            for (int e = rng.Next(1, 5); e > 0; e--)
            {
                data[rng.Next(Math.Min(data.Length, rng.Next(2) == 0 ? 70 : data.Length))] = (byte)rng.Next(256);
            }

            if (rng.Next(5) == 0)
            {
                data = data[..rng.Next(data.Length)];
            }

            try
            {
                Decode(codec, data);
            }
            catch (ImageCodecException)
            {
                // a clean rejection
            }
            catch (Exception ex)
            {
                Assert.Fail($"iteration {i}: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    [Fact]
    public void Codec_Metadata()
    {
        Assert.Equal(DocumentFormat.Bmp, _codec.Format);
        Assert.Contains(".bmp", _codec.FileExtensions);
        Assert.True(_codec.CanEncode);
        Assert.True(_codec.CanDecode("BM\0\0"u8));
        Assert.False(_codec.CanDecode("MB"u8));
        Assert.Equal(DocumentFormat.Bmp, Decode(_codec, Encode(_codec, Pattern(2, 2, PixelFormat.Gray8))).SourceFormat);
    }

    // ---------------------------------------------------------------------------------------------------------

    /// <summary>Writes a BMP with a <paramref name="headerSize"/>-byte info header; <paramref name="rows"/> are already padded, in stored order.</summary>
    private static byte[] Bmp(
        int width, int height, int bpp, byte[][] rows, byte[]? palette = null, uint compression = 0,
        uint colorsUsed = 0, int headerSize = 40, byte[]? headerMasks = null, int ppmX = 0, int ppmY = 0)
    {
        palette ??= [];
        int pixelOffset = 14 + headerSize + palette.Length;
        int fileSize = pixelOffset + rows.Sum(r => r.Length);
        byte[] bmp = new byte[fileSize];
        "BM"u8.CopyTo(bmp);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2), fileSize);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10), pixelOffset);
        Span<byte> info = bmp.AsSpan(14);
        BinaryPrimitives.WriteInt32LittleEndian(info, headerSize);
        BinaryPrimitives.WriteInt32LittleEndian(info[4..], width);
        BinaryPrimitives.WriteInt32LittleEndian(info[8..], height);
        BinaryPrimitives.WriteUInt16LittleEndian(info[12..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(info[14..], (ushort)bpp);
        BinaryPrimitives.WriteUInt32LittleEndian(info[16..], compression);
        BinaryPrimitives.WriteInt32LittleEndian(info[24..], ppmX);
        BinaryPrimitives.WriteInt32LittleEndian(info[28..], ppmY);
        BinaryPrimitives.WriteUInt32LittleEndian(info[32..], colorsUsed);
        headerMasks?.CopyTo(info[40..]);
        palette.CopyTo(bmp, 14 + headerSize);
        int offset = pixelOffset;
        foreach (byte[] row in rows)
        {
            row.CopyTo(bmp, offset);
            offset += row.Length;
        }

        return bmp;
    }

    private static byte[] Masks(params uint[] masks)
    {
        byte[] bytes = new byte[masks.Length * 4];
        for (int i = 0; i < masks.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), masks[i]);
        }

        return bytes;
    }

    private static byte[] WithU32(byte[] data, int offset, uint value)
    {
        byte[] copy = (byte[])data.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(offset), value);
        return copy;
    }

    private static byte[] WithU16(byte[] data, int offset, ushort value)
    {
        byte[] copy = (byte[])data.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(copy.AsSpan(offset), value);
        return copy;
    }

    private static string Pixels(RasterImage image, int y, Func<RgbaColor, char> map) =>
        new([.. Enumerable.Range(0, image.Width).Select(x => map(image.GetPixel(x, y)))]);

    private void AssertRejected(byte[] data, string messagePart)
    {
        var ex = Assert.Throws<ImageCodecException>(() => Decode(_codec, data));
        Assert.Contains(messagePart, ex.Message, StringComparison.OrdinalIgnoreCase);
    }
}
