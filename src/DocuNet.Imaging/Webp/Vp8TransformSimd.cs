using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace DocuNet.Imaging.Webp;

/// <summary>The inverse DCT of <see cref="Vp8Predictors"/> with 128-bit vectors: the same 32-bit arithmetic, four columns at a time.</summary>
internal static class Vp8TransformSimd
{
    /// <summary>Adds the inverse DCT of a 4x4 block of dequantized coefficients (raster order) to the prediction in place.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void InverseTransformAdd(ReadOnlySpan<short> input, Span<byte> pixels, int stride)
    {
        Vector128<short> upper = Vector128.Create(input[..8]);
        Vector128<short> lower = Vector128.Create(input.Slice(8, 8));
        Vector128<int> row0 = Vector128.WidenLower(upper);
        Vector128<int> row1 = Vector128.WidenUpper(upper);
        Vector128<int> row2 = Vector128.WidenLower(lower);
        Vector128<int> row3 = Vector128.WidenUpper(lower);
        Transform(ref row0, ref row1, ref row2, ref row3);
        row0 += Vector128.Create(4); // rounds the shift by 3 below
        Transform(ref row0, ref row1, ref row2, ref row3);

        // Clamping the residuals to 16 bits does not change the clamped sums.
        Vector128<short> residual01 = Vector128.NarrowWithSaturation(row0 >> 3, row1 >> 3);
        Vector128<short> residual23 = Vector128.NarrowWithSaturation(row2 >> 3, row3 >> 3);
        Span<byte> line1 = pixels[stride..];
        Span<byte> line2 = pixels[(2 * stride)..];
        Span<byte> line3 = pixels[(3 * stride)..];
        Vector128<byte> prediction = Vector128.Create(
            BinaryPrimitives.ReadUInt32LittleEndian(pixels),
            BinaryPrimitives.ReadUInt32LittleEndian(line1),
            BinaryPrimitives.ReadUInt32LittleEndian(line2),
            BinaryPrimitives.ReadUInt32LittleEndian(line3)).AsByte();
        Vector128<short> sum01 = Vector128.AddSaturate(Vector128.WidenLower(prediction).AsInt16(), residual01);
        Vector128<short> sum23 = Vector128.AddSaturate(Vector128.WidenUpper(prediction).AsInt16(), residual23);
        Vector128<uint> result = Vector128.NarrowWithSaturation(
            Vector128.Max(sum01, Vector128<short>.Zero).AsUInt16(), Vector128.Max(sum23, Vector128<short>.Zero).AsUInt16()).AsUInt32();
        BinaryPrimitives.WriteUInt32LittleEndian(pixels, result.GetElement(0));
        BinaryPrimitives.WriteUInt32LittleEndian(line1, result.GetElement(1));
        BinaryPrimitives.WriteUInt32LittleEndian(line2, result.GetElement(2));
        BinaryPrimitives.WriteUInt32LittleEndian(line3, result.GetElement(3));
    }

    /// <summary>One pass over the columns; the result is transposed.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transform(ref Vector128<int> row0, ref Vector128<int> row1, ref Vector128<int> row2, ref Vector128<int> row3)
    {
        Vector128<int> a = row0 + row2;
        Vector128<int> b = row0 - row2;
        Vector128<int> c = Multiply2(row1) - Multiply1(row3);
        Vector128<int> e = Multiply1(row1) + Multiply2(row3);
        Vector128<int> out0 = a + e;
        Vector128<int> out1 = b + c;
        Vector128<int> out2 = b - c;
        Vector128<int> out3 = a - e;
        Vector128<int> even0 = Interleave(out0, out2, false);
        Vector128<int> even1 = Interleave(out0, out2, true);
        Vector128<int> odd0 = Interleave(out1, out3, false);
        Vector128<int> odd1 = Interleave(out1, out3, true);
        row0 = Interleave(even0, odd0, false);
        row1 = Interleave(even0, odd0, true);
        row2 = Interleave(even1, odd1, false);
        row3 = Interleave(even1, odd1, true);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Interleave(Vector128<int> first, Vector128<int> second, bool upper)
    {
        Vector128<uint> a = first.AsUInt32();
        Vector128<uint> b = second.AsUInt32();
        return upper
            ? (Vector128.WidenUpper(a) | (Vector128.WidenUpper(b) << 32)).AsInt32()
            : (Vector128.WidenLower(a) | (Vector128.WidenLower(b) << 32)).AsInt32();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Multiply1(Vector128<int> value) => ((value * 20091) >> 16) + value;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Multiply2(Vector128<int> value) => (value * 35468) >> 16;
}
