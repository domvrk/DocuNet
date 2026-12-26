using System.Runtime.CompilerServices;

namespace DocuNet.Imaging.Webp;

/// <summary>
/// The intra predictors and the inverse DCT of VP8 (RFC 6386 §12, §14.3), working in place on a buffer whose row above
/// and column to the left of the predicted block hold the neighboring samples.
/// </summary>
internal static class Vp8Predictors
{
    /// <summary>16x16 and 8x8 DC prediction without the left samples.</summary>
    public const int DcNoLeft = 4;

    /// <summary>16x16 and 8x8 DC prediction without the top samples.</summary>
    public const int DcNoTop = 5;

    /// <summary>16x16 and 8x8 DC prediction with neither (128).</summary>
    public const int DcNoTopLeft = 6;

    public static void Predict16(int mode, byte[] buffer, int position, int stride) => PredictBlock(mode, buffer, position, stride, 16, 5);

    public static void Predict8(int mode, byte[] buffer, int position, int stride) => PredictBlock(mode, buffer, position, stride, 8, 4);

    /// <summary>Inlined, so that the copies and fills of a row have a size known to the compiler.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PredictBlock(int mode, byte[] buffer, int position, int stride, int size, int shift)
    {
        int top = position - stride;
        switch (mode)
        {
            case 1: // TM
                TrueMotion(buffer, position, stride, size);
                return;
            case 2: // V
                for (int y = 0; y < size; y++)
                {
                    buffer.AsSpan(top, size).CopyTo(buffer.AsSpan(position + (y * stride), size));
                }

                return;
            case 3: // H
                for (int y = 0; y < size; y++)
                {
                    int row = position + (y * stride);
                    buffer.AsSpan(row, size).Fill(buffer[row - 1]);
                }

                return;
        }

        int dc;
        if (mode == DcNoTopLeft)
        {
            dc = 0x80;
        }
        else
        {
            int sum = 0;
            for (int i = 0; i < size; i++)
            {
                if (mode != DcNoTop)
                {
                    sum += buffer[top + i];
                }

                if (mode != DcNoLeft)
                {
                    sum += buffer[position + (i * stride) - 1];
                }
            }

            dc = mode == 0 ? (sum + size) >> shift : (sum + (size >> 1)) >> (shift - 1);
        }

        for (int y = 0; y < size; y++)
        {
            buffer.AsSpan(position + (y * stride), size).Fill((byte)dc);
        }
    }

    private static void TrueMotion(byte[] buffer, int position, int stride, int size)
    {
        int top = position - stride;
        int topLeft = buffer[top - 1];
        for (int y = 0; y < size; y++)
        {
            int row = position + (y * stride);
            int left = buffer[row - 1] - topLeft;
            for (int x = 0; x < size; x++)
            {
                buffer[row + x] = Clip8(buffer[top + x] + left);
            }
        }
    }

    private static byte Clip8(int value) => (byte)Math.Clamp(value, 0, 255);

    private static byte Avg3(int first, int middle, int last) => (byte)((first + (2 * middle) + last + 2) >> 2);

    private static byte Avg2(int first, int second) => (byte)((first + second + 1) >> 1);

    /// <summary>Predicts a 4x4 sub-block with one of the ten modes (numbered as in RFC 6386: B_DC_PRED = 0 to B_HU_PRED = 9).</summary>
    public static void Predict4(int mode, byte[] d, int p, int s)
    {
        int t = p - s;
        switch (mode)
        {
            case 0: // DC
            {
                int dc = 4;
                for (int i = 0; i < 4; i++)
                {
                    dc += d[t + i] + d[p + (i * s) - 1];
                }

                Fill4(d, p, s, (byte)(dc >> 3));
                break;
            }

            case 1: // TM
                TrueMotion(d, p, s, 4);
                break;
            case 2: // VE
            {
                byte a = Avg3(d[t - 1], d[t], d[t + 1]);
                byte b = Avg3(d[t], d[t + 1], d[t + 2]);
                byte c = Avg3(d[t + 1], d[t + 2], d[t + 3]);
                byte e = Avg3(d[t + 2], d[t + 3], d[t + 4]);
                for (int y = 0; y < 4; y++)
                {
                    int r = p + (y * s);
                    d[r] = a;
                    d[r + 1] = b;
                    d[r + 2] = c;
                    d[r + 3] = e;
                }

                break;
            }

            case 3: // HE
            {
                int a = d[t - 1];
                int b = d[p - 1];
                int c = d[p + s - 1];
                int e = d[p + (2 * s) - 1];
                int f = d[p + (3 * s) - 1];
                d.AsSpan(p, 4).Fill(Avg3(a, b, c));
                d.AsSpan(p + s, 4).Fill(Avg3(b, c, e));
                d.AsSpan(p + (2 * s), 4).Fill(Avg3(c, e, f));
                d.AsSpan(p + (3 * s), 4).Fill(Avg3(e, f, f));
                break;
            }

            case 4:
                DownLeft(d, p, s);
                break;
            case 5:
                DownRight(d, p, s);
                break;
            case 6:
                VerticalRight(d, p, s);
                break;
            case 7:
                VerticalLeft(d, p, s);
                break;
            case 8:
                HorizontalDown(d, p, s);
                break;
            default:
                HorizontalUp(d, p, s);
                break;
        }
    }

    private static void Fill4(byte[] d, int p, int s, byte value)
    {
        for (int y = 0; y < 4; y++)
        {
            d.AsSpan(p + (y * s), 4).Fill(value);
        }
    }

    private static void Set(byte[] d, int p, int s, int x, int y, byte value) => d[p + x + (y * s)] = value;

    private static void DownRight(byte[] d, int p, int s)
    {
        int i = d[p - 1];
        int j = d[p + s - 1];
        int k = d[p + (2 * s) - 1];
        int l = d[p + (3 * s) - 1];
        int x = d[p - s - 1];
        int a = d[p - s];
        int b = d[p - s + 1];
        int c = d[p - s + 2];
        int e = d[p - s + 3];
        Set(d, p, s, 0, 3, Avg3(j, k, l));
        byte v = Avg3(i, j, k);
        Set(d, p, s, 1, 3, v);
        Set(d, p, s, 0, 2, v);
        v = Avg3(x, i, j);
        Set(d, p, s, 2, 3, v);
        Set(d, p, s, 1, 2, v);
        Set(d, p, s, 0, 1, v);
        v = Avg3(a, x, i);
        Set(d, p, s, 3, 3, v);
        Set(d, p, s, 2, 2, v);
        Set(d, p, s, 1, 1, v);
        Set(d, p, s, 0, 0, v);
        v = Avg3(b, a, x);
        Set(d, p, s, 3, 2, v);
        Set(d, p, s, 2, 1, v);
        Set(d, p, s, 1, 0, v);
        v = Avg3(c, b, a);
        Set(d, p, s, 3, 1, v);
        Set(d, p, s, 2, 0, v);
        Set(d, p, s, 3, 0, Avg3(e, c, b));
    }

    private static void DownLeft(byte[] d, int p, int s)
    {
        int t = p - s;
        int a = d[t];
        int b = d[t + 1];
        int c = d[t + 2];
        int e = d[t + 3];
        int f = d[t + 4];
        int g = d[t + 5];
        int h = d[t + 6];
        int i = d[t + 7];
        Set(d, p, s, 0, 0, Avg3(a, b, c));
        byte v = Avg3(b, c, e);
        Set(d, p, s, 1, 0, v);
        Set(d, p, s, 0, 1, v);
        v = Avg3(c, e, f);
        Set(d, p, s, 2, 0, v);
        Set(d, p, s, 1, 1, v);
        Set(d, p, s, 0, 2, v);
        v = Avg3(e, f, g);
        Set(d, p, s, 3, 0, v);
        Set(d, p, s, 2, 1, v);
        Set(d, p, s, 1, 2, v);
        Set(d, p, s, 0, 3, v);
        v = Avg3(f, g, h);
        Set(d, p, s, 3, 1, v);
        Set(d, p, s, 2, 2, v);
        Set(d, p, s, 1, 3, v);
        v = Avg3(g, h, i);
        Set(d, p, s, 3, 2, v);
        Set(d, p, s, 2, 3, v);
        Set(d, p, s, 3, 3, Avg3(h, i, i));
    }

    private static void VerticalRight(byte[] d, int p, int s)
    {
        int i = d[p - 1];
        int j = d[p + s - 1];
        int k = d[p + (2 * s) - 1];
        int x = d[p - s - 1];
        int a = d[p - s];
        int b = d[p - s + 1];
        int c = d[p - s + 2];
        int e = d[p - s + 3];
        byte v = Avg2(x, a);
        Set(d, p, s, 0, 0, v);
        Set(d, p, s, 1, 2, v);
        v = Avg2(a, b);
        Set(d, p, s, 1, 0, v);
        Set(d, p, s, 2, 2, v);
        v = Avg2(b, c);
        Set(d, p, s, 2, 0, v);
        Set(d, p, s, 3, 2, v);
        Set(d, p, s, 3, 0, Avg2(c, e));
        Set(d, p, s, 0, 3, Avg3(k, j, i));
        Set(d, p, s, 0, 2, Avg3(j, i, x));
        v = Avg3(i, x, a);
        Set(d, p, s, 0, 1, v);
        Set(d, p, s, 1, 3, v);
        v = Avg3(x, a, b);
        Set(d, p, s, 1, 1, v);
        Set(d, p, s, 2, 3, v);
        v = Avg3(a, b, c);
        Set(d, p, s, 2, 1, v);
        Set(d, p, s, 3, 3, v);
        Set(d, p, s, 3, 1, Avg3(b, c, e));
    }

    private static void VerticalLeft(byte[] d, int p, int s)
    {
        int t = p - s;
        int a = d[t];
        int b = d[t + 1];
        int c = d[t + 2];
        int e = d[t + 3];
        int f = d[t + 4];
        int g = d[t + 5];
        int h = d[t + 6];
        int i = d[t + 7];
        Set(d, p, s, 0, 0, Avg2(a, b));
        byte v = Avg2(b, c);
        Set(d, p, s, 1, 0, v);
        Set(d, p, s, 0, 2, v);
        v = Avg2(c, e);
        Set(d, p, s, 2, 0, v);
        Set(d, p, s, 1, 2, v);
        v = Avg2(e, f);
        Set(d, p, s, 3, 0, v);
        Set(d, p, s, 2, 2, v);
        Set(d, p, s, 0, 1, Avg3(a, b, c));
        v = Avg3(b, c, e);
        Set(d, p, s, 1, 1, v);
        Set(d, p, s, 0, 3, v);
        v = Avg3(c, e, f);
        Set(d, p, s, 2, 1, v);
        Set(d, p, s, 1, 3, v);
        v = Avg3(e, f, g);
        Set(d, p, s, 3, 1, v);
        Set(d, p, s, 2, 3, v);
        Set(d, p, s, 3, 2, Avg3(f, g, h));
        Set(d, p, s, 3, 3, Avg3(g, h, i));
    }

    private static void HorizontalUp(byte[] d, int p, int s)
    {
        int i = d[p - 1];
        int j = d[p + s - 1];
        int k = d[p + (2 * s) - 1];
        int l = d[p + (3 * s) - 1];
        Set(d, p, s, 0, 0, Avg2(i, j));
        byte v = Avg2(j, k);
        Set(d, p, s, 2, 0, v);
        Set(d, p, s, 0, 1, v);
        v = Avg2(k, l);
        Set(d, p, s, 2, 1, v);
        Set(d, p, s, 0, 2, v);
        Set(d, p, s, 1, 0, Avg3(i, j, k));
        v = Avg3(j, k, l);
        Set(d, p, s, 3, 0, v);
        Set(d, p, s, 1, 1, v);
        v = Avg3(k, l, l);
        Set(d, p, s, 3, 1, v);
        Set(d, p, s, 1, 2, v);
        byte last = (byte)l;
        Set(d, p, s, 3, 2, last);
        Set(d, p, s, 2, 2, last);
        Set(d, p, s, 0, 3, last);
        Set(d, p, s, 1, 3, last);
        Set(d, p, s, 2, 3, last);
        Set(d, p, s, 3, 3, last);
    }

    private static void HorizontalDown(byte[] d, int p, int s)
    {
        int i = d[p - 1];
        int j = d[p + s - 1];
        int k = d[p + (2 * s) - 1];
        int l = d[p + (3 * s) - 1];
        int x = d[p - s - 1];
        int a = d[p - s];
        int b = d[p - s + 1];
        int c = d[p - s + 2];
        byte v = Avg2(i, x);
        Set(d, p, s, 0, 0, v);
        Set(d, p, s, 2, 1, v);
        v = Avg2(j, i);
        Set(d, p, s, 0, 1, v);
        Set(d, p, s, 2, 2, v);
        v = Avg2(k, j);
        Set(d, p, s, 0, 2, v);
        Set(d, p, s, 2, 3, v);
        Set(d, p, s, 0, 3, Avg2(l, k));
        Set(d, p, s, 3, 0, Avg3(a, b, c));
        Set(d, p, s, 2, 0, Avg3(x, a, b));
        v = Avg3(i, x, a);
        Set(d, p, s, 1, 0, v);
        Set(d, p, s, 3, 1, v);
        v = Avg3(j, i, x);
        Set(d, p, s, 1, 1, v);
        Set(d, p, s, 3, 2, v);
        v = Avg3(k, j, i);
        Set(d, p, s, 1, 2, v);
        Set(d, p, s, 3, 3, v);
        Set(d, p, s, 1, 3, Avg3(l, k, j));
    }

    private static int Mul1(int a) => ((a * 20091) >> 16) + a;

    private static int Mul2(int a) => (a * 35468) >> 16;

    /// <summary><see cref="InverseTransformAdd"/> for a block in which only the first coefficient is not 0.</summary>
    public static void InverseTransformDcAdd(int coefficient, byte[] d, int p, int s)
    {
        int residual = (coefficient + 4) >> 3;
        for (int y = 0; y < 4; y++)
        {
            Span<byte> row = d.AsSpan(p + (y * s), 4);
            row[0] = Clip8(row[0] + residual);
            row[1] = Clip8(row[1] + residual);
            row[2] = Clip8(row[2] + residual);
            row[3] = Clip8(row[3] + residual);
        }
    }

    /// <summary>Adds the inverse DCT of a 4x4 block of dequantized coefficients (raster order) to the prediction in place.</summary>
    public static void InverseTransformAdd(ReadOnlySpan<short> input, byte[] d, int p, int s)
    {
        Span<int> tmp = stackalloc int[16];
        for (int i = 0; i < 4; i++)
        {
            int a = input[i] + input[8 + i];
            int b = input[i] - input[8 + i];
            int c = Mul2(input[4 + i]) - Mul1(input[12 + i]);
            int e = Mul1(input[4 + i]) + Mul2(input[12 + i]);
            tmp[(i * 4) + 0] = a + e;
            tmp[(i * 4) + 1] = b + c;
            tmp[(i * 4) + 2] = b - c;
            tmp[(i * 4) + 3] = a - e;
        }

        for (int i = 0; i < 4; i++)
        {
            int dc = tmp[i] + 4;
            int a = dc + tmp[8 + i];
            int b = dc - tmp[8 + i];
            int c = Mul2(tmp[4 + i]) - Mul1(tmp[12 + i]);
            int e = Mul1(tmp[4 + i]) + Mul2(tmp[12 + i]);
            int row = p + (i * s);
            d[row] = Clip8(d[row] + ((a + e) >> 3));
            d[row + 1] = Clip8(d[row + 1] + ((b + c) >> 3));
            d[row + 2] = Clip8(d[row + 2] + ((b - c) >> 3));
            d[row + 3] = Clip8(d[row + 3] + ((a - e) >> 3));
        }
    }
}
