using DocuNet.Core.Imaging;
using DocuNet.Imaging.Ccitt;
using Xunit;

namespace DocuNet.Imaging.Tests;

/// <summary>The ITU-T T.4 (CCITT Group 3) encoder and decoder on their own: Modified Huffman RLE, T.4 1D and T.4 2D.</summary>
public sealed class CcittGroup3Tests
{
    private const string Eol = "000000000001";

    private static readonly CcittGroup3Options Rle = new() { Mode = CcittGroup3Mode.ModifiedHuffman };
    private static readonly CcittGroup3Options OneD = new() { Mode = CcittGroup3Mode.OneDimensional };
    private static readonly CcittGroup3Options TwoD = new() { Mode = CcittGroup3Mode.TwoDimensional };

    public static TheoryData<CcittGroup3Mode> Modes =>
        [CcittGroup3Mode.ModifiedHuffman, CcittGroup3Mode.OneDimensional, CcittGroup3Mode.TwoDimensional];

    public static TheoryData<int> Widths => [1, 7, 8, 13, 64, 1728, 2550];

    // ---------------------------------------------------------------------------------------------------------
    // Exact bit sequences

    [Fact]
    public void Modified_Huffman_Rle_Emits_Byte_Aligned_Rows_Without_Eol()
    {
        // White 2 (0111), black 4 (011), white 2 (0111) = 11 bits, padded to 2 bytes per row.
        RasterImage image = Build(8, 2, (x, _) => x is < 2 or >= 6);
        Assert.Equal(Bits("0111" + "011" + "0111" + "00000" + "0111" + "011" + "0111" + "00000"), CcittGroup3.Encode(image, Rle));

        // An all-black row starts with a white run of length 0 (00110101).
        Assert.Equal(Bits("00110101" + "000101"), CcittGroup3.Encode(Build(8, 1, (_, _) => false), Rle));
    }

    [Fact]
    public void T4_One_Dimensional_Emits_Eol_Before_Every_Row_And_Rtc()
    {
        string rtc = string.Concat(Enumerable.Repeat(Eol, 6));

        // One all-white 8-pixel row: EOL, white 8 (10011), RTC.
        Assert.Equal(Bits(Eol + "10011" + rtc), CcittGroup3.Encode(Build(8, 1, (_, _) => true)));

        // Without EOL codes and RTC the row is just its runs.
        Assert.Equal(Bits("10011"), CcittGroup3.Encode(Build(8, 1, (_, _) => true), OneD with { EndOfLine = false, EndOfBlock = false }));

        // Fill bits before EOL: every EOL ends on a byte boundary (4 fill bits first, then 7 after the 5-bit row).
        Assert.Equal(
            Bits("0000" + Eol + "10011" + "0000000" + rtc),
            CcittGroup3.Encode(Build(8, 1, (_, _) => true), OneD with { FillBitsBeforeEol = true }));

        // A make-up code: 1800 white pixels = white 1792 (00000001000) + white 8 (10011).
        Assert.Equal(Bits(Eol + "00000001000" + "10011"), CcittGroup3.Encode(Build(1800, 1, (_, _) => true), OneD with { EndOfBlock = false }));
    }

    [Fact]
    public void T4_Two_Dimensional_Tags_Rows_And_Codes_Every_Kth_Row_One_Dimensionally()
    {
        string rtc = string.Concat(Enumerable.Repeat(Eol + "1", 6));
        RasterImage image = Build(8, 3, (x, _) => x is < 2 or >= 6);

        // K = 2: rows 0 and 2 are 1D (tag 1), row 1 is 2D (tag 0): three V(0) codes against the identical row above.
        string oneD = "0111" + "011" + "0111";
        Assert.Equal(
            Bits(Eol + "1" + oneD + Eol + "0" + "111" + Eol + "1" + oneD + rtc),
            CcittGroup3.Encode(image, TwoD with { K = 2 }));

        // K = 1: every row is 1D, each still tagged.
        Assert.Equal(
            Bits(Eol + "1" + oneD + Eol + "1" + oneD + Eol + "1" + oneD + rtc),
            CcittGroup3.Encode(image, TwoD with { K = 1 }));
    }

    // ---------------------------------------------------------------------------------------------------------
    // Round trips

    [Theory]
    [MemberData(nameof(Widths))]
    public void RoundTrip_Of_Every_Pattern_In_Every_Mode(int width)
    {
        foreach (CcittGroup3Mode mode in new[] { CcittGroup3Mode.ModifiedHuffman, CcittGroup3Mode.OneDimensional, CcittGroup3Mode.TwoDimensional })
        {
            var options = new CcittGroup3Options { Mode = mode };
            foreach ((string name, Func<int, int, bool> isWhite) in Patterns(width))
            {
                RasterImage source = Build(width, 23, isWhite);
                byte[] encoded = CcittGroup3.Encode(source, options);
                AssertSamePixels(source, CcittGroup3.DecodeImage(encoded, width, source.Height, options), $"{mode} {name} at width {width}");
            }
        }
    }

    [Fact]
    public void Random_Images_RoundTrip_With_Every_Option_Combination()
    {
        var rng = new Random(3333);
        foreach (CcittGroup3Mode mode in Enum.GetValues<CcittGroup3Mode>())
        {
            foreach (bool reverse in new[] { false, true })
            {
                foreach (bool aligned in new[] { false, true })
                {
                    foreach (bool eol in new[] { false, true })
                    {
                        foreach (bool fill in new[] { false, true })
                        {
                            foreach (bool rtc in new[] { false, true })
                            {
                                var options = new CcittGroup3Options
                                {
                                    Mode = mode,
                                    ReverseBitOrder = reverse,
                                    EncodedByteAlign = aligned,
                                    EndOfLine = eol,
                                    FillBitsBeforeEol = fill,
                                    EndOfBlock = rtc,
                                    K = rng.Next(1, 6),
                                };

                                int width = rng.Next(1, 300);
                                int height = rng.Next(1, 30);
                                double density = rng.NextDouble();
                                bool[] bits = [.. Enumerable.Range(0, width * height).Select(_ => rng.NextDouble() < density)];
                                RasterImage source = Build(width, height, (x, y) => bits[(y * width) + x]);

                                byte[] encoded = CcittGroup3.Encode(source, options);
                                byte[] output = new byte[source.Stride * height];
                                CcittGroup3DecodeResult result = CcittGroup3.DecodeRows(encoded, output, width, height, options);
                                Assert.Equal(new CcittGroup3DecodeResult(height, CcittGroup3StopReason.RowCount), result);
                                Assert.True(source.ReadOnlyData.SequenceEqual(output), $"{options} {width}x{height}");
                            }
                        }
                    }
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void BlackIs1_And_ReverseBitOrder(CcittGroup3Mode mode)
    {
        RasterImage image = Build(13, 5, (x, y) => (x + y) % 3 != 0);
        var options = new CcittGroup3Options { Mode = mode };
        byte[] encoded = CcittGroup3.Encode(image, options);

        byte[] whiteIsOne = new byte[10];
        byte[] blackIsOne = new byte[10];
        Assert.Equal(5, CcittGroup3.Decode(encoded, whiteIsOne, 13, 5, options));
        Assert.Equal(5, CcittGroup3.Decode(encoded, blackIsOne, 13, 5, options with { BlackIs1 = true }));
        Assert.Equal(image.ReadOnlyData.ToArray(), whiteIsOne);
        for (int i = 0; i < 10; i++)
        {
            byte padding = (byte)((i & 1) == 1 ? 0x07 : 0x00); // the 3 padding bits of each 13-pixel row stay 0
            Assert.Equal((byte)(~whiteIsOne[i] & ~padding), blackIsOne[i]);
        }

        // Encoding BlackIs1 rows gives the same stream.
        Assert.Equal(encoded, CcittGroup3.Encode(blackIsOne, 13, 5, options with { BlackIs1 = true }));

        // FillOrder 2: every byte's bits reversed, and the decoder undoes it.
        byte[] reversed = CcittGroup3.Encode(image, options with { ReverseBitOrder = true });
        Assert.Equal(encoded.Select(ReverseByte), reversed);
        AssertSamePixels(image, CcittGroup3.DecodeImage(reversed, 13, 5, options with { ReverseBitOrder = true }), "reversed");
    }

    [Fact]
    public void Encoding_Converts_Other_Pixel_Formats_To_Mono1()
    {
        RasterImage gray = TestImages.Smooth(50, 20, PixelFormat.Gray8);
        RasterImage expected = gray.ConvertTo(PixelFormat.Mono1);
        foreach (CcittGroup3Mode mode in Enum.GetValues<CcittGroup3Mode>())
        {
            var options = new CcittGroup3Options { Mode = mode };
            AssertSamePixels(expected, CcittGroup3.DecodeImage(CcittGroup3.Encode(gray, options), 50, 20, options), mode.ToString());
        }
    }

    // ---------------------------------------------------------------------------------------------------------
    // Stream structure accepted by the decoder

    [Fact]
    public void Rtc_End_Of_Data_And_Row_Count_Stop_Reasons()
    {
        RasterImage image = Build(20, 3, (x, y) => x > y);
        foreach (CcittGroup3Options options in new[] { OneD, TwoD with { K = 2 } })
        {
            byte[] withRtc = CcittGroup3.Encode(image, options);
            byte[] bare = CcittGroup3.Encode(image, options with { EndOfBlock = false });

            Assert.Equal(new CcittGroup3DecodeResult(3, CcittGroup3StopReason.EndOfBlock), CcittGroup3.DecodeRows(withRtc, new byte[30], 20, 10, options));
            Assert.Equal(new CcittGroup3DecodeResult(3, CcittGroup3StopReason.EndOfData), CcittGroup3.DecodeRows(bare, new byte[30], 20, 10, options));
            Assert.Equal(new CcittGroup3DecodeResult(3, CcittGroup3StopReason.EndOfData), CcittGroup3.DecodeRows([.. bare, 0, 0, 0], new byte[30], 20, 10, options));
            Assert.Equal(new CcittGroup3DecodeResult(3, CcittGroup3StopReason.RowCount), CcittGroup3.DecodeRows(withRtc, new byte[9], 20, 3, options));
            Assert.Equal(new CcittGroup3DecodeResult(2, CcittGroup3StopReason.RowCount), CcittGroup3.DecodeRows(withRtc, new byte[6], 20, 2, options));
            Assert.Equal(new CcittGroup3DecodeResult(0, CcittGroup3StopReason.RowCount), CcittGroup3.DecodeRows(withRtc, [], 20, 0, options));
            Assert.Equal(new CcittGroup3DecodeResult(0, CcittGroup3StopReason.EndOfData), CcittGroup3.DecodeRows([], new byte[3], 20, 1, options));

            // The rows past an early RTC stay white.
            byte[] output = new byte[30];
            CcittGroup3.Decode(withRtc, output, 20, 10, options);
            Assert.Equal(image.ReadOnlyData.ToArray(), output[..9]);
            Assert.All(Enumerable.Range(3, 7), y => Assert.Equal(new byte[] { 0xFF, 0xFF, 0xF0 }, output[(y * 3)..((y * 3) + 3)]));
        }

        // Modified Huffman has no RTC: the data simply ends.
        Assert.Equal(new CcittGroup3DecodeResult(3, CcittGroup3StopReason.EndOfData), CcittGroup3.DecodeRows(CcittGroup3.Encode(image, Rle), new byte[30], 20, 10, Rle));
    }

    [Fact]
    public void Decoder_Accepts_Fill_Bits_Leading_Eols_And_Missing_Eols()
    {
        RasterImage image = Build(8, 2, (x, y) => x != y);

        // Build streams by hand from the T.4 1D codes of each row: row y has white y, black 1, white 7 - y.
        static string Row(int y) => WhiteCode(y) + "010" + WhiteCode(7 - y);
        byte[] expected = image.ReadOnlyData.ToArray();

        // Arbitrary fill bits (zeros) before every EOL, and fill before the first EOL of the RTC.
        string rtc1D = string.Concat(Enumerable.Repeat(Eol, 6));
        AssertDecodes(Bits("0000000" + Eol + Row(0) + "000000000000000000" + Eol + Row(1) + "0000" + rtc1D), OneD, expected, CcittGroup3StopReason.EndOfBlock);

        // Several EOL codes before a row (fewer than an RTC) are skipped.
        AssertDecodes(Bits(Eol + Eol + Eol + Row(0) + Eol + Eol + Eol + Eol + Eol + Row(1)), OneD, expected, CcittGroup3StopReason.EndOfData);

        // No EOL at all, with a decoder that does not require them.
        AssertDecodes(Bits(Row(0) + Row(1)), OneD with { EndOfLine = false }, expected, CcittGroup3StopReason.EndOfData);

        // EOLs only before some rows.
        AssertDecodes(Bits(Row(0) + Eol + Row(1)), OneD with { EndOfLine = false }, expected, CcittGroup3StopReason.EndOfData);

        // A two-dimensional stream whose second row is coded two-dimensionally (VR(1), then horizontal: black 1, white 6),
        // ending with fill bits and a tagged RTC (6 x EOL+1).
        AssertDecodes(
            Bits(Eol + "1" + Row(0) + Eol + "0" + "011" + "001" + "010" + "1110" + "00000" + string.Concat(Enumerable.Repeat(Eol + "1", 6))),
            TwoD,
            expected,
            CcittGroup3StopReason.EndOfBlock);

        static void AssertDecodes(byte[] data, CcittGroup3Options options, byte[] expected, CcittGroup3StopReason reason)
        {
            byte[] output = new byte[expected.Length + 1];
            CcittGroup3DecodeResult result = CcittGroup3.DecodeRows(data, output, 8, 3, options);
            Assert.Equal(new CcittGroup3DecodeResult(2, reason), result);
            Assert.Equal(expected, output[..expected.Length]);
        }
    }

    [Fact]
    public void Rtc_Is_Six_Consecutive_Eols_Even_Before_The_First_Row()
    {
        string rtc1D = string.Concat(Enumerable.Repeat(Eol, 6));
        string rtc2D = string.Concat(Enumerable.Repeat(Eol + "1", 6));
        string white = "10011"; // white 8: an all-white 8-pixel row

        // One row followed by only two EOL codes is a truncated RTC: the data just ends, it is not an end of block.
        Assert.Equal(new CcittGroup3DecodeResult(1, CcittGroup3StopReason.EndOfData), CcittGroup3.DecodeRows(Bits(Eol + white + Eol + Eol), new byte[3], 8, 3, OneD));
        Assert.Equal(
            new CcittGroup3DecodeResult(1, CcittGroup3StopReason.EndOfData),
            CcittGroup3.DecodeRows(Bits(Eol + "1" + white + Eol + "1" + Eol + "1"), new byte[3], 8, 3, TwoD));
        Assert.Equal(
            new CcittGroup3DecodeResult(1, CcittGroup3StopReason.EndOfData),
            CcittGroup3.DecodeRows(Bits(Eol + white + string.Concat(Enumerable.Repeat(Eol, 5))), new byte[3], 8, 3, OneD));

        // Six are an RTC, also before the first row.
        Assert.Equal(new CcittGroup3DecodeResult(1, CcittGroup3StopReason.EndOfBlock), CcittGroup3.DecodeRows(Bits(Eol + white + rtc1D), new byte[3], 8, 3, OneD));
        Assert.Equal(new CcittGroup3DecodeResult(0, CcittGroup3StopReason.EndOfBlock), CcittGroup3.DecodeRows(Bits(rtc1D), new byte[3], 8, 3, OneD));
        Assert.Equal(new CcittGroup3DecodeResult(0, CcittGroup3StopReason.EndOfBlock), CcittGroup3.DecodeRows(Bits(rtc2D), new byte[3], 8, 3, TwoD));
        Assert.Equal(new CcittGroup3DecodeResult(0, CcittGroup3StopReason.EndOfBlock), CcittGroup3.DecodeRows(Bits("000" + rtc1D + "1111"), new byte[3], 8, 3, OneD));
        Assert.Equal(new CcittGroup3DecodeResult(0, CcittGroup3StopReason.EndOfBlock), CcittGroup3.DecodeRows(CcittGroup3.Encode([], 8, 0, TwoD), new byte[3], 8, 3, TwoD));

        // A single leading EOL before row 0 is just the row's EOL.
        Assert.Equal(new CcittGroup3DecodeResult(1, CcittGroup3StopReason.EndOfData), CcittGroup3.DecodeRows(Bits(Eol + white), new byte[3], 8, 3, OneD));
    }

    [Fact]
    public void Modified_Huffman_Has_No_Eol_Or_Rtc()
    {
        byte[] rows = CcittGroup3.Encode(Build(8, 2, (x, _) => x != 3), Rle);

        // Trailing zero padding after the last row is the end of the data.
        Assert.Equal(new CcittGroup3DecodeResult(2, CcittGroup3StopReason.EndOfData), CcittGroup3.DecodeRows([.. rows, 0, 0], new byte[3], 8, 3, Rle));

        // An EOL-framed (T.4 1D) stream is not Modified Huffman, and an RTC after the rows is not an end of block.
        AssertRejected(CcittGroup3.Encode(Build(8, 2, (x, _) => x != 3), OneD), 8, Rle, "white");
        AssertRejected([.. rows, .. Bits(string.Concat(Enumerable.Repeat(Eol, 6)))], 8, Rle, "white");
        AssertRejected(Bits(string.Concat(Enumerable.Repeat(Eol, 6))), 8, Rle, "white");
    }

    [Fact]
    public void Two_Dimensional_First_Row_Must_Be_One_Dimensional_In_Strict_Mode_And_Decodes_In_Lenient_Mode()
    {
        // Tag 0 on row 0: strict mode rejects it per T.4 §4.2.1.2.
        AssertRejected(Bits(Eol + "0" + "1"), 8, TwoD, "first row");
        AssertRejected(Bits(Eol + "0" + "1"), 8, TwoD with { EndOfLine = false }, "first row");

        // Lenient mode decodes a 2D-coded first row against the imaginary all-white reference row:
        // Horizontal (001) + white 2 (0111) + black 2 (11) + V(0) (1) -> WWBBWWWW = 0xCF.
        byte[] lenientRow = new byte[1];
        CcittGroup3DecodeResult lenientResult = CcittGroup3.DecodeRows(
            Bits(Eol + "0" + "001" + WhiteCode(2) + "11" + "1"),
            lenientRow,
            8,
            1,
            TwoD with { Lenient = true });
        Assert.Equal(new CcittGroup3DecodeResult(1, CcittGroup3StopReason.RowCount), lenientResult);
        Assert.Equal(0xCF, lenientRow[0]);

        // The same code on row 1 is fine in strict mode.
        Assert.Equal(new CcittGroup3DecodeResult(2, CcittGroup3StopReason.EndOfData), CcittGroup3.DecodeRows(Bits(Eol + "1" + "10011" + Eol + "0" + "1"), new byte[3], 8, 3, TwoD));
    }

    [Fact]
    public void EncodedByteAlign_Without_Required_Eols_Keeps_An_Eol_That_Starts_Mid_Byte()
    {
        // Row 0 (white 1, black 2, white 5) is 12 bits, so after the aligned first EOL it ends 4 bits into a byte and
        // the next EOL (no fill) ends exactly on the following byte boundary. Row 1 is all white; after it an EOL
        // starts 5 bits into a byte. Aligning to the byte boundary at either point would cut the EOL short.
        string row0 = "000111" + "11" + "1100";
        byte[] data = Bits("0000" + Eol + row0 + Eol + "10011" + string.Concat(Enumerable.Repeat(Eol, 6)));
        byte[] expected = [0b1001_1111, 0xFF];
        foreach (bool eol in new[] { false, true })
        {
            byte[] output = new byte[3];
            CcittGroup3DecodeResult result = CcittGroup3.DecodeRows(data, output, 8, 3, OneD with { EncodedByteAlign = true, EndOfLine = eol });
            Assert.Equal(new CcittGroup3DecodeResult(2, CcittGroup3StopReason.EndOfBlock), result);
            Assert.Equal(expected, output[..2]);
        }

        // Encoder output with byte-aligned EOL codes decodes whether or not the decoder requires the EOL codes.
        var rng = new Random(91);
        foreach (CcittGroup3Options baseOptions in new[] { OneD, TwoD with { K = 3 } })
        {
            for (int i = 0; i < 40; i++)
            {
                int width = rng.Next(1, 120);
                int height = rng.Next(1, 12);
                bool[] bits = [.. Enumerable.Range(0, width * height).Select(_ => rng.Next(3) != 0)];
                RasterImage image = Build(width, height, (x, y) => bits[(y * width) + x]);
                byte[] encoded = CcittGroup3.Encode(image, baseOptions with { EncodedByteAlign = true, EndOfLine = true });
                AssertSamePixels(image, CcittGroup3.DecodeImage(encoded, width, height, baseOptions with { EncodedByteAlign = true, EndOfLine = false }), $"{baseOptions.Mode} {width}x{height}");
            }
        }
    }

    [Fact]
    public void EncodedByteAlign_Starts_Every_Row_On_A_Byte_Boundary()
    {
        RasterImage image = Build(21, 4, (x, y) => (x * y) % 5 != 1);
        foreach (CcittGroup3Options baseOptions in new[] { OneD, TwoD with { K = 3 } })
        {
            foreach (bool eol in new[] { false, true })
            {
                CcittGroup3Options options = baseOptions with { EncodedByteAlign = true, EndOfLine = eol };
                byte[] aligned = CcittGroup3.Encode(image, options);
                AssertSamePixels(image, CcittGroup3.DecodeImage(aligned, 21, 4, options), $"{options}");
                Assert.NotEqual(CcittGroup3.Encode(image, options with { EncodedByteAlign = false }), aligned);
            }
        }
    }

    // ---------------------------------------------------------------------------------------------------------
    // Rejection, lenient mode and damaged rows

    [Fact]
    public void Invalid_Streams_Are_Rejected_With_ImageCodecException()
    {
        // A white run longer than the row: white 64 (11011) + 0 on an 8-pixel row.
        AssertRejected(Bits(Eol + "11011" + "00110101"), 8, OneD, "overflows");

        // Runs that end short of the row width, then the next EOL: the black-run decoder hits the EOL.
        AssertRejected(Bits(Eol + "0111" + Eol + "10011"), 8, OneD, "black");

        // An invalid white code.
        AssertRejected(Bits(Eol + "00000000111" + "00000000"), 30, OneD with { EndOfLine = false }, "white");

        // The uncompressed-mode extension code in a 2D row (after an all-white 1D row 0).
        AssertRejected(Bits(Eol + "1" + "10011" + Eol + "0" + "0000001111"), 8, TwoD, "uncompressed");

        // A vertical mode that leaves the row (VR(1) below an all-white row puts a change at 9).
        AssertRejected(Bits(Eol + "1" + "10011" + Eol + "0" + "011"), 8, TwoD, "vertical");

        // EOL required but missing.
        AssertRejected(Bits("10011"), 8, OneD, "EOL");

        // A one-row stream cut anywhere inside the row.
        foreach (CcittGroup3Options options in new[] { Rle, OneD with { EndOfBlock = false }, TwoD with { EndOfBlock = false } })
        {
            byte[] full = CcittGroup3.Encode(Build(500, 1, (x, _) => (x / 7) % 2 == 0), options);
            int firstDataByte = options.Mode == CcittGroup3Mode.ModifiedHuffman ? 1 : 3; // past the EOL (and the tag)
            for (int length = firstDataByte; length < full.Length; length++)
            {
                AssertRejected(full[..length], 500, options, "ends");
            }
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Lenient_Decoding_Keeps_The_Rows_Before_The_Damage(CcittGroup3Mode mode)
    {
        RasterImage image = Build(40, 10, (x, y) => ((x / 4) + y) % 3 != 0);
        var options = new CcittGroup3Options { Mode = mode, EndOfBlock = false };

        // Five good rows, then a sixth whose first white code is invalid (no white code starts with eight 0 bits).
        string badRow = mode switch
        {
            CcittGroup3Mode.ModifiedHuffman => "000000001",
            CcittGroup3Mode.OneDimensional => Eol + "000000001",
            _ => Eol + "1" + "000000001",
        };
        byte[] corrupt = [.. CcittGroup3.Encode(image.ReadOnlyData[..25], 40, 5, options), .. Bits(badRow + "1111111")];

        Assert.Throws<ImageCodecException>(() => CcittGroup3.Decode(corrupt, new byte[50], 40, 10, options));
        byte[] output = new byte[50];
        CcittGroup3DecodeResult result = CcittGroup3.DecodeRows(corrupt, output, 40, 10, options with { Lenient = true });
        Assert.Equal(new CcittGroup3DecodeResult(5, CcittGroup3StopReason.CorruptData), result);
        Assert.Equal(image.ReadOnlyData[..25].ToArray(), output[..25]);
        Assert.All(output[25..], b => Assert.Equal(0xFF, b));
    }

    [Fact]
    public void DamagedRowsBeforeError_Conceals_Damaged_Rows_And_Resynchronises_At_The_Next_Eol()
    {
        // Row 1 overflows the 8-pixel row (white 64 + 0); rows 0 and 2 are fine.
        string good = "0111" + "011" + "0111";
        string rtc = string.Concat(Enumerable.Repeat(Eol, 6));
        byte[] data = Bits(Eol + "10011" + Eol + "11011" + "00110101" + Eol + good + rtc);

        Assert.Throws<ImageCodecException>(() => CcittGroup3.Decode(data, new byte[4], 8, 4, OneD));
        Assert.Equal(new CcittGroup3DecodeResult(1, CcittGroup3StopReason.CorruptData), CcittGroup3.DecodeRows(data, new byte[4], 8, 4, OneD with { Lenient = true }));

        byte[] output = new byte[4];
        CcittGroup3DecodeResult result = CcittGroup3.DecodeRows(data, output, 8, 4, OneD with { DamagedRowsBeforeError = 1 });
        Assert.Equal(new CcittGroup3DecodeResult(3, CcittGroup3StopReason.EndOfBlock, 1), result);
        Assert.Equal(new byte[] { 0xFF, 0xFF, 0b1100_0011, 0xFF }, output);

        // Two damaged rows exceed a budget of one.
        byte[] twice = Bits(Eol + "11011" + "00110101" + Eol + "11011" + "00110101" + Eol + good);
        Assert.Throws<ImageCodecException>(() => CcittGroup3.Decode(twice, new byte[3], 8, 3, OneD with { DamagedRowsBeforeError = 1 }));
        Assert.Equal(new CcittGroup3DecodeResult(3, CcittGroup3StopReason.RowCount, 2), CcittGroup3.DecodeRows(twice, new byte[3], 8, 3, OneD with { DamagedRowsBeforeError = 2 }));

        // Without required EOL codes the budget does not apply (ISO 32000-1 Table 11).
        Assert.Throws<ImageCodecException>(() => CcittGroup3.Decode(data, new byte[4], 8, 4, OneD with { EndOfLine = false, DamagedRowsBeforeError = 5 }));

        // A damaged last row without a following EOL ends the data when more rows were requested.
        Assert.Equal(
            new CcittGroup3DecodeResult(2, CcittGroup3StopReason.EndOfData, 1),
            CcittGroup3.DecodeRows(Bits(Eol + "10011" + Eol + "11011"), new byte[4], 8, 4, OneD with { DamagedRowsBeforeError = 5 }));

        // When the damaged row without a trailing EOL is the final requested row, decoding stops with RowCount.
        byte[] finalDamaged = new byte[2];
        Assert.Equal(
            new CcittGroup3DecodeResult(2, CcittGroup3StopReason.RowCount, 1),
            CcittGroup3.DecodeRows(Bits(Eol + "00110101" + "000101" + Eol + "11011"), finalDamaged, 8, 2, OneD with { DamagedRowsBeforeError = 1 }));
        Assert.Equal(new byte[] { 0x00, 0x00 }, finalDamaged);
    }

    [Fact]
    public void A_Damaged_Row_Repeats_The_Row_Above_Which_Stays_The_Reference_Line()
    {
        string black = "00110101" + "000101"; // white 0, black 8
        string damaged = "11011" + "00110101"; // white 64 + 0: overflows the 8-pixel row
        string rtc2D = string.Concat(Enumerable.Repeat(Eol + "1", 6));
        var options = TwoD with { DamagedRowsBeforeError = 2 };

        // Row 0 black, row 1 damaged (repeats row 0), row 2 two V(0) codes: black only against the black row 0.
        byte[] output = new byte[4];
        CcittGroup3DecodeResult result = CcittGroup3.DecodeRows(Bits(Eol + "1" + black + Eol + "1" + damaged + Eol + "0" + "11" + rtc2D), output, 8, 4, options);
        Assert.Equal(new CcittGroup3DecodeResult(3, CcittGroup3StopReason.EndOfBlock, 1), result);
        Assert.Equal(new byte[] { 0x00, 0x00, 0x00, 0xFF }, output);

        // A damaged row 0 has no row above: it stays white, and white is the reference line for the next row.
        output = new byte[3];
        result = CcittGroup3.DecodeRows(Bits(Eol + "1" + damaged + Eol + "0" + "1" + Eol + "1" + black + rtc2D), output, 8, 3, options);
        Assert.Equal(new CcittGroup3DecodeResult(3, CcittGroup3StopReason.RowCount, 1), result);
        Assert.Equal(new byte[] { 0xFF, 0xFF, 0x00 }, output);

        // BlackIs1 polarity: the copy is of the rendered row.
        output = new byte[3];
        CcittGroup3.DecodeRows(Bits(Eol + "1" + black + Eol + "1" + damaged + rtc2D), output, 8, 3, options with { BlackIs1 = true });
        Assert.Equal(new byte[] { 0xFF, 0xFF, 0x00 }, output);
    }

    [Fact]
    public void Arguments_And_Limits_Are_Validated()
    {
        Assert.Throws<ArgumentException>(() => CcittGroup3.Decode([0x80], new byte[1], 9, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => CcittGroup3.Decode([0x80], new byte[1], 0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => CcittGroup3.Decode([0x80], new byte[1], 8, -1));
        Assert.Throws<ArgumentException>(() => CcittGroup3.Encode(new byte[3], 9, 2));
        Assert.Throws<ArgumentNullException>(() => CcittGroup3.Encode(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CcittGroup3Options { K = 0 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new CcittGroup3Options { DamagedRowsBeforeError = -1 });
        Assert.Throws<ArgumentOutOfRangeException>(() => CcittGroup3.Encode(new byte[1], 8, 1, new CcittGroup3Options { Mode = (CcittGroup3Mode)7 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => CcittGroup3.Decode([0x80], new byte[1], 8, 1, new CcittGroup3Options { Mode = (CcittGroup3Mode)7 }));

        Assert.Throws<ImageCodecException>(() => CcittGroup3.DecodeImage([0x80], 70_000, 1));
        Assert.Throws<ImageCodecException>(() => CcittGroup3.DecodeImage([0x80], 1000, 1000, limits: new ImageDecodeLimits { MaxPixelBufferBytes = 1000 }));
        byte[] encoded = CcittGroup3.Encode(Build(64, 4, (x, _) => x % 2 == 0));
        Assert.Throws<ImageCodecException>(() => CcittGroup3.DecodeImage(encoded, 64, 4, limits: new ImageDecodeLimits { MaxInputBytes = encoded.Length - 1 }));

        // A 1-row image of 100 000 pixels needs 12.5 KB of pixels but 800 KB of change-position buffers.
        var tight = new ImageDecodeLimits { MaxWidth = 200_000, MaxPixelBufferBytes = 100_000 };
        var ex = Assert.Throws<ImageCodecException>(() => CcittGroup3.DecodeImage([0x80], 100_000, 1, limits: tight));
        Assert.Contains("change-position", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Malformed_2D_Rtc_Is_Not_Accepted_As_EndOfBlock()
    {
        string row = Eol + "1" + WhiteCode(8);
        string fiveTaggedEols = string.Concat(Enumerable.Repeat(Eol + "1", 5));

        // Missing final 1 tag bit on the 6th EOL: must stop as EndOfData, not EndOfBlock.
        byte[] missingTag = Bits(row + fiveTaggedEols + Eol);
        CcittGroup3DecodeResult missingTagResult = CcittGroup3.DecodeRows(missingTag, new byte[4], 8, 4, TwoD);
        Assert.Equal(CcittGroup3StopReason.EndOfData, missingTagResult.StopReason);
        Assert.Equal(1, missingTagResult.Rows);

        // 6th EOL followed by a 0 tag bit (and zero padding): must not be accepted as EndOfBlock.
        byte[] zeroTag = Bits(row + fiveTaggedEols + Eol + "0");
        CcittGroup3DecodeResult zeroTagResult = CcittGroup3.DecodeRows(zeroTag, new byte[4], 8, 4, TwoD);
        Assert.Equal(CcittGroup3StopReason.EndOfData, zeroTagResult.StopReason);
        Assert.Equal(1, zeroTagResult.Rows);

        // 6 bare EOLs without 1 tag bits: must not be accepted as a 2D RTC.
        byte[] bareEols = Bits(string.Concat(Enumerable.Repeat(Eol, 6)));
        Assert.Throws<ImageCodecException>(() => CcittGroup3.DecodeRows(bareEols, new byte[4], 8, 4, TwoD));
    }

    [Fact]
    public void Consecutive_Damaged_Rows_Fall_Back_To_White_And_Reset_2D_Reference()
    {
        // Row 0 is all black, row 1 is damaged (repeats black), row 2 is damaged after damaged (white fallback and
        // white reference), and row 3 is a 2D row with no changes (copies the reset white reference).
        string row0 = Eol + "1" + WhiteCode(0) + "000101"; // white 0 + black 8
        string badRow = Eol + "1" + "11011" + WhiteCode(0); // white 64 + 0 -> overflows width 8
        string row3AllWhite2D = Eol + "0" + "1"; // 2D V(0): advances a0 to b1 = width (all white)
        string rtc = string.Concat(Enumerable.Repeat(Eol + "1", 6));

        byte[] data = Bits(row0 + badRow + badRow + row3AllWhite2D + rtc);
        byte[] output = new byte[4];
        CcittGroup3Options options = TwoD with { EndOfLine = true, DamagedRowsBeforeError = 2 };
        CcittGroup3DecodeResult result = CcittGroup3.DecodeRows(data, output, 8, 4, options);

        Assert.Equal(4, result.Rows);
        Assert.Equal(2, result.DamagedRows);
        Assert.Equal(0x00, output[0]); // black (Mono1: 0 = black, 1 = white)
        Assert.Equal(0x00, output[1]); // damaged after good black -> repeated black
        Assert.Equal(0xFF, output[2]); // damaged after damaged -> white fallback
        Assert.Equal(0xFF, output[3]); // 2D row against reset white reference -> white
    }

    [Fact]
    public void EncodedByteAlign_With_Optional_Eol_Handles_Both_Unframed_1792_White_And_MidByte_Eols()
    {
        // Case 1: two unframed byte-aligned 1792-pixel white rows (01 06 A0 | 01 06 A0).
        // Row 0 ends with 5 zero padding bits; Row 1 starts with 7 zeros (1792 make-up 00000001000) -> 12 zeros + 1!
        byte[] unframed = [0x01, 0x06, 0xA0, 0x01, 0x06, 0xA0];
        int stride1792 = 1792 / 8;
        byte[] out1792 = new byte[stride1792 * 2];
        CcittGroup3Options opt = OneD with { EncodedByteAlign = true, EndOfLine = false };
        CcittGroup3DecodeResult res1 = CcittGroup3.DecodeRows(unframed, out1792, 1792, 2, opt);
        Assert.Equal(2, res1.Rows);
        Assert.True(out1792.AsSpan().IndexOfAnyExcept((byte)0xFF) < 0);

        // Case 2: a 10-bit row (ending at bit 2 of byte 1) followed immediately by a mid-byte EOL + second row.
        // Row 0 (width 4): white 2 (0111) + black 2 (11) -> 6 bits, or white 0 (00110101, 8 bits) + black 2 (11, 2 bits) = 10 bits.
        string row10Bits = WhiteCode(0) + "11"; // 8 + 2 = 10 bits (width 2: all black)
        string row2 = WhiteCode(2); // 4 bits (width 2: all white)
        byte[] midByteEol = Bits(Eol + row10Bits + Eol + row2);
        byte[] out2 = new byte[2];
        CcittGroup3DecodeResult res2 = CcittGroup3.DecodeRows(midByteEol, out2, 2, 2, opt);
        Assert.Equal(2, res2.Rows);
        Assert.Equal(0x00, out2[0]); // all black (padding bits 0)
        Assert.Equal(0xC0, out2[1]); // 2 white pixels (1100_0000)
    }

    [Fact]
    public void Fuzz_Random_And_Mutated_Streams_Never_Escape_The_Output_Or_Throw_Anything_Else()
    {
        var rng = new Random(20261214);
        RasterImage text = Build(333, 30, TextLike);
        (byte[] Data, CcittGroup3Options Options)[] seeds =
        [
            (CcittGroup3.Encode(text, Rle), Rle),
            (CcittGroup3.Encode(text, OneD), OneD),
            (CcittGroup3.Encode(text, TwoD with { FillBitsBeforeEol = true }), TwoD),
            (CcittGroup3.Encode(Build(1728, 6, (x, y) => (x / 40 + y) % 2 == 0), TwoD with { K = 3 }), TwoD),
        ];

        for (int iteration = 0; iteration < 3000; iteration++)
        {
            (byte[] seed, CcittGroup3Options seedOptions) = seeds[rng.Next(seeds.Length)];
            byte[] input;
            if (iteration % 3 == 0)
            {
                input = new byte[rng.Next(0, 200)];
                rng.NextBytes(input);
            }
            else
            {
                input = (byte[])seed.Clone();
                for (int e = rng.Next(1, 6); e > 0; e--)
                {
                    input[rng.Next(input.Length)] = (byte)rng.Next(256);
                }

                if (rng.Next(4) == 0)
                {
                    input = input[..rng.Next(input.Length)];
                }
            }

            int width = rng.Next(4) == 0 ? rng.Next(1, 2000) : new[] { 333, 1728 }[rng.Next(2)];
            int rows = rng.Next(0, 40);
            int stride = (width + 7) / 8;
            byte[] output = new byte[(stride * rows) + 16];
            output.AsSpan(stride * rows).Fill(0xA5); // canary bytes past the image
            CcittGroup3Options options = seedOptions with
            {
                BlackIs1 = rng.Next(2) == 0,
                ReverseBitOrder = rng.Next(4) == 0,
                EncodedByteAlign = rng.Next(4) == 0,
                EndOfLine = rng.Next(2) == 0,
                Lenient = rng.Next(3) == 0,
                DamagedRowsBeforeError = rng.Next(3),
            };

            try
            {
                CcittGroup3DecodeResult result = CcittGroup3.DecodeRows(input, output.AsSpan(0, stride * rows), width, rows, options);
                Assert.InRange(result.Rows, 0, rows);
                Assert.InRange(result.DamagedRows, 0, options.DamagedRowsBeforeError);
            }
            catch (ImageCodecException)
            {
                Assert.False(options.Lenient, $"iteration {iteration}: lenient decoding threw");
            }
            catch (Exception ex)
            {
                Assert.Fail($"iteration {iteration} (width {width}, rows {rows}): {ex.GetType().Name}: {ex.Message}");
            }

            Assert.True(output.AsSpan(stride * rows).IndexOfAnyExcept((byte)0xA5) < 0, $"iteration {iteration} wrote past the output");
        }
    }

    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void EncodedByteAlign_Optional_Eol_Decoder_Does_Not_Slice_Into_An_Eol_Framed_Stream()
    {
        // An EOL-framed, byte-aligned 1799-pixel stream decoded with optional EOLs: aligning to the byte boundary
        // before the second EOL would cut it, and its tail (00000001) plus row 1's first bits could read as a valid
        // all-white 1799-pixel row (white 1792 + white 7). Row 1 starts 10011111 (0x9F), so it must not come out 0xFF.
        const int width = 1799;
        int stride = (width + 7) / 8;
        foreach (int row0BlackRun in Enumerable.Range(0, 24))
        {
            RasterImage image = Build(width, 2, (x, y) => y == 0 ? x >= row0BlackRun : x is not (1 or 2));
            Assert.Equal(0x9F, image.ReadOnlyData[stride]);
            byte[] encoded = CcittGroup3.Encode(image, OneD with { EndOfLine = true, EncodedByteAlign = true });
            byte[] output = new byte[stride * 2];
            CcittGroup3DecodeResult result = CcittGroup3.DecodeRows(encoded, output, width, 2, OneD with { EndOfLine = false, EncodedByteAlign = true });
            Assert.Equal(2, result.Rows);
            Assert.Equal(0x9F, output[stride]);
            Assert.True(image.ReadOnlyData.SequenceEqual(output), $"row 0 black run {row0BlackRun}: pixels differ");
        }

        // Unframed byte-aligned 1792-pixel rows still decode.
        byte[] unframed = [0x01, 0x06, 0xA0, 0x01, 0x06, 0xA0];
        byte[] out1792 = new byte[(1792 / 8) * 2];
        Assert.Equal(
            new CcittGroup3DecodeResult(2, CcittGroup3StopReason.RowCount),
            CcittGroup3.DecodeRows(unframed, out1792, 1792, 2, OneD with { EncodedByteAlign = true, EndOfLine = false }));
        Assert.True(out1792.AsSpan().IndexOfAnyExcept((byte)0xFF) < 0);
    }

    [Fact]
    public void Rtc_Codewords_Must_Be_Consecutive_But_The_First_May_Follow_Fill_Bits()
    {
        string row1D = Eol + WhiteCode(8);
        string row2D = Eol + "1" + WhiteCode(8);

        // Six EOL (1D) or EOL + 1 (2D) codewords with an extra 0 bit between them are not an RTC.
        string spaced1D = string.Join("0", Enumerable.Repeat(Eol, 6));
        string spaced2D = string.Join("0", Enumerable.Repeat(Eol + "1", 6));
        Assert.NotEqual(CcittGroup3StopReason.EndOfBlock, CcittGroup3.DecodeRows(Bits(row1D + spaced1D), new byte[4], 8, 4, OneD).StopReason);
        Assert.NotEqual(CcittGroup3StopReason.EndOfBlock, CcittGroup3.DecodeRows(Bits(row2D + spaced2D), new byte[4], 8, 4, TwoD).StopReason);

        // Fill bits before the first codeword are allowed.
        string fill = "0000000";
        Assert.Equal(
            new CcittGroup3DecodeResult(1, CcittGroup3StopReason.EndOfBlock),
            CcittGroup3.DecodeRows(Bits(row1D + fill + string.Concat(Enumerable.Repeat(Eol, 6))), new byte[4], 8, 4, OneD));
        Assert.Equal(
            new CcittGroup3DecodeResult(1, CcittGroup3StopReason.EndOfBlock),
            CcittGroup3.DecodeRows(Bits(row2D + fill + string.Concat(Enumerable.Repeat(Eol + "1", 6))), new byte[4], 8, 4, TwoD));

        // A spaced codeword restarts the count: one stray EOL with fill, then a proper six-codeword RTC.
        Assert.Equal(
            new CcittGroup3DecodeResult(1, CcittGroup3StopReason.EndOfBlock),
            CcittGroup3.DecodeRows(Bits(row2D + Eol + "1" + "0" + string.Concat(Enumerable.Repeat(Eol + "1", 6))), new byte[4], 8, 4, TwoD));
    }

    [Theory]
    [InlineData(CcittGroup3Mode.OneDimensional)]
    [InlineData(CcittGroup3Mode.TwoDimensional)]
    public void Empty_Eol_Frames_Are_Damaged_Rows_When_DamagedRowsBeforeError_Is_Set(CcittGroup3Mode mode)
    {
        bool twoD = mode == CcittGroup3Mode.TwoDimensional;
        string tag = twoD ? "1" : string.Empty;
        string black = Eol + tag + WhiteCode(0) + "000101"; // white 0 + black 8
        string white = Eol + tag + WhiteCode(8);
        string empty = Eol + tag;
        string rtc = string.Concat(Enumerable.Repeat(Eol + tag, 6));
        var options = new CcittGroup3Options { Mode = mode, DamagedRowsBeforeError = 1 };

        // One empty frame: it repeats the black row above.
        byte[] output = new byte[4];
        CcittGroup3DecodeResult result = CcittGroup3.DecodeRows(Bits(black + empty + white + rtc), output, 8, 4, options);
        Assert.Equal(new CcittGroup3DecodeResult(3, CcittGroup3StopReason.EndOfBlock, 1), result);
        Assert.Equal(new byte[] { 0x00, 0x00, 0xFF, 0xFF }, output);

        // Two consecutive empty frames: the second falls back to white.
        byte[] twice = Bits(black + empty + empty + white + rtc);
        output = new byte[5];
        result = CcittGroup3.DecodeRows(twice, output, 8, 5, options with { DamagedRowsBeforeError = 2 });
        Assert.Equal(new CcittGroup3DecodeResult(4, CcittGroup3StopReason.EndOfBlock, 2), result);
        Assert.Equal(new byte[] { 0x00, 0x00, 0xFF, 0xFF, 0xFF }, output);

        // Two empty frames exceed a budget of one.
        Assert.Throws<ImageCodecException>(() => CcittGroup3.Decode(twice, new byte[5], 8, 5, options));
        Assert.Equal(
            new CcittGroup3DecodeResult(2, CcittGroup3StopReason.CorruptData, 1),
            CcittGroup3.DecodeRows(twice, new byte[5], 8, 5, options with { Lenient = true }));

        // Without a damaged-row budget extra EOL codes are just skipped.
        output = new byte[4];
        result = CcittGroup3.DecodeRows(Bits(black + empty + white + rtc), output, 8, 4, options with { DamagedRowsBeforeError = 0 });
        Assert.Equal(new CcittGroup3DecodeResult(2, CcittGroup3StopReason.EndOfBlock), result);
        Assert.Equal(new byte[] { 0x00, 0xFF, 0xFF, 0xFF }, output);

        // Leading EOL codes before row 0 are not empty rows.
        output = new byte[4];
        result = CcittGroup3.DecodeRows(Bits(empty + black + white + rtc), output, 8, 4, options);
        Assert.Equal(new CcittGroup3DecodeResult(2, CcittGroup3StopReason.EndOfBlock), result);
    }

    // ---------------------------------------------------------------------------------------------------------

    /// <summary>The T.4 white terminating code of runs 0..8 (the ones the hand-built streams need).</summary>
    private static string WhiteCode(int run) => run switch
    {
        0 => "00110101",
        1 => "000111",
        2 => "0111",
        3 => "1000",
        4 => "1011",
        5 => "1100",
        6 => "1110",
        7 => "1111",
        _ => "10011",
    };

    private static IEnumerable<(string Name, Func<int, int, bool> IsWhite)> Patterns(int width)
    {
        yield return ("all white", (_, _) => true);
        yield return ("all black", (_, _) => false);
        yield return ("checkerboard", (x, y) => ((x + y) & 1) == 0);
        yield return ("block checkerboard", (x, y) => ((x / 5) + (y / 3)) % 2 == 0);
        yield return ("diagonal stripes", (x, y) => ((x + (2 * y)) / 4) % 2 == 0);
        yield return ("vertical lines", (x, _) => x % 6 != 0);
        yield return ("horizontal rules", (_, y) => y % 5 != 2);
        yield return ("text", TextLike);
        yield return ("last column black", (x, _) => x != width - 1);
        yield return ("first column black", (x, _) => x != 0);
    }

    private static bool TextLike(int x, int y)
    {
        int line = y % 12;
        int column = x % 9;
        bool glyph = line is >= 2 and <= 9 && column is >= 1 and <= 6;
        bool stroke = column == 1 || column == 6 || line == 2 || (line == 6 && ((x / 9) % 3 != 0));
        return !(glyph && stroke && ((x / 9) + (y / 12)) % 5 != 0);
    }

    internal static RasterImage Build(int width, int height, Func<int, int, bool> isWhite)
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
        Assert.True(expected.ReadOnlyData.SequenceEqual(actual.ReadOnlyData), $"{context}: pixels differ");
    }

    private static void AssertRejected(byte[] data, int width, CcittGroup3Options options, string messagePart)
    {
        var ex = Assert.Throws<ImageCodecException>(() => CcittGroup3.Decode(data, new byte[((width + 7) / 8) * 8], width, 8, options));
        Assert.Contains(messagePart, ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static byte ReverseByte(byte value)
    {
        int result = 0;
        for (int i = 0; i < 8; i++)
        {
            result |= ((value >> i) & 1) << (7 - i);
        }

        return (byte)result;
    }

    /// <summary>Packs a string of '0'/'1' into bytes, MSB first, zero-padded to a whole byte.</summary>
    internal static byte[] Bits(string bits)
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
