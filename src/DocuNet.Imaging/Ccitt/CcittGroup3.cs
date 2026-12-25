using DocuNet.Core.Imaging;
using DocuNet.Imaging.Internal;

namespace DocuNet.Imaging.Ccitt;

/// <summary>
/// CCITT Group 3 fax compression (ITU-T T.4): a pure managed encoder and decoder for 1-bit images in all three Group 3
/// schemes (see <see cref="CcittGroup3Mode"/>): TIFF <c>Compression = 2</c> (Modified Huffman RLE), TIFF
/// <c>Compression = 3</c> (T.4 1D or 2D, per <c>T4Options</c>) and PDF <c>/CCITTFaxDecode</c> with <c>/K ≥ 0</c>.
/// </summary>
/// <remarks>
/// <para>Stream layout (T.4 modes):</para>
/// <code>
/// [fill] EOL [tag] row  [fill] EOL [tag] row  ...  RTC
/// </code>
/// <para>
/// <c>EOL</c> is <c>000000000001</c>; optional <c>fill</c> 0 bits before it let it end on a byte boundary. In
/// two-dimensional mode the <c>tag</c> bit after each EOL says how the row is coded: <c>1</c> one-dimensionally
/// (alternating white and black Modified Huffman runs), <c>0</c> two-dimensionally against the row above, in the same
/// Pass/Horizontal/Vertical modes as Group 4. <c>RTC</c> (return to control) is six EOL codes (each followed by a
/// <c>1</c> tag bit in two-dimensional mode). Modified Huffman RLE drops EOL and RTC and starts every row on a byte
/// boundary instead.
/// </para>
/// <para>
/// The decoder accepts EOL codes, fill bits and RTC wherever T.4 allows them, whether or not the options require them;
/// an RTC (six consecutive EOL codes) ends the data, even before the first row, while fewer consecutive EOL codes are
/// just skipped. In two-dimensional mode the first row must be coded one-dimensionally (T.4 §4.2.1.2). Modified
/// Huffman RLE has no EOL codes or RTC at all: its rows are read back to back on byte boundaries, and only zero
/// padding may follow the last one. It never reads past its input, never writes past
/// <c>rows × ceil(width / 8)</c> bytes, and rejects any invalid code, a run that overflows the row, or a row cut short
/// with an <see cref="ImageCodecException"/> (or stops cleanly with <see cref="CcittGroup3Options.Lenient"/>). The
/// Modified Huffman tables, the line buffers and the one- and two-dimensional line coders are shared with
/// <see cref="CcittGroup4"/>.
/// </para>
/// </remarks>
public static class CcittGroup3
{
    private const string Fmt = "CCITT G3";

    /// <summary>The number of EOL codes in an RTC marker.</summary>
    private const int RtcLength = 6;

    /// <summary>
    /// Decodes up to <paramref name="rows"/> rows of <paramref name="width"/> pixels into <paramref name="output"/>,
    /// packed MSB-first with each row padded to a whole byte (padding bits are 0).
    /// </summary>
    /// <returns>
    /// The number of rows decoded. Decoding stops early, without error, at an RTC marker or when the data ends on a row
    /// boundary; the remaining rows are left white. Use
    /// <see cref="DecodeRows(ReadOnlySpan{byte}, Span{byte}, int, int, CcittGroup3Options?)"/> to learn which happened.
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="output"/> is smaller than <c>rows × ceil(width / 8)</c>.</exception>
    /// <exception cref="ImageCodecException">The data holds an invalid code, a run that leaves the row, or ends mid-row.</exception>
    public static int Decode(ReadOnlySpan<byte> input, Span<byte> output, int width, int rows, CcittGroup3Options? options = null) =>
        DecodeRows(input, output, width, rows, options).Rows;

    /// <summary>
    /// Decodes like <see cref="Decode"/>, and also reports why decoding stopped: after the requested row count, at an
    /// RTC marker, because the data simply ended on a row boundary (possibly followed by zero fill), or (when lenient)
    /// at corrupt data; and how many damaged rows were concealed.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="output"/> is smaller than <c>rows × ceil(width / 8)</c>.</exception>
    /// <exception cref="ImageCodecException">The data holds an invalid code, a run that leaves the row, or ends mid-row.</exception>
    public static CcittGroup3DecodeResult DecodeRows(
        ReadOnlySpan<byte> input, Span<byte> output, int width, int rows, CcittGroup3Options? options = null) =>
        DecodeRows(input, output, width, rows, options, scratch: null);

    /// <summary>
    /// <see cref="DecodeRows(ReadOnlySpan{byte}, Span{byte}, int, int, CcittGroup3Options?)"/> with reusable
    /// change-position buffers (null allocates fresh ones), checking for cancellation before every row.
    /// </summary>
    internal static CcittGroup3DecodeResult DecodeRows(
        ReadOnlySpan<byte> input, Span<byte> output, int width, int rows, CcittGroup3Options? options, CcittCoding.LineBuffers? scratch,
        CancellationToken cancellationToken = default)
    {
        int rowBytes = CcittCoding.CheckDecodeArguments(output.Length, width, rows, nameof(output));
        options ??= CcittGroup3Options.Default;
        CheckMode(options.Mode);
        if (rows == 0)
        {
            return new CcittGroup3DecodeResult(0, CcittGroup3StopReason.RowCount);
        }

        bool whiteIsOne = !options.BlackIs1;
        for (int y = 0; y < rows; y++)
        {
            CcittCoding.FillRow(output.Slice(y * rowBytes, rowBytes), width, whiteIsOne);
        }

        scratch ??= new CcittCoding.LineBuffers();
        scratch.Prepare(width);
        var reader = new CcittCoding.BitReader(input, options.ReverseBitOrder);
        bool modifiedHuffman = options.Mode == CcittGroup3Mode.ModifiedHuffman;
        bool requireEol = !modifiedHuffman && options.EndOfLine;
        int decoded = 0;
        int damaged = 0;
        bool previousRowDamaged = false;
        bool sawLeadingEol = false;
        while (decoded < rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A stream whose first row is preceded by an EOL is EOL-framed even when EOL codes are optional: then fill
            // bits and an EOL must be consumed before byte alignment can cut into them (see Synchronize).
            bool preferEol = options.EndOfLine || sawLeadingEol;
            long preSyncPos = reader.Position;
            if (Synchronize(ref reader, options, decoded, allowByteAlign: true, preferEol, out int eols) is { } stop)
            {
                return new CcittGroup3DecodeResult(decoded, stop, damaged);
            }

            if (decoded == 0 && eols > 0)
            {
                sawLeadingEol = true;
            }

            // ISO 32000-1 Table 11: with required EOL codes, an empty frame (an EOL followed straight by another EOL,
            // short of an RTC) is a damaged row when damaged rows are tolerated; otherwise extra EOL codes are skipped.
            if (decoded > 0 && requireEol && options.DamagedRowsBeforeError > 0)
            {
                for (int empty = 1; empty < eols; empty++)
                {
                    if (damaged >= options.DamagedRowsBeforeError)
                    {
                        if (options.Lenient)
                        {
                            return new CcittGroup3DecodeResult(decoded, CcittGroup3StopReason.CorruptData, damaged);
                        }

                        throw new ImageCodecException(
                            $"{Fmt}: row {decoded} is empty (two consecutive EOL codes), one damaged row more than the {options.DamagedRowsBeforeError} tolerated");
                    }

                    ConcealDamagedRow(output, rowBytes, decoded, scratch, ref previousRowDamaged);
                    damaged++;
                    decoded++;
                    if (decoded == rows)
                    {
                        return new CcittGroup3DecodeResult(decoded, CcittGroup3StopReason.RowCount, damaged);
                    }
                }
            }

            long rowStart = reader.Position;
            try
            {
                if (requireEol && eols == 0)
                {
                    throw new ImageCodecException($"{Fmt}: row {decoded} is not preceded by an EOL code");
                }

                DecodeLine(ref reader, scratch, width, options.Mode, decoded, options.Lenient);
            }
            catch (ImageCodecException ex) when (!ex.IsLimitExceeded)
            {
                // With EncodedByteAlign and optional EOLs, aligning to the byte boundary first is right for unframed
                // byte-aligned rows (where padding zeros plus a row's leading zeros can look like an EOL), but if that
                // fails and an EOL actually started mid-byte before the boundary, retry by consuming that EOL instead.
                if (!modifiedHuffman && options.EncodedByteAlign && !preferEol && (preSyncPos & 7) != 0)
                {
                    reader.Position = preSyncPos;
                    long preZeros = reader.CountZeros();
                    if (preZeros >= 11 && preZeros < reader.Remaining)
                    {
                        if (Synchronize(ref reader, options, decoded, allowByteAlign: false, preferEol: false, out _) is { } retryStop)
                        {
                            return new CcittGroup3DecodeResult(decoded, retryStop, damaged);
                        }

                        try
                        {
                            DecodeLine(ref reader, scratch, width, options.Mode, decoded, options.Lenient);
                            CcittCoding.RenderRow(scratch.Current, scratch.CurrentCount, output.Slice(decoded * rowBytes, rowBytes), width, whiteIsOne);
                            scratch.Swap();
                            previousRowDamaged = false;
                            decoded++;
                            continue;
                        }
                        catch (ImageCodecException) when (options.Lenient)
                        {
                            return new CcittGroup3DecodeResult(decoded, CcittGroup3StopReason.CorruptData, damaged);
                        }
                    }

                    reader.Position = rowStart;
                }

                // ISO 32000-1 Table 11: /DamagedRowsBeforeError applies only to EOL-framed rows (/EndOfLine true).
                if (requireEol && damaged < options.DamagedRowsBeforeError)
                {
                    ConcealDamagedRow(output, rowBytes, decoded, scratch, ref previousRowDamaged);
                    damaged++;
                    decoded++;
                    if (decoded == rows)
                    {
                        return new CcittGroup3DecodeResult(decoded, CcittGroup3StopReason.RowCount, damaged);
                    }

                    reader.Position = rowStart;
                    if (!reader.SkipPastNextEndOfLine())
                    {
                        return new CcittGroup3DecodeResult(decoded, CcittGroup3StopReason.EndOfData, damaged);
                    }

                    reader.Position -= 12;
                    continue;
                }

                if (options.Lenient)
                {
                    return new CcittGroup3DecodeResult(decoded, CcittGroup3StopReason.CorruptData, damaged);
                }

                throw;
            }

            CcittCoding.RenderRow(scratch.Current, scratch.CurrentCount, output.Slice(decoded * rowBytes, rowBytes), width, whiteIsOne);
            scratch.Swap();
            previousRowDamaged = false;
            decoded++;
        }

        return new CcittGroup3DecodeResult(decoded, CcittGroup3StopReason.RowCount, damaged);
    }

    /// <summary>
    /// Conceals damaged row <paramref name="row"/> (ISO 32000-1 Table 11): it repeats the preceding good row, which
    /// stays the 2D reference line; row 0 or a row following another damaged row is left white (the output starts
    /// white), and white becomes the reference line.
    /// </summary>
    private static void ConcealDamagedRow(Span<byte> output, int rowBytes, int row, CcittCoding.LineBuffers scratch, ref bool previousRowDamaged)
    {
        if (row > 0 && !previousRowDamaged)
        {
            output.Slice((row - 1) * rowBytes, rowBytes).CopyTo(output.Slice(row * rowBytes, rowBytes));
        }
        else
        {
            scratch.ResetReference();
        }

        previousRowDamaged = true;
    }

    /// <summary>The bytes of the two change-position buffers that decoding or encoding a row of <paramref name="width"/> pixels needs.</summary>
    internal static long ScratchBytes(int width) => CcittCoding.ScratchBytes(width);

    /// <summary>
    /// Decodes a Group 3 stream into a <c>Mono1</c> image (1 = white), checking <paramref name="limits"/> before
    /// allocating. Rows missing at the end of the data are left white.
    /// </summary>
    /// <param name="input">The Group 3 encoded data.</param>
    /// <param name="width">The image width in pixels.</param>
    /// <param name="height">The image height in rows.</param>
    /// <param name="options">Coding scheme, bit order, alignment and EOL handling; <see cref="CcittGroup3Options.BlackIs1"/>
    /// is ignored because the result always uses the <c>Mono1</c> polarity.</param>
    /// <param name="limits">Decode budgets (default <see cref="ImageDecodeLimits.Default"/>).</param>
    /// <exception cref="ImageCodecException">The data is corrupt or the image exceeds the limits.</exception>
    public static RasterImage DecodeImage(
        ReadOnlySpan<byte> input, int width, int height, CcittGroup3Options? options = null, ImageDecodeLimits? limits = null)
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
        Decode(input, pixels, width, height, (options ?? CcittGroup3Options.Default) with { BlackIs1 = false });
        return new RasterImage(width, height, PixelFormat.Mono1, pixels);
    }

    /// <summary>
    /// Encodes <paramref name="rows"/> packed rows (MSB-first, <c>ceil(width / 8)</c> bytes each, bit polarity per
    /// <see cref="CcittGroup3Options.BlackIs1"/>) as a Group 3 stream in the scheme of <see cref="CcittGroup3Options.Mode"/>.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="input"/> is smaller than <c>rows × ceil(width / 8)</c>.</exception>
    public static byte[] Encode(ReadOnlySpan<byte> input, int width, int rows, CcittGroup3Options? options = null) =>
        EncodeRows(input, width, rows, options, CancellationToken.None);

    /// <summary>Encodes an image (converted to <c>Mono1</c> first if needed, transparency over white) as a Group 3 stream.</summary>
    /// <param name="image">The image to encode.</param>
    /// <param name="options">Coding scheme, bit order, alignment, EOL and RTC; <see cref="CcittGroup3Options.BlackIs1"/>
    /// is ignored because the image's own polarity is used.</param>
    public static byte[] Encode(RasterImage image, CcittGroup3Options? options = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        RasterImage mono = CcittCoding.ToBilevel(image);
        return Encode(mono.ReadOnlyData, mono.Width, mono.Height, (options ?? CcittGroup3Options.Default) with { BlackIs1 = false });
    }

    /// <summary><see cref="Encode(ReadOnlySpan{byte}, int, int, CcittGroup3Options?)"/>, checking for cancellation before every row.</summary>
    internal static byte[] EncodeRows(ReadOnlySpan<byte> input, int width, int rows, CcittGroup3Options? options, CancellationToken cancellationToken)
    {
        int stride = CcittCoding.CheckEncodeArguments(input.Length, width, rows, nameof(input));
        options ??= CcittGroup3Options.Default;
        CheckMode(options.Mode);
        bool modifiedHuffman = options.Mode == CcittGroup3Mode.ModifiedHuffman;
        bool twoDimensional = options.Mode == CcittGroup3Mode.TwoDimensional;
        bool endOfLine = !modifiedHuffman && options.EndOfLine;
        bool alignEol = options.FillBitsBeforeEol || options.EncodedByteAlign;

        var writer = new CcittCoding.BitWriter((int)Math.Clamp((long)stride * rows / 8, 64, 1 << 20));
        var lines = new CcittCoding.LineBuffers();
        lines.Prepare(width);
        for (int y = 0; y < rows; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lines.CurrentCount = CcittCoding.FindChanges(input.Slice(y * stride, stride), width, options.BlackIs1, lines.Current);
            if (endOfLine)
            {
                writer.WriteEndOfLine(alignEol);
            }
            else if (modifiedHuffman || options.EncodedByteAlign)
            {
                writer.AlignToByte();
            }

            if (twoDimensional && y % options.K != 0)
            {
                writer.Write(0, 1);
                CcittCoding.Encode2DLine(writer, lines, width);
            }
            else
            {
                if (twoDimensional)
                {
                    writer.Write(1, 1);
                }

                CcittCoding.Encode1DLine(writer, lines, width);
            }

            lines.Swap();
        }

        if (!modifiedHuffman && options.EndOfBlock)
        {
            for (int i = 0; i < RtcLength; i++)
            {
                writer.WriteEndOfLine(alignEol && i == 0);
                if (twoDimensional)
                {
                    writer.Write(1, 1);
                }
            }
        }

        return writer.ToArray(options.ReverseBitOrder);
    }

    // ---------------------------------------------------------------------------------------------------------

    private static void CheckMode(CcittGroup3Mode mode)
    {
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown CCITT Group 3 mode.");
        }
    }

    /// <summary>
    /// Moves to the start of the next row. Modified Huffman: to the next byte boundary, stopping when only zero
    /// padding is left (it has no EOL codes or RTC). T.4 modes: to the next byte boundary where rows are aligned
    /// (unless an EOL starts before it), then past any fill bits and EOL codes. Returns the reason to stop when the
    /// data ends here (only zero bits left) or after an RTC (six consecutive EOL codes, with their tag bits in
    /// two-dimensional mode), else null; <paramref name="eols"/> counts the EOL codes skipped. With
    /// <paramref name="preferEol"/> (the stream is EOL-framed) byte alignment is skipped when fill bits and an EOL
    /// follow, so it never cuts into them; otherwise rows are aligned first. Fill bits may precede only the first
    /// codeword of an RTC: its codewords must follow one another directly (T.4 §4.2.3–4.2.4).
    /// </summary>
    private static CcittGroup3StopReason? Synchronize(
        ref CcittCoding.BitReader reader, CcittGroup3Options options, int decodedRows, bool allowByteAlign, bool preferEol, out int eols)
    {
        eols = 0;
        if (options.Mode == CcittGroup3Mode.ModifiedHuffman)
        {
            if (decodedRows > 0)
            {
                reader.AlignToByte();
            }

            return reader.RestIsZero() ? CcittGroup3StopReason.EndOfData : null;
        }

        if (allowByteAlign && options.EncodedByteAlign && (!preferEol || reader.CountZeros() < 11))
        {
            reader.AlignToByte();
        }

        bool twoDimensional = options.Mode == CcittGroup3Mode.TwoDimensional;
        int rtcCount = 0;
        while (true)
        {
            long zeros = reader.CountZeros();
            if (zeros >= reader.Remaining)
            {
                return CcittGroup3StopReason.EndOfData;
            }

            if (zeros < 11)
            {
                return null; // no valid row starts with more than 7 zero bits, so this is row data
            }

            reader.Position += zeros + 1; // fill bits and the EOL code
            eols++;

            if (rtcCount > 0 && zeros != 11)
            {
                rtcCount = 0; // fill bits between codewords: this EOL can only start a new RTC
            }

            if (!twoDimensional)
            {
                rtcCount++;
                if (rtcCount >= RtcLength)
                {
                    return CcittGroup3StopReason.EndOfBlock;
                }

                continue;
            }

            // Two-dimensional T.4: each RTC codeword is EOL followed by a 1 tag bit (T.4 §4.2.4).
            if (reader.RestIsZero())
            {
                return CcittGroup3StopReason.EndOfData;
            }

            if (reader.Peek(1) != 1)
            {
                return null; // 2D row tag bit (0): leave it for DecodeLine
            }

            long tagPosition = reader.Position;
            reader.Skip(1);
            rtcCount++;
            if (rtcCount >= RtcLength)
            {
                return CcittGroup3StopReason.EndOfBlock;
            }

            long afterTagZeros = reader.CountZeros();
            if (afterTagZeros >= reader.Remaining)
            {
                return CcittGroup3StopReason.EndOfData; // truncated RTC (EOL + 1 followed only by zeros)
            }

            if (afterTagZeros >= 11)
            {
                continue; // another EOL follows immediately
            }

            // Row data follows this 1 tag bit: rewind so DecodeLine reads it.
            reader.Position = tagPosition;
            return null;
        }
    }

    /// <summary>
    /// Decodes one row: its tag bit in two-dimensional mode, then the row one- or two-dimensionally. The first row
    /// (<paramref name="row"/> 0) of a two-dimensional stream must be coded one-dimensionally in strict mode (T.4
    /// §4.2.1.2); in lenient mode a two-dimensionally coded first row is decoded against the imaginary all-white row.
    /// </summary>
    private static void DecodeLine(ref CcittCoding.BitReader reader, CcittCoding.LineBuffers lines, int width, CcittGroup3Mode mode, int row, bool lenient)
    {
        if (mode == CcittGroup3Mode.TwoDimensional)
        {
            if (reader.Remaining < 1)
            {
                throw new ImageCodecException($"{Fmt}: the data ends in the middle of a row");
            }

            int tag = reader.Peek(1);
            reader.Skip(1);
            if (tag == 0)
            {
                if (row == 0 && !lenient)
                {
                    throw new ImageCodecException($"{Fmt}: the first row is coded two-dimensionally (tag bit 0); T.4 requires it to be one-dimensional");
                }

                CcittCoding.Decode2DLine(ref reader, lines, width, Fmt);
                return;
            }
        }

        CcittCoding.Decode1DLine(ref reader, lines, width, Fmt);
    }
}
