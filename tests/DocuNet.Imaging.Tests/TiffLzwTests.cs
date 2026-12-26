using DocuNet.Imaging.Tiff;
using Xunit;

namespace DocuNet.Imaging.Tests;

/// <summary>Focused unit tests for <see cref="TiffLzw"/> bit-position handling and code reading.</summary>
public sealed class TiffLzwTests
{
    [Fact]
    public void ByteIndexForBit_Handles_Bit_Positions_Above_Int32_MaxValue()
    {
        // 256 MiB = 268,435,456 bytes = 2,147,483,648 bits = (long)int.MaxValue + 1.
        long boundaryBitPos = (long)int.MaxValue + 1;
        Assert.Equal(268_435_456, TiffLzw.ByteIndexForBit(boundaryBitPos));
        Assert.Equal(268_435_456, TiffLzw.ByteIndexForBit(boundaryBitPos + 7));
        Assert.Equal(268_435_457, TiffLzw.ByteIndexForBit(boundaryBitPos + 8));

        long nearArrayMaxBitPos = ((long)Array.MaxLength * 8) - 12;
        Assert.Equal(Array.MaxLength - 2, TiffLzw.ByteIndexForBit(nearArrayMaxBitPos));
    }

    [Theory]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(12)]
    public void ReadCode_Reads_All_Widths_Across_Bit_Offsets_And_Buffer_End(int width)
    {
        int mask = (1 << width) - 1;
        int[] expected = [0, 1, mask, 0x155 & mask, 0x2AA & mask, 256, 257, 511 & mask];

        // Pack expected codes MSB-first into a byte buffer.
        int totalBits = expected.Length * width;
        byte[] packed = new byte[(totalBits + 7) / 8];
        long bitPos = 0;
        foreach (int code in expected)
        {
            for (int bit = width - 1; bit >= 0; bit--)
            {
                if (((code >> bit) & 1) != 0)
                {
                    packed[(int)(bitPos >> 3)] |= (byte)(1 << (7 - (int)(bitPos & 7)));
                }

                bitPos++;
            }
        }

        bitPos = 0;
        foreach (int code in expected)
        {
            Assert.Equal(code, TiffLzw.ReadCode(packed, bitPos, width));
            bitPos += width;
        }
    }

    [Fact]
    public void Encode_And_Decode_RoundTrip_Across_Growing_Code_Widths()
    {
        // Enough distinct 2-byte patterns to grow past 9, 10, 11, and 12 bits and trigger a clear code.
        byte[] source = new byte[12_000];
        var rng = new Random(12345);
        rng.NextBytes(source);

        byte[] encoded = TiffLzw.Encode(source, new TiffLzw.EncodeScratch());
        byte[] decoded = new byte[source.Length];
        int produced = TiffLzw.Decode(encoded, decoded, new TiffLzw.Scratch());

        Assert.Equal(source.Length, produced);
        Assert.Equal(source, decoded);
    }
}
