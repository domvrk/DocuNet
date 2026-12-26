using System.Buffers.Binary;
using System.Numerics;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Internal;

namespace DocuNet.Imaging.Ccitt;

/// <summary>
/// The coding primitives shared by the CCITT Group 3 (ITU-T T.4) and Group 4 (ITU-T T.6) codecs: bit reader and writer,
/// change-position line buffers, one-dimensional (Modified Huffman) and two-dimensional (Pass/Horizontal/Vertical)
/// line coding, and rendering of change positions to packed rows.
/// </summary>
/// <remarks>
/// Rows are held as change positions (<c>a0</c>, <c>a1</c>, ... in T.4/T.6 terms): the first change is white→black,
/// then they alternate. Every decoding primitive reads only inside its input, never stores a change beyond the row
/// width, and rejects an invalid code with an <see cref="ImageCodecException"/> whose message starts with the caller's
/// format name.
/// </remarks>
internal static class CcittCoding
{
    /// <summary>The 12-bit end-of-line code <c>000000000001</c>.</summary>
    public const int EndOfLine = 1;

    /// <summary>
    /// <paramref name="image"/> as <c>Mono1</c>, the only format CCITT coding stores. It has no alpha channel, so an image
    /// with one is composited over white first (as the JPEG encoder does): transparent areas become white instead of
    /// whatever colour is stored under them, which is usually black. <c>Rgba64</c> is composited and reduced to gray at 16
    /// bits, so opaque pixels get the same threshold decision as in <see cref="RasterImage.ConvertTo(PixelFormat, byte)"/>.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static RasterImage ToBilevel(RasterImage image, CancellationToken cancellationToken = default)
    {
        if (image.Format == PixelFormat.Mono1)
        {
            return image;
        }

        cancellationToken.ThrowIfCancellationRequested();
        RasterImage opaque = image.Format switch
        {
            PixelFormat.Rgba64 => FlattenOverWhite64(image, cancellationToken),
            _ when image.Format.HasAlpha() => FlattenOverWhite(image, cancellationToken),
            _ => image,
        };
        RasterImage mono = opaque.ConvertTo(PixelFormat.Mono1);
        cancellationToken.ThrowIfCancellationRequested();
        return mono;
    }

    private static RasterImage FlattenOverWhite64(RasterImage image, CancellationToken cancellationToken)
    {
        RasterImage flat = image.ConvertTo(PixelFormat.Rgba64); // a copy
        for (int y = 0; y < flat.Height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Span<byte> row = flat.GetRowSpan(y);
            for (int i = 0; i + 8 <= row.Length; i += 8)
            {
                uint alpha = BinaryPrimitives.ReadUInt16LittleEndian(row[(i + 6)..]);
                if (alpha == ushort.MaxValue)
                {
                    continue;
                }

                for (int c = i; c < i + 6; c += 2)
                {
                    // At most 65535 * 65535 + 32767, which fits 32 bits.
                    uint value = BinaryPrimitives.ReadUInt16LittleEndian(row[c..]);
                    uint blended = ((value * alpha) + (ushort.MaxValue * (ushort.MaxValue - alpha)) + 32767) / ushort.MaxValue;
                    BinaryPrimitives.WriteUInt16LittleEndian(row[c..], (ushort)blended);
                }

                BinaryPrimitives.WriteUInt16LittleEndian(row[(i + 6)..], ushort.MaxValue);
            }
        }

        return flat;
    }

    private static RasterImage FlattenOverWhite(RasterImage image, CancellationToken cancellationToken)
    {
        // Gray stays gray, so a gray ICC profile keeps matching the pixels. ConvertTo always copies: the blend below
        // never touches the caller's image.
        bool gray = image.Format == PixelFormat.GrayAlpha16;
        RasterImage flat = image.ConvertTo(gray ? PixelFormat.GrayAlpha16 : PixelFormat.Rgba32);
        int channels = gray ? 2 : 4;
        for (int y = 0; y < flat.Height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Span<byte> row = flat.GetRowSpan(y);
            for (int i = 0; i + channels <= row.Length; i += channels)
            {
                int alpha = row[i + channels - 1];
                if (alpha == 255)
                {
                    continue;
                }

                for (int c = 0; c < channels - 1; c++)
                {
                    row[i + c] = (byte)(((row[i + c] * alpha) + (255 * (255 - alpha)) + 127) / 255);
                }

                row[i + channels - 1] = 255;
            }
        }

        return flat;
    }

    /// <summary>The bytes of the two change-position buffers that decoding or encoding a row of <paramref name="width"/> pixels needs.</summary>
    public static long ScratchBytes(int width) => 2L * sizeof(int) * ((long)width + LineBuffers.Sentinels);

    private enum Mode
    {
        Pass,
        Horizontal,
        Vertical,
    }

    // ---------------------------------------------------------------------------------------------------------
    // Decoding
    // ---------------------------------------------------------------------------------------------------------

    /// <summary>Decodes one two-dimensionally coded line into <c>lines.Current</c>, using <c>lines.Reference</c>.</summary>
    public static void Decode2DLine(ref BitReader reader, LineBuffers lines, int width, string fmt)
    {
        int[] reference = lines.Reference;
        int[] current = lines.Current;
        int count = 0;
        int a0 = -1; // the imaginary white pixel before the row
        int color = 0; // 0 = white, 1 = black: the color of the run that starts at a0
        int r = 0;

        while (a0 < width)
        {
            (int b1, int b2) = FindB1B2(reference, ref r, a0, color, width);
            (Mode mode, int delta) = ReadMode(ref reader, fmt);
            switch (mode)
            {
                case Mode.Pass:
                    a0 = b2; // the run of `color` continues below b2; no change on the coding line
                    break;

                case Mode.Horizontal:
                    int start = Math.Max(a0, 0);
                    int a1 = start + ReadRun(ref reader, color, width - start, fmt);
                    int a2 = a1 + ReadRun(ref reader, color ^ 1, width - a1, fmt);
                    AddChange(current, ref count, a1, width, fmt);
                    AddChange(current, ref count, a2, width, fmt);
                    a0 = a2;
                    break;

                default:
                    int a1v = b1 + delta;
                    if (a1v < Math.Max(a0, 0) || a1v > width)
                    {
                        throw new ImageCodecException($"{fmt}: vertical mode places a change at {a1v}, outside {Math.Max(a0, 0)}..{width}");
                    }

                    AddChange(current, ref count, a1v, width, fmt);
                    a0 = a1v;
                    color ^= 1;
                    break;
            }
        }

        lines.CurrentCount = count;
    }

    /// <summary>
    /// Decodes one one-dimensionally coded line (alternating white and black Modified Huffman runs, starting white,
    /// that must add up to exactly <paramref name="width"/>) into <c>lines.Current</c>.
    /// </summary>
    public static void Decode1DLine(ref BitReader reader, LineBuffers lines, int width, string fmt)
    {
        int[] current = lines.Current;
        int count = 0;
        int position = 0;
        int color = 0;
        while (position < width)
        {
            position += ReadRun(ref reader, color, width - position, fmt);
            AddChange(current, ref count, position, width, fmt);
            color ^= 1;
        }

        lines.CurrentCount = count;
    }

    /// <summary>
    /// Finds <c>b1</c>, the first change on the reference line right of <paramref name="a0"/> whose new color is the
    /// opposite of <paramref name="color"/>, and <c>b2</c>, the change after it. <paramref name="r"/> caches the
    /// index of the first change right of a0 between calls (a0 only moves right within a row).
    /// </summary>
    /// <remarks>
    /// Changes alternate white→black (even indices) and black→white (odd indices), so the opposite color of
    /// <paramref name="color"/> is reached at indices whose parity equals <paramref name="color"/>. The sentinels at
    /// <c>width</c> after the last change keep both lookups inside the buffer.
    /// </remarks>
    private static (int B1, int B2) FindB1B2(int[] reference, ref int r, int a0, int color, int width)
    {
        while (reference[r] <= a0 && reference[r] < width)
        {
            r++;
        }

        int b1Index = r + ((r & 1) != color ? 1 : 0);
        return (reference[b1Index], reference[b1Index + 1]);
    }

    private static (Mode Mode, int Delta) ReadMode(ref BitReader reader, string fmt)
    {
        int bits = reader.Peek(7);
        (Mode mode, int delta, int length) = ClassifyMode(bits);
        if (length == 0 || length > reader.Remaining)
        {
            if (reader.Remaining < 7)
            {
                throw new ImageCodecException($"{fmt}: the data ends in the middle of a row");
            }

            throw new ImageCodecException(bits == 0b0000001
                ? $"{fmt}: uncompressed mode (extension code) is not supported"
                : $"{fmt}: invalid mode code (EOL or zero fill inside a row)");
        }

        reader.Skip(length);
        return (mode, delta);
    }

    /// <summary>Identifies the mode code at the start of <paramref name="bits"/> (the next 7 bits); length 0 if none.</summary>
    private static (Mode Mode, int Delta, int Length) ClassifyMode(int bits)
    {
        if (bits >= 0b1000000)
        {
            return (Mode.Vertical, 0, 1); // 1 = V(0)
        }

        switch (bits >> 4)
        {
            case 0b011: return (Mode.Vertical, 1, 3); // VR(1)
            case 0b010: return (Mode.Vertical, -1, 3); // VL(1)
            case 0b001: return (Mode.Horizontal, 0, 3);
        }

        if (bits >> 3 == 0b0001)
        {
            return (Mode.Pass, 0, 4);
        }

        switch (bits >> 1)
        {
            case 0b000011: return (Mode.Vertical, 2, 6); // VR(2)
            case 0b000010: return (Mode.Vertical, -2, 6); // VL(2)
        }

        return bits switch
        {
            0b0000011 => (Mode.Vertical, 3, 7), // VR(3)
            0b0000010 => (Mode.Vertical, -3, 7), // VL(3)
            _ => (Mode.Pass, 0, 0), // 0000001 = extension (uncompressed mode), 0000000 = EOL or fill: invalid in a row
        };
    }

    /// <summary>Reads one run (make-up codes followed by a terminating code) of the given color.</summary>
    private static int ReadRun(ref BitReader reader, int color, int maxRun, string fmt)
    {
        int[] lookup = color == 0 ? CcittHuffman.WhiteLookup : CcittHuffman.BlackLookup;
        int total = 0;
        while (true)
        {
            int entry = lookup[reader.Peek(CcittHuffman.LookupBits)];
            if (entry == 0)
            {
                string colorName = color == 0 ? "white" : "black";
                throw new ImageCodecException(reader.Remaining < CcittHuffman.LookupBits
                    ? $"{fmt}: the data ends in the middle of a row"
                    : $"{fmt}: invalid {colorName} run-length code");
            }

            int length = entry >> 16;
            if (length > reader.Remaining)
            {
                throw new ImageCodecException($"{fmt}: the data ends in the middle of a run-length code");
            }

            reader.Skip(length);
            int run = entry & 0xFFFF;
            total += run;
            if (total > maxRun)
            {
                throw new ImageCodecException($"{fmt}: a {total}-pixel run overflows the row ({maxRun} pixels left)");
            }

            if (run < 64)
            {
                return total;
            }
        }
    }

    /// <summary>
    /// Appends a change at <paramref name="position"/>. A change at the row end is implicit and not stored; a change
    /// at the same position as the previous one cancels it (an empty run).
    /// </summary>
    private static void AddChange(int[] changes, ref int count, int position, int width, string fmt)
    {
        if (position >= width)
        {
            return;
        }

        if (count > 0 && changes[count - 1] >= position)
        {
            if (changes[count - 1] > position)
            {
                throw new ImageCodecException($"{fmt}: color changes out of order");
            }

            count--;
            return;
        }

        changes[count++] = position;
    }

    /// <summary>Renders a row of change positions (starting white) into packed bits.</summary>
    public static void RenderRow(int[] changes, int count, Span<byte> row, int width, bool whiteIsOne)
    {
        row.Clear();
        int start = 0;
        bool white = true;
        for (int i = 0; i <= count; i++)
        {
            int end = i < count ? changes[i] : width;
            if (white == whiteIsOne)
            {
                SetBits(row, start, end);
            }

            start = end;
            white = !white;
        }
    }

    /// <summary>Fills a packed row with white (1 bits when <paramref name="whiteIsOne"/>, padding bits stay 0).</summary>
    public static void FillRow(Span<byte> row, int width, bool whiteIsOne)
    {
        row.Clear();
        if (whiteIsOne)
        {
            SetBits(row, 0, width);
        }
    }

    /// <summary>Sets bits <paramref name="start"/> (inclusive) to <paramref name="end"/> (exclusive), MSB-first.</summary>
    private static void SetBits(Span<byte> row, int start, int end)
    {
        if (start >= end)
        {
            return;
        }

        int firstByte = start >> 3;
        int lastByte = (end - 1) >> 3;
        byte headMask = (byte)(0xFF >> (start & 7));
        byte tailMask = (byte)(0xFF << (7 - ((end - 1) & 7)));
        if (firstByte == lastByte)
        {
            row[firstByte] |= (byte)(headMask & tailMask);
            return;
        }

        row[firstByte] |= headMask;
        row[(firstByte + 1)..lastByte].Fill(0xFF);
        row[lastByte] |= tailMask;
    }

    // ---------------------------------------------------------------------------------------------------------
    // Encoding
    // ---------------------------------------------------------------------------------------------------------

    /// <summary>Finds the color changes of one packed row (starting white) and returns how many there are.</summary>
    public static int FindChanges(ReadOnlySpan<byte> row, int width, bool blackIs1, int[] changes)
    {
        byte flip = blackIs1 ? (byte)0 : (byte)0xFF; // normalise so that 1 = black
        int count = 0;
        int black = 0; // the color at the current position, 1 = black
        int x = 0;
        while (x < width)
        {
            int value = row[x >> 3] ^ flip;
            if ((x & 7) == 0 && x + 8 <= width && value == (black == 1 ? 0xFF : 0x00))
            {
                x += 8; // a whole byte of the current color
                continue;
            }

            int bit = (value >> (7 - (x & 7))) & 1;
            if (bit != black)
            {
                changes[count++] = x;
                black = bit;
            }

            x++;
        }

        return count;
    }

    /// <summary>Encodes <c>lines.Current</c> two-dimensionally against <c>lines.Reference</c>.</summary>
    public static void Encode2DLine(BitWriter writer, LineBuffers lines, int width)
    {
        int[] reference = lines.Reference;
        int[] current = lines.Current;
        int a0 = -1;
        int color = 0;
        int r = 0;
        int c = 0;

        while (a0 < width)
        {
            while (current[c] <= a0 && current[c] < width)
            {
                c++;
            }

            int a1 = current[c];
            (int b1, int b2) = FindB1B2(reference, ref r, a0, color, width);

            if (b2 < a1)
            {
                writer.Write(0b0001, 4); // pass
                a0 = b2;
            }
            else if (Math.Abs(a1 - b1) <= 3)
            {
                WriteVertical(writer, a1 - b1);
                a0 = a1;
                color ^= 1;
            }
            else
            {
                int a2 = current[c + 1];
                writer.Write(0b001, 3); // horizontal
                WriteRun(writer, a1 - Math.Max(a0, 0), color);
                WriteRun(writer, a2 - a1, color ^ 1);
                a0 = a2;
            }
        }
    }

    /// <summary>Encodes <c>lines.Current</c> one-dimensionally: alternating white and black runs, starting white.</summary>
    public static void Encode1DLine(BitWriter writer, LineBuffers lines, int width)
    {
        int[] current = lines.Current;
        int count = lines.CurrentCount;
        int position = 0;
        int color = 0;
        for (int i = 0; i < count; i++)
        {
            WriteRun(writer, current[i] - position, color);
            position = current[i];
            color ^= 1;
        }

        WriteRun(writer, width - position, color);
    }

    private static void WriteVertical(BitWriter writer, int delta)
    {
        switch (delta)
        {
            case 0: writer.Write(0b1, 1); break;
            case 1: writer.Write(0b011, 3); break;
            case -1: writer.Write(0b010, 3); break;
            case 2: writer.Write(0b000011, 6); break;
            case -2: writer.Write(0b000010, 6); break;
            case 3: writer.Write(0b0000011, 7); break;
            default: writer.Write(0b0000010, 7); break; // -3
        }
    }

    private static void WriteRun(BitWriter writer, int run, int color)
    {
        CcittHuffman.Code[] codes = color == 0 ? CcittHuffman.WhiteCodes : CcittHuffman.BlackCodes;
        while (run >= CcittHuffman.MaxMakeUp)
        {
            WriteCode(writer, codes[CcittHuffman.IndexOf(CcittHuffman.MaxMakeUp)]);
            run -= CcittHuffman.MaxMakeUp;
        }

        if (run >= 64)
        {
            WriteCode(writer, codes[CcittHuffman.IndexOf(run & ~63)]);
            run &= 63;
        }

        WriteCode(writer, codes[run]);
    }

    private static void WriteCode(BitWriter writer, CcittHuffman.Code code) => writer.Write(code.Bits, code.Length);

    // ---------------------------------------------------------------------------------------------------------
    // Shared helpers
    // ---------------------------------------------------------------------------------------------------------

    /// <summary>Checks the buffer arguments of an encode or decode call; returns the row stride.</summary>
    public static int CheckBufferArguments(int bufferLength, int width, int rows, string paramName)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegative(rows);
        long stride = ((long)width + 7) / 8;
        if (stride * rows > bufferLength)
        {
            throw new ArgumentException($"The {paramName} holds {bufferLength} bytes but {rows} rows need {stride * rows}.", paramName);
        }

        return (int)stride;
    }

    /// <summary>Validates decode limits for a <c>Mono1</c> CCITT image and allocates its pixel buffer.</summary>
    public static byte[] AllocateDecodeImageBuffer(int inputLength, int width, int height, ImageDecodeLimits? limits, string format)
    {
        limits ??= ImageDecodeLimits.Default;
        if (inputLength > limits.MaxInputBytes)
        {
            throw ImageCodecException.LimitExceeded($"{format}: the {inputLength} byte stream exceeds the {limits.MaxInputBytes} byte input limit");
        }

        ImageIO.CheckDimensions(width, height, limits, format);
        int pixelBytes = ImageIO.CheckPixelBuffer(width, height, PixelFormat.Mono1, limits, format);
        ImageIO.CheckBuffer(ScratchBytes(width), limits, format, "change-position buffers");
        return new byte[pixelBytes];
    }

    /// <summary>Returns a copy of <paramref name="data"/> with the bits of every byte reversed (TIFF FillOrder 2 ↔ 1).</summary>
    public static byte[] ReverseBits(ReadOnlySpan<byte> data)
    {
        byte[] reversed = new byte[data.Length];
        for (int i = 0; i < data.Length; i++)
        {
            reversed[i] = ReverseByte(data[i]);
        }

        return reversed;
    }

    public static byte ReverseByte(byte value)
    {
        int v = value;
        v = ((v & 0xF0) >> 4) | ((v & 0x0F) << 4);
        v = ((v & 0xCC) >> 2) | ((v & 0x33) << 2);
        v = ((v & 0xAA) >> 1) | ((v & 0x55) << 1);
        return (byte)v;
    }

    /// <summary>
    /// The coding and reference lines as change positions, each followed by sentinels at <c>width</c> so that
    /// <c>b1</c>, <c>b2</c> and <c>a2</c> lookups never run off the end. One instance can be reused for many
    /// streams (e.g. the strips of a TIFF page): <see cref="Prepare"/> grows the buffers only when needed.
    /// </summary>
    internal sealed class LineBuffers
    {
        internal const int Sentinels = 4;
        private int _width;

        public int[] Reference { get; private set; } = [];

        public int[] Current { get; private set; } = [];

        /// <summary>The number of changes in <see cref="Current"/>; setting it also writes the sentinels after them.</summary>
        public int CurrentCount
        {
            get;
            set
            {
                field = value;
                Current.AsSpan(value, Sentinels).Fill(_width);
            }
        }

        /// <summary>Sizes the buffers for <paramref name="width"/> and resets the reference line to the imaginary all-white row.</summary>
        /// <exception cref="ImageCodecException">The width needs buffers larger than an array can hold.</exception>
        public void Prepare(int width)
        {
            long length = (long)width + Sentinels;
            if (length > Array.MaxLength)
            {
                throw ImageCodecException.LimitExceeded($"CCITT: a {width}-pixel row is too wide to decode");
            }

            if (Reference.Length < length)
            {
                Reference = new int[length];
                Current = new int[length];
            }

            _width = width;
            Reference.AsSpan(0, Sentinels).Fill(width);
        }

        /// <summary>Makes the reference line the imaginary all-white row (no changes).</summary>
        public void ResetReference()
        {
            Reference.AsSpan(0, Sentinels).Fill(_width);
        }

        public void Swap() => (Reference, Current) = (Current, Reference);
    }

    /// <summary>
    /// An MSB-first bit reader that returns zero bits past the end of the input (callers check <see cref="Remaining"/>).
    /// With <paramref name="reverse"/> every byte is read LSB-first (TIFF FillOrder 2) without copying the input.
    /// </summary>
    internal ref struct BitReader(ReadOnlySpan<byte> data, bool reverse)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private readonly bool _reverse = reverse;

        /// <summary>The bit position from the start of the input.</summary>
        public long Position { readonly get; set; }

        public readonly long Remaining => (_data.Length * 8L) - Position;

        /// <summary>Returns the next <paramref name="count"/> (at most 24) bits without consuming them.</summary>
        public readonly int Peek(int count)
        {
            long byteIndex = Position >> 3;
            uint window = 0;
            for (int i = 0; i < 4; i++)
            {
                long index = byteIndex + i;
                uint value = 0;
                if (index < _data.Length)
                {
                    value = _reverse ? ReverseByte(_data[(int)index]) : _data[(int)index];
                }

                window = (window << 8) | value;
            }

            return (int)((window << (int)(Position & 7)) >> (32 - count));
        }

        public void Skip(int count) => Position += count;

        public void AlignToByte() => Position = (Position + 7) & ~7L;

        /// <summary>True when every remaining bit is zero (fill or padding after the last row).</summary>
        public readonly bool RestIsZero() => CountZeros() >= Remaining;

        /// <summary>
        /// The number of consecutive 0 bits from the current position: <see cref="Remaining"/> (or more) when every
        /// remaining bit is zero. Runs in time proportional to the zeros counted.
        /// </summary>
        public readonly long CountZeros()
        {
            if (Remaining <= 0)
            {
                return 0;
            }

            int byteIndex = (int)(Position >> 3);
            int bitOffset = (int)(Position & 7);
            int current = (_reverse ? ReverseByte(_data[byteIndex]) : _data[byteIndex]) & (0xFF >> bitOffset);
            if (current != 0)
            {
                return BitOperations.LeadingZeroCount((uint)current) - 24 - bitOffset;
            }

            long zeros = 8 - bitOffset;
            int next = _data[(byteIndex + 1)..].IndexOfAnyExcept((byte)0);
            if (next < 0)
            {
                return zeros + ((long)(_data.Length - byteIndex - 1) * 8);
            }

            byte value = _reverse ? ReverseByte(_data[byteIndex + 1 + next]) : _data[byteIndex + 1 + next];
            return zeros + ((long)next * 8) + BitOperations.LeadingZeroCount((uint)value) - 24;
        }

        /// <summary>
        /// Moves to just after the next EOL code (eleven or more 0 bits followed by a 1) and returns true, or returns
        /// false (at the end of the input) when there is none.
        /// </summary>
        public bool SkipPastNextEndOfLine()
        {
            while (Remaining > 0)
            {
                long zeros = CountZeros();
                if (zeros >= Remaining)
                {
                    Position += Remaining;
                    return false;
                }

                Position += zeros + 1; // past the 1 bit
                if (zeros >= 11)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>An MSB-first bit writer into a growable buffer.</summary>
    internal sealed class BitWriter(int initialCapacity)
    {
        private byte[] _buffer = new byte[Math.Max(initialCapacity, 16)];
        private int _length;
        private ulong _accumulator;
        private int _bits;

        /// <summary>The number of bits written so far.</summary>
        public long BitLength => ((long)_length * 8) + _bits;

        public void Write(int value, int count)
        {
            _accumulator = (_accumulator << count) | (uint)(value & ((1 << count) - 1));
            _bits += count;
            while (_bits >= 8)
            {
                _bits -= 8;
                Append((byte)(_accumulator >> _bits));
            }
        }

        public void AlignToByte()
        {
            if (_bits > 0)
            {
                Write(0, 8 - _bits);
            }
        }

        /// <summary>Writes an EOL code, preceded by just enough 0 fill bits that it ends on a byte boundary when <paramref name="byteAligned"/>.</summary>
        public void WriteEndOfLine(bool byteAligned)
        {
            if (byteAligned)
            {
                int fill = (int)((8 - ((BitLength + 12) & 7)) & 7);
                if (fill > 0)
                {
                    Write(0, fill);
                }
            }

            Write(EndOfLine, 12);
        }

        public byte[] ToArray(bool reverseBitOrder = false)
        {
            AlignToByte();
            byte[] result = _buffer.AsSpan(0, _length).ToArray();
            if (reverseBitOrder)
            {
                for (int i = 0; i < result.Length; i++)
                {
                    result[i] = ReverseByte(result[i]);
                }
            }

            return result;
        }

        private void Append(byte value)
        {
            if (_length == _buffer.Length)
            {
                Array.Resize(ref _buffer, _buffer.Length * 2);
            }

            _buffer[_length++] = value;
        }
    }
}
