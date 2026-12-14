using DocuNet.Core.Imaging;
using DocuNet.Imaging.Internal;

namespace DocuNet.Imaging.Ccitt;

/// <summary>
/// CCITT Group 4 fax compression (ITU-T T.6, "MMR"): a pure managed encoder and decoder for 1-bit images, as used by
/// TIFF <c>Compression = 4</c> and PDF <c>/CCITTFaxDecode</c> with <c>/K &lt; 0</c>.
/// </summary>
/// <remarks>
/// <para>
/// Every row (the <em>coding line</em>) is coded relative to the row above it (the <em>reference line</em>; an
/// imaginary all-white row for the first one). A row is a sequence of color changes, and each change is coded in
/// one of three modes:
/// </para>
/// <list type="bullet">
///   <item><b>Vertical</b> (<c>1</c>, <c>011</c>/<c>010</c>, ...): the change lies within 3 pixels of the matching
///   change <c>b1</c> on the reference line.</item>
///   <item><b>Pass</b> (<c>0001</c>): a reference-line run ends before the coding line changes color.</item>
///   <item><b>Horizontal</b> (<c>001</c> + two Modified Huffman run lengths): anything else.</item>
/// </list>
/// <para>
/// Rows are stored here as change positions (<c>a0</c>, <c>a1</c>, ... in T.6 terms) and only rendered to packed
/// bits at the end of each row. The decoder never reads past its input, never writes past
/// <c>rows × ceil(width / 8)</c> bytes, and rejects any invalid code with an <see cref="ImageCodecException"/>.
/// </para>
/// </remarks>
public static class CcittGroup4
{
    private const string Fmt = "CCITT G4";

    /// <summary>The 12-bit end-of-line code <c>000000000001</c>; two in a row form EOFB.</summary>
    private const int EndOfLine = 1;

    /// <summary>The 24-bit end-of-facsimile-block marker: two EOL codes.</summary>
    private const int EndOfFacsimileBlock = (EndOfLine << 12) | EndOfLine;

    private enum Mode
    {
        Pass,
        Horizontal,
        Vertical,
    }

    /// <summary>
    /// Decodes up to <paramref name="rows"/> rows of <paramref name="width"/> pixels into <paramref name="output"/>,
    /// packed MSB-first with each row padded to a whole byte (padding bits are 0).
    /// </summary>
    /// <returns>
    /// The number of rows decoded. Decoding stops early, without error, at an end-of-facsimile-block marker or when
    /// the data ends on a row boundary; the remaining rows are left white. Use <c>DecodeRows</c> to learn
    /// which of the two happened (see <see cref="DecodeRows(ReadOnlySpan{byte}, Span{byte}, int, int, CcittGroup4Options?)"/>).
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="output"/> is smaller than <c>rows × ceil(width / 8)</c>.</exception>
    /// <exception cref="ImageCodecException">The data holds an invalid code, a run that leaves the row, or ends mid-row.</exception>
    public static int Decode(ReadOnlySpan<byte> input, Span<byte> output, int width, int rows, CcittGroup4Options? options = null) =>
        DecodeRows(input, output, width, rows, options).Rows;

    /// <summary>
    /// Decodes like <see cref="Decode"/>, and also reports why decoding stopped: after the requested row count, at a
    /// complete end-of-facsimile-block marker (EOFB, two EOL codes), or because the data simply ended on a row
    /// boundary (possibly followed by zero fill). Callers that require an EOFB can tell a valid early end from
    /// truncated data.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="output"/> is smaller than <c>rows × ceil(width / 8)</c>.</exception>
    /// <exception cref="ImageCodecException">The data holds an invalid code, a run that leaves the row, or ends mid-row.</exception>
    public static CcittGroup4DecodeResult DecodeRows(
        ReadOnlySpan<byte> input, Span<byte> output, int width, int rows, CcittGroup4Options? options = null) =>
        DecodeRows(input, output, width, rows, options, scratch: null);

    /// <summary>
    /// <see cref="DecodeRows(ReadOnlySpan{byte}, Span{byte}, int, int, CcittGroup4Options?)"/> with reusable
    /// change-position buffers (null allocates fresh ones).
    /// </summary>
    internal static CcittGroup4DecodeResult DecodeRows(
        ReadOnlySpan<byte> input, Span<byte> output, int width, int rows, CcittGroup4Options? options, LineBuffers? scratch)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegative(rows);
        options ??= CcittGroup4Options.Default;
        long stride = ((long)width + 7) / 8;
        if (stride * rows > output.Length)
        {
            throw new ArgumentException($"The output holds {output.Length} bytes but {rows} rows need {stride * rows}.", nameof(output));
        }

        if (rows == 0)
        {
            return new CcittGroup4DecodeResult(0, CcittGroup4StopReason.RowCount);
        }

        int rowBytes = (int)stride;
        bool whiteIsOne = !options.BlackIs1;
        for (int y = 0; y < rows; y++)
        {
            FillRow(output.Slice(y * rowBytes, rowBytes), width, whiteIsOne);
        }

        scratch ??= new LineBuffers();
        scratch.Prepare(width);
        var reader = new BitReader(input, options.ReverseBitOrder);
        int decoded = 0;
        while (decoded < rows)
        {
            if (CheckEnd(ref reader, options.EncodedByteAlign) is { } stop)
            {
                return new CcittGroup4DecodeResult(decoded, stop);
            }

            if (options.Lenient)
            {
                try
                {
                    DecodeLine(ref reader, scratch, width);
                }
                catch (ImageCodecException ex) when (!ex.IsLimitExceeded)
                {
                    return new CcittGroup4DecodeResult(decoded, CcittGroup4StopReason.CorruptData);
                }
            }
            else
            {
                DecodeLine(ref reader, scratch, width);
            }

            RenderRow(scratch.Current, scratch.CurrentCount, output.Slice(decoded * rowBytes, rowBytes), width, whiteIsOne);
            scratch.Swap();
            decoded++;
        }

        return new CcittGroup4DecodeResult(decoded, CcittGroup4StopReason.RowCount);
    }

    /// <summary>The bytes of the two change-position buffers that decoding or encoding a row of <paramref name="width"/> pixels needs.</summary>
    internal static long ScratchBytes(int width) => 2L * sizeof(int) * ((long)width + LineBuffers.Sentinels);

    /// <summary>
    /// Decodes a Group 4 stream into a <c>Mono1</c> image (1 = white), checking <paramref name="limits"/> before
    /// allocating. Rows missing at the end of the data are left white.
    /// </summary>
    /// <param name="input">The Group 4 encoded data.</param>
    /// <param name="width">The image width in pixels.</param>
    /// <param name="height">The image height in rows.</param>
    /// <param name="limits">Decode budgets (default <see cref="ImageDecodeLimits.Default"/>).</param>
    /// <param name="options">Bit order and row alignment; <see cref="CcittGroup4Options.BlackIs1"/> is ignored
    /// because the result always uses the <c>Mono1</c> polarity.</param>
    /// <exception cref="ImageCodecException">The data is corrupt or the image exceeds the limits.</exception>
    public static RasterImage DecodeImage(
        ReadOnlySpan<byte> input, int width, int height, CcittGroup4Options? options = null, ImageDecodeLimits? limits = null)
    {
        limits ??= ImageDecodeLimits.Default;
        if (input.Length > limits.MaxInputBytes)
        {
            throw ImageCodecException.LimitExceeded($"{Fmt}: the {input.Length} byte stream exceeds the {limits.MaxInputBytes} byte input limit");
        }

        ImageIO.CheckDimensions(width, height, limits, Fmt);
        int pixelBytes = ImageIO.CheckPixelBuffer(width, height, PixelFormat.Mono1, limits, Fmt);
        ImageIO.CheckBuffer(ScratchBytes(width), limits, Fmt, "change-position buffers");
        byte[] pixels = new byte[pixelBytes];
        Decode(input, pixels, width, height, (options ?? CcittGroup4Options.Default) with { BlackIs1 = false });
        return new RasterImage(width, height, PixelFormat.Mono1, pixels);
    }

    /// <summary>
    /// Encodes <paramref name="rows"/> packed rows (MSB-first, <c>ceil(width / 8)</c> bytes each, bit polarity per
    /// <see cref="CcittGroup4Options.BlackIs1"/>) as a Group 4 stream.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="input"/> is smaller than <c>rows × ceil(width / 8)</c>.</exception>
    public static byte[] Encode(ReadOnlySpan<byte> input, int width, int rows, CcittGroup4Options? options = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegative(rows);
        options ??= CcittGroup4Options.Default;
        long longStride = ((long)width + 7) / 8;
        if (longStride * rows > input.Length)
        {
            throw new ArgumentException($"The input holds {input.Length} bytes but {rows} rows need {longStride * rows}.", nameof(input));
        }

        int stride = (int)longStride;
        var writer = new BitWriter((int)Math.Clamp(longStride * rows / 8, 64, 1 << 20));
        var lines = new LineBuffers();
        lines.Prepare(width);
        for (int y = 0; y < rows; y++)
        {
            if (options.EncodedByteAlign)
            {
                writer.AlignToByte();
            }

            lines.CurrentCount = FindChanges(input.Slice(y * stride, stride), width, options.BlackIs1, lines.Current);
            EncodeLine(writer, lines, width);
            lines.Swap();
        }

        if (options.EndOfBlock)
        {
            writer.Write(EndOfLine, 12);
            writer.Write(EndOfLine, 12);
        }

        byte[] encoded = writer.ToArray();
        return options.ReverseBitOrder ? ReverseBits(encoded) : encoded;
    }

    /// <summary>Encodes an image (converted to <c>Mono1</c> first if needed) as a Group 4 stream.</summary>
    /// <param name="image">The image to encode.</param>
    /// <param name="options">Bit order, row alignment and EOFB; <see cref="CcittGroup4Options.BlackIs1"/> is ignored
    /// because the image's own polarity is used.</param>
    public static byte[] Encode(RasterImage image, CcittGroup4Options? options = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        RasterImage mono = image.Format == PixelFormat.Mono1 ? image : image.ConvertTo(PixelFormat.Mono1);
        return Encode(mono.ReadOnlyData, mono.Width, mono.Height, (options ?? CcittGroup4Options.Default) with { BlackIs1 = false });
    }

    // ---------------------------------------------------------------------------------------------------------
    // Decoding
    // ---------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Checks for the end of the coded rows before a row: a complete EOFB (consumed), or data exhausted on a row
    /// boundary (allowing zero padding). Returns null when another row follows. With byte-aligned rows the EOFB is
    /// looked for both right after the previous row and at the next byte boundary, so aligning never skips into it.
    /// </summary>
    private static CcittGroup4StopReason? CheckEnd(ref BitReader reader, bool byteAlign)
    {
        if (TryReadEndOfBlock(ref reader))
        {
            return CcittGroup4StopReason.EndOfBlock;
        }

        if (byteAlign)
        {
            reader.AlignToByte();
            if (TryReadEndOfBlock(ref reader))
            {
                return CcittGroup4StopReason.EndOfBlock;
            }
        }

        if (reader.Remaining <= 0 || (reader.Peek(12) == 0 && reader.RestIsZero()))
        {
            return CcittGroup4StopReason.EndOfData;
        }

        return null; // a lone EOL is not an EOFB: the mode reader rejects it as an invalid code
    }

    /// <summary>Consumes the 24-bit EOFB marker (<c>000000000001 000000000001</c>) if it comes next.</summary>
    private static bool TryReadEndOfBlock(ref BitReader reader)
    {
        if (reader.Remaining < 24 || reader.Peek(24) != EndOfFacsimileBlock)
        {
            return false;
        }

        reader.Skip(24);
        return true;
    }

    /// <summary>Decodes one coding line into <c>lines.Current</c>, using <c>lines.Reference</c>.</summary>
    private static void DecodeLine(ref BitReader reader, LineBuffers lines, int width)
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
            (Mode mode, int delta) = ReadMode(ref reader);
            switch (mode)
            {
                case Mode.Pass:
                    a0 = b2; // the run of `color` continues below b2; no change on the coding line
                    break;

                case Mode.Horizontal:
                    int start = Math.Max(a0, 0);
                    int a1 = start + ReadRun(ref reader, color, width - start);
                    int a2 = a1 + ReadRun(ref reader, color ^ 1, width - a1);
                    AddChange(current, ref count, a1, width);
                    AddChange(current, ref count, a2, width);
                    a0 = a2;
                    break;

                default:
                    int a1v = b1 + delta;
                    if (a1v < Math.Max(a0, 0) || a1v > width)
                    {
                        throw new ImageCodecException($"{Fmt}: vertical mode places a change at {a1v}, outside {Math.Max(a0, 0)}..{width}");
                    }

                    AddChange(current, ref count, a1v, width);
                    a0 = a1v;
                    color ^= 1;
                    break;
            }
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
    /// <paramref name="color"/> is reached at indices whose parity equals <paramref name="color"/>.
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

    private static (Mode Mode, int Delta) ReadMode(ref BitReader reader)
    {
        int bits = reader.Peek(7);
        (Mode mode, int delta, int length) = ClassifyMode(bits);
        if (length == 0 || length > reader.Remaining)
        {
            if (reader.Remaining < 7)
            {
                throw new ImageCodecException($"{Fmt}: the data ends in the middle of a row");
            }

            throw new ImageCodecException(bits == 0b0000001
                ? $"{Fmt}: uncompressed mode (extension code) is not supported"
                : $"{Fmt}: invalid mode code (EOL or zero fill inside a row)");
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
    private static int ReadRun(ref BitReader reader, int color, int maxRun)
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
                    ? $"{Fmt}: the data ends in the middle of a row"
                    : $"{Fmt}: invalid {colorName} run-length code");
            }

            int length = entry >> 16;
            if (length > reader.Remaining)
            {
                throw new ImageCodecException($"{Fmt}: the data ends in the middle of a run-length code");
            }

            reader.Skip(length);
            int run = entry & 0xFFFF;
            total += run;
            if (total > maxRun)
            {
                throw new ImageCodecException($"{Fmt}: a {total}-pixel run overflows the row ({maxRun} pixels left)");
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
    private static void AddChange(int[] changes, ref int count, int position, int width)
    {
        if (position >= width)
        {
            return;
        }

        if (count > 0 && changes[count - 1] >= position)
        {
            if (changes[count - 1] > position)
            {
                throw new ImageCodecException($"{Fmt}: color changes out of order");
            }

            count--;
            return;
        }

        changes[count++] = position;
    }

    /// <summary>Renders a row of change positions (starting white) into packed bits.</summary>
    private static void RenderRow(int[] changes, int count, Span<byte> row, int width, bool whiteIsOne)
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

    private static void FillRow(Span<byte> row, int width, bool whiteIsOne)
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
    private static int FindChanges(ReadOnlySpan<byte> row, int width, bool blackIs1, int[] changes)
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

    private static void EncodeLine(BitWriter writer, LineBuffers lines, int width)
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

    /// <summary>Returns a copy of <paramref name="data"/> with the bits of every byte reversed (TIFF FillOrder 2 ↔ 1).</summary>
    internal static byte[] ReverseBits(ReadOnlySpan<byte> data)
    {
        byte[] reversed = new byte[data.Length];
        for (int i = 0; i < data.Length; i++)
        {
            reversed[i] = ReverseByte(data[i]);
        }

        return reversed;
    }

    private static byte ReverseByte(byte value)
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
                throw ImageCodecException.LimitExceeded($"{Fmt}: a {width}-pixel row is too wide to decode");
            }

            if (Reference.Length < length)
            {
                Reference = new int[length];
                Current = new int[length];
            }

            _width = width;
            Reference.AsSpan(0, Sentinels).Fill(width);
        }

        public void Swap() => (Reference, Current) = (Current, Reference);
    }

    /// <summary>
    /// An MSB-first bit reader that returns zero bits past the end of the input (callers check <see cref="Remaining"/>).
    /// With <paramref name="reverse"/> every byte is read LSB-first (TIFF FillOrder 2) without copying the input.
    /// </summary>
    private ref struct BitReader(ReadOnlySpan<byte> data, bool reverse)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private readonly bool _reverse = reverse;
        private long _bitPos;

        public readonly long Remaining => (_data.Length * 8L) - _bitPos;

        /// <summary>Returns the next <paramref name="count"/> (at most 24) bits without consuming them.</summary>
        public readonly int Peek(int count)
        {
            long byteIndex = _bitPos >> 3;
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

            return (int)((window << (int)(_bitPos & 7)) >> (32 - count));
        }

        public void Skip(int count) => _bitPos += count;

        public void AlignToByte() => _bitPos = (_bitPos + 7) & ~7L;

        /// <summary>True when every remaining bit is zero (fill or padding after the last row).</summary>
        public readonly bool RestIsZero()
        {
            if (Remaining <= 0)
            {
                return true;
            }

            int byteIndex = (int)(_bitPos >> 3);
            byte current = _reverse ? ReverseByte(_data[byteIndex]) : _data[byteIndex];
            if ((current & (0xFF >> (int)(_bitPos & 7))) != 0)
            {
                return false;
            }

            return !_data[(byteIndex + 1)..].ContainsAnyExcept((byte)0);
        }
    }

    /// <summary>An MSB-first bit writer into a growable buffer.</summary>
    private sealed class BitWriter(int initialCapacity)
    {
        private byte[] _buffer = new byte[initialCapacity];
        private int _length;
        private ulong _accumulator;
        private int _bits;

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

        public byte[] ToArray()
        {
            AlignToByte();
            return _buffer.AsSpan(0, _length).ToArray();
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
