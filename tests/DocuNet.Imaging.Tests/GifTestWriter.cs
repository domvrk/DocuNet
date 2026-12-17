using DocuNet.Core.Imaging;

namespace DocuNet.Imaging.Tests;

/// <summary>Builds GIF files block by block, with an LZW encoder independent of the codec's own.</summary>
internal sealed class GifTestWriter
{
    private readonly List<byte> _bytes = [];

    public GifTestWriter(int width, int height, byte[]? globalPalette = null, string version = "GIF89a")
    {
        _bytes.AddRange(System.Text.Encoding.ASCII.GetBytes(version));
        AddUInt16(width);
        AddUInt16(height);
        _bytes.Add((byte)(globalPalette is null ? 0 : 0x80 | SizeField(globalPalette)));
        _bytes.Add(0);
        _bytes.Add(0);
        _bytes.AddRange(globalPalette ?? []);
    }

    /// <summary>Black, red, green and blue.</summary>
    public static byte[] Palette4 => [0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255];

    /// <summary>The length of the file so far.</summary>
    public int Length => _bytes.Count;

    public static RgbaColor Red => new(255, 0, 0);

    public static RgbaColor Green => new(0, 255, 0);

    public static RgbaColor Blue => new(0, 0, 255);

    public GifTestWriter Raw(params byte[] bytes)
    {
        _bytes.AddRange(bytes);
        return this;
    }

    public GifTestWriter Loop(int count, string application = "NETSCAPE2.0") =>
        Raw([0x21, 0xFF, 11, .. System.Text.Encoding.ASCII.GetBytes(application), 3, 1, (byte)count, (byte)(count >> 8), 0]);

    public GifTestWriter Control(int delay = 0, int disposal = 0, int transparent = -1) =>
        Raw(0x21, 0xF9, 4, (byte)((disposal << 2) | (transparent >= 0 ? 1 : 0)), (byte)delay, (byte)(delay >> 8), (byte)Math.Max(transparent, 0), 0);

    /// <summary>Adds an image whose color indices are <paramref name="indices"/>, in display order.</summary>
    public GifTestWriter Image(
        int left, int top, int width, int height, byte[] indices, byte[]? localPalette = null, bool interlaced = false, int minCodeSize = 2, bool clearWhenFull = true)
    {
        if (interlaced)
        {
            indices = [.. InterlacedRows(height).SelectMany(y => indices.Skip(y * width).Take(width))];
        }

        return ImageData(left, top, width, height, SubBlocks(Lzw(indices, minCodeSize, clearWhenFull)), localPalette, interlaced, minCodeSize);
    }

    /// <summary>Adds an image filled with one color index.</summary>
    public GifTestWriter Fill(int left, int top, int width, int height, byte index) =>
        Image(left, top, width, height, [.. Enumerable.Repeat(index, width * height)]);

    /// <summary>Adds an image with the given sub-blocks (which must include the terminator).</summary>
    public GifTestWriter ImageData(
        int left, int top, int width, int height, byte[] subBlocks, byte[]? localPalette = null, bool interlaced = false, int minCodeSize = 2)
    {
        _bytes.Add(0x2C);
        AddUInt16(left);
        AddUInt16(top);
        AddUInt16(width);
        AddUInt16(height);
        _bytes.Add((byte)((localPalette is null ? 0 : 0x80 | SizeField(localPalette)) | (interlaced ? 0x40 : 0)));
        _bytes.AddRange(localPalette ?? []);
        _bytes.Add((byte)minCodeSize);
        _bytes.AddRange(subBlocks);
        return this;
    }

    /// <summary>The file so far, without a trailer.</summary>
    public byte[] WithoutTrailer() => [.. _bytes];

    public byte[] ToArray() => [.. _bytes, 0x3B];

    public static byte[] SubBlocks(byte[] data, int size = 255) =>
        [.. data.Chunk(size).SelectMany(chunk => (byte[])[(byte)chunk.Length, .. chunk]), 0];

    /// <summary>Packs codes of the given widths, LSB first.</summary>
    public static byte[] Pack(params (int Code, int Width)[] codes)
    {
        var bits = new List<bool>();
        foreach ((int code, int width) in codes)
        {
            for (int b = 0; b < width; b++)
            {
                bits.Add(((code >> b) & 1) != 0);
            }
        }

        return [.. bits.Chunk(8).Select(chunk => (byte)chunk.Select((bit, i) => bit ? 1 << i : 0).Sum())];
    }

    /// <summary>
    /// LZW-compresses <paramref name="indices"/>. The code width follows a simulation of the decoder's table. With
    /// <paramref name="clearWhenFull"/> off, the full table stays in use to the end (deferred clear).
    /// </summary>
    public static byte[] Lzw(byte[] indices, int minCodeSize, bool clearWhenFull = true)
    {
        int clear = 1 << minCodeSize;
        var codes = new List<(int Code, int Width)>();
        var table = new Dictionary<string, int>();
        int decoderNext = 0;
        bool first = true;

        void Reset()
        {
            table.Clear();
            for (int i = 0; i < clear; i++)
            {
                table[((char)i).ToString()] = i;
            }

            decoderNext = clear + 2;
            first = true;
        }

        int Width()
        {
            int width = minCodeSize + 1;
            while (width < 12 && decoderNext >= 1 << width)
            {
                width++;
            }

            return width;
        }

        void Emit(int code)
        {
            codes.Add((code, Width()));
            if (code != clear && !first && decoderNext < 4096)
            {
                decoderNext++;
            }

            first = false;
        }

        Reset();
        codes.Add((clear, minCodeSize + 1));
        int encoderNext = clear + 2;
        string current = "";
        foreach (byte index in indices)
        {
            string extended = current + (char)index;
            if (table.ContainsKey(extended))
            {
                current = extended;
                continue;
            }

            Emit(table[current]);
            if (encoderNext < 4096)
            {
                table[extended] = encoderNext++;
            }
            else if (clearWhenFull)
            {
                codes.Add((clear, Width()));
                Reset();
                encoderNext = clear + 2;
            }

            current = ((char)index).ToString();
        }

        Emit(table[current]);
        codes.Add((clear + 1, Width()));
        return Pack([.. codes]);
    }

    private static IEnumerable<int> InterlacedRows(int height)
    {
        IEnumerable<int> Pass(int start, int step) => Enumerable.Range(0, height).Where(y => y >= start && (y - start) % step == 0);
        return Pass(0, 8).Concat(Pass(4, 8)).Concat(Pass(2, 4)).Concat(Pass(1, 2));
    }

    private static int SizeField(byte[] palette) => System.Numerics.BitOperations.Log2((uint)palette.Length / 3) - 1;

    private void AddUInt16(int value)
    {
        _bytes.Add((byte)value);
        _bytes.Add((byte)(value >> 8));
    }
}
