using System.Security.Cryptography;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Webp;
using Xunit;

namespace DocuNet.Imaging.Tests;

/// <summary>The vector routines of the lossy WebP decoder against the scalar ones, and its bit reader against a plain one.</summary>
public class WebpLossySimdTests
{
    private static readonly byte[] Extremes = [0, 1, 2, 126, 127, 128, 129, 253, 254, 255];

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Loop_Filter_Matches_The_Scalar_Filter(bool left, bool top)
    {
        var random = new Random(left ? 1 : 2);
        for (int level = 1; level <= 63; level++)
        {
            foreach (int interior in new[] { 1, 2, (level + 1) / 2, level })
            {
                for (int hev = 0; hev <= 2; hev++)
                {
                    // Noise around one level reaches the filters; its height decides about the limits.
                    int noise = random.Next(1, level + 4);
                    int offset = random.Next(256);
                    var info = new FilterInfo((2 * level) + interior, interior, hev, Inner: random.Next(3) > 0);
                    AssertSameFilter(_ => offset + random.Next(noise), left, top, info);
                    AssertSameFilter(i => offset + (i / 4 % 2 * random.Next(level)) + random.Next(interior + 1), left, top, info);
                    AssertSameFilter(_ => Extremes[random.Next(Extremes.Length)], left, top, info);
                }
            }
        }
    }

    [Theory]
    [InlineData(189, 63, 2)]
    [InlineData(126, 63, 0)]
    [InlineData(30, 10, 1)]
    [InlineData(3, 1, 0)]
    public void Loop_Filter_Matches_For_Every_Step_At_An_Edge(int limit, int interior, int hev)
    {
        // Blocks of 4 pixels with every step between them, and slopes inside that go the other way: as steep as the filter
        // accepts, and steeper. The strongest filter then needs all of its clamping.
        foreach (int slope in new[] { 0, 1, hev, hev + 1, interior / 2, interior - 1, interior, interior + 1 })
        {
            for (int step = -255; step <= 255; step++)
            {
                int start = (255 - step) / 2;
                int side = Math.Sign(step) * slope;
                int[] block = [start + step, start + step - side, start + side, start];
                AssertSameFilter(i => block[i % 4], left: true, top: true, new FilterInfo(limit, interior, hev, Inner: false));
                AssertSameFilter(i => block[i % 4], left: false, top: false, new FilterInfo(limit, interior, hev, Inner: true));
            }
        }
    }

    private static void AssertSameFilter(Func<int, int> sample, bool left, bool top, FilterInfo info)
    {
        // The middle one of 3 x 3 macroblocks, so that a write outside of its reach is seen as well.
        var scalar = new Vp8Frame(48, 48, 48, 24, 3, useVectors: false);
        var vector = new Vp8Frame(48, 48, 48, 24, 3, useVectors: true);
        foreach ((byte[] first, byte[] second) in new[] { (scalar.Y, vector.Y), (scalar.U, vector.U), (scalar.V, vector.V) })
        {
            for (int i = 0; i < first.Length; i++)
            {
                first[i] = second[i] = (byte)Math.Clamp(sample(i), 0, 255);
            }
        }

        Vp8LoopFilter.NormalMacroblock(scalar, (16 * 48) + 16, (8 * 24) + 8, left, top, info);
        Vp8LoopFilter.NormalMacroblock(vector, (16 * 48) + 16, (8 * 24) + 8, left, top, info);

        Assert.True(scalar.Y.AsSpan().SequenceEqual(vector.Y), $"Y differs with {info}");
        Assert.True(scalar.U.AsSpan().SequenceEqual(vector.U), $"U differs with {info}");
        Assert.True(scalar.V.AsSpan().SequenceEqual(vector.V), $"V differs with {info}");
    }

    [Fact]
    public void Inverse_Transform_Matches_The_Scalar_Transform()
    {
        var random = new Random(4);
        short[] extremes = [short.MinValue, short.MinValue + 1, -1, 0, 1, short.MaxValue];
        for (int i = 0; i < 20_000; i++)
        {
            int range = 1 << random.Next(1, 16);
            var coefficients = new short[16];
            for (int k = 0; k < 16; k++)
            {
                coefficients[k] = i % 8 == 0 ? extremes[random.Next(extremes.Length)] : (short)random.Next(-range, range);
            }

            byte[] scalar = RandomBytes(random, 4 * 32);
            byte[] vector = (byte[])scalar.Clone();
            Vp8Predictors.InverseTransformAdd(coefficients, scalar, 0, 32);
            Vp8TransformSimd.InverseTransformAdd(coefficients, vector, 32);
            Assert.Equal(scalar, vector);
        }
    }

    [Fact]
    public void Inverse_Transform_Of_One_Coefficient_Matches_The_Full_Transform()
    {
        var random = new Random(5);
        for (int coefficient = short.MinValue; coefficient <= short.MaxValue; coefficient += Math.Abs(coefficient) < 3000 ? 1 : 97)
        {
            byte[] full = RandomBytes(random, 4 * 32);
            byte[] single = (byte[])full.Clone();
            Vp8Predictors.InverseTransformAdd([(short)coefficient, .. new short[15]], full, 0, 32);
            Vp8Predictors.InverseTransformDcAdd(coefficient, single, 0, 32);
            Assert.Equal(full, single);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Conversion_Matches_The_Scalar_Conversion_At_Every_Width(bool alpha)
    {
        var random = new Random(6);
        for (int width = 1; width <= 70; width++)
        {
            for (int height = 1; height <= 6; height++)
            {
                AssertSameConversion(random, width, height, alpha, (plane, _) => plane.AsSpan().Fill((byte)random.Next(256)));
                AssertSameConversion(random, width, height, alpha, (plane, _) => random.NextBytes(plane));
                AssertSameConversion(random, width, height, alpha, (plane, _) => random.GetItems(Extremes, plane));
            }
        }
    }

    [Fact]
    public void Conversion_Matches_For_Every_Luma_With_Extreme_Chroma()
    {
        foreach (byte u in Extremes)
        {
            foreach (byte v in Extremes)
            {
                AssertSameConversion(new Random(7), 256, 2, alpha: false, (plane, index) =>
                {
                    for (int i = 0; i < plane.Length; i++)
                    {
                        plane[i] = index switch { 0 => (byte)i, 1 => u, _ => v };
                    }
                });
            }
        }
    }

    private static void AssertSameConversion(Random random, int width, int height, bool alpha, Action<byte[], int> fill)
    {
        int mbWidth = (width + 15) / 16;
        var scalar = new Vp8Frame(width, height, mbWidth * 16, mbWidth * 8, (height + 15) / 16, useVectors: false);
        var vector = new Vp8Frame(width, height, mbWidth * 16, mbWidth * 8, (height + 15) / 16, useVectors: true);
        fill(scalar.Y, 0);
        fill(scalar.U, 1);
        fill(scalar.V, 2);
        scalar.Y.CopyTo(vector.Y, 0);
        scalar.U.CopyTo(vector.U, 0);
        scalar.V.CopyTo(vector.V, 0);
        byte[]? alphaPlane = alpha ? RandomBytes(random, width * height) : null;
        int bytes = width * height * (alpha ? 4 : 3);

        byte[] expected = scalar.ToPixels(alphaPlane, new byte[bytes]);
        byte[] actual = vector.ToPixels(alphaPlane, RandomBytes(random, bytes));

        Assert.True(expected.AsSpan().SequenceEqual(actual), $"{width} x {height} differs");
    }

    [Fact]
    public void Bool_Decoder_Matches_A_Plain_One_Up_To_And_Past_The_End()
    {
        var random = new Random(8);
        for (int i = 0; i < 3_000; i++)
        {
            // One in three starts with bytes 0xFF: no encoder writes that, but a damaged file can have it.
            byte[] data = RandomBytes(random, 3 + random.Next(40) + 5);
            int length = random.Next(data.Length - 7);
            data.AsSpan(3, i % 3 == 0 ? random.Next(length + 1) : 0).Fill(0xFF);
            var expected = new PlainBoolDecoder(data.AsSpan(3, length).ToArray());
            var actual = new Vp8BoolDecoder(data, 3, length);
            Assert.Equal(expected.IsOverrun, actual.IsOverrun);
            for (int k = 0; k < 600; k++)
            {
                int probability = random.Next(4) == 0 ? random.Next(3) : random.Next(256);
                Assert.Equal(expected.ReadBool(probability), actual.ReadBool(probability));
                Assert.Equal(expected.IsOverrun, actual.IsOverrun);
            }
        }
    }

    [Theory]
    [InlineData("lossy", "94CC0D9F26DD24C5")]
    [InlineData("lossy-large", "75D4DF7A312D1293")]
    [InlineData("lossy-q100", "EE6516CB2EA3C28E")]
    [InlineData("lossy-1x1", "7AE0B2F5F6E3E532")]
    [InlineData("lossy-exif-xmp", "8A29D4D411DB3C91")]
    public void Files_Decode_The_Same_With_And_Without_Vectors(string name, string damagedHash)
    {
        byte[] webp = File.ReadAllBytes(TestImages.TestDataPath("webp", name + ".webp"));
        int start = webp.AsSpan().IndexOf("VP8 "u8) + 8;
        byte[] expected = Decode(webp, start, useVectors: false)!;
        Assert.Equal(expected, Decode(webp, start, useVectors: true));
        using (Document reference = new Png.PngCodec().Decode(File.OpenRead(TestImages.TestDataPath("webp", name + ".png"))))
        {
            Assert.Equal(reference[0].RenderToRaster().ReadOnlyData.ToArray(), expected);
        }

        // Damaged: larger coefficients, other modes and filters than an encoder writes, or an error. The hash was made with
        // the scalar decoder before the vector routines were added.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var random = new Random(9);
        for (int i = 0; i < 100; i++)
        {
            byte[] damaged = (byte[])webp.Clone();
            for (int k = random.Next(1, 4); k > 0; k--)
            {
                damaged[random.Next(start + Vp8Decoder.HeaderSize, webp.Length)] = (byte)random.Next(256);
            }

            byte[]? pixels = Decode(damaged, start, useVectors: false);
            Assert.Equal(pixels, Decode(damaged, start, useVectors: true));
            hash.AppendData(pixels ?? []);
        }

        Assert.StartsWith(damagedHash, Convert.ToHexString(hash.GetHashAndReset()), StringComparison.Ordinal);
    }

    [Fact]
    public void Large_Frames_Use_Vectors_At_Once()
    {
        Assert.Equal(Vp8Simd.IsSupported, Vp8Simd.ShouldUse(Vp8Simd.WarmUpMacroblocks));
        Assert.Equal(Vp8Simd.IsSupported, Vp8Simd.ShouldUse(1));
    }

    private static byte[]? Decode(byte[] webp, int start, bool useVectors)
    {
        try
        {
            Vp8Frame frame = Vp8Decoder.Decode(webp, start, webp.Length - start, ImageDecodeLimits.Default, CancellationToken.None, useVectors);
            Assert.Equal(useVectors, frame.UseVectors);
            return frame.ToPixels(null, new byte[frame.Width * frame.Height * 3]);
        }
        catch (ImageCodecException)
        {
            return null;
        }
    }

    private static byte[] RandomBytes(Random random, int length)
    {
        byte[] bytes = new byte[length];
        random.NextBytes(bytes);
        return bytes;
    }

    /// <summary>The boolean decoder of RFC 6386 §7.3 with a 32-bit value, two bytes read ahead and one more after every 8 bits.</summary>
    private sealed class PlainBoolDecoder
    {
        private readonly byte[] _data;
        private int _position;
        private uint _value;
        private uint _range = 255;
        private int _bitCount;

        public PlainBoolDecoder(byte[] data)
        {
            _data = data;
            _value = (NextByte() << 8) | NextByte();
        }

        public bool IsOverrun => _position - _data.Length > 1 || (_position - _data.Length == 1 && _bitCount > 0);

        public bool ReadBool(int probability)
        {
            uint split = 1 + (((_range - 1) * (uint)probability) >> 8);
            bool bit = _value >= split << 8;
            _value -= bit ? split << 8 : 0;
            _range = bit ? _range - split : split;
            for (; _range < 128; _range <<= 1)
            {
                _value <<= 1;
                if (++_bitCount == 8)
                {
                    _bitCount = 0;
                    _value |= NextByte();
                }
            }

            return bit;
        }

        private uint NextByte()
        {
            int position = _position++;
            return position < _data.Length ? _data[position] : 0u;
        }
    }
}
