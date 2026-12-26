using DocuNet.Imaging.Internal;
using DocuNet.Imaging.Png;
using Xunit;

namespace DocuNet.Imaging.Tests;

/// <summary>Compares the vector paths of the PNG decoder with the definitions they implement.</summary>
public sealed class PngUnfilterTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(6)]
    [InlineData(8)]
    public void Every_Filter_Restores_Rows_Of_Every_Length(int bpp)
    {
        var random = new Random(bpp);
        for (int length = bpp; length <= 260; length += bpp)
        {
            byte[] filtered = new byte[length];
            byte[] prior = new byte[length];
            random.NextBytes(filtered);
            random.NextBytes(prior);
            for (byte filter = 0; filter <= 4; filter++)
            {
                byte[] target = new byte[length + 16];
                Array.Fill(target, (byte)0xA5);

                Assert.True(PngUnfilter.TryApply(filter, filtered, prior, target.AsSpan(8, length), bpp));

                Assert.Equal(Reference(filter, filtered, prior, bpp), target[8..^8]);
                Assert.All(target[..8], b => Assert.Equal(0xA5, b));
                Assert.All(target[^8..], b => Assert.Equal(0xA5, b));
            }
        }
    }

    [Fact]
    public void Rows_Narrower_Than_A_Pixel_Step_Are_Restored()
    {
        // Sub-byte pixels use one byte per pixel, and interlaced passes may be a single pixel wide.
        for (int length = 1; length < 8; length++)
        {
            byte[] filtered = [.. Enumerable.Range(200, length).Select(v => (byte)v)];
            byte[] prior = [.. Enumerable.Range(90, length).Select(v => (byte)(v * 3))];
            for (byte filter = 0; filter <= 4; filter++)
            {
                byte[] row = new byte[length];
                Assert.True(PngUnfilter.TryApply(filter, filtered, prior, row, 1));
                Assert.Equal(Reference(filter, filtered, prior, 1), row);
            }
        }
    }

    [Fact]
    public void Paeth_Chooses_The_Defined_Neighbour_For_Every_Combination()
    {
        // 8-byte pixels, long enough a row for the vector path. The first is restored to the left values below the
        // upper-left ones; the residual of the second is zero, so it becomes the predictor itself. Its eight bytes have
        // eight different bytes above them.
        byte[] filtered = new byte[104];
        byte[] prior = new byte[104];
        byte[] row = new byte[104];
        int wrong = 0;
        for (int upLeft = 0; upLeft < 256; upLeft++)
        {
            prior.AsSpan(0, 8).Fill((byte)upLeft);
            for (int left = 0; left < 256; left++)
            {
                filtered.AsSpan(0, 8).Fill((byte)(left - upLeft)); // the first pixel's predictor is the byte above it
                for (int up = 0; up < 256; up += 8)
                {
                    for (int lane = 0; lane < 8; lane++)
                    {
                        prior[8 + lane] = (byte)(up + lane);
                    }

                    PngUnfilter.TryApply(4, filtered, prior, row, 8);
                    for (int lane = 0; lane < 8; lane++)
                    {
                        wrong += row[8 + lane] == PngDecoder.Paeth(left, up + lane, upLeft) ? 0 : 1;
                    }
                }
            }
        }

        Assert.Equal(0, wrong);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(255)]
    public void Unknown_Filters_Leave_The_Row_Unchanged(byte filter)
    {
        byte[] row = [1, 2, 3];
        Assert.False(PngUnfilter.TryApply(filter, [4, 5, 6], [7, 8, 9], row, 3));
        Assert.Equal([1, 2, 3], row);
    }

    [Fact]
    public void Adler32_Matches_Its_Definition()
    {
        var random = new Random(32);
        byte[] noise = new byte[20_000];
        random.NextBytes(noise);
        byte[] ones = new byte[20_000];
        Array.Fill(ones, (byte)255); // the largest sums
        int[] lengths = [.. Enumerable.Range(0, 70), 2047, 2048, 2049, 2063, 2064, 4096, 5552, 5553, 20_000];
        foreach (byte[] data in new[] { noise, ones })
        {
            foreach (int length in lengths)
            {
                uint expected = ReferenceAdler32(data.AsSpan(0, length));
                Assert.Equal(expected, ImageIO.Adler32(data.AsSpan(0, length)));

                int split = length / 3;
                Assert.Equal(expected, ImageIO.Adler32(ImageIO.Adler32(data.AsSpan(0, split)), data.AsSpan(split, length - split)));
            }
        }

        Assert.Equal(0x11E60398u, ImageIO.Adler32("Wikipedia"u8));
    }

    private static byte[] Reference(byte filter, byte[] filtered, byte[] prior, int bpp)
    {
        byte[] row = new byte[filtered.Length];
        for (int i = 0; i < row.Length; i++)
        {
            int left = i >= bpp ? row[i - bpp] : 0;
            int upLeft = i >= bpp ? prior[i - bpp] : 0;
            int predicted = filter switch
            {
                1 => left,
                2 => prior[i],
                3 => (left + prior[i]) / 2,
                4 => PngDecoder.Paeth(left, prior[i], upLeft),
                _ => 0,
            };
            row[i] = (byte)(filtered[i] + predicted);
        }

        return row;
    }

    private static uint ReferenceAdler32(ReadOnlySpan<byte> data)
    {
        uint a = 1;
        uint b = 0;
        foreach (byte value in data)
        {
            a = (a + value) % 65521;
            b = (b + a) % 65521;
        }

        return (b << 16) | a;
    }
}
