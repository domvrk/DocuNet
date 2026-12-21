namespace DocuNet.Core.Imaging;

/// <summary>Error-diffusion and ordered dithering to <see cref="PixelFormat.Mono1"/>.</summary>
internal static class RasterDither
{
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
        int width = source.Width;
        int stride = PixelFormat.Mono1.CalculateStride(width);
        byte[] destination = new byte[PixelFormat.Mono1.CalculateBufferSize(width, source.Height)];
        byte[] gray = new byte[width];

        // Errors for the current and next two rows, offset by two so x - 2 .. x + 2 never need bounds checks.
        const int Margin = 2;
        float[][] rows = [new float[width + (2 * Margin)], new float[width + (2 * Margin)], new float[width + (2 * Margin)]];
        ReadOnlySpan<DiffusionTap> taps = kernel.Taps;

        for (int y = 0; y < source.Height; y++)
        {
            ReadOnlySpan<byte> srcRow = source.GetReadOnlyRowSpan(y);
            if (source.Format == PixelFormat.Gray8)
            {
                srcRow[..width].CopyTo(gray);
            }
            else
            {
                RasterImage.ConvertScanline(srcRow, source.Format, gray, PixelFormat.Gray8, width, threshold);
            }

            float[] current = rows[0];
            Span<byte> dstRow = destination.AsSpan(y * stride, stride);
            for (int x = 0; x < width; x++)
            {
                float value = gray[x] + current[x + Margin];
                float output = value >= threshold ? 255f : 0f;
                if (output > 0f)
                {
                    dstRow[x >> 3] |= (byte)(0x80 >> (x & 7));
                }

                float error = value - output;
                foreach (DiffusionTap tap in taps)
                {
                    rows[tap.Dy][x + Margin + tap.Dx] += error * tap.Weight;
                }
            }

            // Rotate the rows: the next row becomes current, and the old current row is cleared for reuse two rows down.
            (rows[0], rows[1], rows[2]) = (rows[1], rows[2], rows[0]);
            Array.Clear(rows[2]);
        }

        return destination;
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
        float[] thresholds = new float[cells];
        for (int i = 0; i < cells; i++)
        {
            double u = (matrix[i] + 0.5) / cells;
            thresholds[i] = (float)(u < 0.5 ? 2 * u * threshold : threshold + (((2 * u) - 1) * (255 - threshold)));
        }

        int width = source.Width;
        int stride = PixelFormat.Mono1.CalculateStride(width);
        byte[] destination = new byte[PixelFormat.Mono1.CalculateBufferSize(width, source.Height)];
        byte[] gray = new byte[width];
        for (int y = 0; y < source.Height; y++)
        {
            ReadOnlySpan<byte> srcRow = source.GetReadOnlyRowSpan(y);
            if (source.Format == PixelFormat.Gray8)
            {
                srcRow[..width].CopyTo(gray);
            }
            else
            {
                RasterImage.ConvertScanline(srcRow, source.Format, gray, PixelFormat.Gray8, width, threshold);
            }

            ReadOnlySpan<float> rowThresholds = thresholds.AsSpan((y % n) * n, n);
            Span<byte> dstRow = destination.AsSpan(y * stride, stride);
            for (int x = 0; x < width; x++)
            {
                if (gray[x] >= rowThresholds[x % n])
                {
                    dstRow[x >> 3] |= (byte)(0x80 >> (x & 7));
                }
            }
        }

        return destination;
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

        private readonly DiffusionTap[] _taps;

        private DiffusionKernel(int divisor, params (int Dx, int Dy, int Numerator)[] taps)
        {
            Divisor = divisor;
            Numerators = Array.ConvertAll(taps, static tap => tap.Numerator);
            _taps = Array.ConvertAll(taps, tap => new DiffusionTap(tap.Dx, tap.Dy, (float)tap.Numerator / divisor));
            Offsets = Array.ConvertAll(taps, static tap => (tap.Dx, tap.Dy));
        }

        /// <summary>The taps, with float weights <c>numerator / divisor</c>.</summary>
        public ReadOnlySpan<DiffusionTap> Taps => _taps;

        /// <summary>The common denominator of the weights.</summary>
        public int Divisor { get; }

        /// <summary>The integer weight numerators, in tap order.</summary>
        public int[] Numerators { get; }

        /// <summary>The (Dx, Dy) offsets, in tap order.</summary>
        public (int Dx, int Dy)[] Offsets { get; }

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
