namespace DocuNet.Imaging.Webp;

/// <summary>
/// A decoded VP8 frame: Y, U and V planes covering whole macroblocks, and their conversion to RGB with the "fancy"
/// upsampling of libwebp (each chroma sample interpolated 9:3:3:1 between its four nearest neighbors) and its 14-bit
/// fixed-point BT.601 conversion.
/// </summary>
internal sealed class Vp8Frame
{
    public Vp8Frame(int width, int height, int yStride, int uvStride, int mbHeight, bool useVectors)
    {
        Width = width;
        Height = height;
        YStride = yStride;
        UvStride = uvStride;
        UseVectors = useVectors;
        Y = new byte[yStride * mbHeight * 16];
        U = new byte[uvStride * mbHeight * 8];
        V = new byte[uvStride * mbHeight * 8];
    }

    public int Width { get; }

    public int Height { get; }

    public int YStride { get; }

    public int UvStride { get; }

    /// <summary>Whether the frame is filtered and converted with vectors.</summary>
    public bool UseVectors { get; }

    public byte[] Y { get; }

    public byte[] U { get; }

    public byte[] V { get; }

    /// <summary>
    /// Converts the frame to RGB (3 bytes a pixel) or, with an <paramref name="alpha"/> plane of
    /// <see cref="Width"/> x <see cref="Height"/> bytes, to RGBA (4 bytes a pixel).
    /// </summary>
    public byte[] ToPixels(byte[]? alpha, byte[] output)
    {
        if (UseVectors)
        {
            Vp8ColorSimd.ToPixels(this, alpha, output);
            return output;
        }

        int bpp = alpha is null ? 3 : 4;
        int stride = Width * bpp;
        // Row 0: the chroma row above is mirrored (the first chroma row is used for both).
        UpsampleLinePair(0, -1, 0, 0, output, 0, -1, bpp);
        int y = 0;
        for (; y + 2 < Height; y += 2)
        {
            int chroma = (y >> 1) + 1;
            UpsampleLinePair(y + 1, y + 2, chroma - 1, chroma, output, (y + 1) * stride, (y + 2) * stride, bpp);
        }

        if ((Height & 1) == 0)
        {
            int chroma = (Height - 1) >> 1;
            UpsampleLinePair(Height - 1, -1, chroma, chroma, output, (Height - 1) * stride, -1, bpp);
        }

        if (alpha is not null)
        {
            for (int i = 0; i < alpha.Length; i++)
            {
                output[(i * 4) + 3] = alpha[i];
            }
        }

        return output;
    }

    /// <summary>
    /// Converts luma row <paramref name="topRow"/> (and <paramref name="bottomRow"/>, unless -1), interpolating chroma
    /// between chroma rows <paramref name="topChroma"/> and <paramref name="currentChroma"/> (libwebp's
    /// <c>UpsampleRgbLinePair</c>).
    /// </summary>
    private void UpsampleLinePair(int topRow, int bottomRow, int topChroma, int currentChroma, byte[] output, int topOut, int bottomOut, int bpp)
    {
        int len = Width;
        int topY = topRow * YStride;
        int bottomY = bottomRow * YStride;
        int topUv = topChroma * UvStride;
        int curUv = currentChroma * UvStride;
        int lastPair = (len - 1) >> 1;
        uint tl = Load(topUv);
        uint l = Load(curUv);

        uint uv0 = ((3 * tl) + l + 0x00020002u) >> 2;
        Store(Y[topY], uv0, output, topOut);
        if (bottomRow >= 0)
        {
            uv0 = ((3 * l) + tl + 0x00020002u) >> 2;
            Store(Y[bottomY], uv0, output, bottomOut);
        }

        for (int x = 1; x <= lastPair; x++)
        {
            uint t = Load(topUv + x);
            uint uv = Load(curUv + x);
            uint avg = tl + t + l + uv + 0x00080008u;
            uint diag12 = (avg + (2 * (t + l))) >> 3;
            uint diag03 = (avg + (2 * (tl + uv))) >> 3;
            uint a = (diag12 + tl) >> 1;
            uint b = (diag03 + t) >> 1;
            Store(Y[topY + (2 * x) - 1], a, output, topOut + (((2 * x) - 1) * bpp));
            Store(Y[topY + (2 * x)], b, output, topOut + (2 * x * bpp));
            if (bottomRow >= 0)
            {
                a = (diag03 + l) >> 1;
                b = (diag12 + uv) >> 1;
                Store(Y[bottomY + (2 * x) - 1], a, output, bottomOut + (((2 * x) - 1) * bpp));
                Store(Y[bottomY + (2 * x)], b, output, bottomOut + (2 * x * bpp));
            }

            tl = t;
            l = uv;
        }

        if ((len & 1) == 0)
        {
            uv0 = ((3 * tl) + l + 0x00020002u) >> 2;
            Store(Y[topY + len - 1], uv0, output, topOut + ((len - 1) * bpp));
            if (bottomRow >= 0)
            {
                uv0 = ((3 * l) + tl + 0x00020002u) >> 2;
                Store(Y[bottomY + len - 1], uv0, output, bottomOut + ((len - 1) * bpp));
            }
        }
    }

    /// <summary>Packs the U and V samples at <paramref name="index"/> as U | V &lt;&lt; 16, to interpolate both at once.</summary>
    private uint Load(int index) => U[index] | ((uint)V[index] << 16);

    private static void Store(int y, uint uv, byte[] output, int at)
    {
        int u = (int)(uv & 0xFF);
        int v = (int)((uv >> 16) & 0xFF);
        int luma = MultHi(y, 19077);
        output[at] = Clip8(luma + MultHi(v, 26149) - 14234);
        output[at + 1] = Clip8(luma - MultHi(u, 6419) - MultHi(v, 13320) + 8708);
        output[at + 2] = Clip8(luma + MultHi(u, 33050) - 17685);
    }

    private static int MultHi(int value, int coefficient) => (value * coefficient) >> 8;

    private static byte Clip8(int value) => (byte)(Math.Clamp(value, 0, 16383) >> 6);
}
