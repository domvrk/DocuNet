using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace DocuNet.Imaging.Jpeg;

/// <content>Upsampling and color conversion of three-component frames.</content>
internal sealed partial class JpegDecoder
{
    /// <summary>Upsamples rows and converts them to RGB, unless the samples are RGB already.</summary>
    private void ConvertRows(Frame frame, int[][] columns, bool isRgb, int startY, int endY, byte[] rgb)
    {
        int startX = frame.IsLarge ? ConvertWithVectors(frame, isRgb, startY, endY, rgb) : 0;
        if (startX < frame.Width)
        {
            ConvertColumns(frame, columns, isRgb, startX, startY, endY, rgb);
        }
    }

    /// <summary>
    /// The pixels from column <paramref name="startX"/> on. This loop has a method of its own to keep it quick to compile,
    /// which the first small image of a process waits for.
    /// </summary>
    private void ConvertColumns(Frame frame, int[][] columns, bool isRgb, int startX, int startY, int endY, byte[] rgb)
    {
        int width = frame.Width;
        int[] columns0 = columns[0];
        int[] columns1 = columns[1];
        int[] columns2 = columns[2];
        for (int y = startY; y < endY; y++)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> row0 = SampleRow(frame, 0, y);
            ReadOnlySpan<byte> row1 = SampleRow(frame, 1, y);
            ReadOnlySpan<byte> row2 = SampleRow(frame, 2, y);
            Span<byte> output = rgb.AsSpan(y * width * 3, width * 3);
            for (int x = startX; x < width; x++)
            {
                byte c0 = row0[columns0[x]];
                byte c1 = row1[columns1[x]];
                byte c2 = row2[columns2[x]];
                if (isRgb)
                {
                    output[x * 3] = c0;
                    output[(x * 3) + 1] = c1;
                    output[(x * 3) + 2] = c2;
                }
                else
                {
                    YCbCrToRgb(c0, c1, c2, output.Slice(x * 3, 3));
                }
            }
        }
    }

    private static ReadOnlySpan<byte> SampleRow(Frame frame, int component, int y)
    {
        Component c = frame.Components[component];
        return c.PlaneRow(y * c.V / frame.MaxV);
    }

    /// <summary>
    /// Converts 16 pixels at a time, with exactly the results of <see cref="ConvertColumns"/>. Returns the column up to which the
    /// rows are done: 0 for unusual sampling factors.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private int ConvertWithVectors(Frame frame, bool isRgb, int startY, int endY, byte[] rgb)
    {
        int chromaH = frame.Components[1].H;
        bool halved = chromaH * 2 == frame.MaxH;
        if (!Vector128.IsHardwareAccelerated || !BitConverter.IsLittleEndian || frame.Components[0].H != frame.MaxH
            || frame.Components[2].H != chromaH || !(halved || chromaH == frame.MaxH))
        {
            return 0;
        }

        int width = frame.Width;
        int endX = width & ~15;
        for (int y = startY; y < endY; y++)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> row0 = SampleRow(frame, 0, y);
            ReadOnlySpan<byte> row1 = SampleRow(frame, 1, y);
            ReadOnlySpan<byte> row2 = SampleRow(frame, 2, y);
            Span<byte> output = rgb.AsSpan(y * width * 3, width * 3);
            for (int x = 0; x < endX; x += 16)
            {
                Vector128<byte> r = Vector128.Create(row0.Slice(x, 16));
                Vector128<byte> g = halved ? LoadTwice(row1[(x / 2)..]) : Vector128.Create(row1.Slice(x, 16));
                Vector128<byte> b = halved ? LoadTwice(row2[(x / 2)..]) : Vector128.Create(row2.Slice(x, 16));
                if (!isRgb)
                {
                    YCbCrToRgb(ref r, ref g, ref b);
                }

                Interleave(r, g, b, output.Slice(x * 3, 48));
            }
        }

        return endX;
    }

    /// <summary>The first eight samples, each twice.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> LoadTwice(ReadOnlySpan<byte> samples) => Vector128.Shuffle(
        Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(samples)).AsByte(),
        Vector128.Create((byte)0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7));

    /// <summary>The 16.16 fixed-point formula of the scalar conversion.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void YCbCrToRgb(ref Vector128<byte> yOrR, ref Vector128<byte> cbOrG, ref Vector128<byte> crOrB)
    {
        Vector128<short> center = Vector128.Create((short)128);
        (Vector128<ushort> yLow, Vector128<ushort> yHigh) = Vector128.Widen(yOrR);
        (Vector128<ushort> cbLow, Vector128<ushort> cbHigh) = Vector128.Widen(cbOrG);
        (Vector128<ushort> crLow, Vector128<ushort> crHigh) = Vector128.Widen(crOrB);
        ToRgb(yLow.AsInt16(), cbLow.AsInt16() - center, crLow.AsInt16() - center, out Vector128<short> rLow, out Vector128<short> gLow, out Vector128<short> bLow);
        ToRgb(yHigh.AsInt16(), cbHigh.AsInt16() - center, crHigh.AsInt16() - center, out Vector128<short> rHigh, out Vector128<short> gHigh, out Vector128<short> bHigh);
        yOrR = Vector128.Narrow(rLow, rHigh).AsByte();
        cbOrG = Vector128.Narrow(gLow, gHigh).AsByte();
        crOrB = Vector128.Narrow(bLow, bHigh).AsByte();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ToRgb(
        Vector128<short> y, Vector128<short> cb, Vector128<short> cr, out Vector128<short> r, out Vector128<short> g, out Vector128<short> b)
    {
        (Vector128<int> cb0, Vector128<int> cb1) = Vector128.Widen(cb);
        (Vector128<int> cr0, Vector128<int> cr1) = Vector128.Widen(cr);
        Vector128<int> half = Vector128.Create(32768);
        r = Clamp(y + Vector128.Narrow(((cr0 * 91881) + half) >> 16, ((cr1 * 91881) + half) >> 16));
        g = Clamp(y + Vector128.Narrow(((cb0 * -22554) - (cr0 * 46802) + half) >> 16, ((cb1 * -22554) - (cr1 * 46802) + half) >> 16));
        b = Clamp(y + Vector128.Narrow(((cb0 * 116130) + half) >> 16, ((cb1 * 116130) + half) >> 16));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Clamp(Vector128<short> value) =>
        Vector128.Min(Vector128.Max(value, Vector128<short>.Zero), Vector128.Create((short)255));

    /// <summary>Writes 16 pixels of three bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Interleave(Vector128<byte> r, Vector128<byte> g, Vector128<byte> b, Span<byte> output)
    {
        const byte No = 255; // selects a zero
        (Vector128.Shuffle(r, Vector128.Create((byte)0, No, No, 1, No, No, 2, No, No, 3, No, No, 4, No, No, 5))
            | Vector128.Shuffle(g, Vector128.Create(No, (byte)0, No, No, 1, No, No, 2, No, No, 3, No, No, 4, No, No))
            | Vector128.Shuffle(b, Vector128.Create(No, No, (byte)0, No, No, 1, No, No, 2, No, No, 3, No, No, 4, No))).CopyTo(output);
        (Vector128.Shuffle(r, Vector128.Create(No, No, (byte)6, No, No, 7, No, No, 8, No, No, 9, No, No, 10, No))
            | Vector128.Shuffle(g, Vector128.Create((byte)5, No, No, 6, No, No, 7, No, No, 8, No, No, 9, No, No, 10))
            | Vector128.Shuffle(b, Vector128.Create(No, (byte)5, No, No, 6, No, No, 7, No, No, 8, No, No, 9, No, No))).CopyTo(output[16..]);
        (Vector128.Shuffle(r, Vector128.Create(No, (byte)11, No, No, 12, No, No, 13, No, No, 14, No, No, 15, No, No))
            | Vector128.Shuffle(g, Vector128.Create(No, No, (byte)11, No, No, 12, No, No, 13, No, No, 14, No, No, 15, No))
            | Vector128.Shuffle(b, Vector128.Create((byte)10, No, No, 11, No, No, 12, No, No, 13, No, No, 14, No, No, 15))).CopyTo(output[32..]);
    }
}
