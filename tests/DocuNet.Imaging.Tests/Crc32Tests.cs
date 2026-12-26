using System.Text;
using DocuNet.Imaging.Internal;
using Xunit;

namespace DocuNet.Imaging.Tests;

public class Crc32Tests
{
    [Theory]
    [InlineData("", 0x00000000u)]
    [InlineData("a", 0xE8B7BE43u)]
    [InlineData("abc", 0x352441C2u)]
    [InlineData("IEND", 0xAE426082u)]
    [InlineData("123456789", 0xCBF43926u)]
    [InlineData("The quick brown fox jumps over the lazy dog", 0x414FA339u)]
    public void Compute_KnownVectors(string text, uint expected) =>
        Assert.Equal(expected, Crc32.Compute(Encoding.ASCII.GetBytes(text)));

    [Fact]
    public void Compute_MatchesBitwiseReference_AtEveryLengthAndAlignment()
    {
        byte[] data = RandomBytes(80);
        for (int offset = 0; offset < 8; offset++)
        {
            for (int length = 0; length <= data.Length - offset; length++)
            {
                ReadOnlySpan<byte> slice = data.AsSpan(offset, length);
                Assert.Equal(TestImages.ReferenceCrc32(slice), Crc32.Compute(slice));
            }
        }
    }

    [Fact]
    public void Append_SplitAnywhere_EqualsOneShot()
    {
        byte[] data = RandomBytes(67);
        uint expected = TestImages.ReferenceCrc32(data);
        for (int split = 0; split <= data.Length; split++)
        {
            Assert.Equal(expected, Crc32.Append(Crc32.Compute(data.AsSpan(0, split)), data.AsSpan(split)));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(13)]
    [InlineData(1000)]
    public void Append_ManyChunks_EqualsOneShot(int chunkSize)
    {
        byte[] data = RandomBytes(10_007);
        uint crc = 0;
        for (int i = 0; i < data.Length; i += chunkSize)
        {
            crc = Crc32.Append(crc, data.AsSpan(i, Math.Min(chunkSize, data.Length - i)));
        }

        Assert.Equal(TestImages.ReferenceCrc32(data), crc);
    }

    private static byte[] RandomBytes(int length)
    {
        byte[] bytes = new byte[length];
        new Random(42).NextBytes(bytes);
        return bytes;
    }
}
