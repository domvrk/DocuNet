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
/// <remarks>Transparency is binary in a GIF: pixels with an alpha below 128 become transparent, all others opaque.</remarks>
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

        if (dither is DitherMode.Bayer4x4 or DitherMode.Bayer8x8)
        {
            OrderedDither(image, colors, indices, transparentIndex, RasterDither.BayerMatrix(dither == DitherMode.Bayer4x4 ? 2 : 3), cancellationToken);
        }
        else
        {
            RasterDither.DiffusionKernel? kernel = dither == DitherMode.None ? null : RasterDither.DiffusionKernel.For(dither);
            DiffuseErrors(image, colors, indices, transparentIndex, kernel, cancellationToken);
        }

        byte[] palette = new byte[(colors.Count + (hasTransparency ? 1 : 0)) * 3];
        for (int i = 0; i < colors.Count; i++)
        {
            WriteColor(palette, i, colors[i]);
        }

        return new IndexedFrame(image.Width, image.Height, indices, palette, transparentIndex);
    }

    /// <summary>
    /// Maps every pixel to its nearest palette color, spreading the error of each opaque pixel with
    /// <paramref name="kernel"/> (none when null). Errors are kept as integer multiples of 1 / divisor per channel.
    /// </summary>
    private static void DiffuseErrors(
        RasterImage image, NearestColorSearch colors, byte[] indices, int transparentIndex, RasterDither.DiffusionKernel? kernel, CancellationToken cancellationToken)
    {
        int[] keys = new int[image.Width];

        // Dithering errors (times the divisor) of the current and next two rows, three channels per pixel, with a margin of two pixels.
        const int Margin = 2;
        int rowLength = (image.Width + (2 * Margin)) * 3;
        int[][] rows = [new int[rowLength], new int[rowLength], new int[rowLength]];
        for (int y = 0; y < image.Height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadRow(image, y, keys);
            Span<byte> row = indices.AsSpan(y * image.Width, image.Width);
            for (int x = 0; x < keys.Length; x++)
            {
                int key = keys[x];
                if (key == Transparent)
                {
                    row[x] = (byte)transparentIndex; // neither takes nor passes on an error
                }
                else if (kernel is null)
                {
                    row[x] = (byte)colors.Find(key);
                }
                else
                {
                    int e = (x + Margin) * 3;
                    int[] current = rows[0];
                    int r = AddError(Red(key), current[e], kernel.Divisor);
                    int g = AddError(Green(key), current[e + 1], kernel.Divisor);
                    int b = AddError(Blue(key), current[e + 2], kernel.Divisor);
                    int index = colors.Find((r << 16) | (g << 8) | b);
                    row[x] = (byte)index;
                    int chosen = colors[index];
                    SpreadError(rows, kernel, e, r - Red(chosen), g - Green(chosen), b - Blue(chosen));
                }
            }

            (rows[0], rows[1], rows[2]) = (rows[1], rows[2], rows[0]);
            Array.Clear(rows[2]);
        }
    }

    /// <summary>
    /// Maps every pixel to the palette color nearest to it after adding the offset of its Bayer matrix cell,
    /// <c>((k + 0.5) / n² − 0.5) × spread</c> to each channel, where the spread is the median per-channel distance
    /// between each palette color and its nearest neighbor in the palette.
    /// </summary>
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

    /// <summary>Adds an accumulated error (in units of 1 / <paramref name="divisor"/>, rounded to nearest) to a channel and clamps it.</summary>
    private static int AddError(int value, int error, int divisor) => Math.Clamp(value + FloorDivide(error + (divisor / 2), divisor), 0, 255);

    private static int FloorDivide(int value, int divisor)
    {
        int quotient = value / divisor;
        return (value % divisor != 0 && value < 0) ? quotient - 1 : quotient;
    }

    /// <summary>Spreads the error of the three channels of the pixel at <paramref name="position"/> with the kernel's integer weights.</summary>
    private static void SpreadError(int[][] rows, RasterDither.DiffusionKernel kernel, int position, int red, int green, int blue)
    {
        (int Dx, int Dy)[] offsets = kernel.Offsets;
        int[] numerators = kernel.Numerators;
        for (int i = 0; i < offsets.Length; i++)
        {
            int[] target = rows[offsets[i].Dy];
            int p = position + (offsets[i].Dx * 3);
            int weight = numerators[i];
            target[p] += red * weight;
            target[p + 1] += green * weight;
            target[p + 2] += blue * weight;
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
    private static void ReadRow(RasterImage image, int y, int[] keys)
    {
        ReadOnlySpan<byte> row = image.GetReadOnlyRowSpan(y);
        for (int x = 0; x < keys.Length; x++)
        {
            switch (image.Format)
            {
                case PixelFormat.Rgba32:
                    int p = x * 4;
                    keys[x] = row[p + 3] < 128 ? Transparent : (row[p] << 16) | (row[p + 1] << 8) | row[p + 2];
                    break;

                case PixelFormat.Rgb24:
                    int q = x * 3;
                    keys[x] = (row[q] << 16) | (row[q + 1] << 8) | row[q + 2];
                    break;

                case PixelFormat.Gray8:
                    keys[x] = row[x] * 0x010101;
                    break;

                case PixelFormat.Mono1:
                    keys[x] = (row[x >> 3] & (0x80 >> (x & 7))) != 0 ? 0xFFFFFF : 0;
                    break;

                default: // Bgra32, Bgr24, GrayAlpha16 and the 16-bit formats (rounded to 8 bits)
                    RgbaColor color = PixelAccess.Read(row, image.Format, x);
                    keys[x] = color.A < 128 ? Transparent : (color.R << 16) | (color.G << 8) | color.B;
                    break;
            }
        }
    }

    /// <summary>
    /// Counts the colors of an image. While there are more than <see cref="MaxGroups"/>, another low bit of every channel
    /// is ignored, so that similar colors are counted together.
    /// </summary>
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
            foreach (int key in keys)
            {
                if (key == Transparent)
                {
                    hasTransparency = true;
                    continue;
                }

                ref ColorGroup group = ref CollectionsMarshal.GetValueRefOrAddDefault(groups, key & mask, out _);
                group.Add(new ColorGroup(1, Red(key), Green(key), Blue(key)));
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

    /// <summary>Finds the palette color closest to a color, remembering recent results.</summary>
    private sealed class NearestColorSearch
    {
        private const int CacheBits = 15;

        private readonly int[] _colors; // 0xRRGGBB, sorted by green
        private readonly int[] _cachedColors = new int[1 << CacheBits]; // color + 1, so that 0 is free
        private readonly byte[] _cachedIndices = new byte[1 << CacheBits];

        public NearestColorSearch(int[] colors)
        {
            _colors = colors;
            Array.Sort(_colors, static (a, b) => (Green(a), a).CompareTo((Green(b), b)));
        }

        public int Count => _colors.Length;

        public int this[int index] => _colors[index];

        /// <summary>
        /// Median per-channel RMS distance from each palette entry to its nearest distinct neighbor, or 0 for a
        /// single-color palette. Keeps ordered dithering proportional to the palette's actual density.
        /// </summary>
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
                _cachedIndices[slot] = (byte)Search(color);
            }

            return _cachedIndices[slot];
        }

        /// <summary>
        /// Searches outwards from where <paramref name="color"/> belongs in the palette until the difference in green
        /// alone exceeds the best distance.
        /// </summary>
        private int Search(int color)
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
