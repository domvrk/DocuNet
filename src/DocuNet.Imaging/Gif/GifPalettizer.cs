using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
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
/// instead of after a slow start.
/// </para>
/// <para>An instance reduces one image after the other, for one caller at a time, and keeps its largest buffer in between.</para>
/// </remarks>
internal sealed class GifPalettizer
{
    private const int MaxColors = 256;

    /// <summary>The color key of transparent pixels; other keys are 0xRRGGBB.</summary>
    private const int Transparent = -1;

    /// <summary>The most colors, or groups of similar colors, that a palette is computed from.</summary>
    private const int MaxGroups = 32_768;

    /// <summary>The hash table of <see cref="GroupColors"/>, 64 KB to 2 MB once it is needed; what is in it does not matter.</summary>
    private ColorGroup[] _groups = [];

    /// <summary>Reduces <paramref name="image"/>; cancellation is checked before each row of every pass over it.</summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public IndexedFrame Convert(RasterImage image, DitherMode dither, CancellationToken cancellationToken)
    {
        byte[] indices = new byte[image.Width * image.Height];
        return ConvertExact(image, indices, cancellationToken) ?? ConvertReduced(image, dither, indices, cancellationToken);
    }

    /// <summary>Keeps every color, numbered in order of appearance; returns null when there are too many.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static IndexedFrame? ConvertExact(RasterImage image, byte[] indices, CancellationToken cancellationToken)
    {
        const int RecentKeysBits = 9;
        const int RecentKeys = 1 << RecentKeysBits;
        int[] keys = new int[image.Width];
        var seen = new Dictionary<int, byte>(MaxColors);
        int[] recentKeys = new int[RecentKeys]; // key + 2, so that 0 is free; a shortcut to what was seen
        byte[] recentIndices = new byte[RecentKeys];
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
                    uint slot = ((uint)key * 2654435761u) >> (32 - RecentKeysBits);
                    if (recentKeys[slot] == key + 2)
                    {
                        lastIndex = recentIndices[slot];
                    }
                    else
                    {
                        if (!seen.TryGetValue(key, out lastIndex))
                        {
                            if (seen.Count == MaxColors)
                            {
                                return null;
                            }

                            lastIndex = (byte)seen.Count;
                            seen.Add(key, lastIndex);
                        }

                        recentKeys[slot] = key + 2;
                        recentIndices[slot] = lastIndex;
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

    private IndexedFrame ConvertReduced(RasterImage image, DitherMode dither, byte[] indices, CancellationToken cancellationToken)
    {
        ReadOnlySpan<ColorGroup> groups = GroupColors(image, out bool hasTransparency, cancellationToken);
        var colors = new NearestColorSearch(CutColors(groups, hasTransparency ? MaxColors - 1 : MaxColors));
        int transparentIndex = hasTransparency ? colors.Count : -1;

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
                if (x > 0 && key == keys[x - 1])
                {
                    row[x] = row[x - 1];
                }
                else
                {
                    row[x] = (byte)(key == Transparent ? transparentIndex : colors.Find(key));
                }
            }
        }
    }

    /// <summary>
    /// Maps every pixel to its nearest palette color, spreading the error of each opaque pixel with
    /// <paramref name="kernel"/>. Errors are kept as integer multiples of 1 / divisor per channel.
    /// </summary>
    private static void DiffuseErrors(
        RasterImage image, NearestColorSearch colors, byte[] indices, int transparentIndex, RasterDither.DiffusionKernel kernel, CancellationToken cancellationToken)
    {
        int[] keys = new int[image.Width];

        // Dithering errors (times the divisor) of the current and next two rows, one vector (R, G, B, 0) per pixel, with a
        // margin of two pixels. The three rows take turns: row y of the image uses row y mod 3.
        const int Margin = 2;
        const int Rows = 3;
        int rowLength = image.Width + (2 * Margin);
        Vector128<int>[] errors = new Vector128<int>[Rows * rowLength];
        int[] targets = new int[kernel.Numerators.Length]; // where each weight's error goes for the first pixel of the row
        var rounding = new RoundedDivision(kernel.Divisor);
        for (int y = 0; y < image.Height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadRow(image, y, keys);
            for (int i = 0; i < targets.Length; i++)
            {
                (int dx, int dy) = kernel.Offsets[i];
                targets[i] = ((y + dy) % Rows * rowLength) + dx + Margin;
            }

            int start = y % Rows * rowLength;
            Span<byte> row = indices.AsSpan(y * image.Width, keys.Length);
            if (Vector128.IsHardwareAccelerated)
            {
                DiffuseRow(keys, row, colors, transparentIndex, errors, start + Margin, targets, kernel.Numerators, rounding);
            }
            else
            {
                DiffuseRowWithoutVectors(keys, row, colors, transparentIndex, errors, start + Margin, targets, kernel.Numerators, rounding);
            }

            errors.AsSpan(start, rowLength).Clear();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void DiffuseRow(
        ReadOnlySpan<int> keys, Span<byte> row, NearestColorSearch colors, int transparentIndex, Vector128<int>[] errors, int current, int[] targets, int[] weights, RoundedDivision rounding)
    {
        int x = 0;
        Vector128<int> fromLeft = Vector128<int>.Zero; // the error passed on by the pixel to the left; every kernel starts with that one
        int toRight = weights[0];
        while (x < keys.Length)
        {
            int key = keys[x];
            if (key == Transparent)
            {
                row[x++] = (byte)transparentIndex; // neither takes nor passes on an error
                fromLeft = Vector128<int>.Zero;
                continue;
            }

            Vector128<int> wanted = Vector128.Clamp(Unpack(key) + rounding.Divide(errors[current + x] + fromLeft), Vector128<int>.Zero, Vector128.Create(255));
            int index = colors.Find(Pack(wanted));
            row[x] = (byte)index;
            Vector128<int> error = wanted - colors.Channels(index);
            fromLeft = error * toRight;
            if (error != Vector128<int>.Zero)
            {
                for (int i = 1; i < targets.Length; i++)
                {
                    errors[targets[i] + x] += error * weights[i];
                }
            }
            else if (colors[index] == key)
            {
                x += FillRun(keys[x..], row[x..], errors.AsSpan(current + x, keys.Length - x));
            }

            x++;
        }
    }

    /// <summary>
    /// Does the same as <see cref="DiffuseRow"/>, which is several times slower than this where vectors are emulated.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void DiffuseRowWithoutVectors(
        ReadOnlySpan<int> keys, Span<byte> row, NearestColorSearch colors, int transparentIndex, Vector128<int>[] errors, int current, int[] targets, int[] weights, RoundedDivision rounding)
    {
        Span<int> channels = MemoryMarshal.Cast<Vector128<int>, int>(errors.AsSpan());
        for (int x = 0; x < keys.Length; x++)
        {
            int key = keys[x];
            if (key == Transparent)
            {
                row[x] = (byte)transparentIndex;
                continue;
            }

            ReadOnlySpan<int> errorsHere = channels.Slice((current + x) * Vector128<int>.Count, 3);
            int r = Math.Clamp(Red(key) + rounding.Divide(errorsHere[0]), 0, 255);
            int g = Math.Clamp(Green(key) + rounding.Divide(errorsHere[1]), 0, 255);
            int b = Math.Clamp(Blue(key) + rounding.Divide(errorsHere[2]), 0, 255);
            int index = colors.Find((r << 16) | (g << 8) | b);
            row[x] = (byte)index;
            r -= Red(colors[index]);
            g -= Green(colors[index]);
            b -= Blue(colors[index]);
            for (int i = 0; i < targets.Length && (r | g | b) != 0; i++)
            {
                Span<int> target = channels.Slice((targets[i] + x) * Vector128<int>.Count, 3);
                target[0] += r * weights[i];
                target[1] += g * weights[i];
                target[2] += b * weights[i];
            }
        }
    }

    /// <summary>
    /// Repeats the first pixel, which was exact, up to the end of its run or the first pixel with an error; returns how
    /// often.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int FillRun(ReadOnlySpan<int> keys, Span<byte> row, ReadOnlySpan<Vector128<int>> errors)
    {
        if (keys.Length == 1 || keys[1] != keys[0])
        {
            return 0;
        }

        int run = LengthOf(keys[1..], keys[0]);
        run = LengthOf(MemoryMarshal.Cast<Vector128<int>, int>(errors.Slice(1, run)), 0) / Vector128<int>.Count;
        row.Slice(1, run).Fill(row[0]);
        return run;
    }

    /// <summary>How many values at the start of <paramref name="values"/> equal <paramref name="value"/>.</summary>
    private static int LengthOf(ReadOnlySpan<int> values, int value)
    {
        int end = values.IndexOfAnyExcept(value);
        return end < 0 ? values.Length : end;
    }

    /// <summary>The channels of a color as (R, G, B, 0).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Unpack(int color) =>
        Vector128.Shuffle(Vector128.CreateScalar(color).AsByte(), Vector128.Create((byte)2, 255, 255, 255, 1, 255, 255, 255, 0, 255, 255, 255, 255, 255, 255, 255)).AsInt32();

    /// <summary>The color with the channels (R, G, B, 0), each 0 to 255.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Pack(Vector128<int> channels) =>
        Vector128.Shuffle(channels.AsByte(), Vector128.Create((byte)8, 4, 0, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255)).AsInt32().ToScalar();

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
    private static void ReadRow(RasterImage image, int y, int[] keys)
    {
        ReadOnlySpan<byte> row = image.GetReadOnlyRowSpan(y);
        if (image.Format == PixelFormat.Rgba32)
        {
            ReadRgbaRow(row, keys);
        }
        else
        {
            ReadOtherRow(row, image.Format, keys);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ReadRgbaRow(ReadOnlySpan<byte> row, int[] keys)
    {
        int done = 0;
        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
        {
            ReadOnlySpan<Vector128<int>> pixels = MemoryMarshal.Cast<byte, Vector128<int>>(row[..(keys.Length * 4)]);
            Vector128<byte> order = Vector128.Create((byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15); // RGBA to BGRA
            foreach (Vector128<int> pixel in pixels)
            {
                Vector128<int> opaque = pixel >> 31; // all ones where alpha is 128 or more
                Vector128<int> color = Vector128.Shuffle(pixel.AsByte(), order).AsInt32() & Vector128.Create(0xFFFFFF);
                (color | ~opaque).CopyTo(keys, done); // Transparent is all ones
                done += Vector128<int>.Count;
            }
        }

        for (int x = done; x < keys.Length; x++)
        {
            ReadOnlySpan<byte> pixel = row.Slice(x * 4, 4);
            keys[x] = pixel[3] < 128 ? Transparent : (pixel[0] << 16) | (pixel[1] << 8) | pixel[2];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ReadOtherRow(ReadOnlySpan<byte> row, PixelFormat format, int[] keys)
    {
        switch (format)
        {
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
                    RgbaColor color = PixelAccess.Read(row, format, x);
                    keys[x] = color.A < 128 ? Transparent : (color.R << 16) | (color.G << 8) | color.B;
                }

                break;
        }
    }

    /// <summary>
    /// Counts the colors of an image, in no particular order. If there are more than <see cref="MaxGroups"/>, the lowest bits
    /// of every channel are ignored, as few as possible, so that similar colors are counted together.
    /// </summary>
    private ReadOnlySpan<ColorGroup> GroupColors(RasterImage image, out bool hasTransparency, CancellationToken cancellationToken)
    {
        if (!TryGroupColors(image, 0xFFFFFF, out hasTransparency, cancellationToken))
        {
            TryGroupColors(image, FindMask(image, cancellationToken), out hasTransparency, cancellationToken);
        }

        Span<ColorGroup> groups = _groups;
        int count = 0;
        foreach (ref readonly ColorGroup group in groups)
        {
            if (group.Count > 0)
            {
                groups[count++] = group;
            }
        }

        return groups[..count];
    }

    /// <summary>
    /// The mask that ignores as few low bits of every channel as possible while leaving at most <see cref="MaxGroups"/> of
    /// the colors of an image, which has more than that, different.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int FindMask(RasterImage image, CancellationToken cancellationToken)
    {
        int[] keys = new int[image.Width];
        uint[] seen7 = new uint[1 << (21 - 5)]; // one bit for each color with 7 bits per channel
        uint[] seen6 = new uint[1 << (18 - 5)];
        int count7 = 0;
        int count6 = 0;
        for (int y = 0; y < image.Height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadRow(image, y, keys);
            foreach (int key in keys)
            {
                if (key != Transparent)
                {
                    count7 += Mark(seen7, ((key >> 3) & 0x1FC000) | ((key >> 2) & 0x3F80) | ((key >> 1) & 0x7F));
                    count6 += Mark(seen6, ((key >> 6) & 0x3F000) | ((key >> 4) & 0xFC0) | ((key >> 2) & 0x3F));
                }
            }

            if (count6 > MaxGroups)
            {
                return 0xF8F8F8; // at most 32 x 32 x 32 colors
            }
        }

        return count7 > MaxGroups ? 0xFCFCFC : 0xFEFEFE;

        // Sets a bit; returns 1 if it was not set before.
        static int Mark(uint[] seen, int color)
        {
            ref uint word = ref seen[color >> 5];
            int added = (int)(~word >> color) & 1;
            word |= 1u << color;
            return added;
        }
    }

    /// <summary>
    /// Adds up the pixels whose colors are equal in the bits of <paramref name="mask"/>; returns false as soon as there are
    /// more than <see cref="MaxGroups"/> such groups. They are left in <see cref="_groups"/>, a hash table
    /// whose free entries have no pixels.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool TryGroupColors(RasterImage image, int mask, out bool hasTransparency, CancellationToken cancellationToken)
    {
        hasTransparency = false;
        if (_groups.Length == 0)
        {
            _groups = new ColorGroup[2048];
        }

        ColorGroup[] groups = _groups;
        Array.Clear(groups);
        int[] keys = new int[image.Width];
        int count = 0;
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

                int color = key & mask;
                ref ColorGroup group = ref Find(groups, color);
                if (group.Count == 0)
                {
                    if (count == MaxGroups)
                    {
                        return false;
                    }

                    if (++count > groups.Length / 2)
                    {
                        groups = _groups = Enlarge(groups);
                        group = ref Find(groups, color);
                    }

                    group.Color = color;
                }

                int length = end - start;
                group.Count += length;
                group.R += (long)Red(key) * length;
                group.G += (long)Green(key) * length;
                group.B += (long)Blue(key) * length;
            }
        }

        return true;

        // The entry of a color, or the free one where it belongs. The length of the table is a power of two.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static ref ColorGroup Find(ColorGroup[] groups, int color)
        {
            int slot = (int)((uint)color * 2654435761u >> BitOperations.LeadingZeroCount((uint)groups.Length - 1));
            while (groups[slot].Count > 0 && groups[slot].Color != color)
            {
                slot = (slot + 1) & (groups.Length - 1);
            }

            return ref groups[slot];
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        static ColorGroup[] Enlarge(ColorGroup[] groups)
        {
            var larger = new ColorGroup[Math.Min(groups.Length * 8, 2 * MaxGroups)];
            foreach (ref readonly ColorGroup group in groups.AsSpan())
            {
                if (group.Count > 0)
                {
                    Find(larger, group.Color) = group;
                }
            }

            return larger;
        }
    }

    /// <summary>
    /// Computes a palette of at most <paramref name="maxColors"/> colors. Starting with one box holding all groups, the
    /// box with the largest squared error along a channel is split at its mean until there are enough; each box then
    /// contributes its average color. The order of the groups makes no difference.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int[] CutColors(ReadOnlySpan<ColorGroup> groups, int maxColors)
    {
        var points = new Point[groups.Length];
        for (int i = 0; i < points.Length; i++)
        {
            points[i] = new Point(groups[i].Count, groups[i].Average(), i);
        }

        var boxes = new Box[maxColors];
        double[] errors = new double[maxColors]; // of the boxes
        boxes[0] = new Box(0, points.Length, BoxSums.Of(points));
        errors[0] = boxes[0].Error;
        int count = 1;
        while (count < maxColors)
        {
            int worst = 0;
            for (int i = 1; i < count; i++)
            {
                if (errors[i] > errors[worst])
                {
                    worst = i;
                }
            }

            Box box = boxes[worst];
            if (box.Error <= 0)
            {
                break; // every box holds a single color
            }

            // Only the smaller part is measured; the rest of the sums belongs to the other one.
            int split = Partition(points, box);
            bool firstIsSmaller = split - box.Start <= box.End - split;
            BoxSums smaller = BoxSums.Of(firstIsSmaller ? points.AsSpan(box.Start..split) : points.AsSpan(split..box.End));
            BoxSums larger = box.Sums - smaller;
            boxes[worst] = new Box(box.Start, split, firstIsSmaller ? smaller : larger);
            boxes[count] = new Box(split, box.End, firstIsSmaller ? larger : smaller);
            errors[worst] = boxes[worst].Error;
            errors[count] = boxes[count].Error;
            count++;
        }

        int[] colors = new int[count];
        for (int i = 0; i < colors.Length; i++)
        {
            ColorGroup total = default;
            foreach (Point point in points.AsSpan(boxes[i].Start..boxes[i].End))
            {
                ColorGroup group = groups[point.Group];
                total = new ColorGroup(0, total.Count + group.Count, total.R + group.R, total.G + group.G, total.B + group.B);
            }

            colors[i] = total.Average();
        }

        return colors;
    }

    /// <summary>Moves the points at or below the box's mean to its front; returns where the others start.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int Partition(Point[] points, Box box)
    {
        int split = 0;
        Span<Point> range = points.AsSpan(box.Start..box.End);
        int shift = 16 - (box.Channel * 8);
        for (int i = 0; i < range.Length; i++)
        {
            // Always swapping is faster than a branch that is hard to predict. Where the point stays, it swaps places with
            // another one above the mean.
            Point point = range[i];
            range[i] = range[split];
            range[split] = point;
            split += ((point.Color >> shift) & 0xFF) <= box.Mean ? 1 : 0;
        }

        return box.Start + split;
    }

    /// <summary>A color group in the search for a palette.</summary>
    /// <param name="Count">The number of pixels.</param>
    /// <param name="Color">Their average color.</param>
    /// <param name="Group">The index of the group.</param>
    private readonly record struct Point(int Count, int Color, int Group);

    /// <summary>A range of points, and the channel along which they differ most.</summary>
    private readonly struct Box
    {
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public Box(int start, int end, BoxSums sums)
        {
            (Start, End, Sums) = (start, end, sums);
            for (int channel = 0; channel < 3; channel++)
            {
                (long sum, long squares) = channel switch { 0 => (sums.R, sums.RR), 1 => (sums.G, sums.GG), _ => (sums.B, sums.BB) };

                // The points have the same value exactly when count * squares = sum * sum; rounding could leave an error then.
                bool same = (Int128)sums.Count * squares == (Int128)sum * sum;
                double error = same ? 0 : squares - ((double)sum * sum / sums.Count);
                if (error > Error)
                {
                    (Channel, Mean, Error) = (channel, (int)(sum / sums.Count), error);
                }
            }
        }

        /// <summary>The first point.</summary>
        public int Start { get; }

        /// <summary>The point after the last one.</summary>
        public int End { get; }

        public BoxSums Sums { get; }

        /// <summary>0, 1 or 2 for R, G or B.</summary>
        public int Channel { get; }

        /// <summary>The mean of that channel, rounded down; unless all points are equal, some are above it and some not.</summary>
        public int Mean { get; }

        /// <summary>The sum of the squared distances to the mean of that channel; 0 when all points are equal.</summary>
        public double Error { get; }
    }

    /// <summary>The number of pixels, and the sums of their channels and of the squares of their channels.</summary>
    private readonly record struct BoxSums(long Count, long R, long G, long B, long RR, long GG, long BB)
    {
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public static BoxSums Of(ReadOnlySpan<Point> points)
        {
            long count = 0, r = 0, g = 0, b = 0, rr = 0, gg = 0, bb = 0;
            foreach (ref readonly Point point in points)
            {
                long red = Red(point.Color), green = Green(point.Color), blue = Blue(point.Color);
                count += point.Count;
                r += point.Count * red;
                g += point.Count * green;
                b += point.Count * blue;
                rr += point.Count * (red * red);
                gg += point.Count * (green * green);
                bb += point.Count * (blue * blue);
            }

            return new BoxSums(count, r, g, b, rr, gg, bb);
        }

        public static BoxSums operator -(BoxSums a, BoxSums b) =>
            new(a.Count - b.Count, a.R - b.R, a.G - b.G, a.B - b.B, a.RR - b.RR, a.GG - b.GG, a.BB - b.BB);
    }

    /// <summary>The number of pixels of one color or several similar ones, and the sums of their channels.</summary>
    /// <param name="Color">What their colors have in common.</param>
    /// <param name="Count">The number of pixels; an array of color indices holds one for each, so there are not too many.</param>
    /// <param name="R">The sum of their red channels.</param>
    /// <param name="G">The sum of their green channels.</param>
    /// <param name="B">The sum of their blue channels.</param>
    private record struct ColorGroup(int Color, int Count, long R, long G, long B)
    {
        /// <summary>The average color, each channel rounded to nearest.</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public readonly int Average() => (Average(R) << 16) | (Average(G) << 8) | Average(B);

        private readonly int Average(long sum) => (int)((sum + (Count / 2)) / Count);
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

        /// <summary>With this many bits, the reciprocal is exact for all these quotients, and products stay below 2^31.</summary>
        private const int ReciprocalBits = 21;

        private readonly int _offset = (Bias * divisor) + (divisor / 2);
        private readonly int _reciprocal = ((1 << ReciprocalBits) / divisor) + 1;

        /// <summary>The rounded quotients of <paramref name="errors"/>, each at most 255 times the divisor, or minus that.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector128<int> Divide(Vector128<int> errors) =>
            (((errors + Vector128.Create(_offset)) * _reciprocal) >> ReciprocalBits) - Vector128.Create(Bias);

        /// <summary>The rounded quotient of <paramref name="error"/>, with the same limits.</summary>
        public int Divide(int error) => (((error + _offset) * _reciprocal) >> ReciprocalBits) - Bias;
    }

    /// <summary>Finds the palette color closest to a color.</summary>
    /// <remarks>
    /// <para>
    /// Of several equally close colors, the first one whose green is not below that of the color wins, else the last one
    /// (the colors being sorted by green).
    /// </para>
    /// <para>
    /// The color space is divided into cells of 16 x 16 x 16 colors. The first search in a cell lists the palette colors
    /// that can be the closest ones to any color in it, usually a few; later searches there only compare those.
    /// </para>
    /// </remarks>
    internal sealed class NearestColorSearch
    {
        private const int RecentBits = 12;
        private const int CellBits = 4;
        private const int CellSize = 1 << CellBits;

        /// <summary>Cells with more candidates use the whole palette instead, which bounds the memory for the lists to 1 MB.</summary>
        private const int MaxCandidates = 64;

        private readonly int[] _colors; // 0xRRGGBB, sorted by green
        private readonly Vector128<int>[] _channels; // the same as (R, G, B, 0)

        /// <summary>Recent results: the color in the upper 24 bits, its index below.</summary>
        private readonly int[] _recent = new int[1 << RecentBits];

        /// <summary>For each cell, where its list starts, times 256, plus the length of the list in vectors; 0 if it was not made yet.</summary>
        private readonly int[] _cells = new int[1 << (3 * (8 - CellBits))];

        /// <summary>
        /// The lists, starting with the whole palette. Each entry is an index in the upper 8 bits and its color below; the
        /// last entry of a list is repeated to fill a vector.
        /// </summary>
        private int[] _lists;
        private int _listsLength;
        private readonly int _paletteVectors;

        public NearestColorSearch(int[] colors)
        {
            _colors = colors;
            Array.Sort(_colors, static (a, b) => (Green(a), a).CompareTo((Green(b), b)));
            _channels = Array.ConvertAll(_colors, Unpack);
            _lists = new int[4 * MaxColors];
            for (int i = 0; i < _colors.Length; i++)
            {
                _lists[i] = (i << 24) | _colors[i];
            }

            _paletteVectors = Pad(0, _colors.Length);
            _listsLength = _paletteVectors * Vector128<int>.Count;
            _recent[0] = Search(0); // the entry of color 0, and no other color, would be right by mistake while it is empty
        }

        public int Count => _colors.Length;

        public int this[int index] => _colors[index];

        /// <summary>The channels of a palette color as (R, G, B, 0).</summary>
        public Vector128<int> Channels(int index) => _channels[index];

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

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Find(int color)
        {
            ref int recent = ref _recent[(int)(((uint)color * 2654435761u) >> (32 - RecentBits))];
            if (recent >>> 8 != color)
            {
                recent = (color << 8) | Search(color);
            }

            return recent & 0xFF;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private int Search(int color)
        {
            int cell = _cells[((color >> 12) & 0xF00) | ((color >> 8) & 0xF0) | ((color >> 4) & 0xF)];
            if (cell == 0)
            {
                cell = ListCandidates(color);
            }

            ReadOnlySpan<int> list = _lists.AsSpan(cell >> 8, (cell & 0xFF) * Vector128<int>.Count);

            // Each candidate gets one number to minimize: its distance (18 bits), then its rank among equally close colors
            // (9 bits). The rank is the index, or 511 - index for a color with less green: those come after all others, last
            // one first.
            const int RankBits = 9;
            const int MaxRank = (1 << RankBits) - 1;
            int least = int.MaxValue;
            if (Vector128.IsHardwareAccelerated)
            {
                Vector128<int> low = Vector128.Create(0xFF);
                Vector128<int> red = Vector128.Create(Red(color));
                Vector128<int> green = Vector128.Create(Green(color));
                Vector128<int> blue = Vector128.Create(Blue(color));
                Vector128<int> best = Vector128.Create(int.MaxValue);
                foreach (Vector128<int> entry in MemoryMarshal.Cast<int, Vector128<int>>(list))
                {
                    Vector128<int> r = ((entry >> 16) & low) - red;
                    Vector128<int> g = ((entry >> 8) & low) - green;
                    Vector128<int> b = (entry & low) - blue;
                    Vector128<int> rank = (entry >>> 24) ^ (g >>> (32 - RankBits)); // all rank bits are flipped where g is negative
                    best = Vector128.Min(best, (((r * r) + (g * g) + (b * b)) << RankBits) + rank);
                }

                least = Least(best);
            }
            else
            {
                foreach (int entry in list)
                {
                    int rank = (entry >>> 24) ^ ((Green(entry) - Green(color)) >>> (32 - RankBits));
                    least = Math.Min(least, (Distance(entry, color) << RankBits) + rank);
                }
            }

            int found = least & MaxRank;
            return found ^ (-(found >> (RankBits - 1)) & MaxRank); // flipped back if it was
        }

        /// <summary>
        /// Lists the palette colors that can be the closest ones to a color in the same cell as <paramref name="color"/>:
        /// not those that are always farther away than another one is at most.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private int ListCandidates(int color)
        {
            int red = Red(color) & -CellSize;
            int green = Green(color) & -CellSize;
            int blue = Blue(color) & -CellSize;
            Span<int> nearest = stackalloc int[MaxColors];
            int limit = Vector128.IsHardwareAccelerated
                ? MeasureCell(red, green, blue, nearest)
                : MeasureCellWithoutVectors(red, green, blue, nearest);

            if (_listsLength + MaxColors > _lists.Length)
            {
                Array.Resize(ref _lists, _lists.Length * 2);
            }

            int start = _listsLength;
            Span<int> list = _lists.AsSpan(start, MaxColors);
            int length = 0;
            for (int i = 0; i < _colors.Length; i++)
            {
                list[length] = _lists[i];
                length += nearest[i] <= limit ? 1 : 0;
            }

            int cell = _paletteVectors;
            if (length <= MaxCandidates)
            {
                int vectors = Pad(start, length);
                _listsLength += vectors * Vector128<int>.Count;
                cell = (start << 8) | vectors;
            }

            _cells[(red << 4) | green | (blue >> 4)] = cell;
            return cell;
        }

        /// <summary>
        /// Measures how close every palette color is to the closest color of the cell that starts at the given one; returns
        /// a distance within which every color of the cell has a palette color.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal int MeasureCell(int red, int green, int blue, Span<int> nearest)
        {
            Vector128<int> low = Vector128.Create(0xFF);
            Vector128<int> end = Vector128.Create(CellSize - 1);
            Vector128<int> limits = Vector128.Create(int.MaxValue);
            Span<Vector128<int>> nearestVectors = MemoryMarshal.Cast<int, Vector128<int>>(nearest);
            ReadOnlySpan<Vector128<int>> palette = MemoryMarshal.Cast<int, Vector128<int>>(_lists.AsSpan(0, _paletteVectors * Vector128<int>.Count));
            for (int i = 0; i < palette.Length; i++)
            {
                // Along each channel, a palette color is this far from the first color of the cell, and end - r from the last.
                Vector128<int> r = ((palette[i] >> 16) & low) - Vector128.Create(red);
                Vector128<int> g = ((palette[i] >> 8) & low) - Vector128.Create(green);
                Vector128<int> b = (palette[i] & low) - Vector128.Create(blue);
                limits = Vector128.Min(limits, SumOfSquares(Vector128.Max(r, end - r), Vector128.Max(g, end - g), Vector128.Max(b, end - b)));
                nearestVectors[i] = SumOfSquares(Outside(r, end), Outside(g, end), Outside(b, end));
            }

            return Least(limits);

            // How far a value is outside of 0 to end.
            static Vector128<int> Outside(Vector128<int> value, Vector128<int> end) =>
                Vector128.Max(Vector128<int>.Zero, Vector128.Max(-value, value - end));

            static Vector128<int> SumOfSquares(Vector128<int> r, Vector128<int> g, Vector128<int> b) => (r * r) + (g * g) + (b * b);
        }

        /// <summary>Does the same as <see cref="MeasureCell"/>, which is far slower than this where vectors are emulated.</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal int MeasureCellWithoutVectors(int red, int green, int blue, Span<int> nearest)
        {
            const int End = CellSize - 1;
            int limit = int.MaxValue;
            for (int i = 0; i < _colors.Length; i++)
            {
                int r = Red(_colors[i]) - red;
                int g = Green(_colors[i]) - green;
                int b = Blue(_colors[i]) - blue;
                limit = Math.Min(limit, Square(Math.Max(r, End - r)) + Square(Math.Max(g, End - g)) + Square(Math.Max(b, End - b)));
                nearest[i] = Square(r - Math.Clamp(r, 0, End)) + Square(g - Math.Clamp(g, 0, End)) + Square(b - Math.Clamp(b, 0, End));
            }

            return limit;
        }

        /// <summary>Repeats the last entry of a list to fill a vector; returns how many vectors the list takes.</summary>
        private int Pad(int start, int length)
        {
            int vectors = (length + Vector128<int>.Count - 1) / Vector128<int>.Count;
            _lists.AsSpan(start + length, (vectors * Vector128<int>.Count) - length).Fill(_lists[start + length - 1]);
            return vectors;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Least(Vector128<int> values)
        {
            values = Vector128.Min(values, Vector128.Shuffle(values, Vector128.Create(2, 3, 2, 3)));
            return Vector128.Min(values, Vector128.Shuffle(values, Vector128.Create(1, 1, 1, 1))).ToScalar();
        }

        private static int Distance(int a, int b) =>
            Square(Red(a) - Red(b)) + Square(Green(a) - Green(b)) + Square(Blue(a) - Blue(b));

        private static int Square(int value) => value * value;
    }
}
