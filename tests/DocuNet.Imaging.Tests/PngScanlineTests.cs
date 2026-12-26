using System.Buffers.Binary;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Png;
using Xunit;
using static DocuNet.Imaging.Tests.TestImages;

namespace DocuNet.Imaging.Tests;

/// <summary>
/// Decodes PNGs of every color type, bit depth, width remainder and interlacing against samples known in advance, and
/// images whose scanlines and <c>IDAT</c> chunks are read in several pieces, intact and damaged.
/// </summary>
public sealed class PngScanlineTests
{
    public static TheoryData<byte, byte, bool> Layouts()
    {
        var layouts = new TheoryData<byte, byte, bool>();
        foreach ((byte colorType, byte[] depths) in new (byte, byte[])[]
                 {
                     (0, [1, 2, 4, 8, 16]), (2, [8, 16]), (3, [1, 2, 4, 8]), (4, [8, 16]), (6, [8, 16]),
                 })
        {
            foreach (byte depth in depths)
            {
                layouts.Add(colorType, depth, false);
                layouts.Add(colorType, depth, true);
            }
        }

        return layouts;
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void Every_Layout_Decodes_To_Its_Samples_At_Every_Width(byte colorType, byte bitDepth, bool interlaced)
    {
        byte[] palette = new byte[(1 << Math.Min(bitDepth, (byte)8)) * 3];
        new Random(5).NextBytes(palette);
        for (int width = 1; width <= 35; width++)
        {
            int height = 1 + (width * 7 % 13);
            int[] Samples(int x, int y) =>
                [.. Enumerable.Range(0, Channels(colorType)).Select(c => ((x * 7919) + (y * 104_729) + (c * 31) + (x * y * 57)) & ((1 << bitDepth) - 1))];

            foreach (bool transparent in colorType is 0 or 2 or 3 ? new[] { false, true } : [false])
            {
                int[] key = Samples(width / 2, height / 2);
                byte[]? transparency = Transparency(colorType, key, transparent);
                byte[] png = PngTestWriter.Write(
                    width, height, colorType, bitDepth, Samples, interlaced, colorType == 3 ? palette : null, transparency);

                foreach (bool wide in new[] { false, true })
                {
                    RasterImage image = DecodeSingle(new PngCodec { PreserveHighBitDepth = wide }, png);

                    Assert.Equal(wide && bitDepth == 16, image.Format.Is16Bit());
                    for (int y = 0; y < height; y++)
                    {
                        for (int x = 0; x < width; x++)
                        {
                            int[] samples = Samples(x, y);
                            Rgba64Color expected = Expected(samples, colorType, bitDepth, palette, transparency, samples.SequenceEqual(key), image.Format.Is16Bit());
                            Assert.Equal(expected, image.GetPixel64(x, y));
                        }
                    }

                    if (image.Format == PixelFormat.Mono1 && width % 8 != 0)
                    {
                        Assert.Equal(0, image.GetReadOnlyRowSpan(height - 1)[^1] & (0xFF >> (width % 8)));
                    }
                }
            }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(1000)]
    [InlineData(int.MaxValue)]
    public void Image_Data_Split_Over_Chunks_Is_Read_As_One_Stream(int chunkSize)
    {
        // 300 rows of 1200 bytes are inflated in several blocks.
        byte[] raw = Scanlines(300, 1200, out byte[] pixels);
        List<(string Type, byte[] Data, bool Damaged)> chunks = [];
        foreach (byte[] part in Zlib(raw).Chunk(chunkSize))
        {
            chunks.Add(("IDAT", part, false));
            if (chunks.Count % 7 == 1)
            {
                chunks.Add(("IDAT", [], false));
                chunks.Add(("tEXt", [.. "IDAT inside a damaged chunk, which counts as absent"u8], true));
            }
        }

        RasterImage image = DecodeSingle(new PngCodec(), Png(400, 300, chunks));

        Assert.Equal(PixelFormat.Rgb24, image.Format);
        Assert.True(pixels.AsSpan().SequenceEqual(image.Data));
    }

    [Fact]
    public void Damage_To_The_Stream_Is_Reported_Before_A_Damaged_Scanline()
    {
        byte[] raw = Scanlines(300, 1200, out _);
        raw[1201 * 2] = 9;     // the third scanline, in the first block
        raw[1201 * 250] = 7;   // a later one, not reported
        byte[] zlib = Zlib(raw);

        Assert.Equal("PNG: invalid scanline filter type 9", Message(zlib));
        Assert.Contains("corrupt deflate data", Message([.. zlib[..^1], (byte)(zlib[^1] ^ 1)])); // a wrong checksum
        Assert.Contains("Adler-32 mismatch", Message(zlib[..^1])); // an incomplete one
        Assert.Contains("more data than the expected 360300 bytes", Message(Zlib([.. raw, 0])));
        Assert.Contains("(360299 of 360300 bytes)", Message(Zlib(raw[..^1])));

        static string Message(byte[] zlib) =>
            Assert.Throws<ImageCodecException>(() => Decode(new PngCodec(), Png(400, 300, [("IDAT", zlib, false)]))).Message;
    }

    [Theory]
    [InlineData(4, false)]
    [InlineData(4, true)]
    [InlineData(8, false)]
    [InlineData(8, true)]
    public void The_First_Palette_Index_Without_An_Entry_Is_Reported(byte bitDepth, bool interlaced)
    {
        byte[] palette = new byte[5 * 3];
        byte[] png = PngTestWriter.Write(40, 3, 3, bitDepth, (x, y) => [(x, y) switch { (8, 0) => 6, (16, 0) => 9, _ => 4 }], interlaced, palette);

        var error = Assert.Throws<ImageCodecException>(() => Decode(new PngCodec(), png));

        Assert.Equal("PNG: palette index 6 is outside the 5-entry palette", error.Message);
    }

    [Fact]
    public void Decoding_Needs_Little_Memory_Besides_The_Pixels()
    {
        byte[] png = Png(2000, 1500, [("IDAT", Zlib(new byte[1500 * 6001]), false)]);
        PngDecoder.Decode(png, ImageDecodeLimits.Default, preserveHighBitDepth: false);

        long before = GC.GetAllocatedBytesForCurrentThread();
        RasterImage image = PngDecoder.Decode(png, ImageDecodeLimits.Default, preserveHighBitDepth: false);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.InRange(allocated, image.Data.Length, image.Data.Length + 500_000);
    }

    private static int Channels(byte colorType) => colorType switch { 2 => 3, 4 => 2, 6 => 4, _ => 1 };

    private static byte[]? Transparency(byte colorType, int[] key, bool transparent)
    {
        if (!transparent)
        {
            return null;
        }

        return colorType == 3 ? [0, 128] : [.. key.SelectMany(v => new[] { (byte)(v >> 8), (byte)v })];
    }

    /// <summary>The decoded color of a pixel, in 16 bits per channel, from the rules of PNG §13.12 and the codec's formats.</summary>
    private static Rgba64Color Expected(int[] samples, byte colorType, byte bitDepth, byte[] palette, byte[]? transparency, bool isKey, bool wide)
    {
        int Scale(int sample) => bitDepth switch
        {
            16 when wide => sample,
            16 => (sample >> 8) * 257,
            _ => sample * 255 / ((1 << bitDepth) - 1) * 257,
        };

        if (colorType == 3)
        {
            int index = samples[0];
            int alpha = transparency is not null && index < transparency.Length ? transparency[index] : 255;
            return new Rgba64Color((ushort)(palette[index * 3] * 257), (ushort)(palette[(index * 3) + 1] * 257), (ushort)(palette[(index * 3) + 2] * 257), (ushort)(alpha * 257));
        }

        int opacity = transparency is not null && isKey ? 0 : 65535;
        int[] scaled = [.. samples.Select(Scale)];
        int[] channels = colorType switch
        {
            0 => [scaled[0], scaled[0], scaled[0], opacity],
            2 => [scaled[0], scaled[1], scaled[2], opacity],
            4 => [scaled[0], scaled[0], scaled[0], scaled[1]],
            _ => scaled,
        };
        return new Rgba64Color((ushort)channels[0], (ushort)channels[1], (ushort)channels[2], (ushort)channels[3]);
    }

    /// <summary>Unfiltered scanlines (filter type 0) of random pixels.</summary>
    private static byte[] Scanlines(int height, int rowBytes, out byte[] pixels)
    {
        pixels = new byte[height * rowBytes];
        new Random(17).NextBytes(pixels);
        byte[] raw = new byte[height * (rowBytes + 1)];
        for (int y = 0; y < height; y++)
        {
            pixels.AsSpan(y * rowBytes, rowBytes).CopyTo(raw.AsSpan((y * (rowBytes + 1)) + 1));
        }

        return raw;
    }

    /// <summary>An 8-bit RGB PNG with the given chunks between <c>IHDR</c> and <c>IEND</c>.</summary>
    private static byte[] Png(int width, int height, List<(string Type, byte[] Data, bool Damaged)> chunks)
    {
        byte[] header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8;
        header[9] = 2;
        using var png = new MemoryStream();
        png.Write(PngDecoder.Signature);
        foreach ((string type, byte[] data, bool damaged) in chunks.Prepend(("IHDR", header, false)).Append(("IEND", [], false)))
        {
            byte[] covered = [.. System.Text.Encoding.ASCII.GetBytes(type), .. data];
            byte[] number = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
            png.Write(number);
            png.Write(covered);
            BinaryPrimitives.WriteUInt32BigEndian(number, ReferenceCrc32(covered) ^ (damaged ? 1u : 0u));
            png.Write(number);
        }

        return png.ToArray();
    }
}
