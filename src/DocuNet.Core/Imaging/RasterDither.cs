using System.Runtime.CompilerServices;

namespace DocuNet.Core.Imaging;

/// <summary>Error-diffusion and ordered dithering to <see cref="PixelFormat.Mono1"/>.</summary>
internal static partial class RasterDither
{
    /// <summary>The columns that a kernel reaches to each side.</summary>
    private const int Margin = 2;

    /// <summary>Converts <paramref name="source"/> to packed <see cref="PixelFormat.Mono1"/> pixels with <paramref name="mode"/> (not <see cref="DitherMode.None"/>).</summary>
    public static byte[] Dither(RasterImage source, DitherMode mode, byte threshold) => mode switch
    {
        DitherMode.Bayer4x4 => Ordered(source, threshold, BayerMatrix(2)),
        DitherMode.Bayer8x8 => Ordered(source, threshold, BayerMatrix(3)),
        _ => ErrorDiffusion(source, threshold, DiffusionKernel.For(mode)),
    };

    /// <summary>Converts with Floyd–Steinberg error diffusion; see <see cref="ErrorDiffusion"/>.</summary>
    public static byte[] FloydSteinberg(RasterImage source, byte threshold) =>
        ErrorDiffusion(source, threshold, DiffusionKernel.For(DitherMode.FloydSteinberg));

    /// <summary>
    /// Converts <paramref name="source"/> to packed <see cref="PixelFormat.Mono1"/> pixels with error diffusion and returns
    /// the new buffer (zero padding bits). Each row is first reduced to BT.601 gray luminance (as
    /// <see cref="RasterImage.ConvertTo(PixelFormat, byte)"/> does); a pixel whose luminance plus the diffused error is at
    /// least <paramref name="threshold"/> becomes white, and its error is spread to unprocessed neighbors (scanning each
    /// row left to right). Solid white has no error and stays white for every threshold; solid black stays black for any
    /// positive threshold.
    /// </summary>
    public static byte[] ErrorDiffusion(RasterImage source, byte threshold, DiffusionKernel kernel)
    {
        if (UseVectors(source.Width, source.Height))
        {
            return DiffuseInBands(source, threshold, kernel);
        }

        int width = source.Width;
        int stride = PixelFormat.Mono1.CalculateStride(width);
        byte[] destination = new byte[PixelFormat.Mono1.CalculateBufferSize(width, source.Height)];
        byte[] gray = new byte[width];

        // The errors of the current row and of the two above it, with zeros on both sides.
        float[] current = new float[width + (2 * Margin)];
        float[] above = new float[current.Length];
        float[] twoAbove = new float[current.Length];
        for (int y = 0; y < source.Height; y++)
        {
            ReadGrayRow(source, y, gray, threshold);

            DiffuseRow(gray, twoAbove, above, current, destination.AsSpan(y * stride, stride), threshold, kernel);
            (twoAbove, above, current) = (above, current, twoAbove);
        }

        return destination;
    }

    /// <summary>
    /// Dithers one row. Instead of passing on its error, a pixel collects the errors that reach it, always in the order in
    /// which the pixels were dithered: from two rows above, the row above and the same row, each from left to right.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void DiffuseRow(
        ReadOnlySpan<byte> gray, ReadOnlySpan<float> twoAbove, ReadOnlySpan<float> above, Span<float> current, Span<byte> destination, byte threshold, DiffusionKernel kernel)
    {
        float twoAboveWeight0 = kernel.WeightFrom(-2, -2);
        float twoAboveWeight1 = kernel.WeightFrom(-1, -2);
        float twoAboveWeight2 = kernel.WeightFrom(0, -2);
        float twoAboveWeight3 = kernel.WeightFrom(1, -2);
        float twoAboveWeight4 = kernel.WeightFrom(2, -2);
        float aboveWeight0 = kernel.WeightFrom(-2, -1);
        float aboveWeight1 = kernel.WeightFrom(-1, -1);
        float aboveWeight2 = kernel.WeightFrom(0, -1);
        float aboveWeight3 = kernel.WeightFrom(1, -1);
        float aboveWeight4 = kernel.WeightFrom(2, -1);
        float weight0 = kernel.WeightFrom(-2, 0);
        float weight1 = kernel.WeightFrom(-1, 0);
        bool isSmall = kernel.IsSmall;
        float limit = threshold;
        float error1 = 0f;
        float error2 = 0f;
        for (int x = 0; x < gray.Length; x++)
        {
            ReadOnlySpan<float> row1 = above.Slice(x, 5);
            float incoming;
            if (isSmall)
            {
                incoming = (row1[1] * aboveWeight1) + (row1[2] * aboveWeight2) + (row1[3] * aboveWeight3);
            }
            else
            {
                ReadOnlySpan<float> row2 = twoAbove.Slice(x, 5);
                incoming = (row2[0] * twoAboveWeight0) + (row2[1] * twoAboveWeight1) + (row2[2] * twoAboveWeight2)
                    + (row2[3] * twoAboveWeight3) + (row2[4] * twoAboveWeight4)
                    + (row1[0] * aboveWeight0) + (row1[1] * aboveWeight1) + (row1[2] * aboveWeight2)
                    + (row1[3] * aboveWeight3) + (row1[4] * aboveWeight4)
                    + (error2 * weight0);
            }

            float value = gray[x] + (incoming + (error1 * weight1));
            int white = value >= limit ? 1 : 0;
            destination[x >> 3] |= (byte)(white << (7 - (x & 7)));
            (error2, error1) = (error1, value - (white * 255f));
            current[x + Margin] = error1;
        }
    }

    /// <summary>
    /// Converts <paramref name="source"/> to packed <see cref="PixelFormat.Mono1"/> pixels with ordered dithering: pixel
    /// (x, y) is white when its BT.601 gray level is at least the threshold of the matrix cell
    /// <c>(x mod n, y mod n)</c>. Cell k of n² (from <paramref name="matrix"/>, values 0 .. n² − 1) has the position
    /// <c>u = (k + 0.5) / n²</c>, mapped piecewise linearly so that u = 0 is 0, u = ½ is <paramref name="threshold"/> and
    /// u = 1 is 255. Every cell threshold is at most 255, so white stays white, and above 0 for a positive
    /// <paramref name="threshold"/>, so black stays black; at the default threshold of 128 a gray level g turns about
    /// g / 255 of the cells white.
    /// </summary>
    public static byte[] Ordered(RasterImage source, byte threshold, int[] matrix)
    {
        int n = (int)Math.Sqrt(matrix.Length);
        int cells = matrix.Length;
        byte[] thresholds = new byte[cells];
        for (int i = 0; i < cells; i++)
        {
            double u = (matrix[i] + 0.5) / cells;
            float cell = (float)(u < 0.5 ? 2 * u * threshold : threshold + (((2 * u) - 1) * (255 - threshold)));
            thresholds[i] = (byte)MathF.Ceiling(cell); // the lowest gray level that is at least the threshold
        }

        int width = source.Width;
        int stride = PixelFormat.Mono1.CalculateStride(width);
        byte[] destination = new byte[PixelFormat.Mono1.CalculateBufferSize(width, source.Height)];
        byte[] gray = new byte[width];
        bool useVectors = UseVectors(width, source.Height);
        for (int y = 0; y < source.Height; y++)
        {
            ReadGrayRow(source, y, gray, threshold);

            ReadOnlySpan<byte> rowThresholds = thresholds.AsSpan((y % n) * n, n);
            Span<byte> dstRow = destination.AsSpan(y * stride, stride);
            int x = useVectors ? OrderRowVectors(gray, rowThresholds, dstRow) : 0;
            for (; x < width; x++)
            {
                if (gray[x] >= rowThresholds[x % n])
                {
                    dstRow[x >> 3] |= (byte)(0x80 >> (x & 7));
                }
            }
        }

        return destination;
    }

    private static void ReadGrayRow(RasterImage source, int y, Span<byte> gray, byte threshold)
    {
        ReadOnlySpan<byte> srcRow = source.GetReadOnlyRowSpan(y);
        if (source.Format == PixelFormat.Gray8)
        {
            srcRow[..source.Width].CopyTo(gray);
        }
        else
        {
            RasterImage.ConvertScanline(srcRow, source.Format, gray, PixelFormat.Gray8, source.Width, threshold);
        }
    }

    /// <summary>
    /// The Bayer index matrix of side <c>2^order</c>, row-major, values <c>0 .. 4^order − 1</c> (order 2: the 4 × 4 matrix
    /// 0 8 2 10 / 12 4 14 6 / 3 11 1 9 / 15 7 13 5), built by bit interleaving.
    /// </summary>
    public static int[] BayerMatrix(int order)
    {
        int n = 1 << order;
        int[] matrix = new int[n * n];
        for (int y = 0; y < n; y++)
        {
            for (int x = 0; x < n; x++)
            {
                int value = 0;
                int xorBits = x ^ y;
                for (int bit = 0; bit < order; bit++)
                {
                    // Interleave the bits of x XOR y (high) and y (low), most significant first, then reverse into place.
                    value |= ((xorBits >> bit) & 1) << (2 * (order - 1 - bit) + 1);
                    value |= ((y >> bit) & 1) << (2 * (order - 1 - bit));
                }

                matrix[(y * n) + x] = value;
            }
        }

        return matrix;
    }

    /// <summary>One neighbor of an error-diffusion kernel.</summary>
    /// <param name="Dx">The column offset (−2 .. 2).</param>
    /// <param name="Dy">The row offset (0 .. 2); taps on row 0 have <c>Dx &gt; 0</c>.</param>
    /// <param name="Weight">The fraction of the error passed on.</param>
    public readonly record struct DiffusionTap(int Dx, int Dy, float Weight);

    /// <summary>The neighbors an error-diffusion mode spreads the error to.</summary>
    public sealed class DiffusionKernel
    {
        private static readonly DiffusionKernel FloydSteinbergKernel = new(
            16, (1, 0, 7), (-1, 1, 3), (0, 1, 5), (1, 1, 1));

        private static readonly DiffusionKernel AtkinsonKernel = new(
            8, (1, 0, 1), (2, 0, 1), (-1, 1, 1), (0, 1, 1), (1, 1, 1), (0, 2, 1));

        private static readonly DiffusionKernel JarvisJudiceNinkeKernel = new(
            48,
            (1, 0, 7), (2, 0, 5),
            (-2, 1, 3), (-1, 1, 5), (0, 1, 7), (1, 1, 5), (2, 1, 3),
            (-2, 2, 1), (-1, 2, 3), (0, 2, 5), (1, 2, 3), (2, 2, 1));

        private static readonly DiffusionKernel StuckiKernel = new(
            42,
            (1, 0, 8), (2, 0, 4),
            (-2, 1, 2), (-1, 1, 4), (0, 1, 8), (1, 1, 4), (2, 1, 2),
            (-2, 2, 1), (-1, 2, 2), (0, 2, 4), (1, 2, 2), (2, 2, 1));

        private const int RowWeights = (2 * Margin) + 1;

        private readonly DiffusionTap[] _taps;
        private readonly float[] _weights = new float[3 * RowWeights];

        private DiffusionKernel(int divisor, params (int Dx, int Dy, int Numerator)[] taps)
        {
            Divisor = divisor;
            Numerators = Array.ConvertAll(taps, static tap => tap.Numerator);
            _taps = Array.ConvertAll(taps, tap => new DiffusionTap(tap.Dx, tap.Dy, (float)tap.Numerator / divisor));
            Offsets = Array.ConvertAll(taps, static tap => (tap.Dx, tap.Dy));
            IsSmall = true;
            foreach (DiffusionTap tap in _taps)
            {
                _weights[(tap.Dy * RowWeights) + Margin + tap.Dx] = tap.Weight;
                IsSmall &= tap.Dy <= 1 && Math.Abs(tap.Dx) <= 1;
            }
        }

        /// <summary>The taps, with float weights <c>numerator / divisor</c>.</summary>
        public ReadOnlySpan<DiffusionTap> Taps => _taps;

        /// <summary>The common denominator of the weights.</summary>
        public int Divisor { get; }

        /// <summary>The integer weight numerators, in tap order.</summary>
        public int[] Numerators { get; }

        /// <summary>The (Dx, Dy) offsets, in tap order.</summary>
        public (int Dx, int Dy)[] Offsets { get; }

        /// <summary>Whether errors only reach the next pixel and the three nearest ones of the next row.</summary>
        public bool IsSmall { get; }

        /// <summary>The fraction of the error that a pixel receives from the one at the offset (<paramref name="dx"/>, <paramref name="dy"/>) from it, 0 if none.</summary>
        public float WeightFrom(int dx, int dy) => _weights[(-dy * RowWeights) + Margin - dx];

        /// <summary>The kernel of an error-diffusion <paramref name="mode"/>.</summary>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode"/> is not an error-diffusion mode.</exception>
        public static DiffusionKernel For(DitherMode mode) => mode switch
        {
            DitherMode.FloydSteinberg => FloydSteinbergKernel,
            DitherMode.Atkinson => AtkinsonKernel,
            DitherMode.JarvisJudiceNinke => JarvisJudiceNinkeKernel,
            DitherMode.Stucki => StuckiKernel,
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "The value is not an error-diffusion dither mode."),
        };
    }
}
