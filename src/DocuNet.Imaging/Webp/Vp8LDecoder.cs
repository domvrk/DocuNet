using DocuNet.Imaging.Internal;

namespace DocuNet.Imaging.Webp;

/// <summary>
/// Decoder of VP8L, the lossless WebP bitstream (RFC 9649 §3): the four transforms (predictor, color, subtract green and
/// color indexing with pixel packing), prefix codes (simple and normal, with meta prefix codes chosen by an entropy
/// image), LZ77 backward references with 2D distance codes, and the color cache.
/// </summary>
/// <remarks>
/// Every buffer is checked against <see cref="ImageDecodeLimits.MaxPixelBufferBytes"/> before it is allocated, and every
/// malformed stream (incomplete codes, references before the start of the image or past its end, a stream that ends
/// early) is rejected with an <see cref="ImageCodecException"/>. The work is bounded by the number of pixels.
/// </remarks>
internal sealed class Vp8LDecoder
{
    public const byte Signature = 0x2F;
    public const int HeaderSize = 5;

    private const int NumLiteralCodes = 256;
    private const int NumLengthCodes = 24;
    private const int NumDistanceCodes = 40;
    private const int MaxCacheBits = 11;
    private const int NumCodeLengthCodes = 19;
    private const int CodesPerGroup = 5;

    private const int TransformPredictor = 0;
    private const int TransformCrossColor = 1;
    private const int TransformSubtractGreen = 2;

    private static readonly int[] CodeLengthCodeOrder = [17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];

    /// <summary>The (x, y) offsets of the 120 short distance codes (RFC 9649 §3.6.2.2).</summary>
    private static readonly sbyte[] DistanceMap =
    [
        0, 1, 1, 0, 1, 1, -1, 1, 0, 2, 2, 0, 1, 2, -1, 2, 2, 1, -2, 1, 2, 2, -2, 2, 0, 3, 3, 0, 1, 3, -1, 3, 3, 1, -3, 1,
        2, 3, -2, 3, 3, 2, -3, 2, 0, 4, 4, 0, 1, 4, -1, 4, 4, 1, -4, 1, 3, 3, -3, 3, 2, 4, -2, 4, 4, 2, -4, 2, 0, 5,
        3, 4, -3, 4, 4, 3, -4, 3, 5, 0, 1, 5, -1, 5, 5, 1, -5, 1, 2, 5, -2, 5, 5, 2, -5, 2, 4, 4, -4, 4, 3, 5, -3, 5,
        5, 3, -5, 3, 0, 6, 6, 0, 1, 6, -1, 6, 6, 1, -6, 1, 2, 6, -2, 6, 6, 2, -6, 2, 4, 5, -4, 5, 5, 4, -5, 4, 3, 6,
        -3, 6, 6, 3, -6, 3, 0, 7, 7, 0, 1, 7, -1, 7, 5, 5, -5, 5, 7, 1, -7, 1, 4, 6, -4, 6, 6, 4, -6, 4, 2, 7, -2, 7,
        7, 2, -7, 2, 3, 7, -3, 7, 7, 3, -7, 3, 5, 6, -5, 6, 6, 5, -6, 5, 8, 0, 4, 7, -4, 7, 7, 4, -7, 4, 8, 1, 8, 2,
        6, 6, -6, 6, 8, 3, 5, 7, -5, 7, 7, 5, -7, 5, 8, 4, 6, 7, -6, 7, 7, 6, -7, 6, 8, 5, 7, 7, -7, 7, 8, 6, 8, 7,
    ];

    private readonly Vp8LBitReader _reader;
    private readonly ImageDecodeLimits _limits;
    private readonly Vp8LHuffman _codes;
    private int _transformsSeen;

    private Vp8LDecoder(byte[] data, int offset, int length, ImageDecodeLimits limits)
    {
        _reader = new Vp8LBitReader(data, offset, length);
        _limits = limits;
        // Prefix tables take 4 bytes an entry; they count against the per-buffer limit (and never past 16M entries).
        _codes = new Vp8LHuffman(Math.Min(limits.MaxPixelBufferBytes / 4, 1 << 24));
    }

    /// <summary>The size and alpha hint of a VP8L header (the first 5 bytes of a <c>VP8L</c> chunk).</summary>
    /// <exception cref="ImageCodecException">The header is truncated, lacks the signature or has an unknown version.</exception>
    public static (int Width, int Height, bool HasAlpha) ReadHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length < HeaderSize || header[0] != Signature)
        {
            throw new ImageCodecException("WebP: invalid VP8L signature");
        }

        uint bits = (uint)(header[1] | (header[2] << 8) | (header[3] << 16) | (header[4] << 24));
        int width = (int)(bits & 0x3FFF) + 1;
        int height = (int)((bits >> 14) & 0x3FFF) + 1;
        bool alpha = ((bits >> 28) & 1) != 0;
        if (bits >> 29 != 0)
        {
            throw new ImageCodecException($"WebP: unsupported VP8L version {bits >> 29}");
        }

        return (width, height, alpha);
    }

    /// <summary>Decodes a whole <c>VP8L</c> chunk (header included) to ARGB pixels.</summary>
    /// <exception cref="ImageCodecException">The stream is malformed, truncated or over the limits.</exception>
    public static uint[] Decode(byte[] data, int offset, int length, ImageDecodeLimits limits, CancellationToken cancellationToken, out int width, out int height)
    {
        (width, height, _) = ReadHeader(data.AsSpan(offset, Math.Min(length, HeaderSize)));
        ImageIO.CheckDimensions(width, height, limits, WebpContainer.Fmt);
        var decoder = new Vp8LDecoder(data, offset + HeaderSize, length - HeaderSize, limits);
        return decoder.DecodeImageStream(width, height, isLevel0: true, cancellationToken);
    }

    /// <summary>Decodes a header-less image stream (the compressed data of an <c>ALPH</c> chunk) of the given size.</summary>
    /// <exception cref="ImageCodecException">The stream is malformed, truncated or over the limits.</exception>
    public static uint[] DecodeHeaderless(byte[] data, int offset, int length, int width, int height, ImageDecodeLimits limits, CancellationToken cancellationToken)
    {
        var decoder = new Vp8LDecoder(data, offset, length, limits);
        return decoder.DecodeImageStream(width, height, isLevel0: true, cancellationToken);
    }

    /// <summary>The number of values a dimension of <paramref name="size"/> is reduced to by blocks of 2^<paramref name="bits"/>.</summary>
    internal static int SubSampleSize(int size, int bits) => (size + (1 << bits) - 1) >> bits;

    private uint[] DecodeImageStream(int xSize, int ySize, bool isLevel0, CancellationToken cancellationToken)
    {
        int transformXSize = xSize;
        List<Transform>? transforms = null;
        if (isLevel0)
        {
            while (ReadBit())
            {
                transforms ??= [];
                transforms.Add(ReadTransform(ref transformXSize, ySize, cancellationToken));
            }
        }

        int cacheBits = 0;
        if (ReadBit())
        {
            cacheBits = _reader.ReadBits(4);
            if (cacheBits is < 1 or > MaxCacheBits)
            {
                throw Corrupt($"invalid color cache size {cacheBits} bits");
            }
        }

        CodeGroups groups = ReadCodes(transformXSize, ySize, cacheBits, isLevel0, cancellationToken);
        uint[] pixels = Allocate(transformXSize, ySize, "image");
        DecodePixels(pixels, transformXSize, groups, cacheBits, cancellationToken);

        if (transforms is null)
        {
            return pixels;
        }

        for (int i = transforms.Count - 1; i >= 0; i--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Transform transform = transforms[i];
            switch (transform.Type)
            {
                case TransformPredictor:
                    InversePredictor(pixels, transform.XSize, ySize, transform.Bits, transform.Data);
                    break;
                case TransformCrossColor:
                    InverseCrossColor(pixels, transform.XSize, ySize, transform.Bits, transform.Data);
                    break;
                case TransformSubtractGreen:
                    InverseSubtractGreen(pixels);
                    break;
                default:
                    pixels = InverseColorIndexing(pixels, transform.XSize, ySize, transform.Bits, transform.Data);
                    break;
            }
        }

        return pixels;
    }

    private Transform ReadTransform(ref int xSize, int ySize, CancellationToken cancellationToken)
    {
        int type = _reader.ReadBits(2);
        if ((_transformsSeen & (1 << type)) != 0)
        {
            throw Corrupt($"transform {type} is used twice");
        }

        _transformsSeen |= 1 << type;
        int width = xSize;
        switch (type)
        {
            case TransformPredictor:
            case TransformCrossColor:
            {
                int bits = _reader.ReadBits(3) + 2;
                uint[] data = DecodeImageStream(SubSampleSize(xSize, bits), SubSampleSize(ySize, bits), isLevel0: false, cancellationToken);
                return new Transform(type, width, bits, data);
            }

            case TransformSubtractGreen:
                return new Transform(type, width, 0, []);

            default:
            {
                int colors = _reader.ReadBits(8) + 1;
                int bits = PackingBits(colors);
                uint[] stored = DecodeImageStream(colors, 1, isLevel0: false, cancellationToken);
                // Indices past the palette are transparent black: pad it to every value a packed index can take.
                uint[] palette = new uint[256];
                palette[0] = stored[0];
                for (int i = 1; i < colors; i++)
                {
                    palette[i] = AddPixels(stored[i], palette[i - 1]);
                }

                xSize = SubSampleSize(xSize, bits);
                return new Transform(type, width, bits, palette);
            }
        }
    }

    private CodeGroups ReadCodes(int xSize, int ySize, int cacheBits, bool isLevel0, CancellationToken cancellationToken)
    {
        int[]? entropyImage = null;
        int entropyBits = 0;
        int entropyXSize = 0;
        int groupCount = 1;
        if (isLevel0 && ReadBit())
        {
            entropyBits = _reader.ReadBits(3) + 2;
            entropyXSize = SubSampleSize(xSize, entropyBits);
            uint[] image = DecodeImageStream(entropyXSize, SubSampleSize(ySize, entropyBits), isLevel0: false, cancellationToken);
            entropyImage = new int[image.Length];
            for (int i = 0; i < image.Length; i++)
            {
                int group = (int)((image[i] >> 8) & 0xFFFF);
                entropyImage[i] = group;
                groupCount = Math.Max(groupCount, group + 1);
            }
        }

        int cacheSize = cacheBits > 0 ? 1 << cacheBits : 0;
        Span<int> alphabetSizes = [NumLiteralCodes + NumLengthCodes + cacheSize, NumLiteralCodes, NumLiteralCodes, NumLiteralCodes, NumDistanceCodes];
        // The handles of the groups count against the buffer limit before they are allocated.
        ImageIO.CheckBuffer((long)groupCount * CodesPerGroup * sizeof(int), _limits, WebpContainer.Fmt, "VP8L prefix code group buffer");
        int[] handles = new int[groupCount * CodesPerGroup];
        int[] lengths = new int[alphabetSizes[0]];
        for (int group = 0; group < groupCount; group++)
        {
            if ((group & 0xFF) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            for (int j = 0; j < CodesPerGroup; j++)
            {
                handles[(group * CodesPerGroup) + j] = ReadCode(lengths.AsSpan(0, alphabetSizes[j]));
            }
        }

        return new CodeGroups(handles, entropyImage, entropyBits, entropyXSize);
    }

    /// <summary>Reads one prefix code of an alphabet of <paramref name="lengths"/>.Length symbols (RFC 9649 §3.7.2.1).</summary>
    private int ReadCode(Span<int> lengths)
    {
        lengths.Clear();
        if (ReadBit())
        {
            // Simple code: one or two symbols, the first of 1 or 8 bits, the second of 8 bits.
            int symbols = _reader.ReadBits(1) + 1;
            int first = _reader.ReadBits(_reader.ReadBits(1) == 0 ? 1 : 8);
            SetSimpleSymbol(lengths, first);
            if (symbols == 2)
            {
                SetSimpleSymbol(lengths, _reader.ReadBits(8));
            }
        }
        else
        {
            Span<int> codeLengthLengths = stackalloc int[NumCodeLengthCodes];
            codeLengthLengths.Clear();
            int count = _reader.ReadBits(4) + 4;
            for (int i = 0; i < count; i++)
            {
                codeLengthLengths[CodeLengthCodeOrder[i]] = _reader.ReadBits(3);
            }

            ReadCodeLengths(codeLengthLengths, lengths);
            CheckSingleSymbolLength(lengths);
        }

        if (_reader.IsEndOfStream)
        {
            throw Truncated();
        }

        int handle = _codes.Build(lengths);
        return handle >= 0 ? handle : throw Corrupt("invalid prefix code");
    }

    /// <summary>A normal code with a single used symbol must give it length 1 (RFC 9649 §3.7.2.1.2).</summary>
    private static void CheckSingleSymbolLength(ReadOnlySpan<int> lengths)
    {
        int used = 0;
        int length = 0;
        foreach (int value in lengths)
        {
            if (value != 0)
            {
                used++;
                length = value;
            }
        }

        if (used == 1 && length != 1)
        {
            throw Corrupt($"a prefix code of a single symbol has code length {length}");
        }
    }

    private static void SetSimpleSymbol(Span<int> lengths, int symbol)
    {
        if (symbol >= lengths.Length)
        {
            throw Corrupt($"simple prefix code symbol {symbol} is outside its alphabet");
        }

        lengths[symbol] = 1;
    }

    private void ReadCodeLengths(ReadOnlySpan<int> codeLengthLengths, Span<int> lengths)
    {
        int lengthCode = _codes.Build(codeLengthLengths);
        if (lengthCode < 0)
        {
            throw Corrupt("invalid code length code");
        }

        int maxSymbol = lengths.Length;
        if (ReadBit())
        {
            int bits = 2 + (2 * _reader.ReadBits(3));
            maxSymbol = 2 + _reader.ReadBits(bits);
            if (maxSymbol > lengths.Length)
            {
                throw Corrupt("code length count exceeds the alphabet");
            }
        }

        int previous = 8;
        int symbol = 0;
        while (symbol < lengths.Length && maxSymbol-- > 0)
        {
            int code = _codes.ReadSymbol(lengthCode, _reader);
            if (code < 16)
            {
                lengths[symbol++] = code;
                if (code != 0)
                {
                    previous = code;
                }

                continue;
            }

            int repeat = code switch
            {
                16 => _reader.ReadBits(2) + 3,
                17 => _reader.ReadBits(3) + 3,
                _ => _reader.ReadBits(7) + 11,
            };
            if (symbol + repeat > lengths.Length)
            {
                throw Corrupt("code lengths overrun the alphabet");
            }

            lengths.Slice(symbol, repeat).Fill(code == 16 ? previous : 0);
            symbol += repeat;
        }
    }

    private void DecodePixels(uint[] pixels, int width, CodeGroups groups, int cacheBits, CancellationToken cancellationToken)
    {
        uint[]? cache = cacheBits > 0 ? new uint[1 << cacheBits] : null;
        int cacheShift = 32 - cacheBits;
        int lengthLimit = NumLiteralCodes + NumLengthCodes;
        int cacheLimit = lengthLimit + (cache?.Length ?? 0);
        int mask = groups.EntropyImage is null ? -1 : (1 << groups.EntropyBits) - 1;
        int[] handles = groups.Handles;
        int total = pixels.Length;
        int position = 0;
        int x = 0;
        int y = 0;
        int group = groups.GroupAt(0, 0);

        while (position < total)
        {
            if ((x & mask) == 0)
            {
                group = groups.GroupAt(x, y);
            }

            int code = _codes.ReadSymbol(handles[group], _reader);
            if (code < NumLiteralCodes)
            {
                int red = _codes.ReadSymbol(handles[group + 1], _reader);
                int blue = _codes.ReadSymbol(handles[group + 2], _reader);
                int alpha = _codes.ReadSymbol(handles[group + 3], _reader);
                uint argb = (uint)((alpha << 24) | (red << 16) | (code << 8) | blue);
                pixels[position++] = argb;
                if (cache is not null)
                {
                    cache[(0x1E35A7BD * argb) >> cacheShift] = argb;
                }
            }
            else if (code < lengthLimit)
            {
                int length = ReadCopyValue(code - NumLiteralCodes);
                int distanceSymbol = _codes.ReadSymbol(handles[group + 4], _reader);
                int distance = PlaneCodeToDistance(width, ReadCopyValue(distanceSymbol));
                if (_reader.IsEndOfStream)
                {
                    throw Truncated();
                }

                if (distance > position || length > total - position)
                {
                    throw Corrupt("backward reference outside the image");
                }

                for (int i = 0; i < length; i++, position++)
                {
                    uint argb = pixels[position - distance];
                    pixels[position] = argb;
                    if (cache is not null)
                    {
                        cache[(0x1E35A7BD * argb) >> cacheShift] = argb;
                    }
                }

                x += length;
                if (x >= width)
                {
                    y += x / width;
                    x %= width;
                    CheckRow(cancellationToken);
                }

                if (position < total)
                {
                    group = groups.GroupAt(x, y);
                }

                continue;
            }
            else if (code < cacheLimit)
            {
                uint argb = cache![code - lengthLimit];
                pixels[position++] = argb;
                cache[(0x1E35A7BD * argb) >> cacheShift] = argb;
            }
            else
            {
                throw Corrupt($"invalid green symbol {code}");
            }

            if (++x == width)
            {
                x = 0;
                y++;
                CheckRow(cancellationToken);
            }
        }

        if (_reader.IsEndOfStream)
        {
            throw Truncated();
        }
    }

    private void CheckRow(CancellationToken cancellationToken)
    {
        if (_reader.IsEndOfStream)
        {
            throw Truncated();
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>Reads the value of an LZ77 length or distance prefix symbol (RFC 9649 §3.6.2.1).</summary>
    private int ReadCopyValue(int symbol)
    {
        if (symbol < 4)
        {
            return symbol + 1;
        }

        int extraBits = (symbol - 2) >> 1;
        int offset = (2 + (symbol & 1)) << extraBits;
        return offset + _reader.ReadBits(extraBits) + 1;
    }

    /// <summary>Maps a distance code to a linear distance, through the 2D neighborhood for the first 120 codes.</summary>
    internal static int PlaneCodeToDistance(int width, int planeCode)
    {
        if (planeCode > 120)
        {
            return planeCode - 120;
        }

        int xOffset = DistanceMap[(planeCode - 1) * 2];
        int yOffset = DistanceMap[((planeCode - 1) * 2) + 1];
        int distance = xOffset + (yOffset * width);
        return Math.Max(distance, 1);
    }

    /// <summary>The (x, y) offset of short distance code <paramref name="index"/> (0 to 119).</summary>
    internal static (int X, int Y) DistanceOffset(int index) => (DistanceMap[index * 2], DistanceMap[(index * 2) + 1]);

    private bool ReadBit() => _reader.ReadBits(1) != 0;

    private uint[] Allocate(int width, int height, string what)
    {
        int bytes = ImageIO.CheckBuffer(width * 4L * height, _limits, WebpContainer.Fmt, $"VP8L {what} buffer");
        return new uint[bytes / 4];
    }

    private static ImageCodecException Corrupt(string message) => new($"WebP: corrupt VP8L data ({message})");

    private static ImageCodecException Truncated() => new("WebP: the VP8L data is truncated");

    // ---------------------------------------------------------------------------------------------------------------
    // Inverse transforms (RFC 9649 §4)

    internal static uint AddPixels(uint a, uint b) =>
        (((a & 0xFF00FF00u) + (b & 0xFF00FF00u)) & 0xFF00FF00u) | (((a & 0x00FF00FFu) + (b & 0x00FF00FFu)) & 0x00FF00FFu);

    internal static uint SubPixels(uint a, uint b) =>
        (((a | 0x00FF00FFu) - (b & 0xFF00FF00u)) & 0xFF00FF00u) | (((a | 0xFF00FF00u) - (b & 0x00FF00FFu)) & 0x00FF00FFu);

    private static uint Average2(uint a, uint b) => (((a ^ b) & 0xFEFEFEFEu) >> 1) + (a & b);

    private static int Clip255(int value) => Math.Clamp(value, 0, 255);

    /// <summary>log2 of the palette indices packed in one pixel for a palette of <paramref name="colors"/> colors.</summary>
    internal static int PackingBits(int colors) => colors switch
    {
        > 16 => 0,
        > 4 => 1,
        > 2 => 2,
        _ => 3,
    };

    private static uint Select(uint top, uint left, uint topLeft)
    {
        int distance = 0;
        for (int shift = 0; shift < 32; shift += 8)
        {
            int t = (int)((top >> shift) & 0xFF);
            int l = (int)((left >> shift) & 0xFF);
            int tl = (int)((topLeft >> shift) & 0xFF);
            distance += Math.Abs(l - tl) - Math.Abs(t - tl);
        }

        return distance <= 0 ? top : left;
    }

    private static uint ClampAddSubtractFull(uint a, uint b, uint c)
    {
        uint result = 0;
        for (int shift = 0; shift < 32; shift += 8)
        {
            int value = (int)((a >> shift) & 0xFF) + (int)((b >> shift) & 0xFF) - (int)((c >> shift) & 0xFF);
            result |= (uint)Clip255(value) << shift;
        }

        return result;
    }

    private static uint ClampAddSubtractHalf(uint a, uint b)
    {
        uint result = 0;
        for (int shift = 0; shift < 32; shift += 8)
        {
            int ca = (int)((a >> shift) & 0xFF);
            int cb = (int)((b >> shift) & 0xFF);
            result |= (uint)Clip255(ca + ((ca - cb) / 2)) << shift;
        }

        return result;
    }

    /// <summary>The prediction of predictor <paramref name="mode"/> from the left, top, top-right and top-left pixels.</summary>
    internal static uint Predict(int mode, uint left, uint top, uint topRight, uint topLeft) => mode switch
    {
        1 => left,
        2 => top,
        3 => topRight,
        4 => topLeft,
        5 => Average2(Average2(left, topRight), top),
        6 => Average2(left, topLeft),
        7 => Average2(left, top),
        8 => Average2(topLeft, top),
        9 => Average2(top, topRight),
        10 => Average2(Average2(left, topLeft), Average2(top, topRight)),
        11 => Select(top, left, topLeft),
        12 => ClampAddSubtractFull(left, top, topLeft),
        13 => ClampAddSubtractHalf(Average2(left, top), topLeft),
        _ => 0xFF000000u, // 0, and the undefined 14 and 15 (as libwebp does)
    };

    private static void InversePredictor(uint[] pixels, int width, int height, int bits, uint[] modes)
    {
        int tilesPerRow = SubSampleSize(width, bits);
        pixels[0] = AddPixels(pixels[0], 0xFF000000u);
        for (int x = 1; x < width; x++)
        {
            pixels[x] = AddPixels(pixels[x], pixels[x - 1]);
        }

        for (int y = 1; y < height; y++)
        {
            int row = y * width;
            pixels[row] = AddPixels(pixels[row], pixels[row - width]);
            int tileRow = (y >> bits) * tilesPerRow;
            for (int x = 1; x < width; x++)
            {
                int mode = (int)((modes[tileRow + (x >> bits)] >> 8) & 0xF);
                int i = row + x;
                // The top-right of the last pixel of a row is, in memory order, the first pixel of the current row.
                uint prediction = Predict(mode, pixels[i - 1], pixels[i - width], pixels[i - width + 1], pixels[i - width - 1]);
                pixels[i] = AddPixels(pixels[i], prediction);
            }
        }
    }

    private static int ColorTransformDelta(sbyte colorPredictor, sbyte color) => (colorPredictor * color) >> 5;

    private static void InverseCrossColor(uint[] pixels, int width, int height, int bits, uint[] elements)
    {
        int tilesPerRow = SubSampleSize(width, bits);
        for (int y = 0; y < height; y++)
        {
            int tileRow = (y >> bits) * tilesPerRow;
            int row = y * width;
            for (int x = 0; x < width; x++)
            {
                uint element = elements[tileRow + (x >> bits)];
                sbyte greenToRed = (sbyte)(element & 0xFF);
                sbyte greenToBlue = (sbyte)((element >> 8) & 0xFF);
                sbyte redToBlue = (sbyte)((element >> 16) & 0xFF);
                uint argb = pixels[row + x];
                sbyte green = (sbyte)(argb >> 8);
                int red = (int)((argb >> 16) & 0xFF);
                int blue = (int)(argb & 0xFF);
                red = (red + ColorTransformDelta(greenToRed, green)) & 0xFF;
                blue = (blue + ColorTransformDelta(greenToBlue, green) + ColorTransformDelta(redToBlue, (sbyte)red)) & 0xFF;
                pixels[row + x] = (argb & 0xFF00FF00u) | ((uint)red << 16) | (uint)blue;
            }
        }
    }

    private static void InverseSubtractGreen(uint[] pixels)
    {
        for (int i = 0; i < pixels.Length; i++)
        {
            uint argb = pixels[i];
            uint green = (argb >> 8) & 0xFF;
            uint redBlue = ((argb & 0x00FF00FFu) + ((green << 16) | green)) & 0x00FF00FFu;
            pixels[i] = (argb & 0xFF00FF00u) | redBlue;
        }
    }

    private uint[] InverseColorIndexing(uint[] packed, int width, int height, int bits, uint[] palette)
    {
        if (bits == 0)
        {
            for (int i = 0; i < packed.Length; i++)
            {
                packed[i] = palette[(packed[i] >> 8) & 0xFF];
            }

            return packed;
        }

        uint[] pixels = Allocate(width, height, "image");
        int packedWidth = SubSampleSize(width, bits);
        int bitsPerIndex = 8 >> bits;
        int indexMask = (1 << bitsPerIndex) - 1;
        int perByteMask = (1 << bits) - 1;
        for (int y = 0; y < height; y++)
        {
            int source = y * packedWidth;
            int target = y * width;
            int value = 0;
            for (int x = 0; x < width; x++)
            {
                if ((x & perByteMask) == 0)
                {
                    value = (int)((packed[source + (x >> bits)] >> 8) & 0xFF);
                }

                pixels[target + x] = palette[value & indexMask];
                value >>= bitsPerIndex;
            }
        }

        return pixels;
    }

    private sealed record Transform(int Type, int XSize, int Bits, uint[] Data);

    /// <summary>The prefix code groups of an image and the entropy image that picks one for each block.</summary>
    private sealed class CodeGroups(int[] handles, int[]? entropyImage, int entropyBits, int entropyXSize)
    {
        public int[] Handles => handles;

        public int[]? EntropyImage => entropyImage;

        public int EntropyBits => entropyBits;

        /// <summary>The index in <see cref="Handles"/> of the first code of the group for pixel (x, y).</summary>
        public int GroupAt(int x, int y) =>
            entropyImage is null ? 0 : entropyImage[((y >> entropyBits) * entropyXSize) + (x >> entropyBits)] * CodesPerGroup;
    }
}
