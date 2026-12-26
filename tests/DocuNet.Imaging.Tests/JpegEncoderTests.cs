using System.Numerics;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Jpeg;
using Xunit;
using static DocuNet.Imaging.Tests.JpegTestWriter;
using static DocuNet.Imaging.Tests.TestImages;

namespace DocuNet.Imaging.Tests;

/// <summary>
/// The JPEG encoder converts, transforms and codes groups of MCU rows apart, with vectors and on several threads when the
/// image is large. The file must not show any of that.
/// </summary>
public sealed class JpegEncoderTests
{
    /// <summary>Large enough for several threads and several groups of rows; both sizes leave a remainder in an MCU.</summary>
    private const int LargeWidth = 747;
    private const int LargeHeight = 531;

    public static TheoryData<int, int, PixelFormat, JpegChromaSubsampling, int, int> ScanCases()
    {
        var data = new TheoryData<int, int, PixelFormat, JpegChromaSubsampling, int, int>();
        foreach (PixelFormat format in Enum.GetValues<PixelFormat>())
        {
            // No vectors and one thread, vectors and one thread, vectors and several threads.
            data.Add(61, 45, format, JpegChromaSubsampling.Yuv420, 0, 90);
            data.Add(397, 301, format, JpegChromaSubsampling.Yuv422, 7, 75);
            data.Add(LargeWidth, LargeHeight, format, JpegChromaSubsampling.Yuv420, 0, 90);
        }

        foreach (JpegChromaSubsampling subsampling in Enum.GetValues<JpegChromaSubsampling>())
        {
            for (int size = 1; size <= 17; size++)
            {
                data.Add(size, 18 - size, PixelFormat.Rgb24, subsampling, 0, 100);
            }

            data.Add(1, 40, PixelFormat.Rgba32, subsampling, 1, 50);
            data.Add(40, 1, PixelFormat.Rgba32, subsampling, 2, 1);

            // Restart intervals of one MCU, that end within a row, with a row, and only after several groups of rows.
            foreach (int restartInterval in new[] { 1, 13, LargeWidth / 8, 1500, 65535 })
            {
                data.Add(LargeWidth, LargeHeight, PixelFormat.Bgra32, subsampling, restartInterval, 100);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(ScanCases))]
    public void Baseline_Scan_Is_What_The_Formulas_Give(
        int width, int height, PixelFormat format, JpegChromaSubsampling subsampling, int restartInterval, int quality)
    {
        RasterImage image = Noisy(width, height, format);
        byte[] file = Encode(Codec(subsampling, restartInterval), image, new() { Quality = quality });

        (byte _, int start, int end) = Segments(file).Single(s => s.Marker == 0xDA);
        int header = (file[start + 2] << 8) | file[start + 3];
        byte[] expected = ReferenceEncoder.Scan(image, subsampling, restartInterval, quality);
        Assert.True(expected.AsSpan().SequenceEqual(file.AsSpan((start + 2 + header)..end)), "the scan data differs");
    }

    [Theory]
    [InlineData(JpegChromaSubsampling.Yuv420, 0)]
    [InlineData(JpegChromaSubsampling.Yuv422, 1500)]
    [InlineData(JpegChromaSubsampling.Yuv444, 13)]
    public void Large_Progressive_Image_Has_The_Coefficients_Of_The_Baseline_One(JpegChromaSubsampling subsampling, int restartInterval)
    {
        RasterImage image = Noisy(LargeWidth, LargeHeight, PixelFormat.Rgba32);
        byte[] baseline = Encode(Codec(subsampling, restartInterval), image, new() { Quality = 100 });
        byte[] progressive = Encode(Codec(subsampling, restartInterval, progressive: true), image, new() { Quality = 100 });

        AssertSameImage(DecodeSingle(new JpegCodec(), baseline), DecodeSingle(new JpegCodec(), progressive));
    }

    [Fact]
    public void Vector_And_Scalar_Color_Rows_Are_Bit_Identical()
    {
        var random = new Random(1);
        foreach (PixelFormat format in new[] { PixelFormat.Rgb24, PixelFormat.Bgr24, PixelFormat.Rgba32, PixelFormat.Bgra32 })
        {
            for (int width = 1; width <= 70; width++)
            {
                byte[] row = new byte[width * format.GetBytesPerPixel()];
                random.NextBytes(row);
                if (width % 3 == 0)
                {
                    row.AsSpan().Fill(width % 2 == 0 ? (byte)255 : (byte)0);
                }

                foreach (int h in new[] { 1, 2 })
                {
                    byte[] expectedLuma = new byte[width];
                    byte[] luma = new byte[width];
                    float[][] expected = [Sums(), Sums()];
                    float[][] actual = [[.. expected[0]], [.. expected[1]]];

                    JpegSamples.AddColorRow(row, format, h, expectedLuma, expected[0], expected[1], from: 0);
                    int converted = JpegVectorSamples.AddColorRow(row, format, h, luma, actual[0], actual[1]);
                    JpegSamples.AddColorRow(row, format, h, luma, actual[0], actual[1], converted);

                    Assert.InRange(converted, Math.Max(0, width - 15), width);
                    Assert.Equal(expectedLuma, luma);
                    Assert.Equal(expected[0].Select(BitConverter.SingleToInt32Bits), actual[0].Select(BitConverter.SingleToInt32Bits));
                    Assert.Equal(expected[1].Select(BitConverter.SingleToInt32Bits), actual[1].Select(BitConverter.SingleToInt32Bits));

                    // The first row of a box has already been added.
                    float[] Sums() => [.. Enumerable.Range(0, (width + h - 1) / h).Select(_ => random.NextSingle() * 510)];
                }
            }
        }
    }

    [Fact]
    public void Vector_And_Scalar_Block_Loops_Are_Identical()
    {
        var random = new Random(2);
        byte[] samples = new byte[(7 * 11) + 8];
        for (int round = 0; round < 2000; round++)
        {
            random.NextBytes(samples);
            float[] expectedBlock = new float[64];
            float[] block = new float[64];
            JpegSamples.LoadBlock(samples, 11, expectedBlock);
            JpegVectorSamples.LoadBlock(samples, 11, block);
            Assert.Equal(expectedBlock, block);

            float[] sums = [.. Enumerable.Range(0, 1 + (round % 40)).Select(_ => random.Next(0, 1021) * 1f)]; // often half-way cases
            byte[] expectedAverages = new byte[sums.Length];
            byte[] averages = new byte[sums.Length];
            JpegSamples.Average(sums, 4, expectedAverages, 0);
            JpegSamples.Average(sums, 4, averages, JpegVectorSamples.Average(sums, 4, averages));
            Assert.Equal(sums.Select(s => (byte)Math.Clamp(MathF.Round(s / 4), 0, 255)), expectedAverages);
            Assert.Equal(expectedAverages, averages);

            // Halves, and values far beyond the limits of a coefficient.
            float range = round % 2 == 0 ? 40 : 40_000;
            float[] coefficients = [.. Enumerable.Range(0, 64).Select(_ => MathF.Round((random.NextSingle() - 0.5f) * range) / 2)];
            float[] divisors = [.. Enumerable.Range(0, 64).Select(_ => (float)random.Next(1, round % 3 == 0 ? 2 : 256))];
            short[] expectedZigzag = new short[64];
            short[] zigzag = new short[64];
            ulong expectedNonzero = JpegSamples.Quantize(coefficients, divisors, expectedZigzag);
            Assert.Equal(expectedNonzero, JpegVectorSamples.Quantize(coefficients, divisors, zigzag));
            Assert.Equal(expectedZigzag, zigzag);
            for (int k = 0; k < 64; k++)
            {
                int natural = JpegTables.ZigzagToNatural[k];
                int limit = k == 0 ? 2047 : 1023;
                Assert.Equal(Math.Clamp((int)MathF.Round(coefficients[natural] / divisors[natural]), -limit, limit), zigzag[k]);
                Assert.Equal(zigzag[k] != 0, ((expectedNonzero >> k) & 1) != 0);
            }

            foreach (int minimum in new[] { 1, 2, 4, 8 })
            {
                ulong atLeast = JpegVectorSamples.AtLeast(zigzag, minimum);
                Assert.Equal(atLeast, JpegSamples.AtLeast(zigzag, expectedNonzero, minimum));
                Assert.Equal(zigzag.Count(value => Math.Abs((int)value) >= minimum), BitOperations.PopCount(atLeast));
            }
        }
    }

    [Fact]
    public void Bit_Buffer_Keeps_Every_Bit_While_It_Grows()
    {
        var random = new Random(3);
        using var buffer = new JpegBitBuffer();
        for (int round = 0; round < 3; round++)
        {
            buffer.Clear();
            var expected = new List<bool>();
            var ends = new List<int>();
            for (int i = 0; i < 20_000; i++)
            {
                int count = random.Next(0, 33);
                uint bits = (uint)(random.NextInt64() & ((1L << count) - 1));
                buffer.Reserve(4);
                buffer.Write(bits, count);
                for (int bit = count - 1; bit >= 0; bit--)
                {
                    expected.Add(((bits >> bit) & 1) != 0);
                }

                if (i % 700 == 0 || i == 19_999)
                {
                    buffer.EndInterval();
                    ends.Add(expected.Count);
                    while (expected.Count % 8 != 0)
                    {
                        expected.Add(false);
                    }
                }
            }

            Assert.Equal(ends, buffer.IntervalEnds);
            Assert.Equal(expected.Count, buffer.Bytes.Length * 8);
            byte[] bytes = buffer.Bytes.ToArray();
            Assert.True(expected.Select((bit, i) => ((bytes[i / 8] >> (7 - (i % 8))) & 1) != 0 == bit).All(same => same));
        }
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 700)]
    [InlineData(false, 100_000)]
    [InlineData(true, 0)]
    [InlineData(true, 700)]
    [InlineData(true, 100_000)]
    public void Failing_Output_Stops_The_Encoder_With_Its_Own_Exception(bool progressive, int allowed)
    {
        RasterImage image = Noisy(LargeWidth, LargeHeight, PixelFormat.Rgb24);
        byte[] complete = Encode(Codec(progressive: progressive), image);
        var failure = new IOException("disk full");
        using var output = new LimitedStream(allowed, () => throw failure);

        Assert.Same(failure, Assert.Throws<IOException>(
            () => JpegEncoder.Encode(image, output, 90, new JpegEncoderOptions { Progressive = progressive })));
        Assert.Equal(1, output.CallsAfterLimit);
        Assert.True(complete.AsSpan().StartsWith(output.Written.ToArray()));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 100_000)]
    [InlineData(true, 0)]
    [InlineData(true, 100_000)]
    public void Cancelling_Between_Writes_Stops_A_Large_Image(bool progressive, int after)
    {
        RasterImage image = Noisy(LargeWidth, LargeHeight, PixelFormat.Rgb24);
        byte[] complete = Encode(Codec(progressive: progressive), image);
        using var cancellation = new CancellationTokenSource();
        using var output = new LimitedStream(after, cancellation.Cancel);

        // Cancelled while the headers are written, the token is seen by the threads that convert the image.
        Assert.ThrowsAny<OperationCanceledException>(
            () => JpegEncoder.Encode(image, output, 90, new JpegEncoderOptions { Progressive = progressive }, cancellation.Token));
        Assert.True(complete.AsSpan().StartsWith(output.Written.ToArray()));

        // What was already coded is not written to the end, even if the output is written in blocks.
        const int Block = 64 * 1024;
        Assert.True(complete.Length > after + (2 * Block), "the image is too small for this test");
        Assert.InRange(output.Written.Length, after, after + Block);
    }

    [Fact]
    public void Baseline_Encoding_Does_Not_Hold_The_Samples_Of_The_Whole_Image()
    {
        RasterImage image = Smooth(500, 500, PixelFormat.Rgb24); // on the calling thread only
        var options = new JpegEncoderOptions();
        JpegEncoder.Encode(image, Stream.Null, 90, options); // fills the array pool
        long before = GC.GetAllocatedBytesForCurrentThread();

        JpegEncoder.Encode(image, Stream.Null, 90, options);

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 100_000); // the samples alone would be 375,000
    }

    [Fact]
    public void Black_And_White_Image_Keeps_Its_Rgb_Profile()
    {
        // It is written as a color image, so the RGB profile matches.
        byte[] profile = IccTestProfiles.Srgb();
        RasterImage decoded = DecodeSingle(new JpegCodec(), Encode(new JpegCodec(), Pattern(33, 9, PixelFormat.Mono1).WithIccProfile(profile)));
        Assert.Equal(profile, decoded.IccProfile.ToArray());
    }

    private static JpegCodec Codec(
        JpegChromaSubsampling subsampling = JpegChromaSubsampling.Yuv420, int restartInterval = 0, bool progressive = false) =>
        new(encoderOptions: new JpegEncoderOptions
        {
            ChromaSubsampling = subsampling, RestartInterval = restartInterval, Progressive = progressive,
        });

    /// <summary>Flat, smooth and random areas; the alpha of formats that have it is random in some of them.</summary>
    private static RasterImage Noisy(int width, int height, PixelFormat format)
    {
        RasterImage image = Pattern(width, height, format);
        var random = new Random(4);
        for (int y = 0; y < height; y++)
        {
            Span<byte> row = image.GetRowSpan(y);
            switch (y / 24 % 4)
            {
                case 0:
                    random.NextBytes(row);
                    break;
                case 1:
                    random.NextBytes(row[..(row.Length / 3)]);
                    row[(row.Length / 2)..].Fill(255);
                    break;
                case 2:
                    row[(row.Length / 2)..].Clear();
                    break;
            }
        }

        return image;
    }

    /// <summary>Writes the scan of a baseline file in the plainest way: whole planes, one block after another, bit by bit.</summary>
    private static class ReferenceEncoder
    {
        public static byte[] Scan(RasterImage image, JpegChromaSubsampling subsampling, int restartInterval, int quality)
        {
            bool gray = image.Format is PixelFormat.Gray8 or PixelFormat.Gray16 or PixelFormat.GrayAlpha16;
            int h = gray || subsampling == JpegChromaSubsampling.Yuv444 ? 1 : 2;
            int v = !gray && subsampling == JpegChromaSubsampling.Yuv420 ? 2 : 1;
            float[][,] planes = gray ? [GrayPlane(image)] : ColorPlanes(image.ConvertTo(PixelFormat.Rgba32), h, v);
            byte[][] quant =
            [
                JpegTables.ScaleQuantTable(JpegTables.StandardLuminanceQuant, quality),
                JpegTables.ScaleQuantTable(JpegTables.StandardChrominanceQuant, quality),
            ];
            Dictionary<int, string>[] dc =
            [
                Codes(JpegTables.DcLuminanceBits, JpegTables.DcLuminanceValues), Codes(JpegTables.DcChrominanceBits, JpegTables.DcChrominanceValues),
            ];
            Dictionary<int, string>[] ac =
            [
                Codes(JpegTables.AcLuminanceBits, JpegTables.AcLuminanceValues), Codes(JpegTables.AcChrominanceBits, JpegTables.AcChrominanceValues),
            ];

            int mcusX = (image.Width + (8 * h) - 1) / (8 * h);
            int mcusY = (image.Height + (8 * v) - 1) / (8 * v);
            int[] predictors = new int[3];
            var output = new BitWriter();
            for (int n = 0; n < mcusX * mcusY; n++)
            {
                if (restartInterval > 0 && n > 0 && n % restartInterval == 0)
                {
                    output.Restart((n / restartInterval) - 1);
                    Array.Clear(predictors);
                }

                for (int c = 0; c < planes.Length; c++)
                {
                    int table = Math.Min(c, 1);
                    (int bx, int by) = c == 0 ? (h, v) : (1, 1);
                    for (int b = 0; b < bx * by; b++)
                    {
                        int[] zigzag = Block(planes[c], ((n % mcusX * bx) + (b % bx)) * 8, ((n / mcusX * by) + (b / bx)) * 8, quant[table]);
                        output.WriteBlock(zigzag, predictors[c], dc[table], ac[table]);
                        predictors[c] = zigzag[0];
                    }
                }
            }

            return output.Finish();
        }

        private static float[,] GrayPlane(RasterImage image)
        {
            image = image.Format == PixelFormat.Gray16 ? image.ConvertTo(PixelFormat.Gray8) : image;
            int size = image.Format.GetBytesPerPixel();
            float[,] plane = new float[image.Height, image.Width];
            for (int y = 0; y < image.Height; y++)
            {
                ReadOnlySpan<byte> row = image.GetReadOnlyRowSpan(y);
                for (int x = 0; x < image.Width; x++)
                {
                    float alpha = size == 1 ? 1 : row[(x * 2) + 1] / 255f;
                    plane[y, x] = ToSample((row[x * size] * alpha) + (255f * (1 - alpha)));
                }
            }

            return plane;
        }

        private static float[][,] ColorPlanes(RasterImage image, int h, int v)
        {
            float[,] luma = new float[image.Height, image.Width];
            float[,] cb = new float[(image.Height + v - 1) / v, (image.Width + h - 1) / h];
            float[,] cr = new float[cb.GetLength(0), cb.GetLength(1)];
            float[,] counts = new float[cb.GetLength(0), cb.GetLength(1)];
            for (int y = 0; y < image.Height; y++)
            {
                ReadOnlySpan<byte> row = image.GetReadOnlyRowSpan(y);
                for (int x = 0; x < image.Width; x++)
                {
                    float alpha = row[(x * 4) + 3] / 255f;
                    float white = 255f * (1 - alpha);
                    float r = (row[x * 4] * alpha) + white;
                    float g = (row[(x * 4) + 1] * alpha) + white;
                    float b = (row[(x * 4) + 2] * alpha) + white;
                    luma[y, x] = ToSample((0.299f * r) + (0.587f * g) + (0.114f * b));
                    cb[y / v, x / h] += (-0.168736f * r) - (0.331264f * g) + (0.5f * b) + 128f;
                    cr[y / v, x / h] += (0.5f * r) - (0.418688f * g) - (0.081312f * b) + 128f;
                    counts[y / v, x / h]++;
                }
            }

            for (int y = 0; y < cb.GetLength(0); y++)
            {
                for (int x = 0; x < cb.GetLength(1); x++)
                {
                    cb[y, x] = ToSample(cb[y, x] / counts[y, x]);
                    cr[y, x] = ToSample(cr[y, x] / counts[y, x]);
                }
            }

            return [luma, cb, cr];
        }

        private static float ToSample(float value) => Math.Clamp(MathF.Round(value), 0, 255);

        private static int[] Block(float[,] plane, int left, int top, byte[] quant)
        {
            float[] samples = new float[64];
            float[] coefficients = new float[64];
            for (int i = 0; i < 64; i++)
            {
                samples[i] = plane[Math.Min(top + (i / 8), plane.GetLength(0) - 1), Math.Min(left + (i % 8), plane.GetLength(1) - 1)] - 128f;
            }

            JpegDct.Forward(samples, coefficients);
            int[] zigzag = new int[64];
            for (int k = 0; k < 64; k++)
            {
                int natural = JpegTables.ZigzagToNatural[k];
                int limit = k == 0 ? 2047 : 1023;
                zigzag[k] = Math.Clamp((int)MathF.Round(coefficients[natural] / quant[natural]), -limit, limit);
            }

            return zigzag;
        }

        /// <summary>The code of every symbol as a string of zeros and ones.</summary>
        private static Dictionary<int, string> Codes(byte[] bits, byte[] values)
        {
            var codes = new Dictionary<int, string>();
            int code = 0;
            for (int length = 1; length <= 16; length++, code *= 2)
            {
                for (int i = 0; i < bits[length - 1]; i++, code++)
                {
                    codes.Add(values[codes.Count], Convert.ToString(code, 2).PadLeft(length, '0'));
                }
            }

            return codes;
        }

        private sealed class BitWriter
        {
            private readonly List<byte> _bytes = [];
            private int _current = 1; // a one, then the bits of the byte so far

            public void WriteBlock(int[] zigzag, int predictor, Dictionary<int, string> dc, Dictionary<int, string> ac)
            {
                Symbol(dc, 0, zigzag[0] - predictor);
                int last = Array.FindLastIndex(zigzag, value => value != 0);
                int run = 0;
                for (int k = 1; k <= last; k++)
                {
                    if (zigzag[k] == 0)
                    {
                        run++;
                        continue;
                    }

                    for (; run > 15; run -= 16)
                    {
                        Bits(ac[0xF0]);
                    }

                    Symbol(ac, run, zigzag[k]);
                    run = 0;
                }

                if (last < 63)
                {
                    Bits(ac[0x00]);
                }
            }

            public void Restart(int number)
            {
                Pad();
                _bytes.AddRange([0xFF, (byte)(0xD0 + (number % 8))]);
            }

            public byte[] Finish()
            {
                Pad();
                return [.. _bytes];
            }

            private void Symbol(Dictionary<int, string> codes, int run, int value)
            {
                string magnitude = value == 0 ? string.Empty : Convert.ToString(Math.Abs(value), 2);
                Bits(codes[(run << 4) | magnitude.Length]);
                Bits(value > 0 ? magnitude : string.Concat(magnitude.Select(bit => bit == '0' ? '1' : '0')));
            }

            private void Bits(string bits)
            {
                foreach (char bit in bits)
                {
                    _current = (_current * 2) + (bit - '0');
                    if (_current >= 256)
                    {
                        _bytes.Add((byte)_current);
                        if ((byte)_current == 0xFF)
                        {
                            _bytes.Add(0);
                        }

                        _current = 1;
                    }
                }
            }

            private void Pad()
            {
                while (_current != 1)
                {
                    Bits("1");
                }
            }
        }
    }

    /// <summary>Keeps what is written, and calls an action before the first write that goes past a limit.</summary>
    private sealed class LimitedStream(int limit, Action onLimit) : MemoryStream
    {
        public MemoryStream Written { get; } = new();

        public int CallsAfterLimit { get; private set; }

        public override void WriteByte(byte value) => Write([value]);

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (Written.Length + buffer.Length > limit)
            {
                CallsAfterLimit++;
                onLimit();
            }

            Written.Write(buffer);
        }
    }
}
