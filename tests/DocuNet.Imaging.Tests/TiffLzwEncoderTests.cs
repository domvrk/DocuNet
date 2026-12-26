using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Tiff;
using Xunit;
using static DocuNet.Imaging.Tests.TestImages;

namespace DocuNet.Imaging.Tests;

/// <summary>
/// The TIFF LZW encoder with its reusable string table: output byte-identical to a plain dictionary-based encoder,
/// lossless, and independent of what the table was used for before.
/// </summary>
public sealed class TiffLzwEncoderTests
{
    /// <summary>Data codes between two clear codes: entries 258 .. 4093 are defined, then the table is cleared.</summary>
    private const int CodesPerTable = 4096 - 2 - 258;

    public static TheoryData<string, int> Inputs()
    {
        var data = new TheoryData<string, int>();
        foreach (string kind in new[] { "flat", "random", "gradient", "two-symbol", "text" })
        {
            foreach (int length in new[] { 0, 1, 2, 3, 255, 256, 4096, 65_536, 200_003 })
            {
                data.Add(kind, length);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Inputs))]
    public void Output_Is_Identical_To_The_Dictionary_Encoder_And_Decodes(string kind, int length) =>
        AssertEncodes(Input(kind, length), new TiffLzw.EncodeScratch());

    [Fact]
    public void Every_Length_Around_Width_Changes_And_Clear_Codes_Is_Exact()
    {
        // Without a repeated byte pair every byte but the last emits one code and defines one entry, so the input length
        // decides exactly where the stream ends relative to the 9/10/11/12-bit switches and to the clear code.
        byte[] pairs = DistinctPairs((2 * CodesPerTable) + 8);
        var scratch = new TiffLzw.EncodeScratch();
        foreach (int boundary in new[] { 512 - 258, 1024 - 258, 2048 - 258, CodesPerTable, 2 * CodesPerTable })
        {
            for (int length = boundary - 4; length <= boundary + 4; length++)
            {
                AssertEncodes(pairs[..length], scratch);
            }
        }
    }

    [Fact]
    public void Full_Table_Emits_A_Clear_Code()
    {
        var scratch = new TiffLzw.EncodeScratch();

        // One byte more than there are free entries fills the table; the next byte is then coded after a clear.
        Assert.Equal(1, CountClearCodes(TiffLzw.Encode(DistinctPairs(CodesPerTable), scratch)));
        Assert.Equal(2, CountClearCodes(TiffLzw.Encode(DistinctPairs(CodesPerTable + 1), scratch)));
        Assert.Equal(3, CountClearCodes(TiffLzw.Encode(DistinctPairs((2 * CodesPerTable) + 1), scratch)));
    }

    [Fact]
    public void Reused_Scratch_Carries_Nothing_Over_Between_Strips()
    {
        var scratch = new TiffLzw.EncodeScratch();
        foreach (int length in new[] { 65_536, 0, 1, 700, 200_003, 3, 65_536 })
        {
            foreach (string kind in new[] { "random", "flat", "text", "gradient", "two-symbol", "flat" })
            {
                AssertEncodes(Input(kind, length), scratch);
            }
        }
    }

    [Fact]
    public void Returned_Strips_Are_Not_Overwritten_By_Later_Ones()
    {
        var scratch = new TiffLzw.EncodeScratch();
        byte[] input = Input("text", 5_000);
        byte[] strip = TiffLzw.Encode(input, scratch);
        TiffLzw.Encode(Input("random", 5_000), scratch);
        Assert.Equal(ReferenceEncode(input), strip);
    }

    [Fact]
    public void Reused_Scratch_Allocates_Only_The_Result()
    {
        byte[] input = Input("random", 65_536);
        var scratch = new TiffLzw.EncodeScratch();
        int size = TiffLzw.Encode(input, scratch).Length;

        long before = GC.GetAllocatedBytesForCurrentThread();
        TiffLzw.Encode(input, scratch);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.InRange(allocated, size, size + 1024);
    }

    [Theory]
    [InlineData(TiffCompression.Lzw)]
    [InlineData(TiffCompression.Deflate)]
    [InlineData(TiffCompression.PackBits)]
    [InlineData(TiffCompression.None)]
    public void Multi_Strip_Multi_Page_Documents_Round_Trip(TiffCompression compression)
    {
        // Several strips a page, with a shorter last one: rented buffers are longer than, or hold data left over from
        // a previous strip beyond, what may be encoded. One encoder (and one table) serves all pages.
        RasterImage[] pages =
        [
            Noise(211, 400, PixelFormat.Rgb24),
            new RasterImage(300, 500, PixelFormat.Rgb24),
            Pattern(150, 301, PixelFormat.Rgba32),
            Noise(257, 700, PixelFormat.Gray8),
            Noise(120, 250, PixelFormat.Rgb48),
            Pattern(1, 1, PixelFormat.Gray8),
        ];
        byte[][] originals = [.. pages.Select(p => p.ReadOnlyData.ToArray())];
        var codec = new TiffCodec(null, compression);
        var document = new Document(pages.Select(DocumentPage.FromRaster));

        Document decoded = Decode(codec, Encode(codec, document));

        Assert.Equal(pages.Length, decoded.Pages.Count);
        for (int i = 0; i < pages.Length; i++)
        {
            RasterImage actual = decoded.Pages[i].RenderToRaster();
            Assert.Equal((pages[i].Width, pages[i].Height), (actual.Width, actual.Height));

            // The decoder keeps the high byte of 16-bit samples, which are stored little-endian.
            byte[] expected = pages[i].Format.Is16Bit() ? [.. originals[i].Where((_, index) => index % 2 == 1)] : originals[i];
            Assert.Equal(expected, actual.ReadOnlyData.ToArray());
            Assert.Equal(originals[i], pages[i].ReadOnlyData.ToArray()); // the predictor worked on a copy
        }
    }

    private static void AssertEncodes(byte[] input, TiffLzw.EncodeScratch scratch)
    {
        byte[] encoded = TiffLzw.Encode(input, scratch);
        Assert.Equal(ReferenceEncode(input), encoded);

        byte[] decoded = new byte[input.Length];
        Assert.Equal(input.Length, TiffLzw.Decode(encoded, decoded, new TiffLzw.Scratch()));
        Assert.Equal(input, decoded);
    }

    private static byte[] Input(string kind, int length)
    {
        var random = new Random(length + 17);
        byte[] data = new byte[length];
        for (int i = 0; i < length; i++)
        {
            data[i] = kind switch
            {
                "flat" => 0xFF,
                "random" => (byte)random.Next(256),
                "gradient" => (byte)(i / 7),
                "two-symbol" => (byte)(random.Next(2) * 255),
                _ => "the quick brown fox jumps over the lazy dog. "u8[(i + (i / 97)) % 45],
            };
        }

        return data;
    }

    /// <summary>Bytes in which no pair of neighbors occurs twice, so that no string longer than one byte is ever found.</summary>
    private static byte[] DistinctPairs(int length)
    {
        // Row d of the walk steps by the odd distance 2d + 1, visiting every byte once: all its (byte, next) pairs differ.
        byte[] data = new byte[length];
        for (int i = 1; i < length; i++)
        {
            data[i] = (byte)(data[i - 1] + (2 * ((i - 1) / 256)) + 1);
        }

        return data;
    }

    private static RasterImage Noise(int width, int height, PixelFormat format)
    {
        var image = new RasterImage(width, height, format);
        var random = new Random(width);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                byte r = (byte)random.Next(256);
                image.SetPixel(x, y, new RgbaColor(r, (byte)random.Next(256), (byte)random.Next(256)));
            }
        }

        return image;
    }

    /// <summary>Counts the clear codes, following the code widths as a decoder does.</summary>
    private static int CountClearCodes(byte[] encoded)
    {
        int clears = 0;
        int width = 9;
        int entries = -1; // the first code after a clear defines nothing
        int position = 0;
        while (true)
        {
            int code = 0;
            for (int i = 0; i < width; i++, position++)
            {
                code = (code << 1) | ((encoded[position >> 3] >> (7 - (position & 7))) & 1);
            }

            if (code == 257)
            {
                return clears;
            }

            if (code == 256)
            {
                clears++;
                width = 9;
                entries = -1;
                continue;
            }

            entries++;
            if (258 + entries >= (1 << width) - 1 && width < 12)
            {
                width++;
            }
        }
    }

    /// <summary>The straightforward encoder that <see cref="TiffLzw.Encode"/> replaced; its output is the expected one, bit for bit.</summary>
    internal static byte[] ReferenceEncode(byte[] data)
    {
        var output = new List<byte>();
        var table = new Dictionary<int, int>();
        int next = 258;
        int width = 9;
        int bits = 0;
        int bitCount = 0;

        void Emit(int code)
        {
            if (next >= 1 << width && width < 12)
            {
                width++;
            }

            bits = (bits << width) | code;
            bitCount += width;
            while (bitCount >= 8)
            {
                output.Add((byte)(bits >> (bitCount - 8)));
                bitCount -= 8;
            }

            bits &= (1 << bitCount) - 1;
        }

        Emit(256);
        int current = -1;
        foreach (byte b in data)
        {
            if (current < 0)
            {
                current = b;
                continue;
            }

            int key = (current << 8) | b;
            if (table.TryGetValue(key, out int code))
            {
                current = code;
                continue;
            }

            Emit(current);
            table[key] = next++;
            current = b;
            if (next == 4096 - 2)
            {
                Emit(256);
                table.Clear();
                next = 258;
                width = 9;
            }
        }

        if (current >= 0)
        {
            Emit(current);
            next++;
        }

        Emit(257);
        if (bitCount > 0)
        {
            output.Add((byte)(bits << (8 - bitCount)));
        }

        return [.. output];
    }
}
