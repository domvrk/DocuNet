using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace DocuNet.Imaging.Webp;

/// <summary>The conversion of <see cref="Vp8Frame"/> to RGB or RGBA with 128-bit vectors, with the same result as its scalar code.</summary>
internal static class Vp8ColorSimd
{
    /// <summary>Samples handled at once; the rows given to the vector loops are longer than the image by at least as many.</summary>
    private const int Step = 16;

    /// <summary>
    /// Converts the frame to RGB (3 bytes a pixel) or, with an <paramref name="alpha"/> plane, to RGBA (4 bytes a pixel),
    /// from top to bottom: each row is first brought to full chroma resolution, then converted.
    /// </summary>
    public static void ToPixels(Vp8Frame frame, byte[]? alpha, Span<byte> output)
    {
        int width = frame.Width;
        int chromaWidth = (width + 1) >> 1;
        int lastChromaRow = (frame.Height - 1) >> 1;
        int bytesPerPixel = alpha is null ? 3 : 4;
        int stride = width * bytesPerPixel;
        int paddedWidth = width + (2 * Step);
        byte[] nearU = new byte[paddedWidth];
        byte[] nearV = new byte[paddedWidth];
        byte[] farU = new byte[paddedWidth];
        byte[] farV = new byte[paddedWidth];
        byte[] u = new byte[2 * paddedWidth];
        byte[] v = new byte[2 * paddedWidth];
        byte[] paddedAlpha = alpha is null ? [] : new byte[paddedWidth];
        byte[] paddedOutput = new byte[paddedWidth * bytesPerPixel];
        PadRow(frame.U.AsSpan(0, chromaWidth), nearU);
        PadRow(frame.V.AsSpan(0, chromaWidth), nearV);
        for (int y = 0; y < frame.Height; y++)
        {
            // An odd row lies between its nearest chroma row and the next one; for the even row after it, they change roles.
            if ((y & 1) == 0 && y > 0)
            {
                (nearU, farU) = (farU, nearU);
                (nearV, farV) = (farV, nearV);
            }
            else
            {
                int farRow = Math.Min((y + 1) >> 1, lastChromaRow) * frame.UvStride;
                PadRow(frame.U.AsSpan(farRow, chromaWidth), farU);
                PadRow(frame.V.AsSpan(farRow, chromaWidth), farV);
            }

            UpsampleRow(nearU, farU, chromaWidth + 1, u);
            UpsampleRow(nearV, farV, chromaWidth + 1, v);
            alpha?.AsSpan(y * width, width).CopyTo(paddedAlpha);

            // A row may be written over the start of the next one, which comes later; only the last rows need a detour.
            Span<byte> target = output[(y * stride)..];
            bool detour = target.Length < paddedOutput.Length;
            ConvertRow(frame.Y.AsSpan(y * frame.YStride), u.AsSpan(1), v.AsSpan(1), paddedAlpha, width, detour ? paddedOutput : target);
            if (detour)
            {
                paddedOutput.AsSpan(0, stride).CopyTo(target);
            }
        }
    }

    /// <summary>Copies a chroma row with its first and its last sample repeated.</summary>
    private static void PadRow(ReadOnlySpan<byte> row, Span<byte> padded)
    {
        padded[0] = row[0];
        row.CopyTo(padded[1..]);
        padded[row.Length + 1] = row[^1];
    }

    /// <summary>
    /// Interpolates the two pixels between each of <paramref name="pairs"/> pairs of neighboring samples, weighted 9:3:3:1
    /// from the <paramref name="near"/> and the <paramref name="far"/> chroma row. For the first and the last pixel of a
    /// row, which lie outside of the samples, repeated samples give the 3:1 mean of the two rows.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void UpsampleRow(ReadOnlySpan<byte> near, ReadOnlySpan<byte> far, int pairs, Span<byte> output)
    {
        for (int x = 0; x < pairs; x += Step)
        {
            Vector128<byte> near0 = Vector128.Create(near.Slice(x, Step));
            Vector128<byte> near1 = Vector128.Create(near.Slice(x + 1, Step));
            Vector128<byte> far0 = Vector128.Create(far.Slice(x, Step));
            Vector128<byte> far1 = Vector128.Create(far.Slice(x + 1, Step));
            Span<byte> target = output.Slice(2 * x, 2 * Step);
            Upsample(
                Vector128.WidenLower(near0), Vector128.WidenLower(near1), Vector128.WidenLower(far0), Vector128.WidenLower(far1)).CopyTo(target);
            Upsample(
                Vector128.WidenUpper(near0), Vector128.WidenUpper(near1), Vector128.WidenUpper(far0), Vector128.WidenUpper(far1)).CopyTo(target[Step..]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Upsample(Vector128<ushort> near0, Vector128<ushort> near1, Vector128<ushort> far0, Vector128<ushort> far1)
    {
        Vector128<ushort> sum = near0 + near1 + far0 + far1 + Vector128.Create((ushort)8);
        Vector128<ushort> first = (((sum + ((near1 + far0) << 1)) >> 3) + near0) >> 1;
        Vector128<ushort> second = (((sum + ((near0 + far1) << 1)) >> 3) + near1) >> 1;
        return (first | (second << 8)).AsByte();
    }

    /// <summary>
    /// Converts a row with full chroma resolution to RGB, or to RGBA when there is an <paramref name="alpha"/> row. Reads
    /// and writes up to <see cref="Step"/> pixels more than <paramref name="width"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ConvertRow(
        ReadOnlySpan<byte> y, ReadOnlySpan<byte> u, ReadOnlySpan<byte> v, ReadOnlySpan<byte> alpha, int width, Span<byte> output)
    {
        bool rgba = !alpha.IsEmpty;
        int quarter = rgba ? 16 : 12; // bytes of 4 pixels
        for (int x = 0; x < width; x += Step)
        {
            Vector128<byte> yy = Vector128.Create(y.Slice(x, Step));
            Vector128<byte> uu = Vector128.Create(u.Slice(x, Step));
            Vector128<byte> vv = Vector128.Create(v.Slice(x, Step));
            Vector128<byte> aa = rgba ? Vector128.Create(alpha.Slice(x, Step)) : Vector128<byte>.Zero;
            Span<byte> target = output.Slice(x / 4 * quarter, 4 * Step);
            Store(ToRgba(Vector128.WidenLower(yy), Vector128.WidenLower(uu), Vector128.WidenLower(vv), Vector128.WidenLower(aa)), quarter, target);
            Store(ToRgba(Vector128.WidenUpper(yy), Vector128.WidenUpper(uu), Vector128.WidenUpper(vv), Vector128.WidenUpper(aa)), quarter, target[(2 * quarter)..]);
        }
    }

    /// <summary>Converts 8 pixels, in the fixed-point arithmetic of the scalar code; returns two vectors of 4 RGBA pixels.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (Vector128<byte> First, Vector128<byte> Second) ToRgba(Vector128<ushort> y, Vector128<ushort> u, Vector128<ushort> v, Vector128<ushort> a)
    {
        Vector128<ushort> luma = MultiplyHigh(y, 19077);
        Vector128<ushort> r = Clip(luma + MultiplyHigh(v, 26149), Vector128.Create((ushort)14234));
        Vector128<ushort> g = Clip(luma + Vector128.Create((ushort)8708), MultiplyHigh(u, 6419) + MultiplyHigh(v, 13320));
        Vector128<ushort> b = Clip(luma + MultiplyHigh(u, 33050), Vector128.Create((ushort)17685));
        Vector128<ushort> rg = r | (g << 8);
        Vector128<ushort> ba = b | (a << 8);
        return ((Vector128.WidenLower(rg) | (Vector128.WidenLower(ba) << 16)).AsByte(), (Vector128.WidenUpper(rg) | (Vector128.WidenUpper(ba) << 16)).AsByte());
    }

    /// <summary>Stores 8 pixels: all 4 bytes of each when a <paramref name="quarter"/> has 16 bytes, else without alpha.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store((Vector128<byte> First, Vector128<byte> Second) pixels, int quarter, Span<byte> target)
    {
        (Vector128<byte> first, Vector128<byte> second) = pixels;
        if (quarter == 12)
        {
            Vector128<byte> dropAlpha = Vector128.Create((byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 255, 255, 255, 255);
            first = Vector128.Shuffle(first, dropAlpha);
            second = Vector128.Shuffle(second, dropAlpha);
        }

        first.CopyTo(target);
        second.CopyTo(target[quarter..]);
    }

    /// <summary>samples * coefficient / 256 for samples of 8 bits: exact, with products of at most 16 bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> MultiplyHigh(Vector128<ushort> samples, int coefficient) =>
        (samples * (ushort)(coefficient >> 8)) + ((samples * (ushort)(coefficient & 0xFF)) >> 8);

    /// <summary>(value - offset) / 64, clamped to 0..255.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> Clip(Vector128<ushort> value, Vector128<ushort> offset) =>
        Vector128.Min(Vector128.SubtractSaturate(value, offset) >> 6, Vector128.Create((ushort)255));
}
