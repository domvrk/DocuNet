using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace DocuNet.Core.Imaging;

/// <content>
/// The vector loops. Those for error diffusion handle eight rows at a time, one in each lane.
/// <para>
/// A pixel needs the errors of the two pixels before it, so a row cannot be split over the lanes. It also needs those of the
/// rows above up to two columns to its right, so the lanes run staggered: when lane 0 is at column <c>t</c>, lane r is at
/// column <c>t - 3r</c>, and everything it needs was computed in earlier steps.
/// </para>
/// <para>
/// The result is that of <see cref="DiffuseRow"/> to the last bit, because each lane does the same single-precision
/// operations in the same order. Neighbors outside of the image add a zero.
/// </para>
/// </content>
internal static partial class RasterDither
{
    /// <summary>
    /// The fewest pixels that use the vector loops (512 × 512). Compiling those takes about 5 ms, once per process, which a
    /// smaller image does not make up for: <see cref="DiffuseRow"/> dithers it in less than 2 ms.
    /// </summary>
    internal const int MinVectorPixels = 262144;

    /// <summary>The widest image that is dithered with vectors, which limits the working rows of a band to about 25 MB.</summary>
    internal const int MaxVectorWidth = 1 << 20;

    /// <summary>The rows of a band, one for each lane.</summary>
    private const int BandRows = 8;

    /// <summary>The columns each lane is behind the one before it.</summary>
    private const int Lag = 3;

    /// <summary>The columns the last lane is behind the first.</summary>
    private const int LastLag = (BandRows - 1) * Lag;

    /// <summary>The steps before lane 0 reaches the first column. They bring in the errors of the rows above the band.</summary>
    private const int LeadIn = 8;

    /// <summary>Zeros on both sides of a row, more than a lane is ever outside of the image.</summary>
    private const int BandMargin = 32;

    /// <summary>Whether an image of this size should be dithered with vectors.</summary>
    internal static bool UseVectors(int width, int height) =>
        (long)width * height >= MinVectorPixels && width <= MaxVectorWidth && height >= BandRows && HasVectors;

    /// <summary>Whether the machine has the vectors: a property of its own, so that small images do not load the vector library to compile the question.</summary>
    private static bool HasVectors => Vector256.IsHardwareAccelerated;

    /// <summary><see cref="ErrorDiffusion"/> of eight rows at a time.</summary>
    internal static byte[] DiffuseInBands(RasterImage source, byte threshold, DiffusionKernel kernel)
    {
        int width = source.Width;
        int stride = PixelFormat.Mono1.CalculateStride(width);
        byte[] destination = new byte[PixelFormat.Mono1.CalculateBufferSize(width, source.Height)];

        int rowLength = BandMargin + width + BandMargin;
        byte[] gray = new byte[BandRows * rowLength];
        ulong[] levels = new ulong[(LeadIn + width + LastLag + 7) & ~7];
        byte[] white = new byte[levels.Length + BandMargin];
        float[] above = new float[rowLength];
        float[] twoAbove = new float[rowLength];

        for (int y = 0; y < source.Height; y += BandRows)
        {
            int rows = Math.Min(BandRows, source.Height - y);
            for (int row = 0; row < rows; row++)
            {
                ReadGrayRow(source, y + row, gray.AsSpan((row * rowLength) + BandMargin, width), threshold);
            }

            Interleave(gray, rowLength, levels);
            DiffuseBand(levels, white, above, twoAbove, width, threshold, kernel);
            for (int row = 0; row < rows; row++)
            {
                PackRow(white.AsSpan(LeadIn + (row * Lag)), row, destination.AsSpan((y + row) * stride, stride));
            }
        }

        return destination;
    }

    /// <summary>Collects the gray levels of each step: byte r of an element is the one of lane r.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Interleave(ReadOnlySpan<byte> gray, int rowLength, Span<ulong> levels)
    {
        for (int i = 0; i < levels.Length; i += 8)
        {
            ReadOnlySpan<byte> first = gray[(BandMargin - LeadIn + i)..];
            Vector256<uint> low = Transpose(first, rowLength - Lag);
            Vector256<uint> high = Transpose(first[(4 * (rowLength - Lag))..], rowLength - Lag);
            (Vector256.WidenLower(low) | (Vector256.WidenLower(high) << 32)).CopyTo(levels[i..]);
            (Vector256.WidenUpper(low) | (Vector256.WidenUpper(high) << 32)).CopyTo(levels[(i + 4)..]);
        }
    }

    /// <summary>Reads eight bytes from each of four rows; element i of the result has byte i of every row.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> Transpose(ReadOnlySpan<byte> rows, int distance)
    {
        Vector256<int> bytes = Vector256.Create(
            BinaryPrimitives.ReadUInt64LittleEndian(rows),
            BinaryPrimitives.ReadUInt64LittleEndian(rows[distance..]),
            BinaryPrimitives.ReadUInt64LittleEndian(rows[(2 * distance)..]),
            BinaryPrimitives.ReadUInt64LittleEndian(rows[(3 * distance)..])).AsInt32();
        return Vector256.Shuffle(
            Vector256.Shuffle(bytes, Vector256.Create(0, 2, 4, 6, 1, 3, 5, 7)).AsByte(),
            Vector256.Create(
                (byte)0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15,
                16, 20, 24, 28, 17, 21, 25, 29, 18, 22, 26, 30, 19, 23, 27, 31)).AsUInt32();
    }

    /// <summary>
    /// Dithers one band. Bit r of an element of <paramref name="white"/> tells whether the pixel of lane r became white in
    /// that step. <paramref name="above"/> and <paramref name="twoAbove"/> are the errors of the last two rows of the band
    /// above, which are replaced by those of this band.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void DiffuseBand(
        ReadOnlySpan<ulong> levels, Span<byte> white, Span<float> above, Span<float> twoAbove, int width, byte threshold, DiffusionKernel kernel)
    {
        Vector256<float> twoAboveWeight0 = Vector256.Create(kernel.WeightFrom(-2, -2));
        Vector256<float> twoAboveWeight1 = Vector256.Create(kernel.WeightFrom(-1, -2));
        Vector256<float> twoAboveWeight2 = Vector256.Create(kernel.WeightFrom(0, -2));
        Vector256<float> twoAboveWeight3 = Vector256.Create(kernel.WeightFrom(1, -2));
        Vector256<float> twoAboveWeight4 = Vector256.Create(kernel.WeightFrom(2, -2));
        Vector256<float> aboveWeight0 = Vector256.Create(kernel.WeightFrom(-2, -1));
        Vector256<float> aboveWeight1 = Vector256.Create(kernel.WeightFrom(-1, -1));
        Vector256<float> aboveWeight2 = Vector256.Create(kernel.WeightFrom(0, -1));
        Vector256<float> aboveWeight3 = Vector256.Create(kernel.WeightFrom(1, -1));
        Vector256<float> aboveWeight4 = Vector256.Create(kernel.WeightFrom(2, -1));
        Vector256<float> weight0 = Vector256.Create(kernel.WeightFrom(-2, 0));
        Vector256<float> weight1 = Vector256.Create(kernel.WeightFrom(-1, 0));
        Vector256<float> thresholds = Vector256.Create((float)threshold);
        Vector256<float> whiteLevel = Vector256.Create(255f);
        bool isSmall = kernel.IsSmall;

        // The errors of one to eight steps ago: in the lanes themselves, in the lanes of the row above, and two rows above.
        Vector256<float> error1 = default, error2 = default;
        Vector256<float> above1 = default, above2 = default, above3 = default, above4 = default, above5 = default;
        Vector256<float> twoAbove4 = default, twoAbove5 = default, twoAbove6 = default, twoAbove7 = default, twoAbove8 = default;
        for (int i = 0; i < levels.Length; i++)
        {
            Vector256<float> incoming = isSmall
                ? (above4 * aboveWeight1) + (above3 * aboveWeight2) + (above2 * aboveWeight3)
                : (twoAbove8 * twoAboveWeight0) + (twoAbove7 * twoAboveWeight1) + (twoAbove6 * twoAboveWeight2)
                    + (twoAbove5 * twoAboveWeight3) + (twoAbove4 * twoAboveWeight4)
                    + (above5 * aboveWeight0) + (above4 * aboveWeight1) + (above3 * aboveWeight2)
                    + (above2 * aboveWeight3) + (above1 * aboveWeight4)
                    + (error2 * weight0);
            Vector256<ushort> level = Vector128.WidenLower(Vector128.CreateScalarUnsafe(levels[i]).AsByte()).ToVector256Unsafe();
            Vector256<float> value = Vector256.ConvertToSingle(Vector256.WidenLower(level).AsInt32()) + (incoming + (error1 * weight1));
            Vector256<float> isWhite = Vector256.GreaterThanOrEqual(value, thresholds);
            Vector256<float> error = value - (isWhite & whiteLevel);

            int t = i - LeadIn;
            if (t < LastLag || t >= width)
            {
                // Some lanes are outside of the image, where there are no pixels and no errors.
                Vector256<int> column = Vector256.Create(t) - Vector256.Create(0, Lag, 2 * Lag, 3 * Lag, 4 * Lag, 5 * Lag, 6 * Lag, LastLag);
                Vector256<float> isInside = Vector256.LessThan(column.AsUInt32(), Vector256.Create((uint)width)).AsSingle();
                isWhite &= isInside;
                error &= isInside;
            }

            white[i] = (byte)isWhite.ExtractMostSignificantBits();

            // What a lane needs from the row above was computed in the lane before it: move every error up by one lane. The one
            // that falls out is for the band below, and lane 0 gets one from the band above.
            int next = BandMargin + t + Lag;
            int done = BandMargin + t - LastLag;
            (error2, error1) = (error1, error);
            (above5, above4, above3, above2) = (above4, above3, above2, above1);
            Vector256<float> moved = NextLane(error);
            above1 = moved.WithElement(0, above[next]);
            above[done] = moved.ToScalar();
            if (!isSmall)
            {
                (twoAbove8, twoAbove7, twoAbove6, twoAbove5) = (twoAbove7, twoAbove6, twoAbove5, twoAbove4);
                moved = NextLane(above4);
                twoAbove4 = moved.WithElement(0, twoAbove[next]);
                twoAbove[done] = moved.ToScalar();
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> NextLane(Vector256<float> value) => Vector256.Shuffle(value, Vector256.Create(7, 0, 1, 2, 3, 4, 5, 6));

    /// <summary>Packs one row to bits, the first pixel in the highest one: pixel x is bit <paramref name="row"/> of element x of <paramref name="white"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void PackRow(ReadOnlySpan<byte> white, int row, Span<byte> destination)
    {
        for (int i = 0; i < destination.Length; i += 4)
        {
            // Move every pixel to the highest bit of its byte.
            uint bits = PackPixels((Vector256.Create(white.Slice(i * 8, 32)).AsUInt64() << (7 - row)).AsByte());
            Span<byte> rest = destination[i..];
            if (!BinaryPrimitives.TryWriteUInt32LittleEndian(rest, bits))
            {
                for (int k = 0; k < rest.Length; k++)
                {
                    rest[k] = (byte)(bits >> (8 * k));
                }
            }
        }
    }

    /// <summary>
    /// Ordered dithering of one row: a pixel is white when its gray level is at least the threshold of its column, which
    /// repeat over the row. Returns how many pixels it did, a multiple of 32.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int OrderRowVectors(ReadOnlySpan<byte> gray, ReadOnlySpan<byte> thresholds, Span<byte> destination)
    {
        Span<byte> repeated = stackalloc byte[32];
        for (int i = 0; i < repeated.Length; i++)
        {
            repeated[i] = thresholds[i % thresholds.Length];
        }

        Vector256<byte> limits = Vector256.Create<byte>(repeated);
        int x = 0;
        for (; x <= gray.Length - 32; x += 32)
        {
            uint bits = PackPixels(Vector256.GreaterThanOrEqual(Vector256.Create(gray.Slice(x, 32)), limits));
            BinaryPrimitives.WriteUInt32LittleEndian(destination[(x >> 3)..], bits);
        }

        return x;
    }

    /// <summary>The highest bit of each byte as four bytes of packed pixels in little-endian order, the first pixel of each in its highest bit.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint PackPixels(Vector256<byte> pixels) =>
        Vector256.Shuffle(
            pixels,
            Vector256.Create(
                (byte)7, 6, 5, 4, 3, 2, 1, 0, 15, 14, 13, 12, 11, 10, 9, 8,
                23, 22, 21, 20, 19, 18, 17, 16, 31, 30, 29, 28, 27, 26, 25, 24)).ExtractMostSignificantBits();
}
