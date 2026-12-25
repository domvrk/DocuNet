using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace DocuNet.Imaging.Png;

/// <summary>Reverses the PNG scanline filters (PNG §9) with vectors.</summary>
/// <remarks>
/// <para>
/// Up depends only on the row above, so it runs whole vectors at a time. Sub, Average and Paeth need the pixel just
/// reconstructed, so they go pixel by pixel, all bytes of a pixel at once, keeping that pixel in a register.
/// </para>
/// <para>
/// Every pixel step loads and stores 8 bytes, whatever the pixel size: the bytes past the pixel are overwritten by the
/// following steps. The last bytes of a row, short rows, and everything on a machine without vectors, go byte by byte.
/// </para>
/// <para>
/// The vector methods are compiled optimized at once: vector code is very slow before that, which the first large image
/// would pay for. Compiling takes longer than decoding an icon, so short rows do without them.
/// </para>
/// </remarks>
internal static class PngUnfilter
{
    /// <summary>The bytes loaded and stored for one pixel; no PNG pixel is larger.</summary>
    private const int Step = sizeof(ulong);

    /// <summary>The shortest row, in bytes, for which the vector methods are used.</summary>
    private const int MinVectorRow = 100;

    /// <summary>
    /// Reconstructs one scanline. Returns false, with <paramref name="row"/> unchanged, when <paramref name="filter"/> is
    /// not a PNG filter type.
    /// </summary>
    /// <param name="filter">The filter type byte.</param>
    /// <param name="filtered">The filtered scanline.</param>
    /// <param name="prior">The reconstructed scanline above (zeros for the first), as long as <paramref name="filtered"/>.</param>
    /// <param name="row">Receives the scanline; as long as <paramref name="filtered"/> and not overlapping the other two.</param>
    /// <param name="bpp">Bytes per pixel, at least 1 and at most 8.</param>
    public static bool TryApply(byte filter, ReadOnlySpan<byte> filtered, ReadOnlySpan<byte> prior, Span<byte> row, int bpp)
    {
        if (filter > 4)
        {
            return false;
        }

        if (filter == 0)
        {
            filtered.CopyTo(row);
            return true;
        }

        int done = 0;
        if (Vector128.IsHardwareAccelerated && filtered.Length >= MinVectorRow)
        {
            done = filter switch
            {
                1 => Sub(filtered, row, bpp),
                2 => Up(filtered, prior, row),
                3 => Average(filtered, prior, row, bpp),
                _ => Paeth(filtered, prior, row, bpp),
            };
        }

        ApplyBytes(filter, filtered, prior, row, bpp, done);
        return true;
    }

    /// <summary>Reconstructs the bytes of a scanline from <paramref name="start"/> on, one at a time.</summary>
    private static void ApplyBytes(byte filter, ReadOnlySpan<byte> filtered, ReadOnlySpan<byte> prior, Span<byte> row, int bpp, int start)
    {
        for (int i = start; i < filtered.Length; i++)
        {
            int left = i >= bpp ? row[i - bpp] : 0;
            int predicted = filter switch
            {
                1 => left,
                2 => prior[i],
                3 => (left + prior[i]) >> 1,
                _ => PngDecoder.Paeth(left, prior[i], i >= bpp ? prior[i - bpp] : 0),
            };
            row[i] = (byte)(filtered[i] + predicted);
        }
    }

    // The vector methods return the number of bytes they reconstructed.

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int Sub(ReadOnlySpan<byte> filtered, Span<byte> row, int bpp)
    {
        int i = 0;
        Vector128<byte> left = default;
        for (; i <= filtered.Length - Step; i += bpp)
        {
            left += Load(filtered, i);
            Store(left, row, i);
        }

        return i;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int Up(ReadOnlySpan<byte> filtered, ReadOnlySpan<byte> prior, Span<byte> row)
    {
        int i = 0;
        for (; i <= filtered.Length - Vector<byte>.Count; i += Vector<byte>.Count)
        {
            (new Vector<byte>(filtered[i..]) + new Vector<byte>(prior[i..])).CopyTo(row[i..]);
        }

        return i;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int Average(ReadOnlySpan<byte> filtered, ReadOnlySpan<byte> prior, Span<byte> row, int bpp)
    {
        int i = 0;
        Vector128<byte> left = default;
        for (; i <= filtered.Length - Step; i += bpp)
        {
            // (left + up) / 2 without a ninth bit: the common bits, plus half of the differing ones.
            Vector128<byte> up = Load(prior, i);
            Vector128<byte> half = Vector128.ShiftRightLogical(((left ^ up) & Vector128.Create((byte)0xFE)).AsUInt16(), 1).AsByte();
            left = Load(filtered, i) + (left & up) + half;
            Store(left, row, i);
        }

        return i;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int Paeth(ReadOnlySpan<byte> filtered, ReadOnlySpan<byte> prior, Span<byte> row, int bpp)
    {
        // In 16-bit lanes. With t = 3 * upLeft - left - up, the predictor is the larger of left and up when
        // t <= min(left, up), else the smaller one when t >= max(left, up), else upLeft: the same choice as
        // PngDecoder.Paeth, ties included, in fewer steps that wait for the pixel before.
        int i = 0;
        Vector128<short> left = default;
        Vector128<short> upLeft = default;
        for (; i <= filtered.Length - Step; i += bpp)
        {
            Vector128<short> up = Vector128.WidenLower(Load(prior, i)).AsInt16();
            Vector128<short> threshold = upLeft + upLeft + upLeft - up - left;
            Vector128<short> smaller = Vector128.Min(left, up);
            Vector128<short> larger = Vector128.Max(left, up);
            Vector128<short> predicted = Vector128.ConditionalSelect(
                Vector128.GreaterThan(threshold, smaller),
                Vector128.ConditionalSelect(Vector128.GreaterThan(larger, threshold), upLeft, smaller),
                larger);
            left = (predicted + Vector128.WidenLower(Load(filtered, i)).AsInt16()) & Vector128.Create((short)0xFF);
            Store(Vector128.Narrow(left, left).AsByte(), row, i);
            upLeft = up;
        }

        return i;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Load(ReadOnlySpan<byte> source, int offset) =>
        Vector128.CreateScalarUnsafe(BinaryPrimitives.ReadUInt64LittleEndian(source[offset..])).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Vector128<byte> pixel, Span<byte> target, int offset) =>
        BinaryPrimitives.WriteUInt64LittleEndian(target[offset..], pixel.AsUInt64().ToScalar());
}
