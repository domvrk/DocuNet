using DocuNet.Core.Codecs;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Tiff;
using Xunit;
using static DocuNet.Imaging.Tests.TestImages;

namespace DocuNet.Imaging.Tests;

/// <summary>
/// The TIFF decoder converts common layouts a row at a time and the rest pixel by pixel. Every layout is checked here
/// against a reference that works from the samples themselves, at widths around the byte boundaries.
/// </summary>
public sealed class TiffRowConversionTests
{
    private const ushort Short = 3;
    private const ushort Long = 4;
    private const int Height = 5;
    private const int WhiteIsZero = 0;
    private const int BlackIsZero = 1;
    private const int Rgb = 2;
    private const int Palette = 3;

    private readonly TiffCodec _codec = new();

    /// <summary>Photometric interpretation, bits per sample, and the kinds of the extra samples (0 unspecified, 1 premultiplied, 2 straight alpha).</summary>
    public static TheoryData<int, int, int[]> Layouts => new()
    {
        // Converted a row at a time.
        { WhiteIsZero, 1, [] }, { BlackIsZero, 1, [] },
        { WhiteIsZero, 2, [] }, { BlackIsZero, 2, [] },
        { WhiteIsZero, 4, [] }, { BlackIsZero, 4, [] },
        { WhiteIsZero, 8, [] }, { BlackIsZero, 8, [] },
        { WhiteIsZero, 16, [] }, { BlackIsZero, 16, [] },
        { Palette, 8, [] },
        { Rgb, 8, [] }, { Rgb, 16, [] },
        { Rgb, 8, [0] }, { Rgb, 16, [0] },
        { Rgb, 8, [2] }, { Rgb, 16, [2] },
        { Rgb, 8, [0, 2] }, { Rgb, 16, [0, 2] },

        // Converted pixel by pixel.
        { WhiteIsZero, 1, [0] }, { BlackIsZero, 1, [2] },
        { WhiteIsZero, 8, [0] }, { BlackIsZero, 8, [2] }, { WhiteIsZero, 16, [2] },
        { Palette, 1, [] }, { Palette, 2, [] }, { Palette, 4, [] }, { Palette, 8, [0] },
        { Rgb, 1, [] }, { Rgb, 4, [] }, { Rgb, 4, [2] },
        { Rgb, 8, [1] }, { Rgb, 16, [1] },
    };

    [Theory]
    [MemberData(nameof(Layouts))]
    public void Every_Layout_Decodes_To_The_Reference_Pixels(int photometric, int bits, int[] extraSamples)
    {
        int samplesPerPixel = (photometric == Rgb ? 3 : 1) + extraSamples.Length;
        var random = new Random((photometric * 100) + bits);
        uint[] colorMap = [.. Enumerable.Range(0, 3 << bits).Select(_ => (uint)random.Next(65536))];
        for (int width = 1; width <= 17; width++)
        {
            int[] samples = [.. Enumerable.Range(0, width * Height * samplesPerPixel).Select(_ => random.Next(1 << bits))];
            foreach (bool planar in samplesPerPixel > 1 ? new[] { false, true } : [false])
            {
                foreach (bool bigEndian in new[] { false, true })
                {
                    foreach (bool lsbFirst in new[] { false, true })
                    {
                        TiffTestPage page = Page(width, photometric, bits, extraSamples, Pack(samples, width, samplesPerPixel, bits, planar, bigEndian, lsbFirst))
                            .Field(284, Short, planar ? 2u : 1u)
                            .Field(266, Short, lsbFirst ? 2u : 1u);
                        if (photometric == Palette)
                        {
                            page.Field(320, Short, colorMap);
                        }

                        RasterImage image = DecodeSingle(_codec, TiffTestWriter.Write(bigEndian, page));

                        string where = $"width {width}, planar {planar}, big-endian {bigEndian}, LSB first {lsbFirst}";
                        AssertPixels(image, samples, photometric, bits, extraSamples, colorMap, where);
                    }
                }
            }
        }
    }

    [Theory]
    [InlineData(WhiteIsZero)]
    [InlineData(BlackIsZero)]
    public void Bilevel_Padding_Bits_Are_Cleared(int photometric)
    {
        for (int width = 1; width <= 17; width++)
        {
            int rowBytes = (width + 7) / 8;
            foreach (byte fill in new byte[] { 0x00, 0xFF })
            {
                byte[] strip = new byte[rowBytes * Height];
                Array.Fill(strip, fill);

                RasterImage image = DecodeSingle(_codec, TiffTestWriter.Write(false, Page(width, photometric, 1, [], [strip])));

                bool white = (fill != 0) == (photometric == BlackIsZero);
                for (int y = 0; y < Height; y++)
                {
                    ReadOnlySpan<byte> row = image.GetReadOnlyRowSpan(y);
                    int setBits = 0;
                    foreach (byte b in row)
                    {
                        setBits += int.PopCount(b);
                    }

                    Assert.Equal(white ? width : 0, setBits);
                }
            }
        }
    }

    [Fact]
    public void A_ColorMap_With_8_Bit_Values_Keeps_Only_The_High_Bytes()
    {
        uint[] colorMap = [.. Enumerable.Range(0, 768).Select(i => (uint)(i % 256))];
        TiffTestPage page = Page(3, Palette, 8, [], [[.. Enumerable.Repeat((byte)200, 3 * Height)]]).Field(320, Short, colorMap);

        RasterImage image = DecodeSingle(_codec, TiffTestWriter.Write(false, page));

        Assert.All(image.ReadOnlyData.ToArray(), b => Assert.Equal(0, b));
    }

    [Fact]
    public void A_Short_ColorMap_Is_Rejected()
    {
        TiffTestPage page = Page(3, Palette, 8, [], [new byte[3 * Height]]).Field(320, Short, new uint[767]);

        var ex = Assert.Throws<ImageCodecException>(() => DecodeSingle(_codec, TiffTestWriter.Write(false, page)));

        Assert.Contains("768", ex.Message);
    }

    private static TiffTestPage Page(int width, int photometric, int bits, int[] extraSamples, byte[][] strips)
    {
        int samplesPerPixel = (photometric == Rgb ? 3 : 1) + extraSamples.Length;
        TiffTestPage page = new TiffTestPage { Strips = strips }
            .Field(256, Long, (uint)width).Field(257, Long, Height)
            .Field(258, Short, [.. Enumerable.Repeat((uint)bits, samplesPerPixel)])
            .Field(259, Short, 1).Field(262, Short, (uint)photometric).Field(277, Short, (uint)samplesPerPixel);
        return extraSamples.Length == 0 ? page : page.Field(338, Short, [.. extraSamples.Select(kind => (uint)kind)]);
    }

    /// <summary>Packs pixel-interleaved samples into one strip per plane, with every padding bit set.</summary>
    private static byte[][] Pack(int[] samples, int width, int samplesPerPixel, int bits, bool planar, bool bigEndian, bool lsbFirst)
    {
        int perRow = planar ? width : width * samplesPerPixel;
        int rowBytes = ((perRow * bits) + 7) / 8;
        byte[][] planes = new byte[planar ? samplesPerPixel : 1][];
        for (int p = 0; p < planes.Length; p++)
        {
            byte[] strip = new byte[rowBytes * Height];
            Array.Fill(strip, (byte)0xFF);
            for (int i = 0; i < perRow * Height; i++)
            {
                int sample = planar ? samples[(i * samplesPerPixel) + p] : samples[i];
                for (int bit = 0; bit < bits; bit++)
                {
                    if ((sample >> (bits - 1 - bit) & 1) == 0)
                    {
                        int position = (i % perRow * bits) + bit;
                        int at = (i / perRow * rowBytes) + (position >> 3);
                        at ^= bits == 16 && !bigEndian ? 1 : 0;
                        int mask = lsbFirst ? 1 << (position & 7) : 0x80 >> (position & 7);
                        strip[at] &= (byte)~mask;
                    }
                }
            }

            planes[p] = strip;
        }

        return planes;
    }

    private static void AssertPixels(RasterImage image, int[] samples, int photometric, int bits, int[] extraSamples, uint[] colorMap, string where)
    {
        int colors = photometric == Rgb ? 3 : 1;
        int samplesPerPixel = colors + extraSamples.Length;
        int alphaExtra = photometric == Palette ? -1 : Array.FindIndex(extraSamples, kind => kind != 0);
        int max = (1 << bits) - 1;
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < image.Width; x++)
            {
                ReadOnlySpan<int> pixel = samples.AsSpan(((y * image.Width) + x) * samplesPerPixel, samplesPerPixel);
                int alpha = alphaExtra < 0 ? max : pixel[colors + alphaExtra];
                bool premultiplied = alphaExtra >= 0 && extraSamples[alphaExtra] == 1;
                byte To8Bit(long value) => (byte)(bits == 16 ? value >> 8 : value * 255 / max);
                byte Color(int value) =>
                    To8Bit(premultiplied && alpha > 0 ? Math.Min(max, (((long)value * max) + (alpha / 2)) / alpha) : value);

                RgbaColor expected;
                if (photometric == Palette)
                {
                    int entries = 1 << bits;
                    expected = new RgbaColor(
                        (byte)(colorMap[pixel[0]] >> 8), (byte)(colorMap[entries + pixel[0]] >> 8), (byte)(colorMap[(2 * entries) + pixel[0]] >> 8));
                }
                else if (photometric == Rgb)
                {
                    expected = new RgbaColor(Color(pixel[0]), Color(pixel[1]), Color(pixel[2]), To8Bit(alpha));
                }
                else
                {
                    byte gray = Color(photometric == WhiteIsZero ? max - pixel[0] : pixel[0]);
                    expected = new RgbaColor(gray, gray, gray, To8Bit(alpha));
                }

                RgbaColor actual = image.GetPixel(x, y);
                Assert.True(expected == actual, $"({x}, {y}): expected {expected}, found {actual} ({where})");
            }
        }
    }
}
