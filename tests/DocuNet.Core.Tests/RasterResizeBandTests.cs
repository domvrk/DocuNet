using System.Buffers;
using System.Collections.Concurrent;
using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

/// <summary>
/// Checks the banded SIMD resize engine byte for byte against a plain two-pass reference that sums in the documented
/// order, for sizes below and above the threading threshold.
/// </summary>
public sealed class RasterResizeBandTests
{
    public static TheoryData<PixelFormat, ResizeFilter> FormatsAndFilters
    {
        get
        {
            var data = new TheoryData<PixelFormat, ResizeFilter>();
            foreach (PixelFormat format in Enum.GetValues<PixelFormat>())
            {
                foreach (ResizeFilter filter in Enum.GetValues<ResizeFilter>().Where(f => f != ResizeFilter.NearestNeighbor))
                {
                    data.Add(format, filter);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(FormatsAndFilters))]
    public void Small_Resizes_Match_The_Reference(PixelFormat format, ResizeFilter filter)
    {
        // Odd ratios, whole ratios (where filters are zero at window edges), upscales, single pixels and extreme shapes.
        (int W, int H, int DstW, int DstH)[] sizes =
        [
            (1, 1, 1, 1), (1, 1, 7, 5), (1, 40, 3, 13), (40, 1, 13, 3), (37, 29, 13, 11), (37, 29, 101, 83), (64, 48, 32, 24),
            (60, 45, 20, 15), (24, 24, 72, 48), (33, 17, 33, 17), (17, 90, 60, 7), (90, 17, 7, 60), (600, 3, 5, 9), (3, 600, 9, 5), (31, 30, 1, 1),
        ];
        for (int i = 0; i < sizes.Length; i++)
        {
            (int w, int h, int dstW, int dstH) = sizes[i];
            AssertMatchesReference(RasterImageRotationTests.CreateRandom(w, h, format, seed: i + 1), dstW, dstH, filter);
        }
    }

    [Theory]
    [MemberData(nameof(FormatsAndFilters))]
    public void Large_Resizes_Match_The_Reference(PixelFormat format, ResizeFilter filter)
    {
        // Both pass orders, and rings of destination sums (downscale) and of source rows (upscale).
        RasterImage source = RasterImageRotationTests.CreateRandom(701, 523, format, seed: 5);
        AssertMatchesReference(source, 350, 261, filter);
        AssertMatchesReference(source, 90, 400, filter);
        AssertMatchesReference(source, 400, 90, filter);
        AssertMatchesReference(RasterImageRotationTests.CreateRandom(120, 90, format, seed: 6), 611, 457, filter);

        // At an odd whole upscale, bicubic and Lanczos windows would not start in order (some taps are exactly zero).
        // These heights put a band edge on such a row with two cores and with most higher counts.
        AssertMatchesReference(RasterImageRotationTests.CreateRandom(150, 205, format, seed: 7), 450, 615, filter);
    }

    [Fact]
    public void Concurrent_Resizes_On_Pool_Threads_All_Match()
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(800, 600, PixelFormat.Rgba32, seed: 9);
        byte[] expected = Reference(source, 400, 300, ResizeFilter.Lanczos3);
        var results = new ConcurrentBag<byte[]>();

        Parallel.For(0, 32, new ParallelOptions { MaxDegreeOfParallelism = 32 }, _ => results.Add(source.Resize(400, 300).ReadOnlyData.ToArray()));

        Assert.Equal(32, results.Count);
        Assert.All(results, result => Assert.True(expected.AsSpan().SequenceEqual(result)));
    }

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(5)]
    [InlineData(1)]
    [InlineData(0)]
    public void ParallelRows_Respects_The_Band_Limit_And_Covers_Every_Row(int maxBands)
    {
        var bands = new ConcurrentBag<(int Start, int End)>();
        ParallelRows.ForRange(1000, 1000, maxBands, (start, end) => bands.Add((start, end)));

        Assert.InRange(bands.Count, 1, Math.Max(1, maxBands));
        int next = 0;
        foreach ((int start, int end) in bands.Order())
        {
            Assert.Equal(next, start);
            Assert.True(end > start);
            next = end;
        }

        Assert.Equal(1000, next);
    }

    [Theory]
    [InlineData(20000, 8200, true, true)]
    [InlineData(20000, 8200, false, true)]
    [InlineData(3000, 9000, true, false)]
    [InlineData(3000, 9000, false, false)]
    public void Band_Limit_Keeps_The_Rented_Buffers_Within_The_Memory_Budget(int srcSize, int dstSize, bool horizontalFirst, bool ringHoldsSums)
    {
        using RasterResizer.Kernel kernel = RasterResizer.Kernel.Build(srcSize, dstSize, ResizeFilter.Lanczos3, 0, dstSize);
        RasterResizer.RowPlan plan = RasterResizer.RowPlan.Create(kernel, kernel, channels: 4, horizontalFirst);
        Assert.Equal(ringHoldsSums, plan.RingHoldsSums);

        // The buffers one band rents, and the size of the arrays the pool hands out for them.
        List<int> requests = [plan.RingLines * plan.LineStride, plan.DecodedStride, plan.OutputStride];
        if (!ringHoldsSums)
        {
            requests.Add(plan.LineStride);
        }

        long requested = requests.Sum(length => (long)length);
        long rented = requests.Sum(ActualRentedLength);
        const long Budget = 64L * 1024 * 1024 / sizeof(double);

        Assert.True(Budget / requested * rented > Budget, "The case must exceed the budget when the pool's rounding is ignored.");
        Assert.InRange(plan.MaxBands * rented, 1, Budget);
        Assert.True((plan.MaxBands + 1) * rented > Budget, "The band limit must not be lower than the budget requires.");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(1024)]
    [InlineData(1025)]
    [InlineData((5 * 1024 * 1024) / sizeof(double))]
    public void RentedLength_Matches_The_Shared_Pool(int length) =>
        Assert.Equal(ActualRentedLength(length), RasterResizer.RentedLength(length));

    [Fact]
    public void RentedLength_Is_Exact_Above_The_Largest_Pooled_Array()
    {
        Assert.Equal(1L << 30, RasterResizer.RentedLength(1 << 30));
        Assert.Equal((1L << 30) + 1, RasterResizer.RentedLength((1 << 30) + 1));
        Assert.Equal(Array.MaxLength, RasterResizer.RentedLength(Array.MaxLength));
    }

    private static long ActualRentedLength(int length)
    {
        double[] array = ArrayPool<double>.Shared.Rent(length);
        try
        {
            return array.Length;
        }
        finally
        {
            ArrayPool<double>.Shared.Return(array);
        }
    }

    private static void AssertMatchesReference(RasterImage source, int dstWidth, int dstHeight, ResizeFilter filter)
    {
        byte[] expected = Reference(source, dstWidth, dstHeight, filter);
        ReadOnlySpan<byte> actual = source.Resize(dstWidth, dstHeight, filter).ReadOnlyData;
        int difference = expected.AsSpan().CommonPrefixLength(actual);
        Assert.True(
            difference == expected.Length && actual.Length == expected.Length,
            $"{source.Format} {filter} {source.Width}x{source.Height} to {dstWidth}x{dstHeight} differs at byte {difference}");
    }

    private static byte[] Reference(RasterImage source, int dstWidth, int dstHeight, ResizeFilter filter)
    {
        PixelFormat format = source.Format;
        int channels = format.GetChannelCount();
        double[] plane = new double[source.Width * source.Height * channels];
        for (int y = 0; y < source.Height; y++)
        {
            for (int x = 0; x < source.Width; x++)
            {
                RasterResizer.DecodePixel(source.GetReadOnlyRowSpan(y), format, x, plane.AsSpan(((y * source.Width) + x) * channels, channels));
            }
        }

        (int Start, double[] Weights)[] columns = Taps(source.Width, dstWidth, filter);
        (int Start, double[] Weights)[] rows = Taps(source.Height, dstHeight, filter);
        double[] output;
        if ((long)MaxTaps(source.Height, dstHeight, filter) * dstWidth <= (long)MaxTaps(source.Width, dstWidth, filter) * dstHeight)
        {
            output = Vertical(Horizontal(plane, source.Width, columns, channels), dstWidth * channels, rows);
        }
        else
        {
            output = Horizontal(Vertical(plane, source.Width * channels, rows), source.Width, columns, channels);
        }

        double norm = filter == ResizeFilter.Box ? (double)source.Width * source.Height : 1.0;
        int stride = format.CalculateStride(dstWidth);
        byte[] result = new byte[format.CalculateBufferSize(dstWidth, dstHeight)];
        for (int y = 0; y < dstHeight; y++)
        {
            for (int x = 0; x < dstWidth; x++)
            {
                RasterResizer.EncodePixel(output.AsSpan(((y * dstWidth) + x) * channels, channels), format, x, result.AsSpan(y * stride, stride), norm);
            }
        }

        return result;
    }

    private static double[] Horizontal(double[] src, int width, (int Start, double[] Weights)[] columns, int channels)
    {
        int height = src.Length / (width * channels);
        double[] dst = new double[columns.Length * height * channels];
        for (int i = 0; i < dst.Length; i++)
        {
            int c = i % channels;
            int x = i / channels % columns.Length;
            int y = i / channels / columns.Length;
            for (int k = 0; k < columns[x].Weights.Length; k++)
            {
                dst[i] += columns[x].Weights[k] * src[(((y * width) + columns[x].Start + k) * channels) + c];
            }
        }

        return dst;
    }

    private static double[] Vertical(double[] src, int rowLength, (int Start, double[] Weights)[] rows)
    {
        double[] dst = new double[rows.Length * rowLength];
        for (int i = 0; i < dst.Length; i++)
        {
            (int start, double[] weights) = rows[i / rowLength];
            for (int k = 0; k < weights.Length; k++)
            {
                dst[i] += weights[k] * src[((start + k) * rowLength) + (i % rowLength)];
            }
        }

        return dst;
    }

    private static double Radius(int srcSize, int dstSize, ResizeFilter filter)
    {
        double scale = (double)srcSize / dstSize;
        return filter == ResizeFilter.Box ? scale / 2 : RasterResizer.FilterSupport(filter) * Math.Max(1.0, scale);
    }

    private static int MaxTaps(int srcSize, int dstSize, ResizeFilter filter) =>
        (int)Math.Min(srcSize, Math.Ceiling(2 * Radius(srcSize, dstSize, filter)) + 3);

    private static (int Start, double[] Weights)[] Taps(int srcSize, int dstSize, ResizeFilter filter)
    {
        var taps = new (int Start, double[] Weights)[dstSize];
        double scale = (double)srcSize / dstSize;
        double radius = Radius(srcSize, dstSize, filter);
        for (int d = 0; d < dstSize; d++)
        {
            double center = (d + 0.5) * scale;
            int low = Math.Max(0, (int)Math.Floor(center - radius));
            int last = Math.Min(srcSize - 1, (int)Math.Ceiling(center + radius));
            double[] weights = new double[last - low + 1];
            double sum = 0;
            for (int j = low; j <= last; j++)
            {
                double weight = filter == ResizeFilter.Box
                    ? Math.Max(0, Math.Min((j + 1L) * dstSize, (d + 1L) * srcSize) - Math.Max((long)j * dstSize, (long)d * srcSize))
                    : RasterResizer.FilterWeight(filter, (j + 0.5 - center) / Math.Max(1.0, scale));
                weights[j - low] = Math.Abs(weight) < 1e-12 ? 0 : weight;
                sum += weights[j - low];
            }

            // Box weights are exact integer overlaps, divided out once when a pixel is written.
            taps[d] = (low, filter == ResizeFilter.Box ? weights : Array.ConvertAll(weights, w => w / sum));
        }

        return taps;
    }
}
