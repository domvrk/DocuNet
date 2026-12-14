using DocuNet.Pdf.Filters;
using DocuNet.Pdf.Objects;
using Xunit;
using static DocuNet.Pdf.Tests.TestHelpers;

namespace DocuNet.Pdf.Tests;

public sealed class PdfFilterTests
{
    private static readonly byte[] SampleText = Latin1("0.15 0.45 0.85 rg 72 580 200 120 re f\nBT /F1 12 Tf (Hello, PDF!) Tj ET\n");

    private static PdfDictionary Dict(string syntax) => Assert.IsType<PdfDictionary>(Parse(syntax));

    [Fact]
    public void FlateDecode_Inflates_Zlib_Data()
    {
        byte[] decoded = new FlateDecodeFilter().Decode(ZlibCompress(SampleText), null);
        Assert.Equal(SampleText, decoded);
    }

    [Fact]
    public void FlateDecode_Falls_Back_To_Raw_Deflate_Without_Zlib_Header()
    {
        byte[] decoded = new FlateDecodeFilter().Decode(RawDeflate(SampleText), null);
        Assert.Equal(SampleText, decoded);
    }

    [Fact]
    public void FlateDecode_Keeps_Data_Recovered_From_A_Truncated_Stream()
    {
        byte[] large = Enumerable.Range(0, 200_000).Select(i => (byte)(i * 31 % 251)).ToArray();
        byte[] compressed = ZlibCompress(large);
        byte[] truncated = compressed[..(compressed.Length * 3 / 4)];

        byte[] decoded = new FlateDecodeFilter().Decode(truncated, null);

        Assert.NotEmpty(decoded);
        Assert.Equal(large.AsSpan(0, decoded.Length).ToArray(), decoded);
    }

    [Fact]
    public void FlateDecode_Rejects_Garbage()
    {
        Assert.Throws<PdfFilterException>(() => new FlateDecodeFilter().Decode(Latin1("this is not compressed"), null));
    }

    [Theory]
    [InlineData("48656C6C6F>", "Hello")]
    [InlineData("48 65 6c\n6C 6f >", "Hello")]
    [InlineData("4865 6C6C 7>", "Hellp")]
    [InlineData("48656C6C6F", "Hello")]   // missing EOD is tolerated
    [InlineData(">", "")]
    public void AsciiHexDecode_Decodes(string input, string expected)
    {
        Assert.Equal(expected, Ascii(new AsciiHexDecodeFilter().Decode(Latin1(input), null)));
    }

    [Fact]
    public void AsciiHexDecode_Rejects_Invalid_Characters()
    {
        Assert.Throws<PdfFilterException>(() => new AsciiHexDecodeFilter().Decode(Latin1("48G5>"), null));
    }

    [Theory]
    [InlineData("9jqo^~>", "Man ")]
    [InlineData("9jqo^BlbD-BleB1DJ+*+F(f,q~>", "Man is distinguished")]
    [InlineData("<~9jqo^~>", "Man ")]
    [InlineData("9jq\no^ ~>", "Man ")]
    [InlineData("z~>", "\0\0\0\0")]
    [InlineData("9jqo^zBlbD-~>", "Man \0\0\0\0is d")]
    [InlineData("~>", "")]
    public void Ascii85Decode_Decodes(string input, string expected)
    {
        Assert.Equal(expected, Ascii(new Ascii85DecodeFilter().Decode(Latin1(input), null)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(257)]
    public void Ascii85Decode_RoundTrips_All_Partial_Group_Lengths(int length)
    {
        byte[] data = new byte[length];
        new Random(length).NextBytes(data);
        if (length >= 8)
        {
            data.AsSpan(4, 4).Clear(); // exercise the 'z' shortcut
        }

        Assert.Equal(data, new Ascii85DecodeFilter().Decode(Ascii85Encode(data), null));
    }

    [Theory]
    [InlineData("9jqo^9~>")]   // a lone final character cannot encode a byte
    [InlineData("9jzqo^~>")]   // 'z' inside a group
    [InlineData("9jqo{~>")]    // character outside ! .. u
    [InlineData("uuuuu~>")]    // value above 2^32 - 1
    public void Ascii85Decode_Rejects_Malformed_Input(string input)
    {
        Assert.Throws<PdfFilterException>(() => new Ascii85DecodeFilter().Decode(Latin1(input), null));
    }

    [Fact]
    public void RunLengthDecode_Decodes_Literal_And_Repeated_Runs()
    {
        byte[] encoded = [2, (byte)'a', (byte)'b', (byte)'c', 254, (byte)'z', 128, 0, (byte)'!'];
        Assert.Equal("abczzz", Ascii(new RunLengthDecodeFilter().Decode(encoded, null)));
    }

    [Fact]
    public void LzwDecode_Decodes_Specification_Example()
    {
        // ISO 32000-1 §7.4.4.2: "-----A---B" encodes to 80 0B 60 50 22 0C 0C 85 01.
        byte[] encoded = [0x80, 0x0B, 0x60, 0x50, 0x22, 0x0C, 0x0C, 0x85, 0x01];
        Assert.Equal("-----A---B", Ascii(new LzwDecodeFilter().Decode(encoded, null)));
    }

    [Fact]
    public void Pipeline_Applies_Single_Filter_Name()
    {
        var stream = new PdfStream(Dict("<< /Filter /FlateDecode >>"), ZlibCompress(SampleText));
        PdfDecodedStream decoded = PdfFilterPipeline.Default.Decode(stream);

        Assert.True(decoded.IsFullyDecoded);
        Assert.Equal(SampleText, decoded.Data);
    }

    [Fact]
    public void Pipeline_Applies_Filter_Arrays_Left_To_Right()
    {
        byte[] encoded = Ascii85Encode(ZlibCompress(SampleText));
        var stream = new PdfStream(Dict("<< /Filter [/ASCII85Decode /FlateDecode] >>"), encoded);

        Assert.Equal(SampleText, PdfFilterPipeline.Default.Decode(stream).Data);
    }

    [Fact]
    public void Pipeline_Expands_Abbreviated_Filter_Names()
    {
        byte[] encoded = Latin1(Convert.ToHexString(ZlibCompress(SampleText)) + ">");
        var stream = new PdfStream(Dict("<< /Filter [/AHx /Fl] >>"), encoded);

        Assert.Equal(SampleText, PdfFilterPipeline.Default.Decode(stream).Data);
    }

    [Fact]
    public void Pipeline_Without_Filter_Returns_Raw_Bytes()
    {
        var stream = new PdfStream(PdfDictionary.Empty, SampleText);
        Assert.Equal(SampleText, PdfFilterPipeline.Default.Decode(stream).Data);
    }

    [Fact]
    public void Pipeline_Stops_In_Front_Of_Image_Codecs()
    {
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0xFF, 0xD9];
        var stream = new PdfStream(Dict("<< /Filter [/FlateDecode /DCTDecode] >>"), ZlibCompress(jpeg));

        PdfDecodedStream decoded = PdfFilterPipeline.Default.Decode(stream);

        Assert.False(decoded.IsFullyDecoded);
        Assert.Equal("DCTDecode", Assert.Single(decoded.RemainingFilters).Name);
        Assert.Equal(jpeg, decoded.Data);
    }

    [Fact]
    public void Pipeline_Rejects_Unknown_Filters()
    {
        var stream = new PdfStream(Dict("<< /Filter /MadeUpDecode >>"), SampleText);
        Assert.Throws<PdfFilterException>(() => PdfFilterPipeline.Default.Decode(stream));
    }

    [Fact]
    public void Pipeline_Pairs_DecodeParms_Array_With_Filters()
    {
        IReadOnlyList<PdfFilterStep> steps = PdfFilterPipeline.GetFilters(
            Dict("<< /Filter [/ASCII85Decode /FlateDecode] /DecodeParms [null << /Predictor 12 /Columns 4 >>] >>"));

        Assert.Equal(2, steps.Count);
        Assert.Null(steps[0].DecodeParms);
        Assert.NotNull(steps[1].DecodeParms);
        Assert.True(steps[1].DecodeParms!.TryGetInt("Columns", out int columns) && columns == 4);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void PngPredictor_Reverses_Each_Row_Filter(byte filterType)
    {
        const int colors = 3, columns = 5, rows = 4;
        const int rowLength = colors * columns;
        byte[] image = new byte[rowLength * rows];
        new Random(filterType).NextBytes(image);

        byte[] encoded = PngEncode(image, rowLength, bytesPerPixel: colors, filterType);
        var parms = Dict($"<< /Predictor 15 /Colors {colors} /BitsPerComponent 8 /Columns {columns} >>");
        byte[] decoded = new FlateDecodeFilter().Decode(ZlibCompress(encoded), parms);

        Assert.Equal(image, decoded);
    }

    [Fact]
    public void PngPredictor_Handles_Mixed_Row_Filters_Like_Xref_Streams()
    {
        // A typical xref stream: /W [1 2 1] -> 4 columns, /Predictor 12 (PNG Up).
        byte[] rows = [0, 0, 0, 255, 1, 0, 15, 0, 1, 2, 0, 0, 2, 0, 5, 1];
        byte[] encoded = [
            .. PngEncode(rows[0..4], 4, 1, 2),
            .. PngEncode(rows[4..8], 4, 1, 1),
            .. EncodeUpAgainst(rows[8..12], rows[4..8]),
            .. EncodeUpAgainst(rows[12..16], rows[8..12]),
        ];

        byte[] decoded = PdfPredictor.Decode(encoded, Dict("<< /Predictor 12 /Columns 4 >>"));
        Assert.Equal(rows, decoded);
    }

    [Theory]
    [InlineData(8, 3)]
    [InlineData(8, 1)]
    [InlineData(16, 1)]
    public void TiffPredictor_Reverses_Horizontal_Differencing(int bitsPerComponent, int colors)
    {
        const int columns = 6, rows = 3;
        int bytesPerSample = bitsPerComponent / 8;
        int rowLength = columns * colors * bytesPerSample;
        byte[] image = new byte[rowLength * rows];
        new Random(bitsPerComponent + colors).NextBytes(image);

        byte[] encoded = (byte[])image.Clone();
        for (int row = 0; row < rows; row++)
        {
            int start = row * rowLength;
            for (int x = columns - 1; x >= 1; x--)
            {
                for (int c = 0; c < colors; c++)
                {
                    int at = start + (x * colors + c) * bytesPerSample;
                    int left = at - colors * bytesPerSample;
                    if (bytesPerSample == 1)
                    {
                        encoded[at] = (byte)(image[at] - image[left]);
                    }
                    else
                    {
                        int diff = ((image[at] << 8) | image[at + 1]) - ((image[left] << 8) | image[left + 1]);
                        encoded[at] = (byte)(diff >> 8);
                        encoded[at + 1] = (byte)diff;
                    }
                }
            }
        }

        var parms = Dict($"<< /Predictor 2 /Colors {colors} /BitsPerComponent {bitsPerComponent} /Columns {columns} >>");
        Assert.Equal(image, PdfPredictor.Decode(encoded, parms));
    }

    [Fact]
    public void TiffPredictor_Handles_One_Bit_Samples()
    {
        // Row of 8 one-bit samples 1,1,0,0,1,0,1,1 encoded as XOR with the left neighbour: 1,0,1,0,1,1,1,0.
        byte[] encoded = [0b1010_1110];
        byte[] decoded = PdfPredictor.Decode(encoded, Dict("<< /Predictor 2 /BitsPerComponent 1 /Columns 8 >>"));
        Assert.Equal([0b1100_1011], decoded);
    }

    private static byte[] PngEncode(byte[] image, int rowLength, int bytesPerPixel, byte filterType)
    {
        int rows = image.Length / rowLength;
        var output = new List<byte>();
        for (int r = 0; r < rows; r++)
        {
            output.Add(filterType);
            for (int i = 0; i < rowLength; i++)
            {
                int x = image[r * rowLength + i];
                int a = i >= bytesPerPixel ? image[r * rowLength + i - bytesPerPixel] : 0;
                int b = r > 0 ? image[(r - 1) * rowLength + i] : 0;
                int c = r > 0 && i >= bytesPerPixel ? image[(r - 1) * rowLength + i - bytesPerPixel] : 0;
                int predicted = filterType switch
                {
                    1 => a,
                    2 => b,
                    3 => (a + b) / 2,
                    4 => Paeth(a, b, c),
                    _ => 0,
                };
                output.Add((byte)(x - predicted));
            }
        }

        return [.. output];
    }

    private static byte[] EncodeUpAgainst(byte[] row, byte[] above) =>
        [2, .. row.Select((value, i) => (byte)(value - above[i]))];

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc)
        {
            return a;
        }

        return pb <= pc ? b : c;
    }
}
