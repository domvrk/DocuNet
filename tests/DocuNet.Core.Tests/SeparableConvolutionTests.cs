using System.Collections.Concurrent;
using System.Diagnostics.Tracing;
using DocuNet.Core.Imaging;
using Xunit;

namespace DocuNet.Core.Tests;

/// <summary>
/// Bit-exact equivalence of <see cref="RasterFilters.Separable(RasterImage, double[], FilteredRowHandler)"/> (clamp-free vectorized interior, tiled vertical pass,
/// parallel row bands) with a plain scalar separable convolution that folds the weights tap by tap.
/// </summary>
public sealed class SeparableConvolutionTests
{
    public static TheoryData<PixelFormat> AllFormats => new(Enum.GetValues<PixelFormat>());

    [Theory]
    [MemberData(nameof(AllFormats))]
    public void Matches_The_Scalar_Reference_For_Every_Border_Case(PixelFormat format)
    {
        // Widths below, at and just above 2 x radius, and every vector block and tail length of the interior.
        (int Width, int Height)[] sizes = [(1, 1), (1, 40), (40, 1), (2, 3), (6, 7), (7, 6), (13, 12), (14, 30), (31, 5), (67, 19), (130, 9)];
        foreach ((int width, int height) in sizes)
        {
            foreach (double sigma in new[] { 0.3, 0.5, 1.0, 2.0, 7.3, 50.0 })
            {
                AssertMatchesReference(RasterImageRotationTests.CreateRandom(width, height, format, seed: 3), sigma);
            }
        }
    }

    [Fact]
    public void Matches_The_Scalar_Reference_For_Consecutive_Widths()
    {
        foreach (PixelFormat format in new[] { PixelFormat.Rgb24, PixelFormat.Rgba32, PixelFormat.Gray8 })
        {
            for (int width = 1; width <= 90; width++)
            {
                AssertMatchesReference(RasterImageRotationTests.CreateRandom(width, 4, format, seed: width), 1.7);
            }
        }
    }

    [Theory]
    [InlineData(PixelFormat.Rgb24, 600, 520, 3.0)]
    [InlineData(PixelFormat.Rgba32, 600, 520, 3.0)]
    [InlineData(PixelFormat.Gray8, 600, 520, 3.0)]
    [InlineData(PixelFormat.Rgb24, 700, 401, 25.0)]
    [InlineData(PixelFormat.Gray8, 40, 7001, 1.0)] // many short rows
    [InlineData(PixelFormat.Gray8, 40, 7001, 20.0)] // parallel, and narrower than the kernel
    [InlineData(PixelFormat.Gray8, 16400, 16, 4.0)] // the fewest rows that run in parallel
    public void Matches_The_Scalar_Reference_Above_The_Parallel_Threshold(PixelFormat format, int width, int height, double sigma)
    {
        Assert.True((long)width * height >= ParallelRows.PixelThreshold && height >= ParallelRows.MinRows);
        AssertMatchesReference(RasterImageRotationTests.CreateRandom(width, height, format, seed: 9), sigma);
    }

    [Theory]
    [InlineData(PixelFormat.Rgb24)]
    [InlineData(PixelFormat.Rgba32)]
    [InlineData(PixelFormat.Gray8)]
    public void Large_Gaussian_Blur_And_Unsharp_Mask_Match_The_Scalar_Reference(PixelFormat format)
    {
        const double Sigma = 2.0;
        const double Amount = 1.5;
        const int Threshold = 4;
        RasterImage source = RasterImageRotationTests.CreateRandom(640, 480, format, seed: 21);
        double[][] blurred = Reference(source, RasterFilters.GaussianKernel(Sigma));
        int channels = format.GetChannelCount();
        int colors = format.HasAlpha() ? channels - 1 : channels;
        var expectedBlur = new RasterImage(source.Width, source.Height, format);
        var expectedSharp = new RasterImage(source.Width, source.Height, format);
        double[] straight = new double[source.Width * channels];
        for (int y = 0; y < source.Height; y++)
        {
            RasterFilters.EncodeRow(blurred[y], format, expectedBlur.GetRowSpan(y), source.Width);

            RasterFilters.DecodeStraightRow(source, y, straight);
            for (int i = 0; i < straight.Length; i++)
            {
                int c = i % channels;
                if (c >= colors)
                {
                    continue; // alpha is kept
                }

                double alpha = format.HasAlpha() ? blurred[y][i - c + colors] : 255.0;
                double blur = format.HasAlpha() ? blurred[y][i] * 255.0 / alpha : blurred[y][i];
                double difference = alpha > 0 ? straight[i] - blur : 0;
                straight[i] = Math.Abs(difference) >= Threshold ? straight[i] + (Amount * difference) : straight[i];
            }

            RasterFilters.EncodeStraightRow(straight, format, expectedSharp.GetRowSpan(y), source.Width);
        }

        Assert.True(expectedBlur.ReadOnlyData.SequenceEqual(source.GaussianBlur(Sigma).ReadOnlyData));
        Assert.True(expectedSharp.ReadOnlyData.SequenceEqual(source.UnsharpMask(Sigma, Amount, Threshold).ReadOnlyData));
    }

    [Theory]
    [InlineData(PixelFormat.Rgb24, 600, 2400, 3.0, 4)]
    [InlineData(PixelFormat.Rgba64, 700, 2000, 5.0, 3)]
    [InlineData(PixelFormat.Gray8, 9000, 170, 2.0, 2)]
    [InlineData(PixelFormat.Gray8, 50, 300, 4.0, 1)] // sequential
    public void Matches_The_Scalar_Reference_When_The_Ring_Wraps_Repeatedly(PixelFormat format, int width, int height, double sigma, int workers)
    {
        // An explicit worker count, so that the batches do not depend on the machine.
        int radius = RasterFilters.GaussianKernel(sigma).Length / 2;
        SeparablePlan plan = SeparablePlan.Create(width, height, format.GetChannelCount(), radius, workers);
        Assert.Equal(workers, plan.Workers);
        Assert.True(plan.Batches >= 4 && height > 3 * plan.RingRows, $"the ring does not wrap three times: {plan}");

        AssertMatchesReference(RasterImageRotationTests.CreateRandom(width, height, format, seed: 5), sigma, plan);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    [InlineData(256)]
    public void Scratch_Memory_Is_Capped_For_Very_Wide_Images(int processors)
    {
        SeparablePlan plan = SeparablePlan.Create(1_048_576, 128, channels: 1, radius: 3, processors);

        Assert.Equal(7 * 4L << 20, plan.WindowBytes);
        Assert.InRange(plan.ExtraBytes, 1, SeparablePlan.DefaultBudget);

        // The same from the rentals: ring rows of 4 MB; per worker a decoded row, a widened row whose padding doubles its
        // pool bucket, the accumulator, and two rows for the handler.
        long accumulator = 8L * plan.SweepRows;
        Assert.True(((plan.RingRows * 4L) + (plan.Workers * (4 + 16 + accumulator + 16))) << 20 <= plan.WindowBytes + SeparablePlan.DefaultBudget);
    }

    [Fact]
    public void Scratch_Budget_Counts_Pool_Rounding_And_Keeps_Ordinary_Images_Parallel()
    {
        // One sample more than a power of two doubles every buffer.
        SeparablePlan exact = SeparablePlan.Create(65_536, 16, 1, 3, 1);
        SeparablePlan rounded = SeparablePlan.Create(65_537, 16, 1, 3, 1);
        Assert.Equal(2 * exact.WindowBytes, rounded.WindowBytes);

        SeparablePlan photo = SeparablePlan.Create(6000, 4000, 4, 6, 16);
        Assert.Equal((16, 8), (photo.Workers, photo.SweepRows));

        // A row beyond the budget still gets the minimum: one worker, one row at a time.
        SeparablePlan minimum = SeparablePlan.Create(100_000_000, 20, 1, 3, 16);
        Assert.Equal((20, 7, 1, 1), (minimum.Batches, minimum.RingRows, minimum.Workers, minimum.SweepRows));
    }

    [Theory]
    [InlineData(1L << 20)] // one worker
    [InlineData(6L << 20)] // fewer workers than processors
    public void Matches_The_Scalar_Reference_When_The_Budget_Caps_A_Wide_Image(long budget)
    {
        const double Sigma = 1.0;
        RasterImage source = RasterImageRotationTests.CreateRandom(65_536, 32, PixelFormat.Mono1, seed: 13);
        SeparablePlan plan = SeparablePlan.Create(source.Width, source.Height, 1, 3, processors: 16, budget);
        Assert.InRange(plan.Workers, 1, 15);
        Assert.True(plan.Workers == 1 || plan.ExtraBytes <= budget);

        int running = 0;
        int mostRunning = 0;
        object gate = new();
        AssertMatchesReference(source, Sigma, plan);
        RasterFilters.Separable(source, RasterFilters.GaussianKernel(Sigma), plan, (_, _) =>
        {
            lock (gate)
            {
                mostRunning = Math.Max(mostRunning, ++running);
            }

            Thread.SpinWait(20_000);
            lock (gate)
            {
                running--;
            }
        });
        Assert.InRange(mostRunning, 1, plan.Workers);
    }

    [Fact]
    public void Returns_Every_Pooled_Buffer_When_The_Handler_Throws()
    {
        RasterImage source = RasterImageRotationTests.CreateRandom(50, 60, PixelFormat.Rgb24, seed: 2); // sequential
        using var rentals = new PoolRentalListener();

        Assert.Throws<InvalidOperationException>(() => RasterFilters.Separable(
            source,
            RasterFilters.GaussianKernel(2.0),
            (y, _) =>
            {
                if (y == 20)
                {
                    throw new InvalidOperationException();
                }
            }));

        Assert.True(rentals.Rented > 0);
        Assert.Empty(rentals.Outstanding);
    }

    /// <summary>Tracks the array pool rentals of the thread that created it (event callbacks run on the renting thread).</summary>
    private sealed class PoolRentalListener : EventListener
    {
        private readonly int _thread = Environment.CurrentManagedThreadId;

        public HashSet<(object? Pool, object? Buffer)> Outstanding { get; } = [];

        public int Rented { get; private set; }

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == "System.Buffers.ArrayPoolEventSource")
            {
                EnableEvents(eventSource, EventLevel.Verbose);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            // Payload: bufferId, bufferSize, poolId, ...
            if (Environment.CurrentManagedThreadId != _thread || eventData.Payload is not { Count: >= 3 } payload)
            {
                return;
            }

            if (eventData.EventName == "BufferRented")
            {
                Rented++;
                Outstanding.Add((payload[2], payload[0]));
            }
            else if (eventData.EventName == "BufferReturned")
            {
                Outstanding.Remove((payload[2], payload[0]));
            }
        }
    }

    private static void AssertMatchesReference(RasterImage source, double sigma, SeparablePlan? plan = null)
    {
        double[] kernel = RasterFilters.GaussianKernel(sigma);
        double[][] expected = Reference(source, kernel);
        var actual = new ConcurrentDictionary<int, double[]>();
        FilteredRowHandler handler = (y, row) => Assert.True(actual.TryAdd(y, row.ToArray()), $"row {y} delivered twice");
        if (plan is { } explicitPlan)
        {
            RasterFilters.Separable(source, kernel, explicitPlan, handler);
        }
        else
        {
            RasterFilters.Separable(source, kernel, handler);
        }

        Assert.Equal(source.Height, actual.Count);
        for (int y = 0; y < expected.Length; y++)
        {
            Assert.True(
                expected[y].AsSpan().SequenceEqual(actual[y]),
                $"{source.Format} {source.Width} x {source.Height}, sigma {sigma}: row {y} differs");
        }
    }

    /// <summary>The scalar definition: horizontal pass rounded to <c>float</c>, then the vertical pass in <c>double</c>.</summary>
    private static double[][] Reference(RasterImage source, double[] kernel)
    {
        int channels = source.Format.GetChannelCount();
        int rowLength = source.Width * channels;
        double[] prefix = new double[kernel.Length + 1];
        for (int i = 0; i < kernel.Length; i++)
        {
            prefix[i + 1] = prefix[i] + kernel[i];
        }

        float[][] horizontal = new float[source.Height][];
        float[] decoded = new float[rowLength];
        for (int y = 0; y < source.Height; y++)
        {
            RasterFilters.DecodeRow(source, y, decoded);
            horizontal[y] = new float[rowLength];
            for (int i = 0; i < rowLength; i++)
            {
                int c = i % channels;
                horizontal[y][i] = (float)Convolve(i / channels, source.Width, kernel, prefix, j => decoded[(j * channels) + c]);
            }
        }

        double[][] result = new double[source.Height][];
        for (int y = 0; y < source.Height; y++)
        {
            result[y] = new double[rowLength];
            for (int i = 0; i < rowLength; i++)
            {
                result[y][i] = Convolve(y, source.Height, kernel, prefix, j => horizontal[j][i]);
            }
        }

        return result;
    }

    private static double Convolve(int position, int size, double[] kernel, double[] prefix, Func<int, float> sample)
    {
        int radius = kernel.Length / 2;
        double sum = 0;
        for (int j = Math.Max(0, position - radius); j <= Math.Min(size - 1, position + radius); j++)
        {
            double weight = kernel[j - position + radius];
            if (j == 0 && position < radius)
            {
                weight += prefix[radius - position];
            }

            if (j == size - 1 && position + radius > size - 1)
            {
                weight += prefix[kernel.Length] - prefix[size - position + radius];
            }

            sum += weight * sample(j);
        }

        return sum;
    }
}
