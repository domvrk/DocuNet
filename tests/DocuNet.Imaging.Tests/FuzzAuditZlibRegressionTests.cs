using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using DocuNet.Core.Documents;
using DocuNet.Imaging.Png;
using DocuNet.Imaging.Tiff;
using Xunit;

namespace DocuNet.Imaging.Tests;

/// <summary>
/// Regression tests for the v0.1.0 fuzzing audit: a zlib header with FDICT set makes the inflater return Z_NEED_DICT,
/// which .NET reports as System.IO.Compression.ZLibException (an IOException), not InvalidDataException.
/// </summary>
public sealed class FuzzAuditZlibRegressionTests
{
    private static readonly byte[] PresetDictionaryZlib = [0x78, 0xBB, 0x00, 0x00, 0x00, 0x01, 0x63, 0x00, 0x00, 0x00, 0x01, 0x00, 0x01];

    private static readonly byte[] Ihdr1x1Gray8 = [0, 0, 0, 1, 0, 0, 0, 1, 8, 0, 0, 0, 0];

    [Fact]
    public void Png_With_A_Preset_Dictionary_Idat_Throws_ImageCodecException()
    {
        byte[] png = Png(("IHDR", Ihdr1x1Gray8), ("IDAT", PresetDictionaryZlib), ("IEND", []));
        Assert.Throws<ImageCodecException>(() => new PngCodec().Decode(new MemoryStream(png)).Dispose());
    }

    [Fact]
    public void Png_With_A_Preset_Dictionary_Iccp_Decodes_Without_The_Profile()
    {
        byte[] png = Png(("IHDR", Ihdr1x1Gray8), ("iCCP", [(byte)'p', 0, 0, .. PresetDictionaryZlib]), ("IDAT", Zlib([0, 0x80])), ("IEND", []));
        using Document doc = new PngCodec().Decode(new MemoryStream(png));
        Assert.Equal(1, doc.PageCount);
    }

    [Theory]
    [InlineData((ushort)8)]
    [InlineData((ushort)32946)]
    public void Tiff_With_A_Preset_Dictionary_Deflate_Strip_Throws_ImageCodecException(ushort compression)
    {
        byte[] tiff = Tiff1x1Gray8(compression, PresetDictionaryZlib);
        Assert.Throws<ImageCodecException>(() =>
        {
            using Document doc = new TiffCodec().Decode(new MemoryStream(tiff));
            doc.Pages[0].RenderToRaster();
        });
    }

    private static byte[] Zlib(byte[] data)
    {
        var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(data);
        }

        return output.ToArray();
    }

    private static byte[] Png(params (string Type, byte[] Data)[] chunks)
    {
        var output = new MemoryStream();
        output.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Span<byte> u32 = stackalloc byte[4];
        foreach ((string type, byte[] data) in chunks)
        {
            BinaryPrimitives.WriteUInt32BigEndian(u32, (uint)data.Length);
            output.Write(u32);
            byte[] typed = [.. Encoding.ASCII.GetBytes(type), .. data];
            output.Write(typed);
            BinaryPrimitives.WriteUInt32BigEndian(u32, Crc32(typed));
            output.Write(u32);
        }

        return output.ToArray();
    }

    private static uint Crc32(byte[] data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++)
            {
                crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
            }
        }

        return ~crc;
    }

    private static byte[] Tiff1x1Gray8(ushort compression, byte[] strip)
    {
        (ushort Tag, ushort Type, uint Value)[] entries =
        [
            (256, 3, 1), (257, 3, 1), (258, 3, 8), (259, 3, compression), (262, 3, 1),
            (273, 4, 0), (277, 3, 1), (278, 3, 1), (279, 4, (uint)strip.Length),
        ];
        uint stripOffset = (uint)(8 + 2 + (entries.Length * 12) + 4);
        var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write("II"u8);
        writer.Write((ushort)42);
        writer.Write(8u);
        writer.Write((ushort)entries.Length);
        foreach ((ushort tag, ushort type, uint value) in entries)
        {
            writer.Write(tag);
            writer.Write(type);
            writer.Write(1u);
            uint v = tag == 273 ? stripOffset : value;
            if (type == 3)
            {
                writer.Write((ushort)v);
                writer.Write((ushort)0);
            }
            else
            {
                writer.Write(v);
            }
        }

        writer.Write(0u);
        writer.Write(strip);
        writer.Flush();
        return output.ToArray();
    }
}
