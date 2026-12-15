namespace DocuNet.Imaging.Ccitt;

/// <summary>The three CCITT Group 3 coding schemes.</summary>
public enum CcittGroup3Mode
{
    /// <summary>
    /// CCITT 1D Modified Huffman run-length encoding (TIFF <c>Compression = 2</c>, TIFF 6.0 §10): one-dimensional runs
    /// only, no EOL codes, every row starting on a byte boundary.
    /// </summary>
    ModifiedHuffman,

    /// <summary>
    /// ITU-T T.4 one-dimensional coding (TIFF <c>Compression = 3</c> with <c>T4Options</c> bit 0 clear, PDF
    /// <c>/CCITTFaxDecode</c> with <c>/K 0</c>): Modified Huffman runs, rows separated by EOL codes, ended by RTC.
    /// </summary>
    OneDimensional,

    /// <summary>
    /// ITU-T T.4 two-dimensional coding (TIFF <c>Compression = 3</c> with <c>T4Options</c> bit 0 set, PDF
    /// <c>/CCITTFaxDecode</c> with <c>/K &gt; 0</c>): every row starts with a tag bit, <c>1</c> for a one-dimensionally
    /// coded row and <c>0</c> for a row coded against the row above in Pass/Horizontal/Vertical modes.
    /// </summary>
    TwoDimensional,
}

/// <summary>Bit-level options of a CCITT Group 3 (ITU-T T.4) stream, as declared by its TIFF or PDF container.</summary>
public sealed record CcittGroup3Options
{
    private readonly int _k = 4;
    private readonly int _damagedRowsBeforeError;

    /// <summary>
    /// The defaults: T.4 one-dimensional coding with EOL codes and RTC, 1 bits white (the <c>Mono1</c> convention),
    /// MSB-first, unaligned rows, no fill bits.
    /// </summary>
    public static CcittGroup3Options Default { get; } = new();

    /// <summary>The coding scheme (default <see cref="CcittGroup3Mode.OneDimensional"/>).</summary>
    public CcittGroup3Mode Mode { get; init; } = CcittGroup3Mode.OneDimensional;

    /// <summary>
    /// Encoder only, for <see cref="CcittGroup3Mode.TwoDimensional"/>: every <c>K</c>-th row (starting with the first)
    /// is coded one-dimensionally and the <c>K − 1</c> rows after it two-dimensionally, as with PDF's <c>/K</c>
    /// (default 4; ITU-T T.4 recommends 2 for standard and 4 for fine vertical resolution). 1 codes every row
    /// one-dimensionally (each still tagged). The decoder follows each row's tag bit and ignores this value.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than 1.</exception>
    public int K
    {
        get => _k;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _k = value;
        }
    }

    /// <summary>
    /// When true, 1 bits in the packed rows are black and 0 bits white (PDF <c>/BlackIs1 true</c>, or the raw
    /// samples of a TIFF, where the code's white is always sample 0). When false (the default) 1 bits are white,
    /// matching <c>Mono1</c> and PDF's default <c>/BlackIs1 false</c>.
    /// </summary>
    public bool BlackIs1 { get; init; }

    /// <summary>
    /// When true, the coded bytes are filled least-significant bit first (TIFF <c>FillOrder</c> 2). The default is
    /// most-significant bit first (TIFF <c>FillOrder</c> 1, and always in PDF).
    /// </summary>
    public bool ReverseBitOrder { get; init; }

    /// <summary>
    /// When true, every coded row starts on a byte boundary (PDF <c>/EncodedByteAlign true</c>): with EOL codes the
    /// encoder pads with 0 bits before each EOL so that it ends on a byte boundary, without them it pads before each
    /// row. The decoder skips to the next byte boundary after each row, unless an EOL code already starts before it
    /// (whether or not <see cref="EndOfLine"/> requires EOL codes). Implied by
    /// <see cref="CcittGroup3Mode.ModifiedHuffman"/>.
    /// </summary>
    public bool EncodedByteAlign { get; init; }

    /// <summary>
    /// T.4 modes only. Encoder: when true (the default) every row is preceded by an EOL code. Decoder: when true every
    /// row must be preceded by an EOL code (PDF <c>/EndOfLine true</c>); when false EOL codes are optional and skipped
    /// wherever they appear between rows.
    /// </summary>
    public bool EndOfLine { get; init; } = true;

    /// <summary>
    /// T.4 modes only. Encoder: when true (the default) the stream ends with RTC (return to control: six EOL codes,
    /// each followed by a <c>1</c> tag bit in two-dimensional mode). The decoder always accepts streams with or without
    /// it; six consecutive EOL codes end the data (<see cref="CcittGroup3StopReason.EndOfBlock"/>), while fewer are
    /// skipped (or counted as empty damaged rows between rows when <see cref="EndOfLine"/> is true and
    /// <see cref="DamagedRowsBeforeError"/> is positive).
    /// </summary>
    public bool EndOfBlock { get; init; } = true;

    /// <summary>
    /// Encoder only, T.4 modes (TIFF <c>T4Options</c> bit 2): 0 fill bits are added before every EOL code so that the
    /// EOL ends on a byte boundary. The decoder always accepts fill bits before an EOL.
    /// </summary>
    public bool FillBitsBeforeEol { get; init; }

    /// <summary>
    /// Decoder only, T.4 modes with <see cref="EndOfLine"/> true (ISO 32000-1 Table 11): how many damaged rows are
    /// tolerated (PDF <c>/DamagedRowsBeforeError</c>). A damaged row (one that fails to decode, or an empty frame between
    /// two EOL codes after the first row) is concealed by repeating the preceding good row, which stays the reference
    /// line; row 0 and a row following another damaged row fall back to white, and white becomes the reference line.
    /// Decoding resumes at the next EOL; one damaged row more than this ends decoding (with an exception, or with
    /// <see cref="CcittGroup3StopReason.CorruptData"/> when <see cref="Lenient"/>). Ignored when EOL codes are optional.
    /// Default 0.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public int DamagedRowsBeforeError
    {
        get => _damagedRowsBeforeError;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _damagedRowsBeforeError = value;
        }
    }

    /// <summary>
    /// Decoder only: when true, invalid or truncated coded data ends decoding instead of throwing. The rows decoded
    /// before the damage are kept, the damaged row and every row after it stay white, and
    /// <see cref="CcittGroup3DecodeResult.StopReason"/> is <see cref="CcittGroup3StopReason.CorruptData"/>. Buffer and
    /// size checks are unaffected.
    /// </summary>
    public bool Lenient { get; init; }
}
