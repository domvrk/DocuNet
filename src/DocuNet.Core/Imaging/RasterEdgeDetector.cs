using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace DocuNet.Core.Imaging;

/// <summary>The row loops of <see cref="RasterImage.EdgeDetection"/>.</summary>
/// <remarks>
/// <para>
/// The magnitude of a pixel is defined by single-precision arithmetic on the channels of <see cref="RasterFilters.DecodeRow"/>.
/// Three kinds of rows give exactly that result:
/// </para>
/// <list type="bullet">
/// <item>8-bit channels without alpha are read straight from the image and use integers, which represent the same values:
/// a sum of squares is exact in a float up to 2²⁴, far above the 255² where the result saturates.</item>
/// <item><see cref="PixelFormat.Mono1"/> takes 64 pixels at a time: the smallest nonzero gradient is already 255, so a pixel
/// is white exactly where a gradient is not zero.</item>
/// <item>The other formats are decoded to floats, a row at a time. The operations and their order are those of the
/// definition.</item>
/// </list>
/// <para>
/// The vector loops are methods of their own that return how many samples they did; a scalar loop does the rest. Both are
/// marked <see cref="MethodImplOptions.AggressiveOptimization"/>, because a process that filters up to a few hundred images
/// would otherwise spend most of its time in their unoptimized first-tier versions. Small images do not use, and so do not
/// compile, the vector loops (see <see cref="MinVectorPixels"/>).
/// </para>
/// </remarks>
internal static class RasterEdgeDetector
{
    /// <summary>
    /// The fewest pixels that use the vector loops (128 × 128). Compiling those takes 3 to 6 ms, once per process, which a
    /// smaller image does not make up for: the scalar loops filter it in a fraction of a millisecond.
    /// </summary>
    internal const int MinVectorPixels = 16384;

    /// <summary>The largest float below 0.5. Adding it and truncating rounds every float from 0 to 255 half up, where adding 0.5 would round 0.49999997 up too.</summary>
    private const float BelowHalf = 0.49999997f;

    /// <summary>Writes the edge map of <paramref name="source"/> to <paramref name="result"/>, a zeroed image of the same size and format.</summary>
    public static void Detect(RasterImage source, RasterImage result, EdgeDetectorMode mode)
    {
        switch (source.Format)
        {
            case PixelFormat.Rgb24:
            case PixelFormat.Bgr24:
            case PixelFormat.Gray8:
                DetectInBytes(source, result, new Filter(mode, source));
                break;
            case PixelFormat.Mono1:
                DetectInMono(source, result, mode);
                break;
            default:
                DetectInFloats(source, result, new Filter(mode, source));
                break;
        }
    }

    /// <summary>The operator, and how to apply it to an image.</summary>
    private readonly struct Filter(EdgeDetectorMode mode, RasterImage source)
    {
        public bool IsLaplacian { get; } = mode == EdgeDetectorMode.Laplacian;

        /// <summary>The weight of the corner neighbors in a gradient.</summary>
        public short Side { get; } = mode == EdgeDetectorMode.Scharr ? (short)3 : (short)1;

        /// <summary>The weight of the neighbors between two corners in a gradient.</summary>
        public short Center { get; } = mode switch
        {
            EdgeDetectorMode.Prewitt => 1,
            EdgeDetectorMode.Scharr => 10,
            _ => 2,
        };

        public int Channels { get; } = source.Format.GetChannelCount();

        public bool UseVectors { get; } = (long)source.Width * source.Height >= MinVectorPixels && HasVectors;
    }

    /// <summary>Whether the machine has vectors: a property of its own, so that small images do not load the vector library to compile the question.</summary>
    private static bool HasVectors => Vector.IsHardwareAccelerated;

    // ---------------------------------------------------------------- 8-bit channels without alpha

    private static void DetectInBytes(RasterImage source, RasterImage result, in Filter filter)
    {
        for (int y = 0; y < source.Height; y++)
        {
            ReadOnlySpan<byte> above = source.GetReadOnlyRowSpan(Math.Max(y - 1, 0));
            ReadOnlySpan<byte> current = source.GetReadOnlyRowSpan(y);
            ReadOnlySpan<byte> below = source.GetReadOnlyRowSpan(Math.Min(y + 1, source.Height - 1));
            if (filter.IsLaplacian)
            {
                LaplacianBytes(above, current, below, result.GetRowSpan(y), filter);
            }
            else
            {
                GradientBytes(above, current, below, result.GetRowSpan(y), filter);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void GradientBytes(ReadOnlySpan<byte> above, ReadOnlySpan<byte> current, ReadOnlySpan<byte> below, Span<byte> dst, in Filter filter)
    {
        // The first and last pixel repeat themselves as their missing neighbor.
        int channels = filter.Channels;
        int last = dst.Length - channels;
        int i = 0;
        for (; i < channels; i++)
        {
            dst[i] = GradientByte(above, current, below, i, i, Math.Min(i + channels, last + i), filter.Side, filter.Center);
        }

        if (filter.UseVectors)
        {
            i = GradientByteVectors(above, current, below, dst, filter);
        }

        for (; i < last; i++)
        {
            dst[i] = GradientByte(above, current, below, i - channels, i, i + channels, filter.Side, filter.Center);
        }

        for (; i < dst.Length; i++)
        {
            dst[i] = GradientByte(above, current, below, i - channels, i, i, filter.Side, filter.Center);
        }
    }

    /// <summary>The vector loop of <see cref="GradientBytes"/>: starts at the second pixel and returns the first sample it did not do.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int GradientByteVectors(ReadOnlySpan<byte> above, ReadOnlySpan<byte> current, ReadOnlySpan<byte> below, Span<byte> dst, in Filter filter)
    {
        int channels = filter.Channels;
        int last = dst.Length - channels;
        int i = channels;
        var side = new Vector<short>(filter.Side);
        var center = new Vector<short>(filter.Center);
        for (; i <= last - Vector<byte>.Count; i += Vector<byte>.Count)
        {
            Vector.Widen(new Vector<byte>(above[(i - channels)..]), out Vector<ushort> aboveLeft0, out Vector<ushort> aboveLeft1);
            Vector.Widen(new Vector<byte>(above[i..]), out Vector<ushort> above0, out Vector<ushort> above1);
            Vector.Widen(new Vector<byte>(above[(i + channels)..]), out Vector<ushort> aboveRight0, out Vector<ushort> aboveRight1);
            Vector.Widen(new Vector<byte>(current[(i - channels)..]), out Vector<ushort> left0, out Vector<ushort> left1);
            Vector.Widen(new Vector<byte>(current[(i + channels)..]), out Vector<ushort> right0, out Vector<ushort> right1);
            Vector.Widen(new Vector<byte>(below[(i - channels)..]), out Vector<ushort> belowLeft0, out Vector<ushort> belowLeft1);
            Vector.Widen(new Vector<byte>(below[i..]), out Vector<ushort> below0, out Vector<ushort> below1);
            Vector.Widen(new Vector<byte>(below[(i + channels)..]), out Vector<ushort> belowRight0, out Vector<ushort> belowRight1);

            // gx = side * (aboveRight - aboveLeft) + center * (right - left) + side * (belowRight - belowLeft), and
            // gy likewise; at most 16 * 255, so every step fits in 16 bits. The two diagonals are shared.
            Vector<ushort> falling0 = belowRight0 - aboveLeft0;
            Vector<ushort> falling1 = belowRight1 - aboveLeft1;
            Vector<ushort> rising0 = aboveRight0 - belowLeft0;
            Vector<ushort> rising1 = aboveRight1 - belowLeft1;
            Vector<short> gx0 = (side * (falling0 + rising0).As<ushort, short>()) + (center * (right0 - left0).As<ushort, short>());
            Vector<short> gx1 = (side * (falling1 + rising1).As<ushort, short>()) + (center * (right1 - left1).As<ushort, short>());
            Vector<short> gy0 = (side * (falling0 - rising0).As<ushort, short>()) + (center * (below0 - above0).As<ushort, short>());
            Vector<short> gy1 = (side * (falling1 - rising1).As<ushort, short>()) + (center * (below1 - above1).As<ushort, short>());
            Vector.Narrow(MagnitudeBytes(gx0, gy0), MagnitudeBytes(gx1, gy1)).CopyTo(dst[i..]);
        }

        return i;
    }

    /// <summary>The gradient magnitude of the sample at <paramref name="m"/>, rounded half up, with its left and right neighbors at <paramref name="l"/> and <paramref name="r"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte GradientByte(ReadOnlySpan<byte> above, ReadOnlySpan<byte> current, ReadOnlySpan<byte> below, int l, int m, int r, int side, int center)
    {
        int gx = (side * (above[r] - above[l] + below[r] - below[l])) + (center * (current[r] - current[l]));
        int gy = (side * (below[l] - above[l] + below[r] - above[r])) + (center * (below[m] - above[m]));
        return (byte)(MathF.Sqrt(Math.Min((gx * gx) + (gy * gy), 255 * 255)) + 0.5f);
    }

    /// <summary><see cref="GradientByte"/> of each lane, from its gradients.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<ushort> MagnitudeBytes(Vector<short> gx, Vector<short> gy)
    {
        // A gradient of 255 saturates the magnitude by itself, so larger ones can be cut to fit the squares in 16 bits.
        var limit = new Vector<ushort>(255);
        Vector<ushort> x = Vector.Min(Vector.Abs(gx).As<short, ushort>(), limit);
        Vector<ushort> y = Vector.Min(Vector.Abs(gy).As<short, ushort>(), limit);
        Vector<ushort> squares = Vector.Min(Vector.AddSaturate(x * x, y * y), new Vector<ushort>(255 * 255));
        Vector.Widen(squares, out Vector<uint> low, out Vector<uint> high);
        return Vector.Narrow(RoundedRoot(low), RoundedRoot(high));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<uint> RoundedRoot(Vector<uint> value) =>
        Vector.ConvertToInt32Native(Vector.SquareRoot(Vector.ConvertToSingle(value.As<uint, int>())) + new Vector<float>(0.5f)).As<int, uint>();

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void LaplacianBytes(ReadOnlySpan<byte> above, ReadOnlySpan<byte> current, ReadOnlySpan<byte> below, Span<byte> dst, in Filter filter)
    {
        int channels = filter.Channels;
        int last = dst.Length - channels;
        int i = 0;
        for (; i < channels; i++)
        {
            dst[i] = LaplacianByte(above[i], current[i], current[i], current[Math.Min(i + channels, last + i)], below[i]);
        }

        if (filter.UseVectors)
        {
            i = LaplacianByteVectors(above, current, below, dst, channels);
        }

        for (; i < last; i++)
        {
            dst[i] = LaplacianByte(above[i], current[i - channels], current[i], current[i + channels], below[i]);
        }

        for (; i < dst.Length; i++)
        {
            dst[i] = LaplacianByte(above[i], current[i - channels], current[i], current[i], below[i]);
        }
    }

    /// <summary>The vector loop of <see cref="LaplacianBytes"/>; see <see cref="GradientByteVectors"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int LaplacianByteVectors(ReadOnlySpan<byte> above, ReadOnlySpan<byte> current, ReadOnlySpan<byte> below, Span<byte> dst, int channels)
    {
        int last = dst.Length - channels;
        int i = channels;
        var limit = new Vector<ushort>(255);
        for (; i <= last - Vector<byte>.Count; i += Vector<byte>.Count)
        {
            Vector.Widen(new Vector<byte>(above[i..]), out Vector<ushort> above0, out Vector<ushort> above1);
            Vector.Widen(new Vector<byte>(current[(i - channels)..]), out Vector<ushort> left0, out Vector<ushort> left1);
            Vector.Widen(new Vector<byte>(current[i..]), out Vector<ushort> center0, out Vector<ushort> center1);
            Vector.Widen(new Vector<byte>(current[(i + channels)..]), out Vector<ushort> right0, out Vector<ushort> right1);
            Vector.Widen(new Vector<byte>(below[i..]), out Vector<ushort> below0, out Vector<ushort> below1);
            Vector<short> value0 = (above0 + below0 + left0 + right0 - (center0 << 2)).As<ushort, short>();
            Vector<short> value1 = (above1 + below1 + left1 + right1 - (center1 << 2)).As<ushort, short>();
            Vector.Narrow(
                Vector.Min(Vector.Abs(value0).As<short, ushort>(), limit),
                Vector.Min(Vector.Abs(value1).As<short, ushort>(), limit)).CopyTo(dst[i..]);
        }

        return i;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte LaplacianByte(int above, int left, int center, int right, int below) =>
        (byte)Math.Min(Math.Abs(above + below + left + right - (4 * center)), 255);

    // ---------------------------------------------------------------- Mono1

    private static void DetectInMono(RasterImage source, RasterImage result, EdgeDetectorMode mode)
    {
        int width = source.Width;
        int words = (int)(((long)width + 63) / 64);
        ulong lastMask = ulong.MaxValue << ((64 - (width & 63)) & 63);
        for (int y = 0; y < source.Height; y++)
        {
            ReadOnlySpan<byte> aboveRow = source.GetReadOnlyRowSpan(Math.Max(y - 1, 0));
            ReadOnlySpan<byte> currentRow = source.GetReadOnlyRowSpan(y);
            ReadOnlySpan<byte> belowRow = source.GetReadOnlyRowSpan(Math.Min(y + 1, source.Height - 1));
            Span<byte> dst = result.GetRowSpan(y);

            // Pixels run from the highest bit to the lowest. The first pixel is its own left neighbor, as the last one, which
            // ReadWord repeats to the end of its word, is its own right neighbor.
            ulong above = ReadWord(aboveRow, 0, width);
            ulong current = ReadWord(currentRow, 0, width);
            ulong below = ReadWord(belowRow, 0, width);
            ulong previousAbove = above >> 63;
            ulong previousCurrent = current >> 63;
            ulong previousBelow = below >> 63;
            for (int w = 0; w < words; w++)
            {
                bool isLast = w == words - 1;
                ulong nextAbove = isLast ? above << 63 : ReadWord(aboveRow, w + 1, width);
                ulong nextCurrent = isLast ? current << 63 : ReadWord(currentRow, w + 1, width);
                ulong nextBelow = isLast ? below << 63 : ReadWord(belowRow, w + 1, width);
                ulong left = (current >> 1) | (previousCurrent << 63);
                ulong right = (current << 1) | (nextCurrent >> 63);
                ulong edges;
                if (mode == EdgeDetectorMode.Laplacian)
                {
                    edges = (above ^ current) | (below ^ current) | (left ^ current) | (right ^ current);
                }
                else
                {
                    ulong aboveLeft = (above >> 1) | (previousAbove << 63);
                    ulong aboveRight = (above << 1) | (nextAbove >> 63);
                    ulong belowLeft = (below >> 1) | (previousBelow << 63);
                    ulong belowRight = (below << 1) | (nextBelow >> 63);
                    edges = SumsDiffer(aboveRight, right, belowRight, aboveLeft, left, belowLeft, mode)
                        | SumsDiffer(belowLeft, below, belowRight, aboveLeft, above, aboveRight, mode);
                }

                WriteWord(dst, w, isLast ? edges & lastMask : edges);
                (previousAbove, previousCurrent, previousBelow) = (above, current, below);
                (above, current, below) = (nextAbove, nextCurrent, nextBelow);
            }
        }
    }

    /// <summary>
    /// The pixels where <c>side · a0 + center · a1 + side · a2</c> differs from the same sum of the <c>b</c> bits, that is
    /// where the gradient between the two lines of three pixels is not zero.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong SumsDiffer(ulong a0, ulong a1, ulong a2, ulong b0, ulong b1, ulong b2, EdgeDetectorMode mode)
    {
        // The binary digits of a0 + a2 and of b0 + b2.
        ulong aOnes = a0 ^ a2;
        ulong aTwos = a0 & a2;
        ulong bOnes = b0 ^ b2;
        ulong bTwos = b0 & b2;
        return mode switch
        {
            // Weights 1, 1, 1: the digits of the sum of all three.
            EdgeDetectorMode.Prewitt => (aOnes ^ a1 ^ bOnes ^ b1) | ((aTwos | (aOnes & a1)) ^ (bTwos | (bOnes & b1))),

            // Weights 3, 10, 3: the sums 0, 3, 6, 10, 13 and 16 differ whenever the side or the center differs.
            EdgeDetectorMode.Scharr => (aOnes ^ bOnes) | (aTwos ^ bTwos) | (a1 ^ b1),

            // Weights 1, 2, 1: the center adds to the second digit.
            _ => (aOnes ^ bOnes) | (aTwos ^ a1 ^ bTwos ^ b1) | ((aTwos & a1) ^ (bTwos & b1)),
        };
    }

    /// <summary>Reads pixels <c>64w</c> to <c>64w + 63</c> of a row, the first in the highest bit; those past the image repeat its last pixel.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ReadWord(ReadOnlySpan<byte> row, int w, int width)
    {
        long remaining = width - (64L * w);
        return remaining >= 64 ? BinaryPrimitives.ReadUInt64BigEndian(row[(w * 8)..]) : ReadLastWord(row[(w * 8)..], (int)remaining);
    }

    private static ulong ReadLastWord(ReadOnlySpan<byte> bytes, int pixels)
    {
        ulong word = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            word |= (ulong)bytes[i] << (56 - (8 * i));
        }

        ulong outside = ulong.MaxValue >> pixels;
        bool lastPixel = ((word >> (64 - pixels)) & 1) != 0;
        return lastPixel ? word | outside : word & ~outside;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteWord(Span<byte> row, int w, ulong word)
    {
        Span<byte> bytes = row[(w * 8)..];
        if (!BinaryPrimitives.TryWriteUInt64BigEndian(bytes, word))
        {
            for (int i = 0; i < bytes.Length; i++)
            {
                bytes[i] = (byte)(word >> (56 - (8 * i)));
            }
        }
    }

    // ---------------------------------------------------------------- 16-bit channels and alpha

    private static void DetectInFloats(RasterImage source, RasterImage result, in Filter filter)
    {
        // The three rows around the output row, with one more pixel on each side, and the magnitudes.
        int length = source.Width * filter.Channels;
        int paddedLength = length + (2 * filter.Channels);
        float[] above = new float[paddedLength];
        float[] current = new float[paddedLength];
        float[] below = new float[paddedLength];
        float[] magnitudes = new float[length];
        DecodePaddedRow(source, 0, filter, current);
        current.CopyTo(above, 0); // the first row is its own row above, as the last one is its own row below
        for (int y = 0; y < source.Height; y++)
        {
            if (y + 1 < source.Height)
            {
                DecodePaddedRow(source, y + 1, filter, below);
            }
            else
            {
                current.CopyTo(below, 0);
            }

            if (filter.IsLaplacian)
            {
                LaplacianFloats(above, current, below, magnitudes, filter);
            }
            else
            {
                GradientFloats(above, current, below, magnitudes, filter);
            }

            Encode(magnitudes, source.Format, source.GetReadOnlyRowSpan(y), result.GetRowSpan(y), filter.UseVectors);
            (above, current, below) = (current, below, above);
        }
    }

    /// <summary>Decodes a row as <see cref="RasterFilters.DecodeRow"/> does, with a copy of its edge pixels on each side.</summary>
    private static void DecodePaddedRow(RasterImage source, int y, in Filter filter, Span<float> dst)
    {
        int channels = filter.Channels;
        Span<float> inside = dst[channels..^channels];
        ReadOnlySpan<byte> row = source.GetReadOnlyRowSpan(y);
        switch (source.Format)
        {
            case PixelFormat.Rgb48:
            case PixelFormat.Gray16:
                DecodeWords(row, inside, filter.UseVectors);
                break;
            case PixelFormat.Rgba64:
                DecodePremultipliedWords(row, inside);
                break;
            default:
                DecodePremultipliedBytes(row, inside, channels, filter.UseVectors);
                break;
        }

        inside[..channels].CopyTo(dst);
        inside[^channels..].CopyTo(dst[^channels..]);
    }

    /// <summary>Decodes 16-bit channels. Dividing in single precision rounds to the same float as dividing in double precision first.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void DecodeWords(ReadOnlySpan<byte> src, Span<float> dst, bool useVectors)
    {
        int i = 0;
        if (useVectors && BitConverter.IsLittleEndian)
        {
            i = DecodeWordVectors(src, dst);
        }

        for (; i < dst.Length; i++)
        {
            dst[i] = PixelAccess.ReadU16(src, i * 2) / 257f;
        }
    }

    /// <summary>The vector loop of <see cref="DecodeWords"/>: returns the first sample it did not do.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int DecodeWordVectors(ReadOnlySpan<byte> src, Span<float> dst)
    {
        int i = 0;
        ReadOnlySpan<ushort> words = MemoryMarshal.Cast<byte, ushort>(src);
        for (; i <= dst.Length - Vector<ushort>.Count; i += Vector<ushort>.Count)
        {
            Vector.Widen(new Vector<ushort>(words[i..]), out Vector<uint> low, out Vector<uint> high);
            DivideTo(low, high, 257f, dst[i..]);
        }

        return i;
    }

    /// <summary>Decodes <see cref="PixelFormat.Rgba64"/> pixels to premultiplied colors and alpha.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void DecodePremultipliedWords(ReadOnlySpan<byte> src, Span<float> dst)
    {
        int previous = 0;
        double alpha = 0;
        double scale = 0;
        for (int i = 0; i < dst.Length; i += 4)
        {
            ReadOnlySpan<byte> pixel = src.Slice(i * 2, 8);
            int word = PixelAccess.ReadU16(pixel, 6);
            if (word != previous)
            {
                previous = word;
                alpha = word / 257.0;
                scale = alpha / 255.0 / 257.0;
            }

            Span<float> channels = dst.Slice(i, 4);
            channels[0] = (float)(PixelAccess.ReadU16(pixel, 0) * scale);
            channels[1] = (float)(PixelAccess.ReadU16(pixel, 2) * scale);
            channels[2] = (float)(PixelAccess.ReadU16(pixel, 4) * scale);
            channels[3] = (float)alpha;
        }
    }

    /// <summary>Decodes 8-bit pixels of two or four channels, the last of them alpha, to premultiplied colors and alpha.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void DecodePremultipliedBytes(ReadOnlySpan<byte> src, Span<float> dst, int channels, bool useVectors)
    {
        int i = 0;
        if (useVectors && BitConverter.IsLittleEndian)
        {
            i = DecodePremultipliedByteVectors(src, dst, channels);
        }

        for (; i < dst.Length; i += channels)
        {
            float alpha = src[i + channels - 1];
            for (int c = 0; c < channels - 1; c++)
            {
                dst[i + c] = src[i + c] * alpha / 255f;
            }

            dst[i + channels - 1] = alpha;
        }
    }

    /// <summary>The vector loop of <see cref="DecodePremultipliedBytes"/>: returns the first sample it did not do.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int DecodePremultipliedByteVectors(ReadOnlySpan<byte> src, Span<float> dst, int channels)
    {
        int i = 0;
        for (; i <= dst.Length - Vector<byte>.Count; i += Vector<byte>.Count)
        {
            Vector.Widen(new Vector<byte>(src[i..]), out Vector<ushort> low, out Vector<ushort> high);
            Vector.Widen(low * AlphaFactors(low, channels), out Vector<uint> values0, out Vector<uint> values1);
            Vector.Widen(high * AlphaFactors(high, channels), out Vector<uint> values2, out Vector<uint> values3);
            DivideTo(values0, values1, 255f, dst[i..]);
            DivideTo(values2, values3, 255f, dst[(i + Vector<ushort>.Count)..]);
        }

        return i;
    }

    /// <summary>
    /// The alpha of each pixel in its color lanes, and 255 in its alpha lane, so that the later division by 255 returns the
    /// alpha unchanged.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<ushort> AlphaFactors(Vector<ushort> pixels, int channels)
    {
        if (channels == 2)
        {
            return ((pixels.As<ushort, uint>() >>> 16) | new Vector<uint>(0x00FF_0000)).As<uint, ushort>();
        }

        Vector<ulong> alpha = pixels.As<ushort, ulong>() >>> 48;
        return (alpha | (alpha << 16) | (alpha << 32) | new Vector<ulong>(0x00FF_0000_0000_0000)).As<ulong, ushort>();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void DivideTo(Vector<uint> low, Vector<uint> high, float divisor, Span<float> dst)
    {
        (Vector.ConvertToSingle(low.As<uint, int>()) / new Vector<float>(divisor)).CopyTo(dst);
        (Vector.ConvertToSingle(high.As<uint, int>()) / new Vector<float>(divisor)).CopyTo(dst[Vector<float>.Count..]);
    }

    /// <summary>
    /// Computes the gradient magnitudes of a row, from rows that start one pixel earlier. Each vector lane does the same
    /// operations as the scalar loop (no fused multiply-add, which rounds differently), so the vector width does not matter.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void GradientFloats(ReadOnlySpan<float> above, ReadOnlySpan<float> current, ReadOnlySpan<float> below, Span<float> dst, in Filter filter)
    {
        float side = filter.Side;
        float center = filter.Center;
        int channels = filter.Channels;
        int right = 2 * channels;
        int i = 0;
        if (filter.UseVectors)
        {
            i = GradientFloatVectors(above, current, below, dst, filter);
        }

        for (; i < dst.Length; i++)
        {
            int m = i + channels;
            int r = i + right;
            float gx = (side * (above[r] - above[i])) + (center * (current[r] - current[i])) + (side * (below[r] - below[i]));
            float gy = (side * (below[i] - above[i])) + (center * (below[m] - above[m])) + (side * (below[r] - above[r]));
            dst[i] = MathF.Sqrt((gx * gx) + (gy * gy));
        }
    }

    /// <summary>The vector loop of <see cref="GradientFloats"/>: returns the first sample it did not do.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int GradientFloatVectors(ReadOnlySpan<float> above, ReadOnlySpan<float> current, ReadOnlySpan<float> below, Span<float> dst, in Filter filter)
    {
        int channels = filter.Channels;
        int right = 2 * channels;
        int i = 0;
        var side = new Vector<float>(filter.Side);
        var center = new Vector<float>(filter.Center);
        for (; i <= dst.Length - Vector<float>.Count; i += Vector<float>.Count)
        {
            var aboveLeft = new Vector<float>(above[i..]);
            var aboveRight = new Vector<float>(above[(i + right)..]);
            var belowLeft = new Vector<float>(below[i..]);
            var belowRight = new Vector<float>(below[(i + right)..]);
            Vector<float> gx = (side * (aboveRight - aboveLeft))
                + (center * (new Vector<float>(current[(i + right)..]) - new Vector<float>(current[i..])))
                + (side * (belowRight - belowLeft));
            Vector<float> gy = (side * (belowLeft - aboveLeft))
                + (center * (new Vector<float>(below[(i + channels)..]) - new Vector<float>(above[(i + channels)..])))
                + (side * (belowRight - aboveRight));
            Vector.SquareRoot((gx * gx) + (gy * gy)).CopyTo(dst[i..]);
        }

        return i;
    }

    /// <summary>Computes the Laplacian magnitudes of a row; see <see cref="GradientFloats"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void LaplacianFloats(ReadOnlySpan<float> above, ReadOnlySpan<float> current, ReadOnlySpan<float> below, Span<float> dst, in Filter filter)
    {
        int channels = filter.Channels;
        int right = 2 * channels;
        int i = 0;
        if (filter.UseVectors)
        {
            i = LaplacianFloatVectors(above, current, below, dst, channels);
        }

        for (; i < dst.Length; i++)
        {
            int m = i + channels;
            dst[i] = Math.Abs(above[m] + below[m] + current[i] + current[i + right] - (4 * current[m]));
        }
    }

    /// <summary>The vector loop of <see cref="LaplacianFloats"/>: returns the first sample it did not do.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int LaplacianFloatVectors(ReadOnlySpan<float> above, ReadOnlySpan<float> current, ReadOnlySpan<float> below, Span<float> dst, int channels)
    {
        int right = 2 * channels;
        int i = 0;
        for (; i <= dst.Length - Vector<float>.Count; i += Vector<float>.Count)
        {
            Vector<float> sum = new Vector<float>(above[(i + channels)..]) + new Vector<float>(below[(i + channels)..])
                + new Vector<float>(current[i..]) + new Vector<float>(current[(i + right)..]);
            Vector.Abs(sum - (new Vector<float>(4f) * new Vector<float>(current[(i + channels)..]))).CopyTo(dst[i..]);
        }

        return i;
    }

    /// <summary>Encodes the magnitudes of a row, rounded, with the alpha of the source pixels <paramref name="src"/>.</summary>
    private static void Encode(ReadOnlySpan<float> magnitudes, PixelFormat format, ReadOnlySpan<byte> src, Span<byte> dst, bool useVectors)
    {
        if (format.Is16Bit())
        {
            EncodeWords(magnitudes, dst, useVectors);
        }
        else
        {
            EncodeBytes(magnitudes, dst, useVectors);
        }

        if (format.HasAlpha())
        {
            int alphaBytes = format.Is16Bit() ? 2 : 1;
            CopyAlpha(src, dst, format.GetChannelCount() * alphaBytes, alphaBytes, useVectors);
        }
    }

    /// <summary>Rounds each magnitude as <see cref="PixelAccess.ScaledToU8"/> does.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void EncodeBytes(ReadOnlySpan<float> magnitudes, Span<byte> dst, bool useVectors)
    {
        int i = 0;
        if (useVectors)
        {
            i = EncodeByteVectors(magnitudes, dst);
        }

        for (; i < dst.Length; i++)
        {
            dst[i] = PixelAccess.ScaledToU8(magnitudes[i]);
        }
    }

    /// <summary>The vector loop of <see cref="EncodeBytes"/>: returns the first sample it did not do.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int EncodeByteVectors(ReadOnlySpan<float> magnitudes, Span<byte> dst)
    {
        int i = 0;
        int n = Vector<float>.Count;
        for (; i <= dst.Length - Vector<byte>.Count; i += Vector<byte>.Count)
        {
            Vector.Narrow(
                Vector.Narrow(RoundToByte(new Vector<float>(magnitudes[i..])), RoundToByte(new Vector<float>(magnitudes[(i + n)..]))),
                Vector.Narrow(RoundToByte(new Vector<float>(magnitudes[(i + (2 * n))..])), RoundToByte(new Vector<float>(magnitudes[(i + (3 * n))..]))))
                .CopyTo(dst[i..]);
        }

        return i;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<uint> RoundToByte(Vector<float> value) =>
        Vector.ConvertToInt32Native(Vector.Min(value, new Vector<float>(255f)) + new Vector<float>(BelowHalf)).As<int, uint>();

    /// <summary>Scales and rounds each magnitude as <see cref="PixelAccess.ScaledToU16"/> does.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void EncodeWords(ReadOnlySpan<float> magnitudes, Span<byte> dst, bool useVectors)
    {
        int i = 0;
        if (useVectors && BitConverter.IsLittleEndian)
        {
            i = EncodeWordVectors(magnitudes, dst);
        }

        for (; i < magnitudes.Length; i++)
        {
            PixelAccess.WriteU16(dst, i * 2, PixelAccess.ScaledToU16(magnitudes[i]));
        }
    }

    /// <summary>The vector loop of <see cref="EncodeWords"/>: returns the first sample it did not do.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int EncodeWordVectors(ReadOnlySpan<float> magnitudes, Span<byte> dst)
    {
        int i = 0;
        Span<ushort> words = MemoryMarshal.Cast<byte, ushort>(dst);
        for (; i <= words.Length - Vector<ushort>.Count; i += Vector<ushort>.Count)
        {
            Vector.Narrow(
                RoundToWord(new Vector<float>(magnitudes[i..])),
                RoundToWord(new Vector<float>(magnitudes[(i + Vector<float>.Count)..]))).CopyTo(words[i..]);
        }

        return i;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<uint> RoundToWord(Vector<float> value)
    {
        Vector.Widen(Vector.Min(value, new Vector<float>(255f)), out Vector<double> low, out Vector<double> high);
        var scale = new Vector<double>(257.0);
        var half = new Vector<double>(0.5 + PixelAccess.MidpointSlack);
        Vector<float> floor = Vector.Narrow(Vector.Floor((low * scale) + half), Vector.Floor((high * scale) + half));
        return Vector.ConvertToInt32Native(floor).As<int, uint>();
    }

    /// <summary>
    /// Replaces the alpha at the end of each pixel with that of <paramref name="src"/>, and pixels that are transparent there
    /// with transparent black.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void CopyAlpha(ReadOnlySpan<byte> src, Span<byte> dst, int pixelBytes, int alphaBytes, bool useVectors)
    {
        int i = 0;
        if (useVectors)
        {
            i = pixelBytes switch
            {
                2 => CopyAlphaVectors<ushort>(src, dst, [0, 255]),
                4 => CopyAlphaVectors<uint>(src, dst, [0, 0, 0, 255]),
                _ => CopyAlphaVectors<ulong>(src, dst, [0, 0, 0, 0, 0, 0, 255, 255]),
            };
        }

        for (; i < src.Length; i += pixelBytes)
        {
            int last = i + pixelBytes - 1;
            int first = last - alphaBytes + 1;
            if (src[first] == 0 && src[last] == 0)
            {
                dst.Slice(i, pixelBytes).Clear();
            }
            else
            {
                dst[first] = src[first];
                dst[last] = src[last];
            }
        }
    }

    /// <summary>The vector loop of <see cref="CopyAlpha"/>: returns the first byte it did not do.</summary>
    /// <typeparam name="T">An integer of the size of a pixel.</typeparam>
    /// <param name="src">The source pixels.</param>
    /// <param name="dst">The pixels to change.</param>
    /// <param name="alphaMask">A pixel with only the bits of its alpha set.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int CopyAlphaVectors<T>(ReadOnlySpan<byte> src, Span<byte> dst, ReadOnlySpan<byte> alphaMask)
        where T : unmanaged
    {
        var mask = new Vector<T>(MemoryMarshal.Read<T>(alphaMask));
        int i = 0;
        for (; i <= src.Length - Vector<byte>.Count; i += Vector<byte>.Count)
        {
            Vector<T> alpha = new Vector<byte>(src[i..]).As<byte, T>() & mask;
            Vector<T> colors = Vector.AndNot(new Vector<byte>(dst[i..]).As<byte, T>(), mask);
            Vector.AndNot(colors | alpha, Vector.Equals(alpha, Vector<T>.Zero)).As<T, byte>().CopyTo(dst[i..]);
        }

        return i;
    }
}
