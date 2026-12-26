using DocuNet.Imaging.Png;
using Xunit;

namespace DocuNet.Imaging.Tests;

/// <summary>Checks the vectorized PNG filters and scoring against a direct scalar transcription of the specification.</summary>
public class PngFiltersTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(6)]
    [InlineData(8)]
    public void Apply_MatchesScalarReference_AtEveryWidth(int bpp)
    {
        var random = new Random(bpp);

        // Every pixel width up to several vectors, so that all prefix/256-bit/128-bit/tail combinations occur.
        for (int width = 1; width * bpp <= 200; width++)
        {
            AssertAllFilters(RandomBytes(random, width * bpp), RandomBytes(random, width * bpp), bpp);
        }

        AssertAllFilters(RandomBytes(random, 4099 * bpp), RandomBytes(random, 4099 * bpp), bpp);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(6)]
    [InlineData(8)]
    public void Apply_MatchesScalarReference_ForExtremeValuesAndTies(int bpp)
    {
        // A few extreme or adjacent values make Paeth ties, the largest distances and Average carries frequent.
        byte[] values = [0, 1, 2, 127, 128, 254, 255];
        var random = new Random(100 + bpp);
        for (int round = 0; round < 50; round++)
        {
            AssertAllFilters(random.GetItems(values, 97 * bpp), random.GetItems(values, 97 * bpp), bpp);
        }
    }

    [Fact]
    public void Apply_RowShorterThanOnePixel_MatchesScalarReference() => AssertAllFilters([200, 17, 3], [9, 250, 128], bpp: 8);

    [Fact]
    public void Apply_UnalignedSpans_MatchScalarReference_AndStayInBounds()
    {
        const int Length = 141;
        var random = new Random(7);
        byte[] row = RandomBytes(random, Length + 32);
        byte[] prior = RandomBytes(random, Length + 32);
        for (int offset = 0; offset < 32; offset++)
        {
            for (int filter = 0; filter < PngFilters.Count; filter++)
            {
                byte[] output = new byte[Length + 64];
                Array.Fill(output, (byte)0xA5);
                PngFilters.Apply(filter, row.AsSpan(offset, Length), prior.AsSpan(31 - offset, Length), 3, output.AsSpan(offset, Length));

                byte[] expected = ReferenceFilter(filter, row.AsSpan(offset, Length), prior.AsSpan(31 - offset, Length), 3);
                Assert.Equal(expected, output.AsSpan(offset, Length).ToArray());
                Assert.All(output[..offset], b => Assert.Equal(0xA5, b));
                Assert.All(output[(offset + Length)..], b => Assert.Equal(0xA5, b));
            }
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(5)]
    public void Apply_UnknownFilter_Throws(int filter) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => PngFilters.Apply(filter, new byte[4], new byte[4], 1, new byte[4]));

    [Fact]
    public void Score_MatchesScalarReference_AtEveryLength()
    {
        byte[] data = RandomBytes(new Random(11), 300);
        for (int length = 0; length <= data.Length; length++)
        {
            Assert.Equal(ReferenceScore(data.AsSpan(0, length)), PngFilters.Score(data.AsSpan(0, length)));
            Assert.Equal(ReferenceScore(data.AsSpan(length)), PngFilters.Score(data.AsSpan(length)));
        }
    }

    [Theory]
    [InlineData(0x80, 128)] // the largest magnitude: would overflow the 16-bit lanes if they were not flushed in time
    [InlineData(0x7F, 127)]
    [InlineData(0xFF, 1)]
    [InlineData(0x00, 0)]
    public void Score_LongUniformRows_DoNotOverflow(byte value, int magnitude)
    {
        foreach (int length in (int[])[255 * 16, 255 * 32, 256 * 32, 257 * 32, 100_003])
        {
            byte[] data = new byte[length];
            Array.Fill(data, value);
            Assert.Equal((long)length * magnitude, PngFilters.Score(data));
        }
    }

    private static void AssertAllFilters(byte[] row, byte[] prior, int bpp)
    {
        for (int filter = 0; filter < PngFilters.Count; filter++)
        {
            byte[] expected = ReferenceFilter(filter, row, prior, bpp);
            byte[] actual = new byte[row.Length];
            PngFilters.Apply(filter, row, prior, bpp, actual);
            Assert.True(expected.AsSpan().SequenceEqual(actual), $"filter {filter}, bpp {bpp}, {row.Length} bytes");
            Assert.Equal(ReferenceScore(expected), PngFilters.Score(actual));
        }
    }

    private static byte[] ReferenceFilter(int filter, ReadOnlySpan<byte> row, ReadOnlySpan<byte> prior, int bpp)
    {
        byte[] output = new byte[row.Length];
        for (int i = 0; i < row.Length; i++)
        {
            int left = i >= bpp ? row[i - bpp] : 0;
            int up = prior[i];
            int upLeft = i >= bpp ? prior[i - bpp] : 0;
            int predicted = filter switch
            {
                1 => left,
                2 => up,
                3 => (left + up) / 2,
                4 => ReferencePaeth(left, up, upLeft),
                _ => 0,
            };
            output[i] = (byte)(row[i] - predicted);
        }

        return output;
    }

    private static int ReferencePaeth(int left, int up, int upLeft)
    {
        int p = left + up - upLeft;
        int toLeft = Math.Abs(p - left);
        int toUp = Math.Abs(p - up);
        int toUpLeft = Math.Abs(p - upLeft);
        if (toLeft <= toUp && toLeft <= toUpLeft)
        {
            return left;
        }

        return toUp <= toUpLeft ? up : upLeft;
    }

    private static long ReferenceScore(ReadOnlySpan<byte> filtered)
    {
        long sum = 0;
        foreach (byte b in filtered)
        {
            sum += Math.Abs((int)(sbyte)b);
        }

        return sum;
    }

    private static byte[] RandomBytes(Random random, int length)
    {
        byte[] bytes = new byte[length];
        random.NextBytes(bytes);
        return bytes;
    }
}
