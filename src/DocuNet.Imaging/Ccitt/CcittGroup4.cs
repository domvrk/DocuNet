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

    /// <summary>The 24-bit end-of-facsimile-block marker: two EOL codes.</summary>
    private const int EndOfFacsimileBlock = (CcittCoding.EndOfLine << 12) | CcittCoding.EndOfLine;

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
    /// change-position buffers (null allocates fresh ones), checking for cancellation before every row.
    /// </summary>
    internal static CcittGroup4DecodeResult DecodeRows(
        ReadOnlySpan<byte> input, Span<byte> output, int width, int rows, CcittGroup4Options? options, CcittCoding.LineBuffers? scratch,
        CancellationToken cancellationToken = default)
    {
        int rowBytes = CcittCoding.CheckDecodeArguments(output.Length, width, rows, nameof(output));
        options ??= CcittGroup4Options.Default;
        if (rows == 0)
        {
            return new CcittGroup4DecodeResult(0, CcittGroup4StopReason.RowCount);
        }

        bool whiteIsOne = !options.BlackIs1;
        for (int y = 0; y < rows; y++)
        {
            CcittCoding.FillRow(output.Slice(y * rowBytes, rowBytes), width, whiteIsOne);
        }

        scratch ??= new CcittCoding.LineBuffers();
        scratch.Prepare(width);
        var reader = new CcittCoding.BitReader(input, options.ReverseBitOrder);
        int decoded = 0;
        while (decoded < rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (CheckEnd(ref reader, options.EncodedByteAlign) is { } stop)
            {
                return new CcittGroup4DecodeResult(decoded, stop);
            }

            if (options.Lenient)
            {
                try
                {
                    CcittCoding.Decode2DLine(ref reader, scratch, width, Fmt);
                }
                catch (ImageCodecException ex) when (!ex.IsLimitExceeded)
                {
                    return new CcittGroup4DecodeResult(decoded, CcittGroup4StopReason.CorruptData);
                }
            }
            else
            {
                CcittCoding.Decode2DLine(ref reader, scratch, width, Fmt);
            }

            CcittCoding.RenderRow(scratch.Current, scratch.CurrentCount, output.Slice(decoded * rowBytes, rowBytes), width, whiteIsOne);
            scratch.Swap();
            decoded++;
        }

        return new CcittGroup4DecodeResult(decoded, CcittGroup4StopReason.RowCount);
    }

    /// <summary>The bytes of the two change-position buffers that decoding or encoding a row of <paramref name="width"/> pixels needs.</summary>
    internal static long ScratchBytes(int width) => CcittCoding.ScratchBytes(width);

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
    public static byte[] Encode(ReadOnlySpan<byte> input, int width, int rows, CcittGroup4Options? options = null) =>
        EncodeRows(input, width, rows, options, CancellationToken.None);

    /// <summary>Encodes an image (converted to <c>Mono1</c> first if needed, transparency over white) as a Group 4 stream.</summary>
    /// <param name="image">The image to encode.</param>
    /// <param name="options">Bit order, row alignment and EOFB; <see cref="CcittGroup4Options.BlackIs1"/> is ignored
    /// because the image's own polarity is used.</param>
    public static byte[] Encode(RasterImage image, CcittGroup4Options? options = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        RasterImage mono = CcittCoding.ToBilevel(image);
        return Encode(mono.ReadOnlyData, mono.Width, mono.Height, (options ?? CcittGroup4Options.Default) with { BlackIs1 = false });
    }

    /// <summary><see cref="Encode(ReadOnlySpan{byte}, int, int, CcittGroup4Options?)"/>, checking for cancellation before every row.</summary>
    internal static byte[] EncodeRows(ReadOnlySpan<byte> input, int width, int rows, CcittGroup4Options? options, CancellationToken cancellationToken)
    {
        int stride = CcittCoding.CheckEncodeArguments(input.Length, width, rows, nameof(input));
        options ??= CcittGroup4Options.Default;
        var writer = new CcittCoding.BitWriter((int)Math.Clamp((long)stride * rows / 8, 64, 1 << 20));
        var lines = new CcittCoding.LineBuffers();
        lines.Prepare(width);
        for (int y = 0; y < rows; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (options.EncodedByteAlign)
            {
                writer.AlignToByte();
            }

            lines.CurrentCount = CcittCoding.FindChanges(input.Slice(y * stride, stride), width, options.BlackIs1, lines.Current);
            CcittCoding.Encode2DLine(writer, lines, width);
            lines.Swap();
        }

        if (options.EndOfBlock)
        {
            writer.Write(CcittCoding.EndOfLine, 12);
            writer.Write(CcittCoding.EndOfLine, 12);
        }

        return writer.ToArray(options.ReverseBitOrder);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Decoding
    // ---------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Checks for the end of the coded rows before a row: a complete EOFB (consumed), or data exhausted on a row
    /// boundary (allowing zero padding). Returns null when another row follows. With byte-aligned rows the EOFB is
    /// looked for both right after the previous row and at the next byte boundary, so aligning never skips into it.
    /// </summary>
    private static CcittGroup4StopReason? CheckEnd(ref CcittCoding.BitReader reader, bool byteAlign)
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
    private static bool TryReadEndOfBlock(ref CcittCoding.BitReader reader)
    {
        if (reader.Remaining < 24 || reader.Peek(24) != EndOfFacsimileBlock)
        {
            return false;
        }

        reader.Skip(24);
        return true;
    }
}
