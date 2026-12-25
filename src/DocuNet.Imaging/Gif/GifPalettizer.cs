using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DocuNet.Core.Imaging;

namespace DocuNet.Imaging.Gif;

/// <summary>A page reduced to color indices.</summary>
/// <param name="Width">Width in pixels.</param>
/// <param name="Height">Height in pixels.</param>
/// <param name="Indices">One palette index per pixel.</param>
/// <param name="Palette">RGB triples, at most 256 (including a transparent entry).</param>
/// <param name="TransparentIndex">The index of transparent pixels, or -1 when there are none.</param>
internal sealed record IndexedFrame(int Width, int Height, byte[] Indices, byte[] Palette, int TransparentIndex);

/// <summary>
/// Reduces an image to at most 256 colors: exactly when it has no more than that, otherwise with a variance-based median
/// cut palette and optional dithering. Deterministic: equal images always give equal results.
/// </summary>
/// <remarks>
/// Transparency is binary in a GIF: pixels with an alpha below 128 become transparent, all others opaque.
/// <para>
/// Many processes encode only a few images, so the loops over the pixels are compiled fully optimized from the first call
/// instead of after a slow start. The scalar color search is not: it relies on the profile that the start collects.
/// </para>
/// </remarks>
internal static class GifPalettizer
{
    private const int MaxColors = 256;

    /// <summary>The color key of transparent pixels; other keys are 0xRRGGBB.</summary>
    private const int Transparent = -1;

    /// <summary>The most colors, or groups of similar colors, that a palette is computed from.</summary>
    private const int MaxGroups = 32_768;

    /// <summary>Reduces <paramref name="image"/>; cancellation is checked before each row of every pass over it.</summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static IndexedFrame Convert(RasterImage image, DitherMode dither, CancellationToken cancellationToken) =>
        ConvertExact(image, cancellationToken) ?? ConvertReduced(image, dither, cancellationToken);

    /// <summary>Keeps every color, numbered in order of appearance; returns null when there are too many.</summary>
    private static IndexedFrame? ConvertExact(RasterImage image, CancellationToken cancellationToken)
    {
        byte[] indices = new byte[image.Width * image.Height];
        int[] keys = new int[image.Width];
        var seen = new Dictionary<int, byte>(MaxColors);
        int lastKey = int.MinValue;
        byte lastIndex = 0;
        int o = 0;
        for (int y = 0; y < image.Height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadRow(image, y, keys);
            foreach (int key in keys)
            {
                if (key != lastKey)
                {
                    lastKey = key;
                    if (!seen.TryGetValue(key, out lastIndex))
                    {
                        if (seen.Count == MaxColors)
                        {
                            return null;
                        }

                        lastIndex = (byte)seen.Count;
                        seen.Add(key, lastIndex);
                    }
                }

                indices[o++] = lastIndex;
            }
        }

        byte[] palette = new byte[seen.Count * 3];
        int transparentIndex = -1;
        foreach ((int key, byte index) in seen)
        {
            if (key == Transparent)
            {
                transparentIndex = index; // its color, black, is never shown
            }
            else
            {
                WriteColor(palette, index, key);
            }
        }

        return new IndexedFrame(image.Width, image.Height, indices, palette, transparentIndex);
    }

    private static IndexedFrame ConvertReduced(RasterImage image, DitherMode dither, CancellationToken cancellationToken)
    {
        ColorGroup[] groups = GroupColors(image, out bool hasTransparency, cancellationToken);
        var colors = new NearestColorSearch(CutColors(groups, hasTransparency ? MaxColors - 1 : MaxColors));
        int transparentIndex = hasTransparency ? colors.Count : -1;
        byte[] indices = new byte[image.Width * image.Height];

        if (dither == DitherMode.None)
        {
            MapColors(image, colors, indices, transparentIndex, cancellationToken);
        }
        else if (dither is DitherMode.Bayer4x4 or DitherMode.Bayer8x8)
        {
            OrderedDither(image, colors, indices, transparentIndex, RasterDither.BayerMatrix(dither == DitherMode.Bayer4x4 ? 2 : 3), cancellationToken);
        }
        else
        {
            DiffuseErrors(image, colors, indices, transparentIndex, RasterDither.DiffusionKernel.For(dither), cancellationToken);
        }

        byte[] palette = new byte[(colors.Count + (hasTransparency ? 1 : 0)) * 3];
        for (int i = 0; i < colors.Count; i++)
        {
            WriteColor(palette, i, colors[i]);
        }

        return new IndexedFrame(image.Width, image.Height, indices, palette, transparentIndex);
    }

    /// <summary>Maps every pixel to its nearest palette color.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void MapColors(
        RasterImage image, NearestColorSearch colors, byte[] indices, int transparentIndex, CancellationToken cancellationToken)
    {
        int[] keys = new int[image.Width];
        for (int y = 0; y < image.Height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadRow(image, y, keys);
            Span<byte> row = indices.AsSpan(y * image.Width, keys.Length);
            for (int x = 0; x < keys.Length; x++)
            {
                int key = keys[x];
                row[x] = (byte)(key == Transparent ? transparentIndex : colors.Find(key));
            }
        }
    }

    /// <summary>
    /// Maps every pixel to its nearest palette color, spreading the error of each opaque pixel with
    /// <paramref name="kernel"/>. Errors are kept as integer multiples of 1 / divisor per channel.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void DiffuseErrors(
        RasterImage image, NearestColorSearch colors, byte[] indices, int transparentIndex, RasterDither.DiffusionKernel kernel, CancellationToken cancellationToken)
    {
        int[] keys = new int[image.Width];

        // Dithering errors (times the divisor) of the current and next two rows, three channels per pixel, with a margin of
        // two pixels. The three rows take turns: row y of the image uses row y mod 3.
        const int Margin = 2;
        const int Rows = 3;
        int rowLength = (image.Width + (2 * Margin)) * 3;
        int[] errors = new int[Rows * rowLength];
        ReadOnlySpan<int> weights = kernel.Numerators;
        Span<int> targets = stackalloc int[weights.Length]; // where each weight's error goes, relative to the pixel's place in a row
        var rounding = new RoundedDivision(kernel.Divisor);
        for (int y = 0; y < image.Height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadRow(image, y, keys);
            for (int i = 0; i < targets.Length; i++)
            {
                (int dx, int dy) = kernel.Offsets[i];
                targets[i] = ((y + dy) % Rows * rowLength) + (dx * 3);
            }

            Span<int> current = errors.AsSpan(y % Rows * rowLength, rowLength);
            Span<byte> row = indices.AsSpan(y * image.Width, keys.Length);
            for (int x = 0; x < keys.Length; x++)
            {
                int key = keys[x];
                if (key == Transparent)
                {
                    row[x] = (byte)transparentIndex; // neither takes nor passes on an error
                    continue;
                }

                int position = (x + Margin) * 3;
                Span<int> error = current.Slice(position, 3);
                int r = Math.Clamp(Red(key) + rounding.Divide(error[0]), 0, 255);
                int g = Math.Clamp(Green(key) + rounding.Divide(error[1]), 0, 255);
                int b = Math.Clamp(Blue(key) + rounding.Divide(error[2]), 0, 255);
                int index = colors.Find((r << 16) | (g << 8) | b);
                row[x] = (byte)index;
                int chosen = colors[index];
                r -= Red(chosen);
                g -= Green(chosen);
                b -= Blue(chosen);
                if ((r | g | b) == 0)
                {
                    continue;
                }

                for (int i = 0; i < targets.Length; i++)
                {
                    Span<int> target = errors.AsSpan(targets[i] + position, 3);
                    int weight = weights[i];
                    target[0] += r * weight;
                    target[1] += g * weight;
                    target[2] += b * weight;
                }
            }

            current.Clear();
        }
    }

    /// <summary>
    /// Maps every pixel to the palette color nearest to it after adding the offset of its Bayer matrix cell,
    /// <c>((k + 0.5) / n² − 0.5) × spread</c> to each channel, where the spread is the median per-channel distance
    /// between each palette color and its nearest neighbor in the palette.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void OrderedDither(
        RasterImage image, NearestColorSearch colors, byte[] indices, int transparentIndex, int[] matrix, CancellationToken cancellationToken)
    {
        int n = (int)Math.Sqrt(matrix.Length);
        double spread = colors.TypicalChannelSpread();
        int[] offsets = Array.ConvertAll(matrix, k => (int)Math.Round((((k + 0.5) / matrix.Length) - 0.5) * spread));
        int[] keys = new int[image.Width];
        for (int y = 0; y < image.Height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadRow(image, y, keys);
            Span<byte> row = indices.AsSpan(y * image.Width, image.Width);
            ReadOnlySpan<int> rowOffsets = offsets.AsSpan((y % n) * n, n);
            for (int x = 0; x < keys.Length; x++)
            {
                int key = keys[x];
                if (key == Transparent)
                {
                    row[x] = (byte)transparentIndex;
                    continue;
                }

                int offset = rowOffsets[x % n];
                int r = Math.Clamp(Red(key) + offset, 0, 255);
                int g = Math.Clamp(Green(key) + offset, 0, 255);
                int b = Math.Clamp(Blue(key) + offset, 0, 255);
                row[x] = (byte)colors.Find((r << 16) | (g << 8) | b);
            }
        }
    }

    private static int Red(int color) => (color >> 16) & 0xFF;

    private static int Green(int color) => (color >> 8) & 0xFF;

    private static int Blue(int color) => color & 0xFF;

    private static void WriteColor(byte[] palette, int index, int color)
    {
        palette[index * 3] = (byte)Red(color);
        palette[(index * 3) + 1] = (byte)Green(color);
        palette[(index * 3) + 2] = (byte)Blue(color);
    }

    /// <summary>Reads a row as color keys.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ReadRow(RasterImage image, int y, int[] keys)
    {
        ReadOnlySpan<byte> row = image.GetReadOnlyRowSpan(y);
        switch (image.Format)
        {
            case PixelFormat.Rgba32:
                for (int x = 0; x < keys.Length; x++)
                {
                    ReadOnlySpan<byte> pixel = row.Slice(x * 4, 4);
                    keys[x] = pixel[3] < 128 ? Transparent : (pixel[0] << 16) | (pixel[1] << 8) | pixel[2];
                }

                break;

            case PixelFormat.Rgb24:
                for (int x = 0; x < keys.Length; x++)
                {
                    ReadOnlySpan<byte> pixel = row.Slice(x * 3, 3);
                    keys[x] = (pixel[0] << 16) | (pixel[1] << 8) | pixel[2];
                }

                break;

            case PixelFormat.Gray8:
                for (int x = 0; x < keys.Length; x++)
                {
                    keys[x] = row[x] * 0x010101;
                }

                break;

            case PixelFormat.Mono1:
                for (int x = 0; x < keys.Length; x++)
                {
                    keys[x] = (row[x >> 3] & (0x80 >> (x & 7))) != 0 ? 0xFFFFFF : 0;
                }

                break;

            default: // Bgra32, Bgr24, GrayAlpha16 and the 16-bit formats (rounded to 8 bits)
                for (int x = 0; x < keys.Length; x++)
                {
                    RgbaColor color = PixelAccess.Read(row, image.Format, x);
                    keys[x] = color.A < 128 ? Transparent : (color.R << 16) | (color.G << 8) | color.B;
                }

                break;
        }
    }

    /// <summary>
    /// Counts the colors of an image. While there are more than <see cref="MaxGroups"/>, another low bit of every channel
    /// is ignored, so that similar colors are counted together.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static ColorGroup[] GroupColors(RasterImage image, out bool hasTransparency, CancellationToken cancellationToken)
    {
        hasTransparency = false;
        int mask = 0xFFFFFF;
        var groups = new Dictionary<int, ColorGroup>();
        int[] keys = new int[image.Width];
        for (int y = 0; y < image.Height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadRow(image, y, keys);
            int end;
            for (int start = 0; start < keys.Length; start = end)
            {
                int key = keys[start];
                end = start + 1;
                while (end < keys.Length && keys[end] == key)
                {
                    end++;
                }

                if (key == Transparent)
                {
                    hasTransparency = true;
                    continue;
                }

                long count = end - start;
                ref ColorGroup group = ref CollectionsMarshal.GetValueRefOrAddDefault(groups, key & mask, out _);
                group.Add(new ColorGroup(count, Red(key) * count, Green(key) * count, Blue(key) * count));
            }

            while (groups.Count > MaxGroups)
            {
                mask &= (mask << 1) & 0xFEFEFE;
                groups = Regroup(groups, mask);
            }
        }

        KeyValuePair<int, ColorGroup>[] sorted = [.. groups];
        Array.Sort(sorted, static (a, b) => a.Key.CompareTo(b.Key)); // independent of the order of appearance
        return Array.ConvertAll(sorted, static entry => entry.Value);
    }

    private static Dictionary<int, ColorGroup> Regroup(Dictionary<int, ColorGroup> groups, int mask)
    {
        var result = new Dictionary<int, ColorGroup>();
        foreach ((int key, ColorGroup value) in groups)
        {
            ref ColorGroup group = ref CollectionsMarshal.GetValueRefOrAddDefault(result, key & mask, out _);
            group.Add(value);
        }

        return result;
    }

    /// <summary>
    /// Computes a palette of at most <paramref name="maxColors"/> colors. Starting with one box holding all groups, the
    /// box with the largest squared error along a channel is split at its mean until there are enough; each box then
    /// contributes its average color.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int[] CutColors(ColorGroup[] groups, int maxColors)
    {
        var boxes = new List<Box>(maxColors) { Box.Measure(groups, 0, groups.Length) };
        while (boxes.Count < maxColors)
        {
            int worst = 0;
            for (int i = 1; i < boxes.Count; i++)
            {
                if (boxes[i].Error > boxes[worst].Error)
                {
                    worst = i;
                }
            }

            Box box = boxes[worst];
            if (box.Error <= 0)
            {
                break; // every box holds a single color
            }

            int split = Partition(groups, box);
            boxes[worst] = Box.Measure(groups, box.Start, split);
            boxes.Add(Box.Measure(groups, split, box.End));
        }

        int[] colors = new int[boxes.Count];
        for (int i = 0; i < colors.Length; i++)
        {
            ColorGroup total = default;
            for (int g = boxes[i].Start; g < boxes[i].End; g++)
            {
                total.Add(groups[g]);
            }

            colors[i] = (total.Average(0) << 16) | (total.Average(1) << 8) | total.Average(2);
        }

        return colors;
    }

    /// <summary>Moves the groups at or below the box's mean to its front; returns where the others start.</summary>
    private static int Partition(ColorGroup[] groups, Box box)
    {
        int split = box.Start;
        for (int i = box.Start; i < box.End; i++)
        {
            if (groups[i].Average(box.Channel) <= box.Mean)
            {
                (groups[i], groups[split]) = (groups[split], groups[i]);
                split++;
            }
        }

        return split;
    }

    /// <summary>A range of color groups, and the channel along which they differ most.</summary>
    /// <param name="Start">The first group.</param>
    /// <param name="End">The group after the last one.</param>
    /// <param name="Channel">0, 1 or 2 for R, G or B.</param>
    /// <param name="Mean">The mean of that channel, rounded down; unless all groups are equal, some are above it and some not.</param>
    /// <param name="Error">The sum of the squared distances to the mean of that channel; 0 when all groups are equal.</param>
    private readonly record struct Box(int Start, int End, int Channel, int Mean, double Error)
    {
        public static Box Measure(ColorGroup[] groups, int start, int end)
        {
            var worst = new Box(start, end, 0, 0, 0);
            for (int channel = 0; channel < 3; channel++)
            {
                long count = 0;
                long sum = 0;
                long squares = 0;
                int min = 255;
                int max = 0;
                for (int i = start; i < end; i++)
                {
                    int value = groups[i].Average(channel);
                    long weighted = groups[i].Count * value;
                    count += groups[i].Count;
                    sum += weighted;
                    squares += weighted * value;
                    min = Math.Min(min, value);
                    max = Math.Max(max, value);
                }

                double error = min == max ? 0 : squares - ((double)sum * sum / count);
                if (error > worst.Error)
                {
                    worst = new Box(start, end, channel, (int)(sum / count), error);
                }
            }

            return worst;
        }
    }

    /// <summary>The number of pixels of one color or several similar ones, and the sums of their channels.</summary>
    private record struct ColorGroup(long Count, long R, long G, long B)
    {
        public void Add(ColorGroup other)
        {
            Count += other.Count;
            R += other.R;
            G += other.G;
            B += other.B;
        }

        public readonly int Average(int channel)
        {
            long sum = channel switch { 0 => R, 1 => G, _ => B };
            return (int)((sum + (Count / 2)) / Count);
        }
    }

    /// <summary>
    /// Divides accumulated errors by the divisor of their kernel, rounding to nearest (halves up), with a multiplication
    /// instead of a division.
    /// </summary>
    internal readonly struct RoundedDivision(int divisor)
    {
        /// <summary>
        /// Added to the quotient to keep it positive. The weights of a kernel add up to at most its divisor, and the error of
        /// a pixel is at most 255, so no quotient is beyond ±255.
        /// </summary>
        private const int Bias = 256;

        private readonly int _offset = (Bias * divisor) + (divisor / 2);
        private readonly ulong _reciprocal = ((1UL << 32) / (uint)divisor) + 1; // exact for quotients far above 2 * Bias

        /// <summary>The rounded quotient of <paramref name="error"/>, which is at most 255 times the divisor, or minus that.</summary>
        public int Divide(int error) => (int)(((ulong)(uint)(error + _offset) * _reciprocal) >> 32) - Bias;
    }

    /// <summary>Finds the palette color closest to a color, remembering recent results.</summary>
    /// <remarks>
    /// Of several equally close colors, the first one whose green is not below that of the color wins, else the last one
    /// (the colors being sorted by green).
    /// </remarks>
    internal sealed class NearestColorSearch
    {
        private const int CacheBits = 15;

        private readonly int[] _colors; // 0xRRGGBB, sorted by green
        private readonly int[] _cachedColors = new int[1 << CacheBits]; // color + 1, so that 0 is free
        private readonly byte[] _cachedIndices = new byte[1 << CacheBits];

        // The palette for SearchVector, by channel, repeating the last color to fill whole vectors.
        private readonly int[] _reds;
        private readonly int[] _greens;
        private readonly int[] _blues;
        private readonly int[] _indices;

        public NearestColorSearch(int[] colors)
        {
            _colors = colors;
            Array.Sort(_colors, static (a, b) => (Green(a), a).CompareTo((Green(b), b)));

            int padded = (colors.Length + Vector<int>.Count - 1) / Vector<int>.Count * Vector<int>.Count;
            _indices = new int[padded];
            for (int i = 0; i < padded; i++)
            {
                _indices[i] = Math.Min(i, colors.Length - 1);
            }

            _reds = Array.ConvertAll(_indices, i => Red(colors[i]));
            _greens = Array.ConvertAll(_indices, i => Green(colors[i]));
            _blues = Array.ConvertAll(_indices, i => Blue(colors[i]));
        }

        public int Count => _colors.Length;

        public int this[int index] => _colors[index];

        /// <summary>
        /// Median per-channel RMS distance from each palette entry to its nearest distinct neighbor, or 0 for a
        /// single-color palette. Keeps ordered dithering proportional to the palette's actual density.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public double TypicalChannelSpread()
        {
            if (_colors.Length <= 1)
            {
                return 0.0;
            }

            int[] nearestSq = new int[_colors.Length];
            for (int i = 0; i < _colors.Length; i++)
            {
                int best = int.MaxValue;
                int ci = _colors[i];
                for (int j = 0; j < _colors.Length; j++)
                {
                    if (j == i)
                    {
                        continue;
                    }

                    int d = Distance(ci, _colors[j]);
                    if (d < best)
                    {
                        best = d;
                    }
                }

                nearestSq[i] = best;
            }

            Array.Sort(nearestSq);
            return Math.Sqrt(nearestSq[nearestSq.Length / 2] / 3.0);
        }

        public int Find(int color)
        {
            int slot = (int)(((uint)color * 2654435761u) >> (32 - CacheBits));
            if (_cachedColors[slot] != color + 1)
            {
                _cachedColors[slot] = color + 1;
                _cachedIndices[slot] = (byte)(Vector.IsHardwareAccelerated ? SearchVector(color) : Search(color));
            }

            return _cachedIndices[slot];
        }

        /// <summary>Measures the distance to every color of the palette, a vector at a time.</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal int SearchVector(int color)
        {
            // Each color gets one number to minimize: its distance (18 bits), then its rank among equally close colors (9 bits).
            // The rank is the index, or 511 - index for a color with less green: those come after all others, last one first.
            const int RankBits = 9;
            const int MaxRank = (1 << RankBits) - 1;

            var red = new Vector<int>(Red(color));
            var green = new Vector<int>(Green(color));
            var blue = new Vector<int>(Blue(color));
            var best = new Vector<int>(int.MaxValue);
            ReadOnlySpan<Vector<int>> reds = MemoryMarshal.Cast<int, Vector<int>>(_reds);
            ReadOnlySpan<Vector<int>> greens = MemoryMarshal.Cast<int, Vector<int>>(_greens)[..reds.Length];
            ReadOnlySpan<Vector<int>> blues = MemoryMarshal.Cast<int, Vector<int>>(_blues)[..reds.Length];
            ReadOnlySpan<Vector<int>> indices = MemoryMarshal.Cast<int, Vector<int>>(_indices)[..reds.Length];
            for (int i = 0; i < reds.Length; i++)
            {
                Vector<int> r = reds[i] - red;
                Vector<int> g = greens[i] - green;
                Vector<int> b = blues[i] - blue;
                Vector<int> distance = (r * r) + (g * g) + (b * b);
                Vector<int> rank = indices[i] ^ (g >>> (32 - RankBits)); // all rank bits are flipped where g is negative
                best = Vector.Min(best, (distance << RankBits) + rank);
            }

            int least = best[0];
            for (int i = 1; i < Vector<int>.Count; i++)
            {
                least = Math.Min(least, best[i]);
            }

            int found = least & MaxRank;
            return found < MaxColors ? found : MaxRank - found;
        }

        /// <summary>
        /// Searches outwards from where <paramref name="color"/> belongs in the palette until the difference in green
        /// alone exceeds the best distance.
        /// </summary>
        internal int Search(int color)
        {
            int green = Green(color);
            int up = 0;
            while (up < _colors.Length && Green(_colors[up]) < green)
            {
                up++;
            }

            int best = 0;
            int bestDistance = int.MaxValue;
            int down = up - 1;
            while (true)
            {
                bool canGoUp = up < _colors.Length && Square(Green(_colors[up]) - green) < bestDistance;
                bool canGoDown = down >= 0 && Square(Green(_colors[down]) - green) < bestDistance;
                if (!canGoUp && !canGoDown)
                {
                    return best;
                }

                int candidate = canGoUp ? up++ : down--;
                int distance = Distance(_colors[candidate], color);
                if (distance < bestDistance)
                {
                    best = candidate;
                    bestDistance = distance;
                }
            }
        }

        private static int Distance(int a, int b) =>
            Square(Red(a) - Red(b)) + Square(Green(a) - Green(b)) + Square(Blue(a) - Blue(b));

        private static int Square(int value) => value * value;
    }
}
