using System.Buffers.Binary;
using System.IO.Compression;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Png;
using Xunit;

namespace DocuNet.Imaging.Tests;

public sealed class PngChunkOrderRegressionTests
{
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
        byte[] idat = CompressZlib([0, 10, 20, 30]); // filter 0 + transparent RGB pixel

        // Invalid order: tRNS before PLTE
        byte[] invalidPng = BuildPng(
            ("IHDR", ihdr),
            ("tRNS", trns),
            ("PLTE", plte),
            ("IDAT", idat),
            ("IEND", []));

        var ex = Assert.Throws<ImageCodecException>(() => codec.Decode(new MemoryStream(invalidPng)));
        Assert.Contains("PLTE", ex.Message, StringComparison.OrdinalIgnoreCase);

        // Valid order: PLTE before tRNS
        byte[] validPng = BuildPng(
            ("IHDR", ihdr),
            ("PLTE", plte),
            ("tRNS", trns),
            ("IDAT", idat),
            ("IEND", []));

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
        byte[] idat = CompressZlib(pixel);
        byte[] plte = [255, 0, 0];
        byte[] trns = [0, 1];

        var variants = new List<byte[]>
        {
            BuildPng(("IHDR", ihdr), ("tRNS", trns), ("tRNS", trns), ("IDAT", idat), ("IEND", [])), // duplicate
        };
        if (colorType == 6)
        {
            // A suggested palette is allowed only with truecolor images (PLTE is prohibited for gray + alpha).
            variants.Add(BuildPng(("IHDR", ihdr), ("tRNS", trns), ("PLTE", plte), ("IDAT", idat), ("IEND", [])));               // before PLTE
            variants.Add(BuildPng(("IHDR", ihdr), ("tRNS", trns), ("PLTE", plte), ("tRNS", trns), ("IDAT", idat), ("IEND", []))); // both
        }

        foreach (byte[] png in variants)
        {
            RasterImage img = codec.Decode(new MemoryStream(png)).Pages[0].RenderToRaster();
            Assert.Equal(128, img.GetPixel(0, 0).A);
        }

        // Still before the image data only.
        byte[] late = BuildPng(("IHDR", ihdr), ("IDAT", idat), ("tRNS", trns), ("IEND", []));
        Assert.Throws<ImageCodecException>(() => codec.Decode(new MemoryStream(late)));
    }

    private static byte[] CompressZlib(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var zlib = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            zlib.Write(raw);
        }

        return ms.ToArray();
    }

    private static byte[] BuildPng(params (string Type, byte[] Data)[] chunks)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Span<byte> header = stackalloc byte[4];

        foreach ((string type, byte[] data) in chunks)
        {
            byte[] typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
            BinaryPrimitives.WriteUInt32BigEndian(header, (uint)data.Length);
            ms.Write(header);
            ms.Write(typeBytes);
            ms.Write(data);

            uint crc = ComputeCrc32(typeBytes, data);
            BinaryPrimitives.WriteUInt32BigEndian(header, crc);
            ms.Write(header);
        }

        return ms.ToArray();
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFF_FFFFu;
        crc = UpdateCrc(crc, type);
        crc = UpdateCrc(crc, data);
        return crc ^ 0xFFFF_FFFFu;
    }

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> bytes)
    {
        foreach (byte b in bytes)
        {
            crc ^= b;
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB8_8320u : crc >> 1;
            }
        }

        return crc;
    }
}
