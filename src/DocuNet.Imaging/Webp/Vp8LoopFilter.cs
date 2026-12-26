namespace DocuNet.Imaging.Webp;

/// <summary>The simple and normal VP8 loop filters (RFC 6386 §15), in the arithmetic of libwebp.</summary>
internal static class Vp8LoopFilter
{
    /// <summary>Filters the edges of one macroblock of luma with the simple filter.</summary>
    public static void SimpleMacroblock(byte[] y, int position, int stride, bool left, bool top, int limit, bool inner)
    {
        if (left)
        {
            SimpleEdge(y, position, 1, stride, limit + 4);
        }

        if (inner)
        {
            for (int k = 4; k < 16; k += 4)
            {
                SimpleEdge(y, position + k, 1, stride, limit);
            }
        }

        if (top)
        {
            SimpleEdge(y, position, stride, 1, limit + 4);
        }

        if (inner)
        {
            for (int k = 4; k < 16; k += 4)
            {
                SimpleEdge(y, position + (k * stride), stride, 1, limit);
            }
        }
    }

    /// <summary>Filters the edges of one macroblock (luma and chroma) with the normal filter, which nearly all files use.</summary>
    public static void NormalMacroblock(Vp8Frame frame, int yPosition, int uvPosition, bool left, bool top, FilterInfo info)
    {
        if (frame.UseVectors)
        {
            Vp8LoopFilterSimd.NormalMacroblock(frame, yPosition, uvPosition, left, top, info);
            return;
        }

        int ys = frame.YStride;
        int uvs = frame.UvStride;
        int limit = info.Limit;
        int interior = info.Interior;
        int hev = info.HevThreshold;
        if (left)
        {
            MacroblockEdge(frame.Y, yPosition, 1, ys, 16, limit + 4, interior, hev);
            MacroblockEdge(frame.U, uvPosition, 1, uvs, 8, limit + 4, interior, hev);
            MacroblockEdge(frame.V, uvPosition, 1, uvs, 8, limit + 4, interior, hev);
        }

        if (info.Inner)
        {
            for (int k = 4; k < 16; k += 4)
            {
                InnerEdge(frame.Y, yPosition + k, 1, ys, 16, limit, interior, hev);
            }

            InnerEdge(frame.U, uvPosition + 4, 1, uvs, 8, limit, interior, hev);
            InnerEdge(frame.V, uvPosition + 4, 1, uvs, 8, limit, interior, hev);
        }

        if (top)
        {
            MacroblockEdge(frame.Y, yPosition, ys, 1, 16, limit + 4, interior, hev);
            MacroblockEdge(frame.U, uvPosition, uvs, 1, 8, limit + 4, interior, hev);
            MacroblockEdge(frame.V, uvPosition, uvs, 1, 8, limit + 4, interior, hev);
        }

        if (info.Inner)
        {
            for (int k = 4; k < 16; k += 4)
            {
                InnerEdge(frame.Y, yPosition + (k * ys), ys, 1, 16, limit, interior, hev);
            }

            InnerEdge(frame.U, uvPosition + (4 * uvs), uvs, 1, 8, limit, interior, hev);
            InnerEdge(frame.V, uvPosition + (4 * uvs), uvs, 1, 8, limit, interior, hev);
        }
    }

    /// <summary>
    /// Filters 16 pixels across an edge: <paramref name="step"/> crosses the edge, <paramref name="along"/> moves along it.
    /// </summary>
    private static void SimpleEdge(byte[] p, int position, int step, int along, int limit)
    {
        int threshold = (2 * limit) + 1;
        for (int i = 0; i < 16; i++, position += along)
        {
            if (NeedsFilter(p, position, step, threshold))
            {
                Filter2(p, position, step);
            }
        }
    }

    private static void MacroblockEdge(byte[] p, int position, int step, int along, int size, int limit, int interior, int hev)
    {
        int threshold = (2 * limit) + 1;
        for (int i = 0; i < size; i++, position += along)
        {
            if (NeedsFilter2(p, position, step, threshold, interior))
            {
                if (Hev(p, position, step, hev))
                {
                    Filter2(p, position, step);
                }
                else
                {
                    Filter6(p, position, step);
                }
            }
        }
    }

    private static void InnerEdge(byte[] p, int position, int step, int along, int size, int limit, int interior, int hev)
    {
        int threshold = (2 * limit) + 1;
        for (int i = 0; i < size; i++, position += along)
        {
            if (NeedsFilter2(p, position, step, threshold, interior))
            {
                if (Hev(p, position, step, hev))
                {
                    Filter2(p, position, step);
                }
                else
                {
                    Filter4(p, position, step);
                }
            }
        }
    }

    private static int SignedClip1(int v) => Math.Clamp(v, -128, 127);

    private static int SignedClip2(int v) => Math.Clamp(v, -16, 15);

    private static byte Clip1(int v) => (byte)Math.Clamp(v, 0, 255);

    private static void Filter2(byte[] p, int i, int step)
    {
        int p1 = p[i - (2 * step)];
        int p0 = p[i - step];
        int q0 = p[i];
        int q1 = p[i + step];
        int a = (3 * (q0 - p0)) + SignedClip1(p1 - q1);
        int a1 = SignedClip2((a + 4) >> 3);
        int a2 = SignedClip2((a + 3) >> 3);
        p[i - step] = Clip1(p0 + a2);
        p[i] = Clip1(q0 - a1);
    }

    private static void Filter4(byte[] p, int i, int step)
    {
        int p1 = p[i - (2 * step)];
        int p0 = p[i - step];
        int q0 = p[i];
        int q1 = p[i + step];
        int a = 3 * (q0 - p0);
        int a1 = SignedClip2((a + 4) >> 3);
        int a2 = SignedClip2((a + 3) >> 3);
        int a3 = (a1 + 1) >> 1;
        p[i - (2 * step)] = Clip1(p1 + a3);
        p[i - step] = Clip1(p0 + a2);
        p[i] = Clip1(q0 - a1);
        p[i + step] = Clip1(q1 - a3);
    }

    private static void Filter6(byte[] p, int i, int step)
    {
        int p2 = p[i - (3 * step)];
        int p1 = p[i - (2 * step)];
        int p0 = p[i - step];
        int q0 = p[i];
        int q1 = p[i + step];
        int q2 = p[i + (2 * step)];
        int a = SignedClip1((3 * (q0 - p0)) + SignedClip1(p1 - q1));
        int a1 = ((27 * a) + 63) >> 7;
        int a2 = ((18 * a) + 63) >> 7;
        int a3 = ((9 * a) + 63) >> 7;
        p[i - (3 * step)] = Clip1(p2 + a3);
        p[i - (2 * step)] = Clip1(p1 + a2);
        p[i - step] = Clip1(p0 + a1);
        p[i] = Clip1(q0 - a1);
        p[i + step] = Clip1(q1 - a2);
        p[i + (2 * step)] = Clip1(q2 - a3);
    }

    private static bool Hev(byte[] p, int i, int step, int threshold) =>
        Math.Abs(p[i - (2 * step)] - p[i - step]) > threshold || Math.Abs(p[i + step] - p[i]) > threshold;

    private static bool NeedsFilter(byte[] p, int i, int step, int threshold) =>
        (4 * Math.Abs(p[i - step] - p[i])) + Math.Abs(p[i - (2 * step)] - p[i + step]) <= threshold;

    private static bool NeedsFilter2(byte[] p, int i, int step, int threshold, int interior)
    {
        int p3 = p[i - (4 * step)];
        int p2 = p[i - (3 * step)];
        int p1 = p[i - (2 * step)];
        int p0 = p[i - step];
        int q0 = p[i];
        int q1 = p[i + step];
        int q2 = p[i + (2 * step)];
        int q3 = p[i + (3 * step)];
        if ((4 * Math.Abs(p0 - q0)) + Math.Abs(p1 - q1) > threshold)
        {
            return false;
        }

        return Math.Abs(p3 - p2) <= interior && Math.Abs(p2 - p1) <= interior && Math.Abs(p1 - p0) <= interior
            && Math.Abs(q3 - q2) <= interior && Math.Abs(q2 - q1) <= interior && Math.Abs(q1 - q0) <= interior;
    }
}
