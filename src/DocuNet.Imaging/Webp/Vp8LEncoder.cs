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
    private const int PredictorBits = 4;

    private static readonly int[] CodeLengthCodeOrder = [17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];
    private static readonly int[] CacheBitCandidates = [0, 4, 7, 10];

    /// <summary>Encodes ARGB pixels as the payload of a <c>VP8L</c> chunk (header included).</summary>
    public static byte[] Encode(uint[] argb, int width, int height, bool hasAlpha, CancellationToken cancellationToken)
    {
        var writer = new Vp8LBitWriter((argb.Length / 2) + 64);
        writer.WriteBits(Vp8LDecoder.Signature, 8);
        writer.WriteBits((uint)(width - 1), 14);
        writer.WriteBits((uint)(height - 1), 14);
        writer.WriteBits(hasAlpha ? 1u : 0u, 1);
        writer.WriteBits(0, 3); // version

        uint[]? palette = FindPalette(argb);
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

    /// <summary>The distinct colors of the image, sorted, when there are at most 256 of them; otherwise null.</summary>
    private static uint[]? FindPalette(uint[] argb)
    {
        var colors = new HashSet<uint>();
        uint last = ~argb[0];
        foreach (uint pixel in argb)
        {
            if (pixel != last && colors.Add(pixel) && colors.Count > 256)
            {
                return null;
            }

            last = pixel;
        }

        uint[] palette = [.. colors];
        Array.Sort(palette);
        return palette;
    }

    private static void WritePaletteImage(Vp8LBitWriter writer, uint[] argb, int width, int height, uint[] palette, CancellationToken cancellationToken)
    {
        int colors = palette.Length;
        int bits = Vp8LDecoder.PackingBits(colors);
        writer.WriteBits(1, 1);
        writer.WriteBits(3, 2); // color indexing
        writer.WriteBits((uint)(colors - 1), 8);
        uint[] delta = new uint[colors];
        delta[0] = palette[0];
        for (int i = 1; i < colors; i++)
        {
            delta[i] = Vp8LDecoder.SubPixels(palette[i], palette[i - 1]);
        }

        WriteEntropyCodedImage(writer, delta, colors, isLevel0: false, cancellationToken);

        var index = new Dictionary<uint, int>(colors);
        for (int i = 0; i < colors; i++)
        {
            index[palette[i]] = i;
        }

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
                packed[target + (x >> bits)] |= (uint)index[argb[row + x]] << (8 + ((x & perByteMask) * bitsPerIndex));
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
        uint[] green = new uint[argb.Length];
        for (int i = 0; i < argb.Length; i++)
        {
            uint pixel = argb[i];
            uint g = (pixel >> 8) & 0xFF;
            green[i] = (pixel & 0xFF00FF00u) | ((((pixel >> 16) - g) & 0xFF) << 16) | ((pixel - g) & 0xFF);
        }

        // Predictor.
        writer.WriteBits(1, 1);
        writer.WriteBits(0, 2);
        writer.WriteBits(PredictorBits - 2, 3);
        int tilesX = Vp8LDecoder.SubSampleSize(width, PredictorBits);
        int tilesY = Vp8LDecoder.SubSampleSize(height, PredictorBits);
        byte[] modes = ChoosePredictors(green, width, height, tilesX, tilesY, cancellationToken);
        uint[] modeImage = new uint[modes.Length];
        for (int i = 0; i < modes.Length; i++)
        {
            modeImage[i] = 0xFF000000u | ((uint)modes[i] << 8);
        }

        WriteEntropyCodedImage(writer, modeImage, tilesX, isLevel0: false, cancellationToken);
        uint[] residuals = ApplyPredictors(green, width, height, tilesX, modes);

        writer.WriteBits(0, 1); // no further transform
        WriteEntropyCodedImage(writer, residuals, width, isLevel0: true, cancellationToken);
    }

    /// <summary>The prediction the decoder makes for pixel (x, y) with <paramref name="mode"/> (border rules included).</summary>
    private static uint Prediction(uint[] p, int i, int x, int y, int width, int mode)
    {
        if (y == 0)
        {
            return x == 0 ? 0xFF000000u : p[i - 1];
        }

        if (x == 0)
        {
            return p[i - width];
        }

        return Vp8LDecoder.Predict(mode, p[i - 1], p[i - width], p[i - width + 1], p[i - width - 1]);
    }

    private static byte[] ChoosePredictors(uint[] p, int width, int height, int tilesX, int tilesY, CancellationToken cancellationToken)
    {
        byte[] modes = new byte[tilesX * tilesY];
        Span<long> cost = stackalloc long[14];
        for (int ty = 0; ty < tilesY; ty++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int y0 = Math.Max(1, ty << PredictorBits);
            int y1 = Math.Min(height, (ty + 1) << PredictorBits);
            for (int tx = 0; tx < tilesX; tx++)
            {
                int x0 = Math.Max(1, tx << PredictorBits);
                int x1 = Math.Min(width, (tx + 1) << PredictorBits);
                cost.Clear();
                for (int y = y0; y < y1; y++)
                {
                    for (int x = x0; x < x1; x++)
                    {
                        int i = (y * width) + x;
                        for (int mode = 0; mode < 14; mode++)
                        {
                            cost[mode] += ResidualCost(Vp8LDecoder.SubPixels(p[i], Vp8LDecoder.Predict(mode, p[i - 1], p[i - width], p[i - width + 1], p[i - width - 1])));
                        }
                    }
                }

                int best = 11; // a good default for tiles with no predicted pixels
                for (int mode = 0; mode < 14; mode++)
                {
                    if (cost[mode] < cost[best])
                    {
                        best = mode;
                    }
                }

                modes[(ty * tilesX) + tx] = (byte)best;
            }
        }

        return modes;
    }

    /// <summary>The sum of the magnitudes of the four channel residuals, each taken as a signed byte.</summary>
    private static int ResidualCost(uint residual)
    {
        int cost = 0;
        for (int shift = 0; shift < 32; shift += 8)
        {
            int value = (sbyte)(byte)(residual >> shift);
            cost += value < 0 ? -value : value;
        }

        return cost;
    }

    private static uint[] ApplyPredictors(uint[] p, int width, int height, int tilesX, byte[] modes)
    {
        uint[] residuals = new uint[p.Length];
        for (int y = 0; y < height; y++)
        {
            int tileRow = (y >> PredictorBits) * tilesX;
            for (int x = 0; x < width; x++)
            {
                int i = (y * width) + x;
                residuals[i] = Vp8LDecoder.SubPixels(p[i], Prediction(p, i, x, y, width, modes[tileRow + (x >> PredictorBits)]));
            }
        }

        return residuals;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Entropy coding

    private readonly record struct Token(int Length, int PlaneCode);

    /// <summary>Writes an image as the decoder's entropy-coded image: color cache info, (no meta codes), prefix codes, data.</summary>
    private static void WriteEntropyCodedImage(Vp8LBitWriter writer, uint[] pixels, int width, bool isLevel0, CancellationToken cancellationToken)
    {
        List<Token> tokens = FindMatches(pixels, width, cancellationToken);

        int bestBits = 0;
        double bestCost = double.MaxValue;
        foreach (int cacheBits in CacheBitCandidates)
        {
            if (cacheBits > 0 && pixels.Length < 64)
            {
                break;
            }

            int[][] histograms = BuildHistograms(pixels, tokens, cacheBits);
            double cost = EstimateBits(histograms) + (cacheBits > 0 ? (1 << cacheBits) * 0.5 : 0);
            if (cost < bestCost)
            {
                bestCost = cost;
                bestBits = cacheBits;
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

        int[][] counts = BuildHistograms(pixels, tokens, bestBits);
        var codes = new PrefixCode[5];
        for (int i = 0; i < 5; i++)
        {
            codes[i] = WriteCode(writer, counts[i]);
        }

        WriteTokens(writer, pixels, tokens, bestBits, codes);
    }

    /// <summary>
    /// Greedy LZ77 parse: at each pixel the longest match among the previous pixel, the pixel above and a hash chain of
    /// earlier positions. A token of length 0 is a literal.
    /// </summary>
    private static List<Token> FindMatches(uint[] p, int width, CancellationToken cancellationToken)
    {
        int n = p.Length;
        var tokens = new List<Token>(n / 2);
        Dictionary<int, int> shortCodes = DistanceCodes(width);
        int[] head = new int[1 << HashBits];
        Array.Fill(head, -1);
        int[] chain = new int[n];
        int i = 0;
        while (i < n)
        {
            if ((i & 0xFFFF) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            int bestLength = 0;
            int bestDistance = 0;
            int maxLength = Math.Min(MaxLength, n - i);
            if (maxLength >= MinMatch)
            {
                if (i >= 1)
                {
                    bestLength = MatchLength(p, i, i - 1, maxLength);
                    bestDistance = 1;
                }

                if (i >= width && width > 1)
                {
                    int length = MatchLength(p, i, i - width, maxLength);
                    if (length > bestLength)
                    {
                        bestLength = length;
                        bestDistance = width;
                    }
                }

                int candidate = head[Hash(p[i], p[i + 1])];
                for (int steps = 0; candidate >= 0 && steps < MaxChain && bestLength < maxLength; steps++)
                {
                    int distance = i - candidate;
                    if (distance > MaxWindow)
                    {
                        break;
                    }

                    if (p[candidate + bestLength] == p[i + bestLength])
                    {
                        int length = MatchLength(p, i, candidate, maxLength);
                        if (length > bestLength)
                        {
                            bestLength = length;
                            bestDistance = distance;
                        }
                    }

                    candidate = chain[candidate];
                }
            }

            if (bestLength >= MinMatch)
            {
                int planeCode = shortCodes.TryGetValue(bestDistance, out int code) ? code : bestDistance + 120;
                tokens.Add(new Token(bestLength, planeCode));
                for (int k = 0; k < bestLength; k++)
                {
                    Insert(p, head, chain, i + k);
                }

                i += bestLength;
            }
            else
            {
                tokens.Add(new Token(0, 0));
                Insert(p, head, chain, i);
                i++;
            }
        }

        return tokens;
    }

    private static void Insert(uint[] p, int[] head, int[] chain, int i)
    {
        if (i + 1 < p.Length)
        {
            int hash = Hash(p[i], p[i + 1]);
            chain[i] = head[hash];
            head[hash] = i;
        }
    }

    private static int Hash(uint a, uint b) => (int)(((a * 0x1E35A7BDu) ^ (b * 0x9E3779B1u) ^ (a >> 7)) >> (32 - HashBits));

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

        int highBit = 31 - System.Numerics.BitOperations.LeadingZeroCount((uint)v);
        int second = (v >> (highBit - 1)) & 1;
        int extraBits = highBit - 1;
        return ((2 * highBit) + second, extraBits, v & ((1 << extraBits) - 1));
    }

    private static int CacheKey(uint argb, int cacheBits) => (int)((0x1E35A7BDu * argb) >> (32 - cacheBits));

    /// <summary>Counts the symbols of the five alphabets (green/length/cache, red, blue, alpha, distance).</summary>
    private static int[][] BuildHistograms(uint[] pixels, List<Token> tokens, int cacheBits)
    {
        int cacheSize = cacheBits > 0 ? 1 << cacheBits : 0;
        int[][] h =
        [
            new int[NumLiteralCodes + NumLengthCodes + cacheSize], new int[NumLiteralCodes], new int[NumLiteralCodes],
            new int[NumLiteralCodes], new int[NumDistanceCodes],
        ];
        uint[]? cache = cacheBits > 0 ? new uint[cacheSize] : null;
        int position = 0;
        foreach (Token token in tokens)
        {
            if (token.Length == 0)
            {
                uint argb = pixels[position++];
                if (cache is not null)
                {
                    int key = CacheKey(argb, cacheBits);
                    if (cache[key] == argb)
                    {
                        h[0][NumLiteralCodes + NumLengthCodes + key]++;
                        continue;
                    }

                    cache[key] = argb;
                }

                h[0][(argb >> 8) & 0xFF]++;
                h[1][(argb >> 16) & 0xFF]++;
                h[2][argb & 0xFF]++;
                h[3][argb >> 24]++;
                continue;
            }

            h[0][NumLiteralCodes + PrefixEncode(token.Length).Symbol]++;
            h[4][PrefixEncode(token.PlaneCode).Symbol]++;
            if (cache is not null)
            {
                for (int k = 0; k < token.Length; k++)
                {
                    uint argb = pixels[position + k];
                    cache[CacheKey(argb, cacheBits)] = argb;
                }
            }

            position += token.Length;
        }

        return h;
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
        int position = 0;
        foreach (Token token in tokens)
        {
            if (token.Length == 0)
            {
                uint argb = pixels[position++];
                if (cache is not null)
                {
                    int key = CacheKey(argb, cacheBits);
                    if (cache[key] == argb)
                    {
                        codes[0].Write(writer, NumLiteralCodes + NumLengthCodes + key);
                        continue;
                    }

                    cache[key] = argb;
                }

                codes[0].Write(writer, (int)((argb >> 8) & 0xFF));
                codes[1].Write(writer, (int)((argb >> 16) & 0xFF));
                codes[2].Write(writer, (int)(argb & 0xFF));
                codes[3].Write(writer, (int)(argb >> 24));
                continue;
            }

            (int lengthSymbol, int lengthBits, int lengthExtra) = PrefixEncode(token.Length);
            codes[0].Write(writer, NumLiteralCodes + lengthSymbol);
            writer.WriteBits((uint)lengthExtra, lengthBits);
            (int distanceSymbol, int distanceBits, int distanceExtra) = PrefixEncode(token.PlaneCode);
            codes[4].Write(writer, distanceSymbol);
            writer.WriteBits((uint)distanceExtra, distanceBits);
            if (cache is not null)
            {
                for (int k = 0; k < token.Length; k++)
                {
                    uint argb = pixels[position + k];
                    cache[CacheKey(argb, cacheBits)] = argb;
                }
            }

            position += token.Length;
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Prefix codes

    /// <summary>The code words of a prefix code, as written: bit-reversed codes and their lengths (0 for a single-symbol code).</summary>
    private sealed class PrefixCode(int[] codes, int[] lengths)
    {
        public void Write(Vp8LBitWriter writer, int symbol) => writer.WriteBits((uint)codes[symbol], lengths[symbol]);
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
