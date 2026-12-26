using System.Buffers;
using System.Buffers.Binary;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Internal;
using DocuNet.Pdf.Filters;
using DocuNet.Pdf.Objects;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;
using static DocuNet.Pdf.Tests.TestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>Adler-32 verification and output sizing of <see cref="FlateDecodeFilter"/> and <see cref="PdfOutputBuffer"/>.</summary>
public sealed class FlateOutputTests
{
    private const int Budget = 8 * 1024 * 1024;

    /// <summary>Unknown (0), exact, too small, too large and impossibly large size hints for 3,000,000 bytes.</summary>
    public static TheoryData<long> SizeHints => [0, 3_000_000, 1, 2_999_999, 3_000_001, 5_000_000, long.MaxValue];

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(5551)]
    [InlineData(5552)]
    [InlineData(5553)]
    [InlineData(11104)]
    [InlineData(11105)]
    [InlineData(1_000_003)]
    public void Adler32_Matches_The_Byte_Wise_Definition(int length)
    {
        byte[] max = new byte[length];
        Array.Fill(max, (byte)0xFF); // the largest sums, which overflow first if a block is too long

        Assert.Equal(ReferenceAdler32(max), ImageIO.Adler32(max));
        Assert.Equal(ReferenceAdler32(new byte[length]), ImageIO.Adler32(new byte[length]));
        Assert.Equal(ReferenceAdler32(Noise(length)), ImageIO.Adler32(Noise(length)));
    }

    [Fact]
    public void Adler32_Matches_Known_Values()
    {
        Assert.Equal(1u, ImageIO.Adler32([]));
        Assert.Equal(0x11E60398u, ImageIO.Adler32("Wikipedia"u8));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5552)]
    [InlineData(5553)]
    [InlineData(300_000)]
    public void Strict_Decoding_Verifies_The_Checksum(int length)
    {
        byte[] plain = Noise(length);
        byte[] compressed = ZlibCompress(plain);
        var strict = new PdfFilterContext(Budget, strict: true);
        Assert.Equal(ReferenceAdler32(plain), BinaryPrimitives.ReadUInt32BigEndian(compressed.AsSpan(compressed.Length - 4)));
        Assert.Equal(plain, FlateDecodeFilter.Inflate(compressed, strict));
        Assert.Equal(plain, FlateDecodeFilter.Inflate((byte[])[.. compressed, (byte)'\r', (byte)'\n'], strict));

        byte[] damaged = [.. compressed];
        damaged[^1] ^= 1;
        Assert.Throws<PdfFilterException>(() => FlateDecodeFilter.Inflate(damaged, strict));

        var meter = new PdfDecodeMeter(long.MaxValue);
        Assert.Equal(plain, FlateDecodeFilter.Inflate(damaged, new PdfFilterContext(Budget, strict: true) { TolerateChecksum = true, Meter = meter }));
        Assert.True(meter.ChecksumMismatchFound);
    }

    [Theory]
    [MemberData(nameof(SizeHints))]
    public void Any_Size_Hint_Gives_The_Same_Output(long hint)
    {
        byte[] plain = Noise(3_000_000);
        byte[] zlib = ZlibCompress(plain);
        var lenient = new PdfFilterContext(Budget) { ExpectedDecodedBytes = hint };
        var strict = new PdfFilterContext(Budget, strict: true) { ExpectedDecodedBytes = hint };

        Assert.Equal(plain, FlateDecodeFilter.Inflate(zlib, lenient));
        Assert.Equal(plain, FlateDecodeFilter.Inflate(RawDeflate(plain), lenient));
        Assert.Equal(plain, FlateDecodeFilter.Inflate(zlib, strict));
        Assert.Equal(plain, FlateDecodeFilter.Inflate(zlib, strict with { TolerateChecksum = true }));
    }

    [Theory]
    [MemberData(nameof(SizeHints))]
    public void Truncated_Data_Is_Recovered_Leniently_And_Rejected_Strictly(long hint)
    {
        byte[] plain = Noise(3_000_000);
        byte[] zlib = ZlibCompress(plain);
        byte[] truncated = zlib[..(zlib.Length / 2)];
        var lenient = new PdfFilterContext(Budget) { ExpectedDecodedBytes = hint };
        var strict = new PdfFilterContext(Budget, strict: true) { ExpectedDecodedBytes = hint };

        byte[] recovered = FlateDecodeFilter.Inflate(truncated, lenient);
        Assert.InRange(recovered.Length, plain.Length / 3, plain.Length - 1);
        Assert.True(plain.AsSpan(0, recovered.Length).SequenceEqual(recovered));
        Assert.Throws<PdfFilterException>(() => FlateDecodeFilter.Inflate(truncated, strict));
        Assert.Throws<PdfFilterException>(() => FlateDecodeFilter.Inflate(truncated, strict with { TolerateChecksum = true }));
    }

    [Theory]
    [MemberData(nameof(SizeHints))]
    public void The_Budget_Is_Exact_Whatever_The_Size_Hint(long hint)
    {
        byte[] plain = Noise(3_000_000);
        byte[] zlib = ZlibCompress(plain);
        foreach (bool strict in new[] { false, true })
        {
            Assert.Equal(plain, FlateDecodeFilter.Inflate(zlib, new PdfFilterContext(plain.Length, strict) { ExpectedDecodedBytes = hint }));
            PdfFilterException ex = Assert.Throws<PdfFilterException>(
                () => FlateDecodeFilter.Inflate(zlib, new PdfFilterContext(plain.Length - 1, strict) { ExpectedDecodedBytes = hint }));
            Assert.True(ex.IsLimitExceeded);

            // The shared meter stops the decode as well.
            var metered = new PdfFilterContext(Budget, strict) { ExpectedDecodedBytes = hint, Meter = new PdfDecodeMeter(plain.Length - 1) };
            Assert.True(Assert.Throws<PdfFilterException>(() => FlateDecodeFilter.Inflate(zlib, metered)).IsLimitExceeded);
        }
    }

    [Fact]
    public void Output_Allocations_Stay_Near_The_Decoded_Size()
    {
        byte[] plain = Noise(4_000_000);
        byte[] zlib = ZlibCompress(plain);

        long known = AllocatedBy(() => FlateDecodeFilter.Inflate(zlib, new PdfFilterContext(Budget) { ExpectedDecodedBytes = plain.Length }));
        Assert.InRange(known, plain.Length, plain.Length + 200_000);

        // Unknown size: the result plus, when the pool is empty, segments of the same total size.
        long unknown = AllocatedBy(() => FlateDecodeFilter.Inflate(zlib, new PdfFilterContext(Budget)));
        Assert.InRange(unknown, plain.Length, (plain.Length * 2L) + (2 * 1024 * 1024));
    }

    [Fact]
    public void A_Size_The_Input_Cannot_Inflate_To_Is_Not_Allocated()
    {
        byte[] zlib = ZlibCompress(new byte[100]);
        var context = new PdfFilterContext(int.MaxValue) { ExpectedDecodedBytes = 1_000_000_000 };
        Assert.InRange(AllocatedBy(() => FlateDecodeFilter.Inflate(zlib, context)), 0, 1_000_000);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void A_Huge_Size_Hint_For_A_Small_Stream_Is_Not_Allocated_Up_Front(bool strict, bool tolerateChecksum)
    {
        // The hint is within what deflate could reach in theory (1032:1), but far from what this stream holds.
        byte[] plain = Noise(200_000);
        byte[] zlib = ZlibCompress(plain);
        long hint = zlib.Length * 1000L;
        Assert.True(hint > 80_000_000);
        var context = new PdfFilterContext(int.MaxValue, strict) { TolerateChecksum = tolerateChecksum, ExpectedDecodedBytes = hint };

        byte[] result = [];
        long allocated = AllocatedBy(() => result = FlateDecodeFilter.Inflate(zlib, context));
        Assert.Equal(plain, result);
        Assert.InRange(allocated, plain.Length, 3_000_000);
    }

    [Fact]
    public void A_Realistic_Size_Hint_For_Well_Compressible_Data_Is_Allocated_Exactly()
    {
        // Like a scanned page: mostly blank, about 20:1.
        byte[] plain = new byte[17_000_000];
        Noise(1_500_000).CopyTo(plain, 0);
        byte[] zlib = ZlibCompress(plain);
        Assert.InRange(plain.Length / zlib.Length, 15, 30);

        var context = new PdfFilterContext(int.MaxValue) { ExpectedDecodedBytes = plain.Length };
        Assert.InRange(AllocatedBy(() => FlateDecodeFilter.Inflate(zlib, context)), plain.Length, plain.Length + 200_000);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(100, 0)]
    [InlineData(1000, 0)]
    [InlineData(4096, 0)]
    [InlineData(70_000, 0)]
    [InlineData(1_500_000, 0)]
    [InlineData(1_500_000, 1_400_000)] // outgrows its known size
    public void Pooled_Segments_Are_Never_Larger_Than_The_Remaining_Budget(int budget, int knownLength)
    {
        const int smallestPooledArray = 16;
        var pool = new RecordingPool();
        byte[] data = Noise(budget);
        using (var output = new PdfOutputBuffer(new PdfFilterContext(budget), "Test", estimatedLength: long.MaxValue, knownLength, pool))
        {
            int capacity = knownLength;
            for (int i = 0; i < data.Length; i += 100)
            {
                output.Add(data.AsSpan(i, Math.Min(100, data.Length - i)));
            }

            // Every segment is filled before the next is rented, so the capacity so far is the output at that time.
            foreach (int rented in pool.Rented)
            {
                Assert.InRange(rented, 1, Math.Max(budget - capacity, smallestPooledArray));
                capacity += rented;
            }

            Assert.NotEmpty(pool.Rented);
            Assert.Equal(data, output.ToArray());
            Assert.True(Assert.Throws<PdfFilterException>(() => output.Add(0)).IsLimitExceeded);
        }

        Assert.Equal(pool.Rented.Count, pool.ReturnedCount);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1_500_000, 0)]
    [InlineData(1_500_000, 700_001)]
    [InlineData(1_500_000, 1_500_000)]
    [InlineData(1_500_000, 2_000_000)]
    public void The_Output_Buffer_Joins_Mixed_Writes_Across_Segments(int length, int knownLength)
    {
        var expected = new List<byte>();
        using var output = new PdfOutputBuffer(new PdfFilterContext(length + 1), "Test", estimatedLength: 1, knownLength);
        byte[] noise = Noise(5000);
        int i = 0;
        while (expected.Count < length)
        {
            int count = Math.Min(i * 37 % noise.Length, length - expected.Count);
            switch (i % 3)
            {
                case 0:
                    output.Add(noise.AsSpan(0, count));
                    expected.AddRange(noise.AsSpan(0, count));
                    break;
                case 1:
                    output.AddRepeated((byte)i, count);
                    expected.AddRange(Enumerable.Repeat((byte)i, count));
                    break;
                default:
                    output.Add((byte)i);
                    expected.Add((byte)i);
                    break;
            }

            i++;
        }

        Assert.Equal(expected.Count, output.Count);
        Assert.Equal(expected.ToArray(), output.ToArray());

        output.Add(7); // exactly fills the budget
        Assert.True(Assert.Throws<PdfFilterException>(() => output.Add(8)).IsLimitExceeded);
        Assert.Equal(length + 1, output.Count);
    }

    [Theory]
    [InlineData(null, 600)]
    [InlineData("<< /Predictor 1 /Columns 30 >>", 600)]
    [InlineData("<< /Predictor 2 /Columns 30 >>", 600)]
    [InlineData("<< /Predictor 15 /Columns 30 >>", 620)]
    [InlineData("<< /Predictor 12 /Colors 3 /Columns 10 >>", 620)]
    [InlineData("<< /Predictor 12 /BitsPerComponent 1 /Columns 233 >>", 620)]
    [InlineData("<< /Predictor 12 /Columns 0 >>", 0)]
    [InlineData("<< /Predictor 12 /Colors 9999 >>", 0)]
    [InlineData("<< /Predictor 12 /BitsPerComponent -8 >>", 0)]
    public void Predicted_Data_Size_Counts_The_Row_Tags(string? parms, long expected)
    {
        PdfDictionary? dictionary = parms is null ? null : Assert.IsType<PdfDictionary>(Parse(parms));
        Assert.Equal(expected, PdfPredictor.GetEncodedLength(600, dictionary));
    }

    [Fact]
    public void Images_With_And_Without_A_Predictor_Decode_To_Their_Samples()
    {
        const int width = 700;
        const int height = 500;
        byte[] samples = Noise(width * height * 3);
        byte[] tagged = new byte[samples.Length + height]; // every row has the filter type None
        for (int y = 0; y < height; y++)
        {
            samples.AsSpan(y * width * 3, width * 3).CopyTo(tagged.AsSpan((y * ((width * 3) + 1)) + 1));
        }

        List<(string Key, PdfObject Value)> header = [.. ImageHeader(width, height, N("DeviceRGB"), 8), ("Filter", N("FlateDecode"))];
        Assert.Equal(samples, Extract(header, ZlibCompress(samples)).ReadOnlyData.ToArray());

        // Trailing slack after the samples (a stray end of line) outgrows the expected size and is ignored.
        Assert.Equal(samples, Extract(header, ZlibCompress([.. samples, (byte)'\n'])).ReadOnlyData.ToArray());

        header.Add(("DecodeParms", D(("Predictor", I(15)), ("Colors", I(3)), ("Columns", I(width)))));
        RasterImage predicted = Extract(header, ZlibCompress(tagged));
        Assert.Equal(samples, predicted.ReadOnlyData.ToArray());
    }

    private static long AllocatedBy(Func<byte[]> decode)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        byte[] result = decode();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        GC.KeepAlive(result);
        return allocated;
    }

    /// <summary>Compressible (about 2:1) pseudo-random data.</summary>
    private static byte[] Noise(int length)
    {
        var random = new Random(length);
        byte[] data = new byte[length];
        for (int i = 0; i < length; i++)
        {
            data[i] = (byte)(random.Next(16) + (i >> 12));
        }

        return data;
    }

    /// <summary>A pool that notes the size of every array it hands out.</summary>
    private sealed class RecordingPool : ArrayPool<byte>
    {
        public List<int> Rented { get; } = [];

        public int ReturnedCount { get; private set; }

        public override byte[] Rent(int minimumLength)
        {
            byte[] array = Shared.Rent(minimumLength);
            Rented.Add(array.Length);
            return array;
        }

        public override void Return(byte[] array, bool clearArray = false)
        {
            ReturnedCount++;
            Shared.Return(array, clearArray);
        }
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
