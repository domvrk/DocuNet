using DocuNet.Core.Imaging;
using DocuNet.Imaging.Ccitt;
using Xunit;

namespace DocuNet.Imaging.Tests;

/// <summary>The ITU-T T.6 (CCITT Group 4) encoder and decoder on their own.</summary>
public sealed class CcittGroup4Tests
{
    /// <summary>The end-of-facsimile-block marker: two EOL codes.</summary>
    private const string Eofb = "000000000001" + "000000000001";

    public static TheoryData<int> Widths => [1, 7, 8, 13, 64, 1728, 2550];

    [Theory]
    [MemberData(nameof(Widths))]
    public void RoundTrip_Of_Every_Pattern_At_Many_Widths(int width)
    {
        foreach ((string name, Func<int, int, bool> isWhite) in Patterns(width))
        {
            RasterImage source = Build(width, 37, isWhite);
            byte[] encoded = CcittGroup4.Encode(source);
            RasterImage decoded = CcittGroup4.DecodeImage(encoded, width, source.Height);
            AssertSamePixels(source, decoded, $"{name} at width {width}");
        }
    }

    [Fact]
    public void Random_Images_RoundTrip_With_Every_Option_Combination()
    {
        var rng = new Random(4242);
        foreach (bool reverse in new[] { false, true })
        {
            foreach (bool aligned in new[] { false, true })
            {
                foreach (bool eofb in new[] { false, true })
                {
                    var options = new CcittGroup4Options { ReverseBitOrder = reverse, EncodedByteAlign = aligned, EndOfBlock = eofb };
                    for (int i = 0; i < 6; i++)
                    {
                        int width = rng.Next(1, 300);
                        int height = rng.Next(1, 40);
                        double density = rng.NextDouble();
                        bool[] bits = Enumerable.Range(0, width * height).Select(_ => rng.NextDouble() < density).ToArray();
                        RasterImage source = Build(width, height, (x, y) => bits[(y * width) + x]);

                        byte[] encoded = CcittGroup4.Encode(source, options);
                        AssertSamePixels(source, CcittGroup4.DecodeImage(encoded, width, height, options), $"{options} {width}x{height}");
                    }
                }
            }
        }
    }

    [Fact]
    public void Encoder_Emits_The_Exact_T6_Bit_Sequence()
    {
        // One all-white 8-pixel row: V(0) against the imaginary white reference line, then EOFB.
        Assert.Equal(Bits("1" + Eofb), CcittGroup4.Encode(Build(8, 1, (_, _) => true)));

        // White 2, black 4, white 2: horizontal mode (001) + white run 2 (0111) + black run 4 (011), then V(0).
        Assert.Equal(Bits("001" + "0111" + "011" + "1" + Eofb), CcittGroup4.Encode(Build(8, 1, (x, _) => x is < 2 or >= 6)));

        // The same row twice: the second row is two V(0) codes (a1 = b1 at 2 and 6) plus V(0) at the row end.
        Assert.Equal(
            Bits("001" + "0111" + "011" + "1" + "1" + "1" + "1" + Eofb),
            CcittGroup4.Encode(Build(8, 2, (x, _) => x is < 2 or >= 6)));

        // A black stripe shifted right by one pixel: VR(1) = 011 twice, then V(0).
        Assert.Equal(
            Bits("001" + "0111" + "011" + "1" + "011" + "011" + "1" + Eofb),
            CcittGroup4.Encode(Build(8, 2, (x, y) => x < 2 + y || x >= 6 + y)));

        // Pass mode: the black pixel of row 0 at x = 1 ends (b2 = 2) before row 1 turns black at x = 5.
        // Row 1: P (0001); then a1 = 5 is 3 left of b1 = 8: VL(3) (0000010); a1 = 6 vs b1 = 8: VL(2) (000010); V(0).
        byte[] pass = CcittGroup4.Encode(Build(8, 2, (x, y) => y == 0 ? x != 1 : x != 5));
        string row0 = "001" + "000111" + "010" + "1"; // horizontal: white 1 + black 1, then V(0)
        Assert.Equal(Bits(row0 + "0001" + "0000010" + "000010" + "1" + Eofb), pass);
    }

    [Fact]
    public void Long_Runs_Use_Make_Up_And_Extended_Make_Up_Codes()
    {
        // 2600 white pixels, then 1 black, then 9 white: white 2600 = 2560 (000000011111) + 40 (00101001).
        RasterImage image = Build(2610, 1, (x, _) => x != 2600);
        string expected = "001" + "000000011111" + "00101001" + "010" + "1" + Eofb;
        Assert.Equal(Bits(expected), CcittGroup4.Encode(image));

        // A 1800-pixel black run: 1792 (00000001000) + 8 (000101).
        image = Build(1801, 1, (x, _) => x == 1800);
        expected = "001" + "00110101" + "00000001000" + "000101" + "1" + Eofb; // white 0, black 1800, V(0)
        Assert.Equal(Bits(expected), CcittGroup4.Encode(image));
        AssertSamePixels(image, CcittGroup4.DecodeImage(CcittGroup4.Encode(image), 1801, 1), "1800 black");
    }

    [Fact]
    public void BlackIs1_Inverts_The_Packed_Bits()
    {
        RasterImage image = Build(13, 5, (x, y) => (x + y) % 3 != 0);
        byte[] encoded = CcittGroup4.Encode(image);

        byte[] whiteIsOne = new byte[2 * 5];
        byte[] blackIsOne = new byte[2 * 5];
        Assert.Equal(5, CcittGroup4.Decode(encoded, whiteIsOne, 13, 5));
        Assert.Equal(5, CcittGroup4.Decode(encoded, blackIsOne, 13, 5, new CcittGroup4Options { BlackIs1 = true }));

        for (int i = 0; i < whiteIsOne.Length; i++)
        {
            byte padding = (byte)((i & 1) == 1 ? 0x07 : 0x00); // 13 pixels leave 3 padding bits in every second byte
            Assert.Equal((byte)(~whiteIsOne[i] & ~padding), blackIsOne[i]);
            Assert.Equal(0, whiteIsOne[i] & padding);
        }

        // Encoding BlackIs1 input gives the same stream as the Mono1 image.
        Assert.Equal(encoded, CcittGroup4.Encode(blackIsOne, 13, 5, new CcittGroup4Options { BlackIs1 = true }));
    }

    [Fact]
    public void Decoding_Stops_At_Eofb_And_Leaves_Missing_Rows_White()
    {
        RasterImage image = Build(20, 3, (x, y) => x % 4 != y);
        byte[] encoded = CcittGroup4.Encode(image);

        byte[] output = new byte[3 * 10];
        Assert.Equal(3, CcittGroup4.Decode(encoded, output, 20, 10)); // asks for 10 rows, the stream holds 3
        RasterImage decoded = new(20, 10, PixelFormat.Mono1, output);
        for (int y = 0; y < 10; y++)
        {
            for (int x = 0; x < 20; x++)
            {
                RgbaColor expected = y < 3 ? image.GetPixel(x, y) : RgbaColor.White;
                Assert.Equal(expected, decoded.GetPixel(x, y));
            }
        }

        // Without EOFB the data simply ends; trailing zero fill is tolerated too.
        byte[] bare = CcittGroup4.Encode(image, new CcittGroup4Options { EndOfBlock = false });
        Assert.Equal(3, CcittGroup4.Decode([.. bare, 0, 0, 0], new byte[30], 20, 10));

        // Asking for fewer rows than encoded stops early.
        Assert.Equal(2, CcittGroup4.Decode(encoded, new byte[6], 20, 2));
        Assert.Equal(0, CcittGroup4.Decode([], new byte[6], 20, 2));
    }

    [Fact]
    public void DecodeRows_Reports_Why_Decoding_Stopped()
    {
        RasterImage image = Build(20, 3, (x, y) => x % 4 != y);
        byte[] withEofb = CcittGroup4.Encode(image);
        byte[] bare = CcittGroup4.Encode(image, new CcittGroup4Options { EndOfBlock = false });

        Assert.Equal(new CcittGroup4DecodeResult(3, CcittGroup4StopReason.EndOfBlock), CcittGroup4.DecodeRows(withEofb, new byte[30], 20, 10));
        Assert.Equal(new CcittGroup4DecodeResult(3, CcittGroup4StopReason.EndOfData), CcittGroup4.DecodeRows(bare, new byte[30], 20, 10));
        Assert.Equal(new CcittGroup4DecodeResult(3, CcittGroup4StopReason.RowCount), CcittGroup4.DecodeRows(withEofb, new byte[9], 20, 3));
        Assert.Equal(new CcittGroup4DecodeResult(0, CcittGroup4StopReason.RowCount), CcittGroup4.DecodeRows(withEofb, [], 20, 0));

        // FillOrder 2 is undone on the fly.
        byte[] reversed = CcittGroup4.Encode(image, new CcittGroup4Options { ReverseBitOrder = true });
        byte[] output = new byte[30];
        Assert.Equal(
            new CcittGroup4DecodeResult(3, CcittGroup4StopReason.EndOfBlock),
            CcittGroup4.DecodeRows(reversed, output, 20, 10, new CcittGroup4Options { ReverseBitOrder = true }));
        Assert.Equal(CcittGroup4.DecodeImage(withEofb, 20, 3).ReadOnlyData.ToArray(), output[..9]);
    }

    [Fact]
    public void A_Single_Eol_Is_Not_An_End_Of_Block()
    {
        AssertRejected(Bits("000000000001"), 8, "mode");
        AssertRejected(Bits("000000000001" + "0000000000"), 8, "mode"); // EOL then fill, no second EOL

        RasterImage image = Build(8, 2, (x, y) => x != y);
        byte[] bare = CcittGroup4.Encode(image, new CcittGroup4Options { EndOfBlock = false, EncodedByteAlign = true });
        Assert.Throws<ImageCodecException>(() => CcittGroup4.Decode([.. bare, 0x00, 0x10], new byte[4], 8, 4));
    }

    [Fact]
    public void Byte_Aligned_Streams_Find_The_Eofb_With_Or_Without_Its_Own_Alignment()
    {
        RasterImage image = Build(21, 3, (x, y) => ((x / 3) + y) % 2 == 0);
        var aligned = new CcittGroup4Options { EncodedByteAlign = true };

        // The encoder writes the EOFB right after the last row (not byte-aligned): aligning first would skip into it.
        byte[] unalignedEofb = CcittGroup4.Encode(image, aligned);
        byte[] output = new byte[3 * 10];
        Assert.Equal(new CcittGroup4DecodeResult(3, CcittGroup4StopReason.EndOfBlock), CcittGroup4.DecodeRows(unalignedEofb, output, 21, 10, aligned));
        Assert.Equal(CcittGroup4.DecodeImage(CcittGroup4.Encode(image), 21, 3).ReadOnlyData.ToArray(), output[..9]);

        // An EOFB that starts on the next byte boundary is found too.
        byte[] alignedEofb = [.. CcittGroup4.Encode(image, aligned with { EndOfBlock = false }), 0x00, 0x10, 0x01];
        Assert.Equal(new CcittGroup4DecodeResult(3, CcittGroup4StopReason.EndOfBlock), CcittGroup4.DecodeRows(alignedEofb, new byte[30], 21, 10, aligned));
    }

    [Fact]
    public void DecodeImage_Checks_The_Input_And_Scratch_Limits()
    {
        byte[] encoded = CcittGroup4.Encode(Build(64, 4, (x, _) => x % 2 == 0));
        Assert.Throws<ImageCodecException>(() => CcittGroup4.DecodeImage(encoded, 64, 4, limits: new ImageDecodeLimits { MaxInputBytes = encoded.Length - 1 }));

        // A 1-row image of 100 000 pixels needs 12.5 KB of pixels but 800 KB of change-position buffers.
        var tight = new ImageDecodeLimits { MaxWidth = 200_000, MaxPixelBufferBytes = 100_000 };
        var ex = Assert.Throws<ImageCodecException>(() => CcittGroup4.DecodeImage([0x80], 100_000, 1, limits: tight));
        Assert.Contains("change-position", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Invalid_Streams_Are_Rejected_With_ImageCodecException()
    {
        // VR(1) on the first row of an 8-pixel image puts a1 at 9, past the row end.
        AssertRejected(Bits("011"), 8, "vertical");

        // The uncompressed-mode extension code.
        AssertRejected(Bits("0000001111"), 8, "uncompressed");

        // An EOL in the middle of a row.
        AssertRejected(Bits("001" + "0111" + "011" + "000000000001"), 8, "mode");

        // A horizontal white run longer than the row: white 64 (11011) + 0 on an 8-pixel row.
        AssertRejected(Bits("001" + "11011" + "00110101"), 8, "overflows");

        // An invalid black code: 000000000000 inside a run.
        AssertRejected(Bits("001" + "0111" + "0000000000001"), 8, "black");

        // A one-row stream cut anywhere before its end.
        byte[] full = CcittGroup4.Encode(Build(500, 1, (x, _) => (x / 7) % 2 == 0), new CcittGroup4Options { EndOfBlock = false });
        for (int length = 1; length < full.Length; length++)
        {
            AssertRejected(full[..length], 500, "ends");
        }
    }

    [Fact]
    public void Arguments_Are_Validated()
    {
        Assert.Throws<ArgumentException>(() => CcittGroup4.Decode([0x80], new byte[1], 9, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => CcittGroup4.Decode([0x80], new byte[1], 0, 1));
        Assert.Throws<ArgumentException>(() => CcittGroup4.Encode(new byte[3], 9, 2));
        Assert.Throws<ImageCodecException>(() => CcittGroup4.DecodeImage([0x80], 70_000, 1));
        Assert.Throws<ImageCodecException>(() => CcittGroup4.DecodeImage([0x80], 1000, 1000, limits: new ImageDecodeLimits { MaxPixelBufferBytes = 1000 }));
    }

    [Fact]
    public void Encoding_Converts_Other_Pixel_Formats_To_Mono1()
    {
        RasterImage gray = TestImages.Smooth(50, 20, PixelFormat.Gray8);
        RasterImage expected = gray.ConvertTo(PixelFormat.Mono1);
        AssertSamePixels(expected, CcittGroup4.DecodeImage(CcittGroup4.Encode(gray), 50, 20), "gray");
    }

    [Fact]
    public void Fuzz_Random_And_Mutated_Streams_Never_Escape_The_Output_Or_Throw_Anything_Else()
    {
        var rng = new Random(20261212);
        RasterImage text = Build(333, 40, TextLike);
        byte[][] seeds =
        [
            CcittGroup4.Encode(text),
            CcittGroup4.Encode(Build(77, 30, (x, y) => ((x * 7) + (y * 3)) % 11 > 4)),
            CcittGroup4.Encode(Build(1728, 6, (x, y) => (x / 40 + y) % 2 == 0)),
        ];

        for (int iteration = 0; iteration < 3000; iteration++)
        {
            byte[] input;
            if (iteration % 3 == 0)
            {
                input = new byte[rng.Next(0, 200)];
                rng.NextBytes(input);
            }
            else
            {
                input = (byte[])seeds[rng.Next(seeds.Length)].Clone();
                for (int e = rng.Next(1, 6); e > 0; e--)
                {
                    input[rng.Next(input.Length)] = (byte)rng.Next(256);
                }

                if (rng.Next(4) == 0)
                {
                    input = input[..rng.Next(input.Length)];
                }
            }

            int width = rng.Next(4) == 0 ? rng.Next(1, 2000) : new[] { 333, 77, 1728 }[rng.Next(3)];
            int rows = rng.Next(0, 50);
            int stride = (width + 7) / 8;
            byte[] output = new byte[(stride * rows) + 16];
            output.AsSpan(stride * rows).Fill(0xA5); // canary bytes past the image
            var options = new CcittGroup4Options { BlackIs1 = rng.Next(2) == 0, ReverseBitOrder = rng.Next(4) == 0, EncodedByteAlign = rng.Next(4) == 0 };
            try
            {
                int decoded = CcittGroup4.Decode(input, output.AsSpan(0, stride * rows), width, rows, options);
                Assert.InRange(decoded, 0, rows);
            }
            catch (ImageCodecException)
            {
                // a clean rejection
            }
            catch (Exception ex)
            {
                Assert.Fail($"iteration {iteration} (width {width}, rows {rows}): {ex.GetType().Name}: {ex.Message}");
            }

            Assert.True(output.AsSpan(stride * rows).IndexOfAnyExcept((byte)0xA5) < 0, $"iteration {iteration} wrote past the output");
        }
    }

    // ---------------------------------------------------------------------------------------------------------

    private static IEnumerable<(string Name, Func<int, int, bool> IsWhite)> Patterns(int width)
    {
        yield return ("all white", (_, _) => true);
        yield return ("all black", (_, _) => false);
        yield return ("checkerboard", (x, y) => ((x + y) & 1) == 0);
        yield return ("block checkerboard", (x, y) => ((x / 5) + (y / 3)) % 2 == 0);
        yield return ("diagonal stripes", (x, y) => ((x + (2 * y)) / 4) % 2 == 0);
        yield return ("anti-diagonal", (x, y) => ((width - x + y) % 9) > 2);
        yield return ("vertical lines", (x, _) => x % 6 != 0);
        yield return ("horizontal rules", (_, y) => y % 5 != 2);
        yield return ("text", TextLike);
        yield return ("last column black", (x, _) => x != width - 1);
        yield return ("first column black", (x, _) => x != 0);
    }

    /// <summary>Glyph-like blobs: short strokes, serifs and gaps, as on a scanned text page.</summary>
    private static bool TextLike(int x, int y)
    {
        int line = y % 12;
        int column = x % 9;
        bool glyph = line is >= 2 and <= 9 && column is >= 1 and <= 6;
        bool stroke = column == 1 || column == 6 || line == 2 || (line == 6 && ((x / 9) % 3 != 0));
        return !(glyph && stroke && ((x / 9) + (y / 12)) % 5 != 0);
    }

    private static RasterImage Build(int width, int height, Func<int, int, bool> isWhite)
    {
        var image = new RasterImage(width, height, PixelFormat.Mono1, 200, 200);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if (isWhite(x, y))
                {
                    image.SetPixel(x, y, RgbaColor.White);
                }
            }
        }

        return image;
    }

    private static void AssertSamePixels(RasterImage expected, RasterImage actual, string context)
    {
        Assert.Equal((expected.Width, expected.Height), (actual.Width, actual.Height));
        for (int y = 0; y < expected.Height; y++)
        {
            for (int x = 0; x < expected.Width; x++)
            {
                if (expected.GetPixel(x, y) != actual.GetPixel(x, y))
                {
                    Assert.Fail($"{context}: pixel ({x},{y}) expected {expected.GetPixel(x, y)}, got {actual.GetPixel(x, y)}");
                }
            }
        }
    }

    private static void AssertRejected(byte[] data, int width, string messagePart)
    {
        var ex = Assert.Throws<ImageCodecException>(() => CcittGroup4.Decode(data, new byte[((width + 7) / 8) * 8], width, 8));
        Assert.Contains(messagePart, ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Packs a string of '0'/'1' into bytes, MSB first, zero-padded to a whole byte.</summary>
    private static byte[] Bits(string bits)
    {
        byte[] bytes = new byte[(bits.Length + 7) / 8];
        for (int i = 0; i < bits.Length; i++)
        {
            if (bits[i] == '1')
            {
                bytes[i >> 3] |= (byte)(0x80 >> (i & 7));
            }
        }

        return bytes;
    }
}
