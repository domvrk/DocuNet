using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace DocuNet.Imaging.Tests;

/// <summary>
/// A deliberately simple, independent PNG writer for decoder tests: any color type and bit depth, optional
/// Adam7 interlacing, and a rotating choice of all five filter types (row r uses filter r % 5).
/// </summary>
internal static class PngTestWriter
{
    private static readonly (int X, int Y, int Dx, int Dy)[] Adam7 =
    [
        (0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2),
    ];

    /// <param name="samples">Raw sample values (per channel) of the pixel at (x, y).</param>
    public static byte[] Write(
        int width,
        int height,
        byte colorType,
        byte bitDepth,
        Func<int, int, int[]> samples,
        bool interlaced = false,
        byte[]? palette = null,
        byte[]? transparency = null,
        CompressionLevel level = CompressionLevel.Optimal)
    {
        int channels = colorType switch { 2 => 3, 4 => 2, 6 => 4, _ => 1 };
        int bitsPerPixel = channels * bitDepth;
        int bpp = Math.Max(1, bitsPerPixel / 8);

        using var raw = new MemoryStream();
        var passes = interlaced ? Adam7 : [(0, 0, 1, 1)];
        int rowNumber = 0;
        foreach (var (x0, y0, dx, dy) in passes)
        {
            int passWidth = width > x0 ? (width - x0 + dx - 1) / dx : 0;
            int passHeight = height > y0 ? (height - y0 + dy - 1) / dy : 0;
            if (passWidth == 0 || passHeight == 0)
            {
                continue;
            }

            int rowBytes = ((passWidth * bitsPerPixel) + 7) / 8;
            byte[] prior = new byte[rowBytes];
            for (int r = 0; r < passHeight; r++)
            {
                byte[] row = new byte[rowBytes];
                var bits = new BitPacker(row);
                for (int i = 0; i < passWidth; i++)
                {
                    foreach (int sample in samples(x0 + (i * dx), y0 + (r * dy)))
                    {
                        bits.Put(sample, bitDepth);
                    }
                }

                int filter = rowNumber++ % 5;
                raw.WriteByte((byte)filter);
                raw.Write(Filter(filter, row, prior, bpp));
                prior = row;
            }
        }

        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), height);
        ihdr[8] = bitDepth;
        ihdr[9] = colorType;
        ihdr[12] = interlaced ? (byte)1 : (byte)0;
        Chunk(png, "IHDR", ihdr);
        if (palette is not null)
        {
            Chunk(png, "PLTE", palette);
        }

        if (transparency is not null)
        {
            Chunk(png, "tRNS", transparency);
        }

        Chunk(png, "tEXt", Encoding.Latin1.GetBytes("Comment\0ancillary chunks are skipped"));
        byte[] compressed = TestImages.Zlib(raw.ToArray(), level);

        // Split the data over two IDAT chunks to exercise concatenation.
        int half = compressed.Length / 2;
        Chunk(png, "IDAT", compressed[..half]);
        Chunk(png, "IDAT", compressed[half..]);
        Chunk(png, "IEND", []);
        return png.ToArray();
    }

    private static byte[] Filter(int filter, byte[] row, byte[] prior, int bpp)
    {
        byte[] output = new byte[row.Length];
        for (int i = 0; i < row.Length; i++)
        {
            int a = i >= bpp ? row[i - bpp] : 0;
            int b = prior[i];
            int c = i >= bpp ? prior[i - bpp] : 0;
            int predictor = filter switch
            {
                1 => a,
                2 => b,
                3 => (a + b) / 2,
                4 => Paeth(a, b, c),
                _ => 0,
            };
            output[i] = (byte)(row[i] - predictor);
        }

        return output;
    }

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a);
        int pb = Math.Abs(p - b);
        int pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc)
        {
            return a;
        }

        return pb <= pc ? b : c;
    }

    private static void Chunk(Stream output, string type, byte[] data)
    {
        byte[] header = new byte[8];
        BinaryPrimitives.WriteInt32BigEndian(header, data.Length);
        Encoding.ASCII.GetBytes(type).CopyTo(header, 4);
        output.Write(header);
        output.Write(data);
        byte[] crcInput = [.. header.AsSpan(4), .. data];
        byte[] crc = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, TestImages.ReferenceCrc32(crcInput));
        output.Write(crc);
    }

    /// <summary>Packs samples MSB-first; 16-bit samples are big-endian.</summary>
    private sealed class BitPacker(byte[] target)
    {
        private int _bit;

        public void Put(int value, int bits)
        {
            for (int b = bits - 1; b >= 0; b--)
            {
                if (((value >> b) & 1) != 0)
                {
                    target[_bit >> 3] |= (byte)(0x80 >> (_bit & 7));
                }

                _bit++;
            }
        }
    }
}
