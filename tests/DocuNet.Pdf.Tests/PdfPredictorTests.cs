using DocuNet.Pdf.Filters;
using Xunit;

namespace DocuNet.Pdf.Tests;

/// <summary>Checks the per-filter PNG predictor loops against a direct per-byte transcription of the PNG specification.</summary>
public sealed class PdfPredictorTests
{
    private const int MixedFilters = -1;

    /// <summary>(colors, bits per component): 1, 2, 3, 4, 6, 8 and 40 bytes per pixel, plus packed sub-byte layouts.</summary>
    private static readonly (int Colors, int Bits)[] Layouts =
        [(1, 1), (3, 1), (1, 2), (3, 4), (1, 8), (2, 8), (3, 8), (4, 8), (1, 16), (3, 16), (4, 16), (40, 8)];

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(MixedFilters)]
    public void DecodePng_Matches_The_Reference_For_Every_Layout_And_Width(int filterType)
    {
        foreach ((int colors, int bits) in Layouts)
        {
            // Every width up to 100 pixels covers all vector/tail splits, including rows shorter than one vector.
            foreach (int columns in Enumerable.Range(1, 100).Append(1021))
            {
                byte[] encoded = RandomRows(colors, bits, columns, rowCount: 7, filterType);
                byte[] expected = ReferenceDecode(encoded, colors, bits, columns);
                byte[] actual = PdfPredictor.DecodePng(encoded, colors, bits, columns, lenient: false);
                Assert.True(expected.AsSpan().SequenceEqual(actual), $"colors {colors}, bits {bits}, columns {columns}");
            }
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void DecodePng_Handles_Wraparound_And_Paeth_Ties(int filterType)
    {
        // Only extreme values: sums wrap modulo 256 and the Paeth distances tie often.
        const int Columns = 67;
        byte[] extremes = [0, 1, 127, 128, 254, 255];
        byte[] encoded = RandomRows(3, 8, Columns, rowCount: 20, filterType);
        int stride = Columns * 3 + 1;
        for (int i = 0; i < encoded.Length; i++)
        {
            if (i % stride != 0)
            {
                encoded[i] = extremes[encoded[i] % extremes.Length];
            }
        }

        Assert.Equal(ReferenceDecode(encoded, 3, 8, Columns), PdfPredictor.DecodePng(encoded, 3, 8, Columns, lenient: false));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void DecodePng_Drops_A_Truncated_Row_When_Lenient_And_Rejects_It_When_Strict(int filterType)
    {
        const int Columns = 17;
        const int Stride = Columns * 3 + 1;
        byte[] encoded = RandomRows(3, 8, Columns, rowCount: 3, filterType);
        byte[] complete = ReferenceDecode(encoded, 3, 8, Columns);

        for (int length = 0; length <= encoded.Length; length++)
        {
            byte[] truncated = encoded[..length];
            int completeRows = length / Stride;
            byte[] expected = complete[..(completeRows * (Stride - 1))];

            Assert.Equal(expected, PdfPredictor.DecodePng(truncated, 3, 8, Columns, lenient: true));
            if (length % Stride == 0)
            {
                Assert.Equal(expected, PdfPredictor.DecodePng(truncated, 3, 8, Columns, lenient: false));
            }
            else
            {
                Assert.Throws<PdfFilterException>(() => PdfPredictor.DecodePng(truncated, 3, 8, Columns, lenient: false));
            }
        }
    }

    [Theory]
    [InlineData(5, false)]
    [InlineData(5, true)]
    [InlineData(255, false)]
    [InlineData(255, true)]
    public void DecodePng_Rejects_An_Unknown_Filter_Type(byte filterType, bool lenient)
    {
        byte[] encoded = RandomRows(1, 8, 40, rowCount: 3, filterType: 2);
        encoded[2 * 41] = filterType;

        var exception = Assert.Throws<PdfFilterException>(() => PdfPredictor.DecodePng(encoded, 1, 8, 40, lenient));
        Assert.Contains($"unknown row filter type {filterType} in row 2", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DecodePng_Ignores_An_Unknown_Filter_Type_In_A_Dropped_Truncated_Row()
    {
        byte[] encoded = RandomRows(1, 8, 40, rowCount: 2, filterType: 2);
        encoded[41] = 9;

        byte[] decoded = PdfPredictor.DecodePng(encoded.AsSpan(0, 60), 1, 8, 40, lenient: true);

        Assert.Equal(encoded[1..41], decoded);
    }

    /// <summary>Random filtered rows; <see cref="MixedFilters"/> cycles through all five filter types.</summary>
    private static byte[] RandomRows(int colors, int bits, int columns, int rowCount, int filterType)
    {
        int stride = (colors * bits * columns + 7) / 8 + 1;
        var encoded = new byte[stride * rowCount];
        FillPseudoRandom(encoded, seed: (uint)(colors * 1_000_003 + bits * 10_007 + columns + 1));
        for (int row = 0; row < rowCount; row++)
        {
            encoded[row * stride] = (byte)(filterType == MixedFilters ? (row * 3 + 1) % 5 : filterType);
        }

        return encoded;
    }

    /// <summary>A fixed xorshift sequence, so failures are reproducible.</summary>
    private static void FillPseudoRandom(Span<byte> target, uint seed)
    {
        uint state = seed;
        foreach (ref byte value in target)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            value = (byte)(state >> 8);
        }
    }

    private static byte[] ReferenceDecode(byte[] encoded, int colors, int bits, int columns)
    {
        int rowLength = (colors * bits * columns + 7) / 8;
        int bytesPerPixel = Math.Max(1, (colors * bits + 7) / 8);
        int rowCount = encoded.Length / (rowLength + 1);
        var output = new byte[rowCount * rowLength];

        for (int row = 0; row < rowCount; row++)
        {
            int filterType = encoded[row * (rowLength + 1)];
            for (int i = 0; i < rowLength; i++)
            {
                int position = row * rowLength + i;
                bool hasLeft = i >= bytesPerPixel;
                int left = hasLeft ? output[position - bytesPerPixel] : 0;
                int up = row > 0 ? output[position - rowLength] : 0;
                int upLeft = hasLeft && row > 0 ? output[position - rowLength - bytesPerPixel] : 0;
                int prediction = filterType switch
                {
                    0 => 0,
                    1 => left,
                    2 => up,
                    3 => (left + up) / 2,
                    4 => ReferencePaeth(left, up, upLeft),
                    _ => throw new ArgumentException("Unknown filter type", nameof(encoded)),
                };
                output[position] = (byte)(encoded[row * (rowLength + 1) + 1 + i] + prediction);
            }
        }

        return output;
    }

    private static int ReferencePaeth(int left, int up, int upLeft)
    {
        int estimate = left + up - upLeft;
        // MinBy keeps the first of equal keys, which is the specified tie-break order: left, up, upper-left.
        return new[] { left, up, upLeft }.MinBy(candidate => Math.Abs(estimate - candidate));
    }
}
