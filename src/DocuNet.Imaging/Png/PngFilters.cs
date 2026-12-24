using System.Runtime.Intrinsics;

namespace DocuNet.Imaging.Png;

/// <summary>
/// The PNG row filters (encode direction) and the residual score used to choose between them. Encoding only reads
/// unfiltered bytes, so every filter vectorizes; the results are identical to the scalar definition on all hardware.
/// </summary>
internal static class PngFilters
{
    /// <summary>The number of PNG filter types: None, Sub, Up, Average and Paeth.</summary>
    public const int Count = 5;

    /// <summary>Vectors summed into 16-bit lanes before widening: each adds at most 2 * 128, so 255 is the limit.</summary>
    private const int MaxVectorsPerBlock = 255;

    /// <summary>A filter's prediction of a byte from its left, upper and upper-left neighbours.</summary>
    private interface IPredictor
    {
        static abstract int Predict(int left, int up, int upLeft);

        static abstract Vector128<byte> Predict(Vector128<byte> left, Vector128<byte> up, Vector128<byte> upLeft);

        static abstract Vector256<byte> Predict(Vector256<byte> left, Vector256<byte> up, Vector256<byte> upLeft);
    }

    /// <summary>Writes the residuals of <paramref name="row"/> under the given filter type to <paramref name="output"/>.</summary>
    /// <param name="filter">The PNG filter type, 0 to 4.</param>
    /// <param name="row">The unfiltered row.</param>
    /// <param name="prior">The unfiltered row above (zeros for the first row), as long as <paramref name="row"/>.</param>
    /// <param name="bpp">Bytes per complete pixel, at least 1.</param>
    /// <param name="output">Receives the residuals; at least as long as <paramref name="row"/>.</param>
    public static void Apply(int filter, ReadOnlySpan<byte> row, ReadOnlySpan<byte> prior, int bpp, Span<byte> output)
    {
        switch (filter)
        {
            case 0:
                row.CopyTo(output);
                break;
            case 1:
                Apply<Sub>(row, prior, bpp, output);
                break;
            case 2:
                Apply<Up>(row, prior, bpp, output);
                break;
            case 3:
                Apply<Average>(row, prior, bpp, output);
                break;
            case 4:
                Apply<PaethPredictor>(row, prior, bpp, output);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(filter), filter, "PNG: unknown filter type");
        }
    }

    /// <summary>The sum of the absolute values of the residuals taken as signed bytes (-128 counts as 128).</summary>
    public static long Score(ReadOnlySpan<byte> filtered)
    {
        long sum = 0;
        int i = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            while (filtered.Length - i >= Vector256<byte>.Count)
            {
                int vectors = Math.Min((filtered.Length - i) / Vector256<byte>.Count, MaxVectorsPerBlock);
                Vector256<ushort> block = Vector256<ushort>.Zero;
                for (; vectors > 0; vectors--, i += Vector256<byte>.Count)
                {
                    Vector256<byte> v = Vector256.Create(filtered.Slice(i, Vector256<byte>.Count));
                    Vector256<byte> magnitude = Vector256.Min(v, Vector256<byte>.Zero - v);
                    block += Vector256.WidenLower(magnitude) + Vector256.WidenUpper(magnitude);
                }

                sum += Vector256.Sum(Vector256.WidenLower(block) + Vector256.WidenUpper(block));
            }
        }

        if (Vector128.IsHardwareAccelerated)
        {
            while (filtered.Length - i >= Vector128<byte>.Count)
            {
                int vectors = Math.Min((filtered.Length - i) / Vector128<byte>.Count, MaxVectorsPerBlock);
                Vector128<ushort> block = Vector128<ushort>.Zero;
                for (; vectors > 0; vectors--, i += Vector128<byte>.Count)
                {
                    Vector128<byte> v = Vector128.Create(filtered.Slice(i, Vector128<byte>.Count));
                    Vector128<byte> magnitude = Vector128.Min(v, Vector128<byte>.Zero - v);
                    block += Vector128.WidenLower(magnitude) + Vector128.WidenUpper(magnitude);
                }

                sum += Vector128.Sum(Vector128.WidenLower(block) + Vector128.WidenUpper(block));
            }
        }

        for (; i < filtered.Length; i++)
        {
            byte b = filtered[i];
            sum += b < 128 ? b : 256 - b; // |(sbyte)b| without the Math.Abs(-128) overflow
        }

        return sum;
    }

    private static void Apply<TPredictor>(ReadOnlySpan<byte> row, ReadOnlySpan<byte> prior, int bpp, Span<byte> output)
        where TPredictor : struct, IPredictor
    {
        // The first pixel has no left neighbours: they count as zero.
        int i = 0;
        for (; i < Math.Min(bpp, row.Length); i++)
        {
            output[i] = (byte)(row[i] - TPredictor.Predict(0, prior[i], 0));
        }

        if (Vector256.IsHardwareAccelerated)
        {
            for (; i <= row.Length - Vector256<byte>.Count; i += Vector256<byte>.Count)
            {
                Vector256<byte> predicted = TPredictor.Predict(
                    Vector256.Create(row.Slice(i - bpp, Vector256<byte>.Count)),
                    Vector256.Create(prior.Slice(i, Vector256<byte>.Count)),
                    Vector256.Create(prior.Slice(i - bpp, Vector256<byte>.Count)));
                (Vector256.Create(row.Slice(i, Vector256<byte>.Count)) - predicted).CopyTo(output[i..]);
            }
        }

        if (Vector128.IsHardwareAccelerated)
        {
            for (; i <= row.Length - Vector128<byte>.Count; i += Vector128<byte>.Count)
            {
                Vector128<byte> predicted = TPredictor.Predict(
                    Vector128.Create(row.Slice(i - bpp, Vector128<byte>.Count)),
                    Vector128.Create(prior.Slice(i, Vector128<byte>.Count)),
                    Vector128.Create(prior.Slice(i - bpp, Vector128<byte>.Count)));
                (Vector128.Create(row.Slice(i, Vector128<byte>.Count)) - predicted).CopyTo(output[i..]);
            }
        }

        for (; i < row.Length; i++)
        {
            output[i] = (byte)(row[i] - TPredictor.Predict(row[i - bpp], prior[i], prior[i - bpp]));
        }
    }

    private readonly struct Sub : IPredictor
    {
        public static int Predict(int left, int up, int upLeft) => left;

        public static Vector128<byte> Predict(Vector128<byte> left, Vector128<byte> up, Vector128<byte> upLeft) => left;

        public static Vector256<byte> Predict(Vector256<byte> left, Vector256<byte> up, Vector256<byte> upLeft) => left;
    }

    private readonly struct Up : IPredictor
    {
        public static int Predict(int left, int up, int upLeft) => up;

        public static Vector128<byte> Predict(Vector128<byte> left, Vector128<byte> up, Vector128<byte> upLeft) => up;

        public static Vector256<byte> Predict(Vector256<byte> left, Vector256<byte> up, Vector256<byte> upLeft) => up;
    }

    /// <summary>The vector forms use floor((a + b) / 2) = (a &amp; b) + ((a ^ b) >> 1), which cannot overflow a byte.</summary>
    private readonly struct Average : IPredictor
    {
        public static int Predict(int left, int up, int upLeft) => (left + up) >> 1;

        public static Vector128<byte> Predict(Vector128<byte> left, Vector128<byte> up, Vector128<byte> upLeft) =>
            (left & up) + ((left ^ up) >>> 1);

        public static Vector256<byte> Predict(Vector256<byte> left, Vector256<byte> up, Vector256<byte> upLeft) =>
            (left & up) + ((left ^ up) >>> 1);
    }

    /// <summary>The vector forms work in 16-bit lanes, as the distances span -510 to 510.</summary>
    private readonly struct PaethPredictor : IPredictor
    {
        public static int Predict(int left, int up, int upLeft) => PngDecoder.Paeth(left, up, upLeft);

        public static Vector128<byte> Predict(Vector128<byte> left, Vector128<byte> up, Vector128<byte> upLeft) =>
            Vector128.Narrow(
                Select(Vector128.WidenLower(left).AsInt16(), Vector128.WidenLower(up).AsInt16(), Vector128.WidenLower(upLeft).AsInt16()),
                Select(Vector128.WidenUpper(left).AsInt16(), Vector128.WidenUpper(up).AsInt16(), Vector128.WidenUpper(upLeft).AsInt16()));

        public static Vector256<byte> Predict(Vector256<byte> left, Vector256<byte> up, Vector256<byte> upLeft) =>
            Vector256.Narrow(
                Select(Vector256.WidenLower(left).AsInt16(), Vector256.WidenLower(up).AsInt16(), Vector256.WidenLower(upLeft).AsInt16()),
                Select(Vector256.WidenUpper(left).AsInt16(), Vector256.WidenUpper(up).AsInt16(), Vector256.WidenUpper(upLeft).AsInt16()));

        private static Vector128<ushort> Select(Vector128<short> left, Vector128<short> up, Vector128<short> upLeft)
        {
            // With p = left + up - upLeft: |p - left|, |p - up| and |p - upLeft|.
            Vector128<short> toLeft = Vector128.Abs(up - upLeft);
            Vector128<short> toUp = Vector128.Abs(left - upLeft);
            Vector128<short> toUpLeft = Vector128.Abs(left + up - upLeft - upLeft);
            Vector128<short> useLeft = Vector128.LessThanOrEqual(toLeft, toUp) & Vector128.LessThanOrEqual(toLeft, toUpLeft);
            Vector128<short> useUp = Vector128.LessThanOrEqual(toUp, toUpLeft);
            return Vector128.ConditionalSelect(useLeft, left, Vector128.ConditionalSelect(useUp, up, upLeft)).AsUInt16();
        }

        private static Vector256<ushort> Select(Vector256<short> left, Vector256<short> up, Vector256<short> upLeft)
        {
            Vector256<short> toLeft = Vector256.Abs(up - upLeft);
            Vector256<short> toUp = Vector256.Abs(left - upLeft);
            Vector256<short> toUpLeft = Vector256.Abs(left + up - upLeft - upLeft);
            Vector256<short> useLeft = Vector256.LessThanOrEqual(toLeft, toUp) & Vector256.LessThanOrEqual(toLeft, toUpLeft);
            Vector256<short> useUp = Vector256.LessThanOrEqual(toUp, toUpLeft);
            return Vector256.ConditionalSelect(useLeft, left, Vector256.ConditionalSelect(useUp, up, upLeft)).AsUInt16();
        }
    }
}
