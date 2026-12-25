using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace DocuNet.Core.Imaging;

/// <summary>
/// The AVX2 form of <see cref="RasterWarper"/>'s filtered sampling, for pixels whose whole filter window lies inside a
/// source of one of the common 8-bit formats or <see cref="PixelFormat.Mono1"/>. The pixels it writes are byte for byte
/// those of the scalar sampler, which handles everything else.
/// </summary>
/// <remarks>
/// <para>
/// Bilinear and Bicubic weights and all sums are computed with the operations of the scalar code in the same order and
/// without fused multiply-add, which rounds differently, so every intermediate double is the same.
/// </para>
/// <para>
/// Lanczos3 weights take two sines per tap. They are first computed without <see cref="Math.Sin"/> (see
/// <see cref="FastLanczos3"/>), which changes their last bits. A pixel with a level closer than
/// <see cref="RoundingGuard"/> to the point where its rounding changes is computed again with the scalar code's weights.
/// </para>
/// </remarks>
internal static class RasterWarpKernel
{
    /// <summary>
    /// How far a level computed with <see cref="FastLanczos3"/> weights must be from a rounding boundary to be used. Such a
    /// level is off by less than 3e-10, or 1e-6 where it was divided by a tiny alpha (see <see cref="FastLanczos3"/>).
    /// </summary>
    private const double RoundingGuard = 1e-5;

    /// <summary>
    /// The smallest output, in pixels, worth using this class for. A smaller one takes the scalar sampler less time than
    /// compiling this code takes on its first use in a process.
    /// </summary>
    internal const int MinPixels = 10_000;

    /// <summary>
    /// How many pixels past a filter window may be read: windows are read in groups of four taps, and a group of
    /// three-byte pixels as 16 bytes, which reach into the sixth pixel.
    /// </summary>
    internal const int Margin = 5;

    /// <summary>A filter's support and its weights at four distances (not negative).</summary>
    internal interface IFilter
    {
        static abstract double Support { get; }

        static abstract Vector256<double> Evaluate(Vector256<double> x);
    }

    /// <summary>What the sampling loop needs to know about a format.</summary>
    private interface IPixel
    {
        /// <summary>The filtered channels on the 0 to 255 scale (not clamped), un-premultiplied for the formats with alpha.</summary>
        static abstract Vector256<double> Sum(in Window window, ReadOnlySpan<double> wx, ReadOnlySpan<double> wy);

        /// <summary>
        /// True when every pixel of the window (and of what its last group of four taps reads) is the same one, whose
        /// channels are then in the bytes of <paramref name="pixel"/>.
        /// </summary>
        static abstract bool IsFlat(in Window window, out uint pixel);

        /// <summary>Writes the channels, one per byte of <paramref name="rounded"/>, to pixel <paramref name="x"/> of a zeroed row.</summary>
        static abstract void Store(uint rounded, Span<byte> dstRow, int x);
    }

    /// <summary>How the pixels of a color format enter the sums.</summary>
    private interface IColorPixel
    {
        /// <summary>The channels of pixel <paramref name="index"/> of a group of four, times <paramref name="weight"/>.</summary>
        static abstract Vector256<double> Weighted(Vector128<byte> group, int index, Vector256<double> weight);

        /// <summary>Sixteen bytes of pixels equal to the first one of <paramref name="group"/>.</summary>
        static abstract Vector128<byte> Repeat(Vector128<byte> group);
    }

    /// <summary>How the pixels of a one-channel format are read.</summary>
    private interface IGrayPixel
    {
        /// <summary>The levels of four pixels from <paramref name="x"/>, the first one in the lowest byte.</summary>
        static abstract uint Read4(ReadOnlySpan<byte> row, int x);
    }

    /// <summary>True when this processor and <paramref name="format"/> are supported.</summary>
    public static bool IsSupported(PixelFormat format) =>
        Avx2.IsSupported && format is PixelFormat.Rgb24 or PixelFormat.Bgr24 or PixelFormat.Rgba32 or PixelFormat.Bgra32 or PixelFormat.Gray8 or PixelFormat.Mono1;

    /// <summary>
    /// Renders pixels of row <paramref name="dy"/> from <paramref name="dx"/> on for as long as their filter windows lie
    /// well inside the source, and returns the index of the first pixel not rendered.
    /// </summary>
    /// <param name="source">The image to sample, of a supported format.</param>
    /// <param name="inverse">The destination-to-source mapping.</param>
    /// <param name="filter">Bilinear, Bicubic or Lanczos3.</param>
    /// <param name="weights">Scratch space of twice <see cref="RasterWarper.MaxTaps"/>.</param>
    /// <param name="dstRow">The destination row; the pixels to render must be zero.</param>
    /// <param name="dx">The first pixel to render.</param>
    /// <param name="dy">The row.</param>
    /// <param name="dstWidth">The width of the destination.</param>
    public static int RenderRun(
        RasterImage source, in ProjectiveTransform inverse, ResizeFilter filter, Span<double> weights, Span<byte> dstRow, int dx, int dy, int dstWidth) => filter switch
        {
            ResizeFilter.Bilinear => RenderRun<Bilinear>(source, inverse, weights, dstRow, dx, dy, dstWidth),
            ResizeFilter.Bicubic => RenderRun<Bicubic>(source, inverse, weights, dstRow, dx, dy, dstWidth),
            _ => RenderRun<Lanczos3>(source, inverse, weights, dstRow, dx, dy, dstWidth),
        };

    private static int RenderRun<TFilter>(
        RasterImage source, in ProjectiveTransform inverse, Span<double> weights, Span<byte> dstRow, int dx, int dy, int dstWidth)
        where TFilter : struct, IFilter => source.Format switch
        {
            PixelFormat.Rgb24 or PixelFormat.Bgr24 => RenderRun<TFilter, Rgb>(source, inverse, weights, dstRow, dx, dy, dstWidth),
            PixelFormat.Rgba32 => RenderRun<TFilter, Rgba>(source, inverse, weights, dstRow, dx, dy, dstWidth),
            PixelFormat.Bgra32 => RenderRun<TFilter, Bgra>(source, inverse, weights, dstRow, dx, dy, dstWidth),
            PixelFormat.Gray8 => RenderRun<TFilter, Gray>(source, inverse, weights, dstRow, dx, dy, dstWidth),
            _ => RenderRun<TFilter, Mono>(source, inverse, weights, dstRow, dx, dy, dstWidth),
        };

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int RenderRun<TFilter, TPixel>(
        RasterImage source, in ProjectiveTransform inverse, Span<double> weights, Span<byte> dstRow, int dx, int dy, int dstWidth)
        where TFilter : struct, IFilter
        where TPixel : struct, IPixel
    {
        ReadOnlySpan<byte> pixels = source.ReadOnlyData;
        int stride = source.Stride;
        int width = source.Width;
        Span<double> wx = weights[..RasterWarper.MaxTaps];
        Span<double> wy = weights.Slice(RasterWarper.MaxTaps, RasterWarper.MaxTaps);

        // The source position is computed as in RasterWarper, with u and v in one vector.
        Vector128<double> perX = Vector128.Create(inverse.M11, inverse.M12);
        Vector128<double> ofRow = Vector128.Create(dy + 0.5) * Vector128.Create(inverse.M21, inverse.M22);
        Vector128<double> offset = Vector128.Create(inverse.M31, inverse.M32);
        double wPerX = inverse.M13;
        double wOfRow = (dy + 0.5) * inverse.M23;
        double wOffset = inverse.M33;

        bool constantScale = RasterWarper.HasConstantScale(inverse);
        (double scaleU, double scaleV) = constantScale ? RasterWarper.LocalScales(inverse, 0, 0, wOffset) : default;
        Vector128<double> end = Vector128.Create((double)width, source.Height);

        for (; dx < dstWidth; dx++)
        {
            double x = dx + 0.5;
            double w = (x * wPerX) + wOfRow + wOffset;
            if (w <= 0)
            {
                return dx;
            }

            Vector128<double> position = (Vector128.Create(x) * perX) + ofRow + offset;
            if (w is not 1.0)
            {
                position /= Vector128.Create(w);
            }

            if (!constantScale)
            {
                (scaleU, scaleV) = RasterWarper.LocalScales(inverse, position[0], position[1], w);
            }

            Vector128<double> center = position - Vector128.Create(0.5);
            Vector128<double> radius = Vector128.Create(TFilter.Support) * Vector128.Create(scaleU, scaleV);
            Vector128<double> low = Vector128.Ceiling(center - radius);
            Vector128<double> high = Vector128.Floor(center + radius);

            // Neither holds for NaN.
            if (!Vector128.GreaterThanOrEqualAll(low, Vector128<double>.Zero) || !Vector128.LessThanAll(high, end))
            {
                return dx;
            }

            Vector128<int> first = Sse2.ConvertToVector128Int32WithTruncation(low);
            Vector128<int> count = Sse2.ConvertToVector128Int32WithTruncation(high - low) + Vector128<int>.One;
            var window = new Window(pixels, stride, first[0], first[1], count[0], count[1]);

            // The last group of four taps, and what is read with it, must be inside, too (see Margin).
            if (window.X + ((window.CountX + 3) & ~3) + 2 > width || window.CountX > RasterWarper.MaxTaps || window.CountY > RasterWarper.MaxTaps)
            {
                return dx;
            }

            // The normalized weights sum to 1 except for rounding errors far below one half, so equal pixels give that pixel.
            if (TPixel.IsFlat(window, out uint flat))
            {
                TPixel.Store(flat, dstRow, dx);
                continue;
            }

            if (typeof(TFilter) == typeof(Lanczos3) &&
                TryWeights<FastLanczos3>(low[0], window.CountX, center[0], scaleU, wx) && TryWeights<FastLanczos3>(low[1], window.CountY, center[1], scaleV, wy))
            {
                Vector256<double> fast = TPixel.Sum(window, wx, wy);
                if (IsClearOfRounding(fast))
                {
                    TPixel.Store(Round(fast), dstRow, dx);
                    continue;
                }
            }

            if (!TryWeights<TFilter>(low[0], window.CountX, center[0], scaleU, wx) || !TryWeights<TFilter>(low[1], window.CountY, center[1], scaleV, wy))
            {
                return dx;
            }

            TPixel.Store(Round(TPixel.Sum(window, wx, wy)), dstRow, dx);
        }

        return dx;
    }

    /// <summary>
    /// The normalized weights of <paramref name="count"/> taps from <paramref name="first"/>, followed by zeros up to a
    /// multiple of four. False when they cannot be normalized.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryWeights<TFilter>(double first, int count, double center, double scale, Span<double> weights)
        where TFilter : struct, IFilter
    {
        Vector256<double> tap = Vector256.Create(first) + Vector256.Create(0.0, 1.0, 2.0, 3.0);
        double sum = 0;
        for (int k = 0; k < count; k += 4)
        {
            // Taps past the last one get weight zero, which leaves every sum as it is.
            Vector256<double> inWindow = Vector256.LessThan(Vector256.Create(0.0, 1.0, 2.0, 3.0), Vector256.Create((double)(count - k)));
            Vector256<double> group = TFilter.Evaluate(Vector256.Abs((tap - Vector256.Create(center)) / Vector256.Create(scale))) & inWindow;
            group.CopyTo(weights.Slice(k, 4));
            sum += group[0];
            sum += group[1];
            sum += group[2];
            sum += group[3];
            tap += Vector256.Create(4.0);
        }

        if (sum <= 1e-12)
        {
            return false;
        }

        for (int k = 0; k < count; k += 4)
        {
            Span<double> group = weights.Slice(k, 4);
            (Vector256.Create<double>(group) / Vector256.Create(sum)).CopyTo(group);
        }

        return true;
    }

    /// <summary>True when no level is within <see cref="RoundingGuard"/> of a point where rounding it to an integer changes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsClearOfRounding(Vector256<double> levels)
    {
        Vector256<double> x = levels + Vector256.Create(0.5);
        return !Vector256.LessThanAny(Vector256.Abs(x - Vector256.Round(x)), Vector256.Create(RoundingGuard));
    }

    /// <summary>Levels rounded to bytes as the scalar encoder does.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Round(Vector256<double> levels)
    {
        Vector256<double> clamped = Avx.Min(Avx.Max(levels, Vector256<double>.Zero), Vector256.Create(255.0));
        Vector128<int> rounded = Avx.ConvertToVector128Int32WithTruncation(clamped + Vector256.Create(0.5));
        return Vector128.Shuffle(rounded.AsByte(), Vector128.Create((byte)0, 4, 8, 12, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0)).AsUInt32()[0];
    }

    /// <summary>The weighted sums of the channels of a window, one lane per channel.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> SumColor<TPixel>(in Window window, int bytesPerPixel, ReadOnlySpan<double> wx, ReadOnlySpan<double> wy)
        where TPixel : struct, IColorPixel
    {
        ReadOnlySpan<byte> pixels = window.Pixels;
        int countX = window.CountX;
        int countY = window.CountY;
        Vector256<double> total = Vector256<double>.Zero;
        for (int j = 0; j < countY; j++)
        {
            int at = ((window.Y + j) * window.Stride) + (window.X * bytesPerPixel);
            Vector256<double> sum = Vector256<double>.Zero;
            for (int k = 0; k < countX; k += 4)
            {
                Vector128<byte> group = Vector128.Create(pixels.Slice(at, 16));
                at += 4 * bytesPerPixel;
                sum += TPixel.Weighted(group, 0, Vector256.Create(wx[k]));
                sum += TPixel.Weighted(group, 1, Vector256.Create(wx[k + 1]));
                if (countX - k > 2)
                {
                    sum += TPixel.Weighted(group, 2, Vector256.Create(wx[k + 2]));
                    sum += TPixel.Weighted(group, 3, Vector256.Create(wx[k + 3]));
                }
            }

            total += Vector256.Create(wy[j]) * sum;
        }

        return total;
    }

    /// <summary>The weighted sum of a window of a one-channel format in the first lane, and zeros.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> SumGray<TPixel>(in Window window, ReadOnlySpan<double> wx, ReadOnlySpan<double> wy)
        where TPixel : struct, IGrayPixel
    {
        int countX = window.CountX;
        int last = window.CountY - 1;
        double total = 0;
        for (int j = 0; j <= last; j += 4)
        {
            // Four rows at once, one lane each. Rows past the last one repeat it and have weight zero.
            ReadOnlySpan<byte> row0 = window.Row(j);
            ReadOnlySpan<byte> row1 = window.Row(Math.Min(j + 1, last));
            ReadOnlySpan<byte> row2 = window.Row(Math.Min(j + 2, last));
            ReadOnlySpan<byte> row3 = window.Row(Math.Min(j + 3, last));
            Vector256<double> sum = Vector256<double>.Zero;
            for (int k = 0; k < countX; k += 4)
            {
                int x = window.X + k;
                Vector128<uint> group = Vector128.Create(TPixel.Read4(row0, x), TPixel.Read4(row1, x), TPixel.Read4(row2, x), TPixel.Read4(row3, x));
                sum += Vector256.Create(wx[k]) * Column(group, 0);
                sum += Vector256.Create(wx[k + 1]) * Column(group, 1);
                if (countX - k > 2)
                {
                    sum += Vector256.Create(wx[k + 2]) * Column(group, 2);
                    sum += Vector256.Create(wx[k + 3]) * Column(group, 3);
                }
            }

            Vector256<double> weighted = Vector256.Create(wy.Slice(j, 4)) * sum;
            total += weighted[0];
            total += weighted[1];
            total += weighted[2];
            total += weighted[3];
        }

        return Vector256.CreateScalar(total);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsFlatColor<TPixel>(in Window window, int bytesPerPixel, out uint pixel)
        where TPixel : struct, IColorPixel
    {
        ReadOnlySpan<byte> pixels = window.Pixels;
        int at = (window.Y * window.Stride) + (window.X * bytesPerPixel);
        Vector128<byte> repeated = TPixel.Repeat(Vector128.Create(pixels.Slice(at, 16)));
        pixel = repeated.AsUInt32()[0];
        for (int j = 0; j < window.CountY; j++, at += window.Stride)
        {
            for (int k = 0; k < window.CountX; k += 4)
            {
                if (Vector128.Create(pixels.Slice(at + (k * bytesPerPixel), 16)) != repeated)
                {
                    return false;
                }
            }
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsFlatGray<TPixel>(in Window window, out uint pixel)
        where TPixel : struct, IGrayPixel
    {
        pixel = TPixel.Read4(window.Row(0), window.X);
        if (pixel != BitOperations.RotateLeft(pixel, 8))
        {
            return false;
        }

        for (int j = 0; j < window.CountY; j++)
        {
            ReadOnlySpan<byte> row = window.Row(j);
            for (int k = 0; k < window.CountX; k += 4)
            {
                if (TPixel.Read4(row, window.X + k) != pixel)
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>Byte <paramref name="index"/> of each of the four elements, as doubles.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Column(Vector128<uint> group, int index) =>
        Avx.ConvertToVector256Double(((group >> (index * 8)) & Vector128.Create(0xFFu)).AsInt32());

    /// <summary>The four bytes of pixel <paramref name="index"/> of a group of four-byte pixels.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Channels(Vector128<byte> group, int index) => Vector128.Shuffle(group, index switch
    {
        0 => Vector128.Create((byte)0, 80, 80, 80, 1, 80, 80, 80, 2, 80, 80, 80, 3, 80, 80, 80),
        1 => Vector128.Create((byte)4, 80, 80, 80, 5, 80, 80, 80, 6, 80, 80, 80, 7, 80, 80, 80),
        2 => Vector128.Create((byte)8, 80, 80, 80, 9, 80, 80, 80, 10, 80, 80, 80, 11, 80, 80, 80),
        _ => Vector128.Create((byte)12, 80, 80, 80, 13, 80, 80, 80, 14, 80, 80, 80, 15, 80, 80, 80),
    }).AsInt32();

    /// <summary>The alpha of pixel <paramref name="index"/> of a group for the color lanes, and 1 for the alpha lane.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> AlphaFactors(Vector128<byte> group, int index) => Vector128.Shuffle(group, index switch
    {
        0 => Vector128.Create((byte)3, 80, 80, 80, 3, 80, 80, 80, 3, 80, 80, 80, 80, 80, 80, 80),
        1 => Vector128.Create((byte)7, 80, 80, 80, 7, 80, 80, 80, 7, 80, 80, 80, 80, 80, 80, 80),
        2 => Vector128.Create((byte)11, 80, 80, 80, 11, 80, 80, 80, 11, 80, 80, 80, 80, 80, 80, 80),
        _ => Vector128.Create((byte)15, 80, 80, 80, 15, 80, 80, 80, 15, 80, 80, 80, 80, 80, 80, 80),
    }).AsInt32() | Vector128.Create(0, 0, 0, 1);

    /// <summary>Divides the premultiplied color lanes by the alpha lane.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Unpremultiply(Vector256<double> sum) =>
        Vector256.ConditionalSelect(Vector256.Create(0L, 0, 0, -1).AsDouble(), sum, sum / Vector256.Create(sum[3]));

    /// <summary>Writes a pixel with alpha, leaving a fully transparent one zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreWithAlpha(uint rounded, Span<byte> dstRow, int x)
    {
        if (rounded >> 24 != 0)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(dstRow.Slice(x * 4, 4), rounded);
        }
    }

    /// <summary>The taps of one destination pixel: <c>CountX</c> x <c>CountY</c> source pixels from (<c>X</c>, <c>Y</c>).</summary>
    private readonly ref struct Window(ReadOnlySpan<byte> pixels, int stride, int x, int y, int countX, int countY)
    {
        public readonly ReadOnlySpan<byte> Pixels = pixels;
        public readonly int Stride = stride;
        public readonly int X = x;
        public readonly int Y = y;
        public readonly int CountX = countX;
        public readonly int CountY = countY;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ReadOnlySpan<byte> Row(int j) => Pixels.Slice((Y + j) * Stride, Stride);
    }

    private readonly struct Bilinear : IFilter
    {
        public static double Support => 1.0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<double> Evaluate(Vector256<double> x) =>
            Vector256.LessThan(x, Vector256<double>.One) & (Vector256<double>.One - x);
    }

    private readonly struct Bicubic : IFilter
    {
        public static double Support => 2.0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<double> Evaluate(Vector256<double> x)
        {
            Vector256<double> two = Vector256.Create(2.0);
            Vector256<double> near = (((Vector256.Create(1.5) * x) - Vector256.Create(2.5)) * x * x) + Vector256<double>.One;
            Vector256<double> far = (((((Vector256.Create(-0.5) * x) + Vector256.Create(2.5)) * x) - Vector256.Create(4.0)) * x) + two;
            return Vector256.ConditionalSelect(Vector256.LessThan(x, Vector256<double>.One), near, Vector256.LessThan(x, two) & far);
        }
    }

    private readonly struct Lanczos3 : IFilter
    {
        public static double Support => 3.0;

        public static Vector256<double> Evaluate(Vector256<double> x) => Vector256.Create(
            RasterResizer.FilterWeight(ResizeFilter.Lanczos3, x[0]),
            RasterResizer.FilterWeight(ResizeFilter.Lanczos3, x[1]),
            RasterResizer.FilterWeight(ResizeFilter.Lanczos3, x[2]),
            RasterResizer.FilterWeight(ResizeFilter.Lanczos3, x[3]));
    }

    /// <summary>Lanczos3 weights without calls to <see cref="Math.Sin"/>, equal to the exact ones except for their last bits.</summary>
    /// <remarks>
    /// <para>
    /// With <c>s = sin(πx / 3)</c>, <c>sin(πx)</c> is <c>3s − 4s³</c>, so the weight <c>3 · sin(πx) · s / (πx)²</c> is
    /// <c>s² · (9 − 12s²) / (πx)²</c>. The sine comes from its Taylor series up to the 19th power, on [0, π/2] after
    /// mirroring, where the first omitted term is below 3e-16.
    /// </para>
    /// <para>
    /// With that and the rounding of each step, a weight is off by less than 1e-14. An axis has at most 6 · scale + 2 taps,
    /// its weights sum to at least 0.9 · scale and their magnitudes to less than 1.6 times that, so its normalized weights
    /// are off by less than 3e-13 in total, and a level by less than 255 · 2 · 1.6 · 3e-13, or 3e-10. For the formats with
    /// alpha the color sums, and so their errors, are 255 times larger. Dividing by an alpha a (at least 0.4 for a pixel
    /// that is not written as fully transparent) gives an error below 2 · 256 · 3e-10 / a, or 4e-7.
    /// </para>
    /// </remarks>
    internal readonly struct FastLanczos3 : IFilter
    {
        public static double Support => 3.0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<double> Evaluate(Vector256<double> x)
        {
            Vector256<double> a = x * Vector256.Create(Math.PI / 3);
            a = Avx.Min(a, Vector256.Create(Math.PI) - a);
            Vector256<double> z = a * a;
            Vector256<double> z2 = z * z;
            Vector256<double> z4 = z2 * z2;
            Vector256<double> p01 = Vector256.MultiplyAddEstimate(z, Vector256.Create(-1.0 / 6), Vector256<double>.One);
            Vector256<double> p23 = Vector256.MultiplyAddEstimate(z, Vector256.Create(-1.0 / 5040), Vector256.Create(1.0 / 120));
            Vector256<double> p45 = Vector256.MultiplyAddEstimate(z, Vector256.Create(-1.0 / 39916800), Vector256.Create(1.0 / 362880));
            Vector256<double> p67 = Vector256.MultiplyAddEstimate(z, Vector256.Create(-1.0 / 1307674368000), Vector256.Create(1.0 / 6227020800));
            Vector256<double> p89 = Vector256.MultiplyAddEstimate(z, Vector256.Create(-1.0 / 121645100408832000), Vector256.Create(1.0 / 355687428096000));
            Vector256<double> p4To9 = Vector256.MultiplyAddEstimate(z4, p89, Vector256.MultiplyAddEstimate(z2, p67, p45));
            Vector256<double> p = Vector256.MultiplyAddEstimate(z4, p4To9, Vector256.MultiplyAddEstimate(z2, p23, p01));
            Vector256<double> sine = a * p;
            Vector256<double> square = sine * sine;
            Vector256<double> angle = x * Vector256.Create(Math.PI);
            Vector256<double> weight = square * (Vector256.Create(9.0) - (Vector256.Create(12.0) * square)) / (angle * angle);
            return Vector256.ConditionalSelect(Vector256.LessThan(x, Vector256.Create(1e-9)), Vector256<double>.One, weight);
        }
    }

    private readonly struct Rgb : IPixel, IColorPixel
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsFlat(in Window window, out uint pixel) => IsFlatColor<Rgb>(window, 3, out pixel);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<byte> Repeat(Vector128<byte> group) =>
            Vector128.Shuffle(group, Vector128.Create((byte)0, 1, 2, 0, 1, 2, 0, 1, 2, 0, 1, 2, 0, 1, 2, 0));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<double> Sum(in Window window, ReadOnlySpan<double> wx, ReadOnlySpan<double> wy) => SumColor<Rgb>(window, 3, wx, wy);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Store(uint rounded, Span<byte> dstRow, int x)
        {
            Span<byte> pixel = dstRow.Slice(x * 3, 3);
            BinaryPrimitives.WriteUInt16LittleEndian(pixel, (ushort)rounded);
            pixel[2] = (byte)(rounded >> 16);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<double> Weighted(Vector128<byte> group, int index, Vector256<double> weight) =>
            weight * Avx.ConvertToVector256Double(Vector128.Shuffle(group, index switch
            {
                0 => Vector128.Create((byte)0, 80, 80, 80, 1, 80, 80, 80, 2, 80, 80, 80, 80, 80, 80, 80),
                1 => Vector128.Create((byte)3, 80, 80, 80, 4, 80, 80, 80, 5, 80, 80, 80, 80, 80, 80, 80),
                2 => Vector128.Create((byte)6, 80, 80, 80, 7, 80, 80, 80, 8, 80, 80, 80, 80, 80, 80, 80),
                _ => Vector128.Create((byte)9, 80, 80, 80, 10, 80, 80, 80, 11, 80, 80, 80, 80, 80, 80, 80),
            }).AsInt32());
    }

    /// <summary>Weight times color, then times alpha, as the scalar code does for this format.</summary>
    private readonly struct Rgba : IPixel, IColorPixel
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsFlat(in Window window, out uint pixel) => IsFlatColor<Rgba>(window, 4, out pixel);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<byte> Repeat(Vector128<byte> group) => Vector128.Create(group.AsUInt32()[0]).AsByte();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<double> Sum(in Window window, ReadOnlySpan<double> wx, ReadOnlySpan<double> wy) =>
            Unpremultiply(SumColor<Rgba>(window, 4, wx, wy));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Store(uint rounded, Span<byte> dstRow, int x) => StoreWithAlpha(rounded, dstRow, x);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<double> Weighted(Vector128<byte> group, int index, Vector256<double> weight) =>
            weight * Avx.ConvertToVector256Double(Channels(group, index)) * Avx.ConvertToVector256Double(AlphaFactors(group, index));
    }

    /// <summary>Weight times the product of color and alpha, as the scalar code does for this format.</summary>
    private readonly struct Bgra : IPixel, IColorPixel
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsFlat(in Window window, out uint pixel) => IsFlatColor<Bgra>(window, 4, out pixel);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<byte> Repeat(Vector128<byte> group) => Vector128.Create(group.AsUInt32()[0]).AsByte();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<double> Sum(in Window window, ReadOnlySpan<double> wx, ReadOnlySpan<double> wy) =>
            Unpremultiply(SumColor<Bgra>(window, 4, wx, wy));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Store(uint rounded, Span<byte> dstRow, int x) => StoreWithAlpha(rounded, dstRow, x);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<double> Weighted(Vector128<byte> group, int index, Vector256<double> weight) =>
            weight * Avx.ConvertToVector256Double(Channels(group, index) * AlphaFactors(group, index));
    }

    private readonly struct Gray : IPixel, IGrayPixel
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsFlat(in Window window, out uint pixel) => IsFlatGray<Gray>(window, out pixel);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<double> Sum(in Window window, ReadOnlySpan<double> wx, ReadOnlySpan<double> wy) => SumGray<Gray>(window, wx, wy);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Store(uint rounded, Span<byte> dstRow, int x) => dstRow[x] = (byte)rounded;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint Read4(ReadOnlySpan<byte> row, int x) => BinaryPrimitives.ReadUInt32LittleEndian(row.Slice(x, 4));
    }

    private readonly struct Mono : IPixel, IGrayPixel
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsFlat(in Window window, out uint pixel) => IsFlatGray<Mono>(window, out pixel);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<double> Sum(in Window window, ReadOnlySpan<double> wx, ReadOnlySpan<double> wy) => SumGray<Mono>(window, wx, wy);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Store(uint rounded, Span<byte> dstRow, int x)
        {
            if ((byte)rounded >= 128)
            {
                dstRow[x >> 3] |= (byte)(0x80 >> (x & 7));
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint Read4(ReadOnlySpan<byte> row, int x)
        {
            int index = x >> 3;
            int next = index + 1 < row.Length ? row[index + 1] : 0;
            uint bits = (uint)(((row[index] << 8) | next) >> (12 - (x & 7))) & 0xF;

            // Spread the bits, leftmost pixel first, to the lowest bit of each byte, and turn 1 into 255.
            return (((bits * 0x08040201u) >> 3) & 0x01010101u) * 255;
        }
    }
}
