using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace DocuNet.Imaging.Webp;

/// <summary>
/// The normal loop filter of <see cref="Vp8LoopFilter"/> with 128-bit vectors: the 16 pixels along an edge (or 8 of U and
/// 8 of V) are filtered at once, with the same result. An edge is always handled as "lines" parallel to it, from the
/// fourth line before the edge to the fourth line after it; for vertical edges the columns are turned into lines first.
/// </summary>
internal static class Vp8LoopFilterSimd
{
    /// <summary>Lines on each side of an edge that decide about the filter.</summary>
    private const int Reach = 4;

    /// <summary>Filters the edges of one macroblock (luma and chroma) with the normal filter.</summary>
    public static void NormalMacroblock(Vp8Frame frame, int yPosition, int uvPosition, bool left, bool top, FilterInfo info)
    {
        Span<Vector128<byte>> lines = stackalloc Vector128<byte>[Reach + 16];
        VerticalEdges(frame.Y, frame.Y, yPosition, yPosition + (8 * frame.YStride), frame.YStride, 16, left, info, lines);
        VerticalEdges(frame.U, frame.V, uvPosition, uvPosition, frame.UvStride, 8, left, info, lines);
        HorizontalEdges(frame.Y, frame.Y, yPosition, yPosition + 8, frame.YStride, 16, top, info, lines);
        HorizontalEdges(frame.U, frame.V, uvPosition, uvPosition, frame.UvStride, 8, top, info, lines);
    }

    /// <summary>
    /// Filters the left edge and the inner vertical edges of a block <paramref name="size"/> pixels wide: 8 rows from
    /// <paramref name="position1"/> in <paramref name="plane1"/> and 8 from <paramref name="position2"/> in <paramref name="plane2"/>.
    /// </summary>
    private static void VerticalEdges(
        byte[] plane1, byte[] plane2, int position1, int position2, int stride, int size, bool left, FilterInfo info, Span<Vector128<byte>> lines)
    {
        if (!left && !info.Inner)
        {
            return;
        }

        // The lines are the 4 columns before the block, when needed, and those of the block: in groups of 8, of which the
        // last two may overlap.
        int first = left ? 0 : Reach;
        int end = info.Inner ? Reach + size : 2 * Reach;

        for (int line = first; line < end; line += 8)
        {
            int start = Math.Min(line, end - 8);
            LoadColumns(plane1.AsSpan(position1 - Reach + start), plane2.AsSpan(position2 - Reach + start), stride, lines.Slice(start, 8));
        }

        FilterEdges(lines, size, left, info);
        for (int line = first; line < end; line += 8)
        {
            int start = Math.Min(line, end - 8);
            StoreColumns(lines.Slice(start, 8), plane1.AsSpan(position1 - Reach + start), plane2.AsSpan(position2 - Reach + start), stride);
        }
    }

    /// <summary>
    /// Filters the top edge and the inner horizontal edges of a block <paramref name="size"/> pixels high: 8 columns from
    /// <paramref name="position1"/> in <paramref name="plane1"/> and 8 from <paramref name="position2"/> in <paramref name="plane2"/>.
    /// </summary>
    private static void HorizontalEdges(
        byte[] plane1, byte[] plane2, int position1, int position2, int stride, int size, bool top, FilterInfo info, Span<Vector128<byte>> lines)
    {
        if (!top && !info.Inner)
        {
            return;
        }

        int first = top ? 0 : Reach;
        int end = info.Inner ? Reach + size : 2 * Reach;
        for (int line = first; line < end; line++)
        {
            int offset = (line - Reach) * stride;
            lines[line] = LoadPair(plane1.AsSpan(position1 + offset), plane2.AsSpan(position2 + offset));
        }

        FilterEdges(lines, size, top, info);
        for (int line = first; line < end; line++)
        {
            int offset = (line - Reach) * stride;
            StorePair(lines[line], plane1.AsSpan(position1 + offset), plane2.AsSpan(position2 + offset));
        }
    }

    /// <summary>Filters the edge before line 4 when <paramref name="outer"/>, then the inner edges, in this order.</summary>
    private static void FilterEdges(Span<Vector128<byte>> lines, int size, bool outer, FilterInfo info)
    {
        if (outer)
        {
            MacroblockEdge(lines[..(2 * Reach)], info);
        }

        for (int edge = 4; info.Inner && edge < size; edge += 4)
        {
            InnerEdge(lines.Slice(edge, 2 * Reach), info);
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Filters: the lines are p3 p2 p1 p0 | q0 q1 q2 q3, and a filter value of 0 leaves a pixel as it is.

    /// <summary>Filters the edge between two macroblocks: up to three pixels change on each side.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void MacroblockEdge(Span<Vector128<byte>> lines, FilterInfo info)
    {
        Vector128<sbyte> mask = FilterMask(lines, info.Limit + 4, info.Interior);
        Vector128<sbyte> hev = HighVariance(lines, info.HevThreshold);
        Vector128<sbyte> p2 = ToSigned(lines[1]);
        Vector128<sbyte> p1 = ToSigned(lines[2]);
        Vector128<sbyte> p0 = ToSigned(lines[3]);
        Vector128<sbyte> q0 = ToSigned(lines[4]);
        Vector128<sbyte> q1 = ToSigned(lines[5]);
        Vector128<sbyte> q2 = ToSigned(lines[6]);
        Vector128<sbyte> a = AddDifference(Vector128.SubtractSaturate(p1, q1), p0, q0) & mask;

        // High variance: only the two pixels at the edge.
        FilterTwo(a & hev, ref p0, ref q0);

        // Else three pixels on each side, with 27/128, 18/128 and 9/128 of the value.
        a = Vector128.AndNot(a, hev);
        Vector128<short> lower = Vector128.WidenLower(a) * 9;
        Vector128<short> upper = Vector128.WidenUpper(a) * 9;
        Vector128<sbyte> a3 = RoundShift7(lower, upper);
        Vector128<sbyte> a2 = RoundShift7(lower * 2, upper * 2);
        Vector128<sbyte> a1 = RoundShift7(lower * 3, upper * 3);
        lines[1] = ToUnsigned(Vector128.AddSaturate(p2, a3));
        lines[2] = ToUnsigned(Vector128.AddSaturate(p1, a2));
        lines[3] = ToUnsigned(Vector128.AddSaturate(p0, a1));
        lines[4] = ToUnsigned(Vector128.SubtractSaturate(q0, a1));
        lines[5] = ToUnsigned(Vector128.SubtractSaturate(q1, a2));
        lines[6] = ToUnsigned(Vector128.SubtractSaturate(q2, a3));
    }

    /// <summary>Filters an edge between the 4x4 blocks of a macroblock: up to two pixels change on each side.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void InnerEdge(Span<Vector128<byte>> lines, FilterInfo info)
    {
        Vector128<sbyte> mask = FilterMask(lines, info.Limit, info.Interior);
        Vector128<sbyte> hev = HighVariance(lines, info.HevThreshold);
        Vector128<sbyte> p1 = ToSigned(lines[2]);
        Vector128<sbyte> p0 = ToSigned(lines[3]);
        Vector128<sbyte> q0 = ToSigned(lines[4]);
        Vector128<sbyte> q1 = ToSigned(lines[5]);
        Vector128<sbyte> a = AddDifference(Vector128.SubtractSaturate(p1, q1) & hev, p0, q0) & mask;
        Vector128<sbyte> a1 = FilterTwo(a, ref p0, ref q0);

        // Low variance: also the second pixel on each side.
        Vector128<sbyte> a3 = Vector128.AndNot((a1 + Vector128<sbyte>.One) >> 1, hev);
        lines[2] = ToUnsigned(Vector128.AddSaturate(p1, a3));
        lines[3] = ToUnsigned(p0);
        lines[4] = ToUnsigned(q0);
        lines[5] = ToUnsigned(Vector128.SubtractSaturate(q1, a3));
    }

    /// <summary>All bits set where the pixels across the edge differ little enough to be filtered.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<sbyte> FilterMask(Span<Vector128<byte>> lines, int limit, int interior)
    {
        // 4 * |p0 - q0| + |p1 - q1| <= 2 * limit + 1, halved to fit bytes. The limit is at most 193, so saturation keeps the result.
        Vector128<byte> step = AbsoluteDifference(lines[3], lines[4]);
        Vector128<byte> edge = Vector128.AddSaturate(Vector128.AddSaturate(step, step), AbsoluteDifference(lines[2], lines[5]) >> 1);
        Vector128<byte> before = Vector128.Max(AbsoluteDifference(lines[0], lines[1]), AbsoluteDifference(lines[1], lines[2]));
        Vector128<byte> after = Vector128.Max(AbsoluteDifference(lines[7], lines[6]), AbsoluteDifference(lines[6], lines[5]));
        Vector128<byte> near = Vector128.Max(AbsoluteDifference(lines[2], lines[3]), AbsoluteDifference(lines[5], lines[4]));
        Vector128<byte> steepest = Vector128.Max(Vector128.Max(before, after), near);
        return (Vector128.LessThanOrEqual(edge, Vector128.Create((byte)limit))
            & Vector128.LessThanOrEqual(steepest, Vector128.Create((byte)interior))).AsSByte();
    }

    /// <summary>All bits set where the two pixels nearest to the edge differ by more than the threshold on either side.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<sbyte> HighVariance(Span<Vector128<byte>> lines, int threshold) =>
        Vector128.GreaterThan(
            Vector128.Max(AbsoluteDifference(lines[2], lines[3]), AbsoluteDifference(lines[5], lines[4])),
            Vector128.Create((byte)threshold)).AsSByte();

    /// <summary>
    /// <paramref name="value"/> + 3 * (q0 - p0), clamped to -128..127. All three steps go the same way, so saturating each
    /// of them gives the clamped sum.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<sbyte> AddDifference(Vector128<sbyte> value, Vector128<sbyte> p0, Vector128<sbyte> q0)
    {
        Vector128<sbyte> difference = Vector128.SubtractSaturate(q0, p0);
        value = Vector128.AddSaturate(value, difference);
        value = Vector128.AddSaturate(value, difference);
        return Vector128.AddSaturate(value, difference);
    }

    /// <summary>Moves the two pixels at the edge towards each other; returns the amount taken from q0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<sbyte> FilterTwo(Vector128<sbyte> a, ref Vector128<sbyte> p0, ref Vector128<sbyte> q0)
    {
        Vector128<sbyte> a1 = Vector128.AddSaturate(a, Vector128.Create((sbyte)4)) >> 3;
        Vector128<sbyte> a2 = Vector128.AddSaturate(a, Vector128.Create((sbyte)3)) >> 3;
        p0 = Vector128.AddSaturate(p0, a2);
        q0 = Vector128.SubtractSaturate(q0, a1);
        return a1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<sbyte> RoundShift7(Vector128<short> lower, Vector128<short> upper)
    {
        Vector128<short> half = Vector128.Create((short)63);
        return Vector128.Narrow((lower + half) >> 7, (upper + half) >> 7);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> AbsoluteDifference(Vector128<byte> a, Vector128<byte> b) => Vector128.Max(a, b) - Vector128.Min(a, b);

    /// <summary>Moves 0..255 to -128..127, so that saturating arithmetic clamps like the scalar filter.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<sbyte> ToSigned(Vector128<byte> pixels) => (pixels ^ Vector128.Create((byte)0x80)).AsSByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> ToUnsigned(Vector128<sbyte> pixels) => pixels.AsByte() ^ Vector128.Create((byte)0x80);

    // ---------------------------------------------------------------------------------------------------------------
    // Columns to lines and back

    /// <summary>
    /// Loads one line for each of 8 columns: 8 pixels from <paramref name="first"/>, then 8 from <paramref name="second"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void LoadColumns(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second, int stride, Span<Vector128<byte>> lines)
    {
        Span<Vector128<byte>> block = stackalloc Vector128<byte>[8];
        for (int i = 0; i < 4; i++)
        {
            lines[i] = LoadPair(first[(2 * i * stride)..], first[(((2 * i) + 1) * stride)..]);
            lines[4 + i] = LoadPair(second[(2 * i * stride)..], second[(((2 * i) + 1) * stride)..]);
        }

        // Four times: a block of 16 rows of 8 pixels is transposed to 8 rows of 16.
        Interleave(lines, block);
        Interleave(block, lines);
        Interleave(lines, block);
        Interleave(block, lines);
    }

    /// <summary>The reverse of <see cref="LoadColumns"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void StoreColumns(ReadOnlySpan<Vector128<byte>> lines, Span<byte> first, Span<byte> second, int stride)
    {
        // Three times: a block of 8 rows of 16 pixels is transposed to 16 rows of 8.
        Span<Vector128<byte>> once = stackalloc Vector128<byte>[8];
        Span<Vector128<byte>> twice = stackalloc Vector128<byte>[8];
        Span<Vector128<byte>> block = stackalloc Vector128<byte>[8];
        Interleave(lines, once);
        Interleave(once, twice);
        Interleave(twice, block);
        for (int i = 0; i < 4; i++)
        {
            StorePair(block[i], first[(2 * i * stride)..], first[(((2 * i) + 1) * stride)..]);
            StorePair(block[4 + i], second[(2 * i * stride)..], second[(((2 * i) + 1) * stride)..]);
        }
    }

    /// <summary>Loads 8 pixels of each of two places into one vector.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> LoadPair(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second) =>
        Vector128.Create(BinaryPrimitives.ReadUInt64LittleEndian(first), BinaryPrimitives.ReadUInt64LittleEndian(second)).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StorePair(Vector128<byte> pixels, Span<byte> first, Span<byte> second)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(first, pixels.AsUInt64().GetElement(0));
        BinaryPrimitives.WriteUInt64LittleEndian(second, pixels.AsUInt64().GetElement(1));
    }

    /// <summary>
    /// Interleaves the 64 bytes of the first 4 vectors with those of the last 4. This rotates the bits of a byte's index,
    /// 0 to 127, by one place; the index is row * 8 + column before, and column * 16 + row after the fourth time.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Interleave(ReadOnlySpan<Vector128<byte>> source, Span<Vector128<byte>> target)
    {
        source = source[..8];
        target = target[..8];
        Interleave(source[0], source[4], out target[0], out target[1]);
        Interleave(source[1], source[5], out target[2], out target[3]);
        Interleave(source[2], source[6], out target[4], out target[5]);
        Interleave(source[3], source[7], out target[6], out target[7]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Interleave(Vector128<byte> a, Vector128<byte> b, out Vector128<byte> lower, out Vector128<byte> upper)
    {
        lower = (Vector128.WidenLower(a) | (Vector128.WidenLower(b) << 8)).AsByte();
        upper = (Vector128.WidenUpper(a) | (Vector128.WidenUpper(b) << 8)).AsByte();
    }
}
