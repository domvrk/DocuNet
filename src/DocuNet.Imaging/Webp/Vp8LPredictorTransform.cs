using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace DocuNet.Imaging.Webp;

/// <summary>
/// The subtract green and predictor transforms of a VP8L encoder (RFC 9649 §4), the inverse of what
/// <see cref="Vp8LDecoder"/> does.
/// </summary>
/// <remarks>
/// Two ARGB pixels are processed at a time in a <see cref="ulong"/>, with plain integer arithmetic that is fast on every
/// processor. Operations that need more than 8 bits per channel work on every other channel at a time, in 16-bit lanes.
/// Choosing the predictors, which takes the longest, uses vectors of four pixels where the processor has them.
/// </remarks>
internal static class Vp8LPredictorTransform
{
    /// <summary>log2 of the width and height of the tiles that have a predictor each.</summary>
    public const int TileBits = 4;

    private const int Modes = 14;
    private const int DefaultMode = 11; // a good choice for tiles with no predicted pixels
    private const ulong EvenChannels = 0x00FF00FF00FF00FF;
    private const ulong LaneOnes = 0x0001000100010001;
    private const ulong LaneBias = 0x0100010001000100;
    private const uint Black = 0xFF000000;
    private const ulong TwoBlack = 0xFF000000FF000000;

    /// <summary>Subtracts the green channel of each pixel from its red and blue channels.</summary>
    public static void SubtractGreen(uint[] pixels)
    {
        for (int i = 0; i < pixels.Length; i++)
        {
            uint pixel = pixels[i];
            uint green = (pixel >> 8) & 0xFF;
            uint redBlue = ((pixel & 0x00FF00FF) | 0x01000100) - (green * 0x00010001);
            pixels[i] = (pixel & 0xFF00FF00) | (redBlue & 0x00FF00FF);
        }
    }

    /// <summary>The predictor of each tile that leaves the smallest residuals.</summary>
    public static byte[] ChooseModes(uint[] pixels, int width, int height, CancellationToken cancellationToken)
    {
        int tilesX = Vp8LDecoder.SubSampleSize(width, TileBits);
        int tilesY = Vp8LDecoder.SubSampleSize(height, TileBits);
        byte[] modes = new byte[tilesX * tilesY];
        Span<ulong> costs = stackalloc ulong[Modes];
        Span<Vector128<ushort>> vectorCosts = stackalloc Vector128<ushort>[Modes];
        for (int ty = 0; ty < tilesY; ty++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int y0 = Math.Max(1, ty << TileBits);
            int y1 = Math.Min(height, (ty + 1) << TileBits);
            for (int tx = 0; tx < tilesX; tx++)
            {
                int x0 = Math.Max(1, tx << TileBits);
                int x1 = Math.Min(width, (tx + 1) << TileBits);
                costs.Clear();
                if (Vector128.IsHardwareAccelerated && x1 - x0 >= Vector128<uint>.Count)
                {
                    vectorCosts.Clear();
                    for (int y = y0; y < y1; y++)
                    {
                        AddVectorCosts(vectorCosts, pixels, (y * width) + x0, (y * width) + x1, width);
                    }

                    for (int mode = 0; mode < Modes; mode++)
                    {
                        costs[mode] = (vectorCosts[mode].GetLower() + vectorCosts[mode].GetUpper()).AsUInt64().ToScalar();
                    }

                    x0 = x1 - ((x1 - x0) % Vector128<uint>.Count);
                }

                for (int y = y0; y < y1; y++)
                {
                    int i = (y * width) + x0;
                    int end = (y * width) + x1;
                    for (; i + 1 < end; i += 2)
                    {
                        AddCosts(costs, Pair(pixels, i), Pair(pixels, i - 1), Pair(pixels, i - width), Pair(pixels, i - width + 1), Pair(pixels, i - width - 1), TwoBlack);
                    }

                    if (i < end)
                    {
                        // The other pixel of the pair is 0 and predicted as 0, so it costs nothing.
                        AddCosts(costs, pixels[i], pixels[i - 1], pixels[i - width], pixels[i - width + 1], pixels[i - width - 1], Black);
                    }
                }

                modes[(ty * tilesX) + tx] = (byte)Cheapest(costs);
            }
        }

        return modes;
    }

    /// <summary>Replaces each pixel by its difference from what the decoder predicts for it with the predictor of its tile.</summary>
    public static void ApplyModes(uint[] pixels, int width, int height, byte[] modes, CancellationToken cancellationToken)
    {
        // From the last pixel to the first: a pixel is predicted from earlier ones, which still have to be the original ones.
        int tilesX = Vp8LDecoder.SubSampleSize(width, TileBits);
        for (int y = height - 1; y > 0; y--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int row = y * width;
            for (int tx = tilesX - 1; tx >= 0; tx--)
            {
                int mode = modes[((y >> TileBits) * tilesX) + tx];
                int start = row + Math.Max(1, tx << TileBits);
                int i = row + Math.Min(width, (tx + 1) << TileBits);
                for (i -= 2; i >= start; i -= 2)
                {
                    ulong prediction = Predict(mode, Pair(pixels, i - 1), Pair(pixels, i - width), Pair(pixels, i - width + 1), Pair(pixels, i - width - 1));
                    SetPair(pixels, i, Subtract(Pair(pixels, i), prediction));
                }

                if (i + 1 == start)
                {
                    ulong prediction = Predict(mode, pixels[start - 1], pixels[start - width], pixels[start - width + 1], pixels[start - width - 1]);
                    pixels[start] = (uint)Subtract(pixels[start], prediction);
                }
            }

            pixels[row] = (uint)Subtract(pixels[row], pixels[row - width]);
        }

        for (int x = width - 1; x > 0; x--)
        {
            pixels[x] = (uint)Subtract(pixels[x], pixels[x - 1]);
        }

        pixels[0] = (uint)Subtract(pixels[0], Black);
    }

    /// <summary>The pixels at <paramref name="index"/> and the one after it. The caller makes sure that both exist.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Pair(uint[] pixels, int index) => Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<uint, byte>(ref pixels[index]));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SetPair(uint[] pixels, int index, ulong pair) => Unsafe.WriteUnaligned(ref Unsafe.As<uint, byte>(ref pixels[index]), pair);

    /// <summary>
    /// The predictions of <paramref name="mode"/> for two pixels from those left, above, above right and above left of
    /// them: the same as <see cref="Vp8LDecoder.Predict"/> for each.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong Predict(int mode, ulong left, ulong top, ulong topRight, ulong topLeft) => mode switch
    {
        1 => left,
        2 => top,
        3 => topRight,
        4 => topLeft,
        5 => Average(Average(left, topRight), top),
        6 => Average(left, topLeft),
        7 => Average(left, top),
        8 => Average(topLeft, top),
        9 => Average(top, topRight),
        10 => Average(Average(left, topLeft), Average(top, topRight)),
        11 => Select(top, left, topLeft),
        12 => ClampedGradient(left, top, topLeft),
        13 => ClampedHalfGradient(Average(left, top), topLeft),
        _ => TwoBlack,
    };

    /// <summary>
    /// Adds what the residuals of two pixels cost with each predictor. A cost is kept as four 16-bit sums, which have room
    /// for the 256 pixels of a tile (two residuals of at most 128 for each pair of pixels).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddCosts(Span<ulong> costs, ulong current, ulong left, ulong top, ulong topRight, ulong topLeft, ulong black)
    {
        ulong leftTopLeft = Average(left, topLeft);
        ulong leftTop = Average(left, top);
        ulong topTopRight = Average(top, topRight);
        costs[13] += Cost(current, ClampedHalfGradient(leftTop, topLeft));
        costs[12] += Cost(current, ClampedGradient(left, top, topLeft));
        costs[11] += Cost(current, Select(top, left, topLeft));
        costs[10] += Cost(current, Average(leftTopLeft, topTopRight));
        costs[9] += Cost(current, topTopRight);
        costs[8] += Cost(current, Average(topLeft, top));
        costs[7] += Cost(current, leftTop);
        costs[6] += Cost(current, leftTopLeft);
        costs[5] += Cost(current, Average(Average(left, topRight), top));
        costs[4] += Cost(current, topLeft);
        costs[3] += Cost(current, topRight);
        costs[2] += Cost(current, top);
        costs[1] += Cost(current, left);
        costs[0] += Cost(current, black);
    }

    /// <summary>Does what <see cref="AddCosts"/> does for the pixels from <paramref name="i"/> to <paramref name="end"/>, as far as they fill vectors.</summary>
    private static void AddVectorCosts(Span<Vector128<ushort>> costs, uint[] pixels, int i, int end, int width)
    {
        ref uint start = ref MemoryMarshal.GetArrayDataReference(pixels);
        for (; i + Vector128<uint>.Count <= end; i += Vector128<uint>.Count)
        {
            Vector128<byte> current = Vector128.LoadUnsafe(ref start, (nuint)i).AsByte();
            Vector128<byte> left = Vector128.LoadUnsafe(ref start, (nuint)(i - 1)).AsByte();
            Vector128<byte> top = Vector128.LoadUnsafe(ref start, (nuint)(i - width)).AsByte();
            Vector128<byte> topRight = Vector128.LoadUnsafe(ref start, (nuint)(i - width + 1)).AsByte();
            Vector128<byte> topLeft = Vector128.LoadUnsafe(ref start, (nuint)(i - width - 1)).AsByte();
            Vector128<byte> leftTopLeft = Average(left, topLeft);
            Vector128<byte> leftTop = Average(left, top);
            Vector128<byte> topTopRight = Average(top, topRight);
            costs[13] += Cost(current, ClampedHalfGradient(leftTop, topLeft));
            costs[12] += Cost(current, ClampedGradient(left, top, topLeft));
            costs[11] += Cost(current, Select(top, left, topLeft));
            costs[10] += Cost(current, Average(leftTopLeft, topTopRight));
            costs[9] += Cost(current, topTopRight);
            costs[8] += Cost(current, Average(topLeft, top));
            costs[7] += Cost(current, leftTop);
            costs[6] += Cost(current, leftTopLeft);
            costs[5] += Cost(current, Average(Average(left, topRight), top));
            costs[4] += Cost(current, topLeft);
            costs[3] += Cost(current, topRight);
            costs[2] += Cost(current, top);
            costs[1] += Cost(current, left);
            costs[0] += Cost(current, Vector128.Create(Black).AsByte());
        }

        static Vector128<ushort> Cost(Vector128<byte> current, Vector128<byte> prediction) =>
            AddPairs(Vector128.Abs((current - prediction).AsSByte()).AsByte());

        static Vector128<ushort> AddPairs(Vector128<byte> values) =>
            (values.AsUInt16() & Vector128.Create((ushort)0xFF)) + (values.AsUInt16() >> 8);

        static Vector128<byte> Average(Vector128<byte> a, Vector128<byte> b) => Half(a ^ b) + (a & b);

        static Vector128<byte> Half(Vector128<byte> values) => (values.AsUInt16() >> 1).AsByte() & Vector128.Create((byte)0x7F);

        static Vector128<byte> Difference(Vector128<byte> a, Vector128<byte> b) => Vector128.Max(a, b) - Vector128.Min(a, b);

        static Vector128<byte> Select(Vector128<byte> top, Vector128<byte> left, Vector128<byte> topLeft)
        {
            Vector128<int> difference = (AddPairs(Difference(left, topLeft)) - AddPairs(Difference(top, topLeft))).AsInt32();
            Vector128<int> larger = Vector128.GreaterThan((difference << 16 >> 16) + (difference >> 16), Vector128<int>.Zero);
            return Vector128.ConditionalSelect(larger.AsByte(), left, top);
        }

        // In the next two, the difference that is added or the one that is subtracted is 0.
        static Vector128<byte> ClampedGradient(Vector128<byte> a, Vector128<byte> b, Vector128<byte> c) =>
            Vector128.SubtractSaturate(Vector128.AddSaturate(a, Vector128.SubtractSaturate(b, c)), Vector128.SubtractSaturate(c, b));

        static Vector128<byte> ClampedHalfGradient(Vector128<byte> a, Vector128<byte> b) =>
            Vector128.SubtractSaturate(Vector128.AddSaturate(a, Half(Vector128.SubtractSaturate(a, b))), Half(Vector128.SubtractSaturate(b, a)));
    }

    private static int Cheapest(ReadOnlySpan<ulong> costs)
    {
        int best = DefaultMode;
        for (int mode = 0; mode < Modes; mode++)
        {
            if (Sum(costs[mode]) < Sum(costs[best]))
            {
                best = mode;
            }
        }

        return best;

        static ulong Sum(ulong lanes) => (lanes & 0xFFFF) + ((lanes >> 16) & 0xFFFF) + ((lanes >> 32) & 0xFFFF) + (lanes >> 48);
    }

    /// <summary>The magnitudes of the channel residuals, each taken as a signed byte, added up in four lanes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Cost(ulong pixels, ulong prediction)
    {
        ulong residual = Subtract(pixels, prediction);
        ulong negative = (residual >> 7) & 0x0101010101010101;
        ulong magnitude = (residual ^ ((negative << 8) - negative)) + negative;
        return (magnitude & EvenChannels) + ((magnitude >> 8) & EvenChannels);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Subtract(ulong a, ulong b)
    {
        const ulong HighBits = 0x8080808080808080;
        return ((a | HighBits) - (b & ~HighBits)) ^ ((a ^ ~b) & HighBits);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Average(ulong a, ulong b) => (((a ^ b) & 0xFEFEFEFEFEFEFEFE) >> 1) + (a & b);

    /// <summary>The left pixel where the one above is closer to the one above left than the left one is, and the one above elsewhere.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Select(ulong top, ulong left, ulong topLeft)
    {
        // Bit 16 of the difference is set where the left distance is the larger one.
        ulong larger = ((Distances(left, topLeft) + 0x0000FFFF0000FFFF - Distances(top, topLeft)) >> 16) & 0x0000000100000001;
        return top ^ ((top ^ left) & ((larger << 32) - larger));
    }

    /// <summary>For each pixel, the sum of the differences of its channels (at most 1020).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Distances(ulong a, ulong b)
    {
        ulong channels = LaneDistances(a & EvenChannels, b & EvenChannels) + LaneDistances((a >> 8) & EvenChannels, (b >> 8) & EvenChannels);
        return (channels + (channels >> 16)) & 0x0000FFFF0000FFFF;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong LaneDistances(ulong a, ulong b)
    {
        ulong difference = (a | LaneBias) - b;
        ulong negative = ~(difference >> 8) & LaneOnes;
        return ((difference & EvenChannels) ^ ((negative << 8) - negative)) + negative;
    }

    /// <summary>a + b - c, clamped to 0 to 255.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ClampedGradient(ulong a, ulong b, ulong c)
    {
        ulong even = ClampLanes((a & EvenChannels) + (b & EvenChannels) + LaneBias - (c & EvenChannels));
        ulong odd = ClampLanes(((a >> 8) & EvenChannels) + ((b >> 8) & EvenChannels) + LaneBias - ((c >> 8) & EvenChannels));
        return even | (odd << 8);
    }

    /// <summary>a + (a - b) / 2 (rounded towards 0), clamped to 0 to 255.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ClampedHalfGradient(ulong a, ulong b)
    {
        ulong even = ClampedHalfGradientLanes(a & EvenChannels, b & EvenChannels);
        ulong odd = ClampedHalfGradientLanes((a >> 8) & EvenChannels, (b >> 8) & EvenChannels);
        return even | (odd << 8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ClampedHalfGradientLanes(ulong a, ulong b)
    {
        ulong difference = (a | LaneBias) - b;
        ulong negative = ~(difference >> 8) & LaneOnes;
        ulong half = ((difference + negative) >> 1) & 0x01FF01FF01FF01FF; // plus half the bias
        return ClampLanes(a + half + (LaneBias >> 1));
    }

    /// <summary>Clamps lanes that hold a value of -256 to 511 plus <see cref="LaneBias"/> to 0 to 255.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ClampLanes(ulong lanes)
    {
        ulong inRange = (lanes >> 8) & LaneOnes;
        ulong above = (lanes >> 9) & LaneOnes;
        return (lanes & ((inRange << 8) - inRange)) | ((above << 8) - above);
    }
}
