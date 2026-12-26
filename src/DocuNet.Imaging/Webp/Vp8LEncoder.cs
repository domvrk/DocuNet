using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace DocuNet.Imaging.Webp;

/// <summary>
/// A lossless VP8L encoder (RFC 9649 §3). Images of at most 256 colors are written with the color indexing transform
/// (and pixel packing for 16 colors or fewer); others with the subtract green and predictor transforms (the predictor of
/// each 16x16 tile chosen by the smallest residuals). Pixels are then LZ77-coded (runs, the row above and a hash chain,
/// with the 2D distance codes) through a color cache when it pays, and written with canonical prefix codes.
/// </summary>
internal static class Vp8LEncoder
{
    private const int NumLiteralCodes = 256;
    private const int NumLengthCodes = 24;
    private const int NumDistanceCodes = 40;
    private const int MaxLength = 4096;
    private const int MinMatch = 3;
    private const int MaxWindow = (1 << 20) - 120;
    private const int HashBits = 16;
    private const int MaxChain = 32;
    private const int CancellationInterval = 1 << 16;

    private static readonly int[] CodeLengthCodeOrder = [17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];
    private static readonly int[] CacheBitCandidates = [0, 4, 7, 10];

    /// <summary>
    /// Encodes ARGB pixels as the payload of a <c>VP8L</c> chunk (header included). The transforms are applied in place, so
    /// <paramref name="argb"/> does not hold the image any more afterwards.
    /// </summary>
    public static byte[] Encode(uint[] argb, int width, int height, bool hasAlpha, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var writer = new Vp8LBitWriter((argb.Length / 2) + 64);
        writer.WriteBits(Vp8LDecoder.Signature, 8);
        writer.WriteBits((uint)(width - 1), 14);
        writer.WriteBits((uint)(height - 1), 14);
        writer.WriteBits(hasAlpha ? 1u : 0u, 1);
        writer.WriteBits(0, 3); // version

        ColorTable? palette = ColorTable.Create(argb);
        if (palette is not null)
        {
            WritePaletteImage(writer, argb, width, height, palette, cancellationToken);
        }
        else
        {
            WriteTrueColorImage(writer, argb, width, height, cancellationToken);
        }

        return writer.ToArray();
    }

    private static void WritePaletteImage(Vp8LBitWriter writer, uint[] argb, int width, int height, ColorTable palette, CancellationToken cancellationToken)
    {
        uint[] sorted = palette.Colors;
        int colors = sorted.Length;
        int bits = Vp8LDecoder.PackingBits(colors);
        writer.WriteBits(1, 1);
        writer.WriteBits(3, 2); // color indexing
        writer.WriteBits((uint)(colors - 1), 8);
        uint[] delta = new uint[colors];
        delta[0] = sorted[0];
        for (int i = 1; i < colors; i++)
        {
            delta[i] = Vp8LDecoder.SubPixels(sorted[i], sorted[i - 1]);
        }

        WriteEntropyCodedImage(writer, delta, colors, isLevel0: false, cancellationToken);

        int packedWidth = Vp8LDecoder.SubSampleSize(width, bits);
        int bitsPerIndex = 8 >> bits;
        int perByteMask = (1 << bits) - 1;
        uint[] packed = new uint[packedWidth * height];
        for (int y = 0; y < height; y++)
        {
            int row = y * width;
            int target = y * packedWidth;
            for (int x = 0; x < width; x++)
            {
                packed[target + (x >> bits)] |= (uint)palette.IndexOf(argb[row + x]) << (8 + ((x & perByteMask) * bitsPerIndex));
            }
        }

        for (int i = 0; i < packed.Length; i++)
        {
            packed[i] |= 0xFF000000u;
        }

        writer.WriteBits(0, 1); // no further transform
        WriteEntropyCodedImage(writer, packed, packedWidth, isLevel0: true, cancellationToken);
    }

    private static void WriteTrueColorImage(Vp8LBitWriter writer, uint[] argb, int width, int height, CancellationToken cancellationToken)
    {
        // Subtract green.
        writer.WriteBits(1, 1);
        writer.WriteBits(2, 2);
        Vp8LPredictorTransform.SubtractGreen(argb);

        // Predictor.
        writer.WriteBits(1, 1);
        writer.WriteBits(0, 2);
        writer.WriteBits(Vp8LPredictorTransform.TileBits - 2, 3);
        byte[] modes = Vp8LPredictorTransform.ChooseModes(argb, width, height, cancellationToken);
        uint[] modeImage = new uint[modes.Length];
        for (int i = 0; i < modes.Length; i++)
        {
            modeImage[i] = 0xFF000000u | ((uint)modes[i] << 8);
        }

        WriteEntropyCodedImage(writer, modeImage, Vp8LDecoder.SubSampleSize(width, Vp8LPredictorTransform.TileBits), isLevel0: false, cancellationToken);
        Vp8LPredictorTransform.ApplyModes(argb, width, height, modes, cancellationToken);

        writer.WriteBits(0, 1); // no further transform
        WriteEntropyCodedImage(writer, argb, width, isLevel0: true, cancellationToken);
    }

    /// <summary>The distinct colors of an image that has at most 256 of them, as a small hash table with open addressing.</summary>
    private sealed class ColorTable
    {
        private const int MaxColors = 256;
        private const int SlotBits = 10;

        private readonly uint[] _slotColors = new uint[1 << SlotBits];
        private readonly short[] _slotIndexes = new short[1 << SlotBits]; // 0 for an empty slot, else the index of the color plus 1

        /// <summary>The colors, sorted.</summary>
        public uint[] Colors { get; private set; } = [];

        /// <summary>The table of the colors of an image, or null when it has more than 256.</summary>
        public static ColorTable? Create(uint[] argb)
        {
            var table = new ColorTable();
            var colors = new List<uint>();
            uint last = ~argb[0];
            foreach (uint pixel in argb)
            {
                if (pixel == last)
                {
                    continue;
                }

                last = pixel;
                int slot = table.FindSlot(pixel);
                if (table._slotIndexes[slot] == 0)
                {
                    if (colors.Count == MaxColors)
                    {
                        return null;
                    }

                    colors.Add(pixel);
                    table._slotColors[slot] = pixel;
                    table._slotIndexes[slot] = 1;
                }
            }

            colors.Sort();
            for (int i = 0; i < colors.Count; i++)
            {
                table._slotIndexes[table.FindSlot(colors[i])] = (short)(i + 1);
            }

            table.Colors = [.. colors];
            return table;
        }

        /// <summary>The index in <see cref="Colors"/> of a color of the image.</summary>
        public int IndexOf(uint color) => _slotIndexes[FindSlot(color)] - 1;

        /// <summary>The slot of a color, or the empty one it belongs in.</summary>
        private int FindSlot(uint color)
        {
            int slot = (int)((color * 0x9E3779B1u) >> (32 - SlotBits));
            while (_slotIndexes[slot] != 0 && _slotColors[slot] != color)
            {
                slot = (slot + 1) & ((1 << SlotBits) - 1);
            }

            return slot;
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Entropy coding

    /// <summary>A number of pixels written one by one, then (unless <paramref name="Length"/> is 0) a match.</summary>
    private readonly record struct Token(int Literals, int Length, int PlaneCode);

    /// <summary>Writes an image as the decoder's entropy-coded image: color cache info, (no meta codes), prefix codes, data.</summary>
    private static void WriteEntropyCodedImage(Vp8LBitWriter writer, uint[] pixels, int width, bool isLevel0, CancellationToken cancellationToken)
    {
        List<Token> tokens = FindMatches(pixels, width, cancellationToken);

        int bestBits = 0;
        int[][] counts = [];
        double bestCost = double.MaxValue;
        foreach (int cacheBits in CacheBitCandidates)
        {
            if (cacheBits > 0 && pixels.Length < 64)
            {
                break;
            }

            cancellationToken.ThrowIfCancellationRequested();
            int[][] histograms = BuildHistograms(pixels, tokens, cacheBits);
            double cost = EstimateBits(histograms) + (cacheBits > 0 ? (1 << cacheBits) * 0.5 : 0);
            if (cost < bestCost)
            {
                bestCost = cost;
                bestBits = cacheBits;
                counts = histograms;
            }
        }

        if (bestBits > 0)
        {
            writer.WriteBits(1, 1);
            writer.WriteBits((uint)bestBits, 4);
        }
        else
        {
            writer.WriteBits(0, 1);
        }

        if (isLevel0)
        {
            writer.WriteBits(0, 1); // a single group of prefix codes
        }

        var codes = new PrefixCode[5];
        for (int i = 0; i < 5; i++)
        {
            codes[i] = WriteCode(writer, counts[i]);
        }

        cancellationToken.ThrowIfCancellationRequested();
        WriteTokens(writer, pixels, tokens, bestBits, codes);
    }

    /// <summary>
    /// Greedy LZ77 parse: at each pixel the longest match among the previous pixel, the pixel above and a hash chain of
    /// earlier positions.
    /// </summary>
    private static List<Token> FindMatches(uint[] p, int width, CancellationToken cancellationToken)
    {
        int n = p.Length;
        var tokens = new List<Token>();
        if (n <= MinMatch)
        {
            tokens.Add(new Token(n, 0, 0));
            return tokens;
        }

        Dictionary<int, int> shortCodes = DistanceCodes(width);
        using var earlier = new EarlierPixels(p);
        int literals = 0;
        int nextCheck = 0;
        int i = 0;
        while (i < n)
        {
            if (i >= nextCheck)
            {
                cancellationToken.ThrowIfCancellationRequested();
                nextCheck = i + CancellationInterval;
            }

            if (!earlier.Add(i))
            {
                literals++;
                i++;
                continue;
            }

            int maxLength = Math.Min(MaxLength, n - i);
            int bestLength = MinMatch - 1; // shorter matches are not used
            int bestDistance = 1;
            int length = MatchLength(p, i, i - 1, maxLength);
            if (length > bestLength)
            {
                bestLength = length;
            }

            if (i >= width && width > 1)
            {
                length = MatchLength(p, i, i - width, maxLength);
                if (length > bestLength)
                {
                    bestLength = length;
                    bestDistance = width;
                }
            }

            int candidate = earlier.Previous(i);
            for (int steps = 0; candidate >= 0 && steps < MaxChain && bestLength < maxLength; steps++)
            {
                int distance = i - candidate;
                if (distance > MaxWindow)
                {
                    break;
                }

                if (p[candidate + bestLength] == p[i + bestLength])
                {
                    length = MatchLength(p, i, candidate, maxLength);
                    if (length > bestLength)
                    {
                        bestLength = length;
                        bestDistance = distance;
                    }
                }

                candidate = earlier.Previous(candidate);
            }

            if (bestLength < MinMatch)
            {
                literals++;
                i++;
                continue;
            }

            int planeCode = shortCodes.TryGetValue(bestDistance, out int code) ? code : bestDistance + 120;
            tokens.Add(new Token(literals, bestLength, planeCode));
            literals = 0;
            for (int k = 1; k < bestLength; k++)
            {
                earlier.Add(i + k);
            }

            i += bestLength;
        }

        if (literals > 0)
        {
            tokens.Add(new Token(literals, 0, 0));
        }

        return tokens;
    }

    /// <summary>The positions of an image passed so far, to be looked up by the pixels there.</summary>
    private sealed class EarlierPixels : IDisposable
    {
        private readonly uint[] _pixels;

        /// <summary>For each hash of two pixels the last position that has it, or -1. Rented, as it is large next to a small image.</summary>
        private readonly int[] _head = ArrayPool<int>.Shared.Rent(1 << HashBits);

        /// <summary>For each position the one before it with the same hash, or -1.</summary>
        private readonly int[] _chain;

        /// <summary>
        /// A bit for each hash of three pixels, set once they have been passed: most pixels of a photo do not start a match,
        /// which this tells without a walk along the chain. It has 4 to 8 bits per pixel, up to 16 MiB.
        /// </summary>
        private readonly uint[] _seen;

        private readonly int _seenShift;

        public EarlierPixels(uint[] pixels)
        {
            _pixels = pixels;
            _head.AsSpan(0, 1 << HashBits).Fill(-1);
            _chain = GC.AllocateUninitializedArray<int>(pixels.Length); // an entry is only read after it was written
            int seenBits = Math.Clamp(BitOperations.Log2((uint)pixels.Length) + 3, 8, 27);
            _seen = new uint[1 << (seenBits - 5)];
            _seenShift = 32 - seenBits;
        }

        public void Dispose() => ArrayPool<int>.Shared.Return(_head);

        /// <summary>
        /// Adds a position, and returns false when no position before it can start with the same three pixels (or there are
        /// not that many left).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Add(int position)
        {
            uint[] pixels = _pixels;
            if (position + 1 >= pixels.Length)
            {
                return false;
            }

            uint first = pixels[position];
            uint hash = (first * 0x1E35A7BDu) ^ (pixels[position + 1] * 0x9E3779B1u) ^ (first >> 7);
            ref int head = ref _head[hash >> (32 - HashBits)];
            _chain[position] = head;
            head = position;
            if (position + 2 >= pixels.Length)
            {
                return false;
            }

            uint bit = ((hash ^ (pixels[position + 2] * 0x2545F491u)) * 0x9E3779B1u) >> _seenShift;
            ref uint seen = ref _seen[bit >> 5];
            uint mask = 1u << (int)(bit & 31);
            bool found = (seen & mask) != 0;
            seen |= mask;
            return found;
        }

        /// <summary>The last position before the given one whose first two pixels have the same hash, or -1.</summary>
        public int Previous(int position) => _chain[position];
    }

    private static int MatchLength(uint[] p, int i, int j, int maxLength)
    {
        int length = 0;
        while (length < maxLength && p[i + length] == p[j + length])
        {
            length++;
        }

        return length;
    }

    /// <summary>The smallest of the 120 short distance codes for each distance it reaches in an image of this width.</summary>
    private static Dictionary<int, int> DistanceCodes(int width)
    {
        var codes = new Dictionary<int, int>(120);
        for (int k = 0; k < 120; k++)
        {
            (int x, int y) = Vp8LDecoder.DistanceOffset(k);
            int distance = x + (y * width);
            if (distance >= 1)
            {
                codes.TryAdd(distance, k + 1);
            }
        }

        return codes;
    }

    /// <summary>Splits an LZ77 length or distance code value (1 or more) into its prefix symbol and extra bits.</summary>
    private static (int Symbol, int ExtraBits, int ExtraValue) PrefixEncode(int value)
    {
        int v = value - 1;
        if (v < 4)
        {
            return (v, 0, 0);
        }

        int highBit = 31 - BitOperations.LeadingZeroCount((uint)v);
        int second = (v >> (highBit - 1)) & 1;
        int extraBits = highBit - 1;
        return ((2 * highBit) + second, extraBits, v & ((1 << extraBits) - 1));
    }

    private static int CacheKey(uint argb, int cacheBits) => (int)((0x1E35A7BDu * argb) >> (32 - cacheBits));

    /// <summary>Counts the symbols of the five alphabets (green/length/cache, red, blue, alpha, distance).</summary>
    private static int[][] BuildHistograms(uint[] pixels, List<Token> tokens, int cacheBits)
    {
        int cacheSize = cacheBits > 0 ? 1 << cacheBits : 0;
        int[] green = new int[NumLiteralCodes + NumLengthCodes + cacheSize];
        int[] red = new int[NumLiteralCodes];
        int[] blue = new int[NumLiteralCodes];
        int[] alpha = new int[NumLiteralCodes];
        int[] distance = new int[NumDistanceCodes];
        uint[]? cache = cacheBits > 0 ? new uint[cacheSize] : null;
        int position = 0;
        foreach (Token token in tokens)
        {
            foreach (uint argb in pixels.AsSpan(position, token.Literals))
            {
                if (cache is not null)
                {
                    int key = CacheKey(argb, cacheBits);
                    if (cache[key] == argb)
                    {
                        green[NumLiteralCodes + NumLengthCodes + key]++;
                        continue;
                    }

                    cache[key] = argb;
                }

                green[(argb >> 8) & 0xFF]++;
                red[(argb >> 16) & 0xFF]++;
                blue[argb & 0xFF]++;
                alpha[argb >> 24]++;
            }

            position += token.Literals;
            if (token.Length > 0)
            {
                green[NumLiteralCodes + PrefixEncode(token.Length).Symbol]++;
                distance[PrefixEncode(token.PlaneCode).Symbol]++;
                AddToCache(cache, cacheBits, pixels.AsSpan(position, token.Length));
                position += token.Length;
            }
        }

        return [green, red, blue, alpha, distance];
    }

    private static void AddToCache(uint[]? cache, int cacheBits, ReadOnlySpan<uint> pixels)
    {
        if (cache is null)
        {
            return;
        }

        foreach (uint argb in pixels)
        {
            cache[CacheKey(argb, cacheBits)] = argb;
        }
    }

    /// <summary>The Shannon estimate of the bits the histograms take, plus a rough cost of their codes.</summary>
    private static double EstimateBits(int[][] histograms)
    {
        double bits = 0;
        foreach (int[] histogram in histograms)
        {
            long total = 0;
            int used = 0;
            foreach (int count in histogram)
            {
                total += count;
                used += count > 0 ? 1 : 0;
            }

            foreach (int count in histogram)
            {
                if (count > 0)
                {
                    bits += count * Math.Log2((double)total / count);
                }
            }

            bits += used * 4;
        }

        return bits;
    }

    private static void WriteTokens(Vp8LBitWriter writer, uint[] pixels, List<Token> tokens, int cacheBits, PrefixCode[] codes)
    {
        uint[]? cache = cacheBits > 0 ? new uint[1 << cacheBits] : null;
        (PrefixCode green, PrefixCode red, PrefixCode blue, PrefixCode alpha, PrefixCode distance) = (codes[0], codes[1], codes[2], codes[3], codes[4]);
        int position = 0;
        foreach (Token token in tokens)
        {
            foreach (uint argb in pixels.AsSpan(position, token.Literals))
            {
                if (cache is not null)
                {
                    int key = CacheKey(argb, cacheBits);
                    if (cache[key] == argb)
                    {
                        green.Write(writer, NumLiteralCodes + NumLengthCodes + key);
                        continue;
                    }

                    cache[key] = argb;
                }

                green.Write(writer, (int)((argb >> 8) & 0xFF), red, (int)((argb >> 16) & 0xFF));
                blue.Write(writer, (int)(argb & 0xFF), alpha, (int)(argb >> 24));
            }

            position += token.Literals;
            if (token.Length > 0)
            {
                (int lengthSymbol, int lengthBits, int lengthExtra) = PrefixEncode(token.Length);
                green.Write(writer, NumLiteralCodes + lengthSymbol);
                writer.WriteBits((uint)lengthExtra, lengthBits);
                (int distanceSymbol, int distanceBits, int distanceExtra) = PrefixEncode(token.PlaneCode);
                distance.Write(writer, distanceSymbol);
                writer.WriteBits((uint)distanceExtra, distanceBits);
                AddToCache(cache, cacheBits, pixels.AsSpan(position, token.Length));
                position += token.Length;
            }
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Prefix codes

    /// <summary>The code words of a prefix code, as written: bit-reversed codes and their lengths (0 for a single-symbol code).</summary>
    private sealed class PrefixCode(int[] codes, int[] lengths)
    {
        private readonly int[] _codes = codes;
        private readonly int[] _lengths = lengths;

        public void Write(Vp8LBitWriter writer, int symbol) => writer.WriteBits((uint)_codes[symbol], _lengths[symbol]);

        /// <summary>Writes a symbol of this code and then one of another code, at most 30 bits.</summary>
        public void Write(Vp8LBitWriter writer, int symbol, PrefixCode other, int otherSymbol)
        {
            int length = _lengths[symbol];
            writer.WriteBits((uint)(_codes[symbol] | (other._codes[otherSymbol] << length)), length + other._lengths[otherSymbol]);
        }
    }

    /// <summary>Writes the prefix code for <paramref name="histogram"/> (RFC 9649 §3.7.2.1) and returns its code words.</summary>
    private static PrefixCode WriteCode(Vp8LBitWriter writer, int[] histogram)
    {
        int n = histogram.Length;
        Span<int> used = stackalloc int[3];
        int count = 0;
        for (int s = 0; s < n && count < 3; s++)
        {
            if (histogram[s] > 0)
            {
                used[count++] = s;
            }
        }

        if (count == 0 || (count == 1 && used[0] < 256) || (count == 2 && used[1] < 256))
        {
            // Simple code of one or two symbols below 256 (an unused alphabet is written as the single symbol 0).
            int first = count == 0 ? 0 : used[0];
            writer.WriteBits(1, 1);
            writer.WriteBits(count == 2 ? 1u : 0u, 1);
            if (first < 2)
            {
                writer.WriteBits(0, 1);
                writer.WriteBits((uint)first, 1);
            }
            else
            {
                writer.WriteBits(1, 1);
                writer.WriteBits((uint)first, 8);
            }

            int[] simpleLengths = new int[n];
            int[] simpleCodes = new int[n];
            if (count == 2)
            {
                writer.WriteBits((uint)used[1], 8);
                simpleLengths[used[0]] = 1;
                simpleLengths[used[1]] = 1;
                simpleCodes[used[1]] = 1; // canonical: the smaller symbol gets code 0
            }

            return new PrefixCode(simpleCodes, simpleLengths);
        }

        int[] lengths = HuffmanLengths(histogram, Vp8LHuffman.MaxCodeLength);
        writer.WriteBits(0, 1);
        WriteCodeLengths(writer, lengths);
        return count == 1 ? new PrefixCode(new int[n], new int[n]) : new PrefixCode(CanonicalCodes(lengths), lengths);
    }

    /// <summary>Writes code lengths through a code length code, with the run-length codes 16, 17 and 18.</summary>
    private static void WriteCodeLengths(Vp8LBitWriter writer, int[] lengths)
    {
        var tokens = new List<(int Code, int Extra)>();
        int i = 0;
        while (i < lengths.Length)
        {
            int value = lengths[i];
            int run = 1;
            while (i + run < lengths.Length && lengths[i + run] == value)
            {
                run++;
            }

            i += run;
            if (value == 0)
            {
                while (run >= 3)
                {
                    if (run <= 10)
                    {
                        tokens.Add((17, run - 3));
                        run = 0;
                    }
                    else
                    {
                        int r = Math.Min(run, 138);
                        tokens.Add((18, r - 11));
                        run -= r;
                    }
                }
            }
            else
            {
                tokens.Add((value, 0));
                run--;
                while (run >= 3)
                {
                    int r = Math.Min(run, 6);
                    tokens.Add((16, r - 3));
                    run -= r;
                }
            }

            for (; run > 0; run--)
            {
                tokens.Add((value, 0));
            }
        }

        int[] histogram = new int[19];
        foreach ((int code, _) in tokens)
        {
            histogram[code]++;
        }

        int[] codeLengthLengths = HuffmanLengths(histogram, 7);
        int distinct = histogram.Count(c => c > 0);
        int written = 4;
        for (int k = 0; k < 19; k++)
        {
            if (codeLengthLengths[CodeLengthCodeOrder[k]] > 0)
            {
                written = Math.Max(written, k + 1);
            }
        }

        writer.WriteBits((uint)(written - 4), 4);
        for (int k = 0; k < written; k++)
        {
            writer.WriteBits((uint)codeLengthLengths[CodeLengthCodeOrder[k]], 3);
        }

        writer.WriteBits(0, 1); // the lengths of the whole alphabet follow
        int[] codes = CanonicalCodes(codeLengthLengths);
        foreach ((int code, int extra) in tokens)
        {
            if (distinct > 1)
            {
                writer.WriteBits((uint)codes[code], codeLengthLengths[code]);
            }

            switch (code)
            {
                case 16:
                    writer.WriteBits((uint)extra, 2);
                    break;
                case 17:
                    writer.WriteBits((uint)extra, 3);
                    break;
                case 18:
                    writer.WriteBits((uint)extra, 7);
                    break;
            }
        }
    }

    /// <summary>Bit-reversed canonical code words for <paramref name="lengths"/>.</summary>
    private static int[] CanonicalCodes(int[] lengths)
    {
        Span<int> count = stackalloc int[Vp8LHuffman.MaxCodeLength + 1];
        count.Clear();
        foreach (int length in lengths)
        {
            count[length]++;
        }

        count[0] = 0;
        Span<int> next = stackalloc int[Vp8LHuffman.MaxCodeLength + 1];
        int code = 0;
        for (int length = 1; length <= Vp8LHuffman.MaxCodeLength; length++)
        {
            code = (code + count[length - 1]) << 1;
            next[length] = code;
        }

        int[] codes = new int[lengths.Length];
        for (int s = 0; s < lengths.Length; s++)
        {
            if (lengths[s] > 0)
            {
                codes[s] = Vp8LHuffman.Reverse(next[lengths[s]]++, lengths[s]);
            }
        }

        return codes;
    }

    /// <summary>
    /// Huffman code lengths of at most <paramref name="maxLength"/> bits for the symbols with a nonzero count (a single
    /// symbol gets length 1); counts are flattened until the tree is shallow enough.
    /// </summary>
    internal static int[] HuffmanLengths(int[] histogram, int maxLength)
    {
        int n = histogram.Length;
        int[] lengths = new int[n];
        var symbols = new List<int>();
        for (int s = 0; s < n; s++)
        {
            if (histogram[s] > 0)
            {
                symbols.Add(s);
            }
        }

        if (symbols.Count == 0)
        {
            return lengths;
        }

        if (symbols.Count == 1)
        {
            lengths[symbols[0]] = 1;
            return lengths;
        }

        long[] weights = new long[symbols.Count];
        for (int i = 0; i < weights.Length; i++)
        {
            weights[i] = histogram[symbols[i]];
        }

        while (true)
        {
            int[] depths = TreeDepths(weights);
            int deepest = depths.Max();
            if (deepest <= maxLength)
            {
                for (int i = 0; i < depths.Length; i++)
                {
                    lengths[symbols[i]] = depths[i];
                }

                return lengths;
            }

            for (int i = 0; i < weights.Length; i++)
            {
                weights[i] = (weights[i] + 1) >> 1;
            }
        }
    }

    /// <summary>The depth of each leaf of a Huffman tree over <paramref name="weights"/> (ties broken deterministically).</summary>
    private static int[] TreeDepths(long[] weights)
    {
        int leaves = weights.Length;
        int[] parent = new int[(2 * leaves) - 1];
        var queue = new PriorityQueue<int, (long Weight, int Order)>(leaves);
        long[] nodeWeight = new long[parent.Length];
        for (int i = 0; i < leaves; i++)
        {
            nodeWeight[i] = weights[i];
            queue.Enqueue(i, (weights[i], i));
        }

        int next = leaves;
        while (queue.Count > 1)
        {
            int a = queue.Dequeue();
            int b = queue.Dequeue();
            nodeWeight[next] = nodeWeight[a] + nodeWeight[b];
            parent[a] = next;
            parent[b] = next;
            queue.Enqueue(next, (nodeWeight[next], next));
            next++;
        }

        int root = next - 1;
        int[] depth = new int[parent.Length];
        for (int node = root - 1; node >= 0; node--)
        {
            depth[node] = depth[parent[node]] + 1;
        }

        return depth[..leaves];
    }
}
