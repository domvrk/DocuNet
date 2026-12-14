namespace DocuNet.Imaging.Ccitt;

/// <summary>Bit-level options of a CCITT Group 4 (ITU-T T.6) stream, as declared by its TIFF or PDF container.</summary>
public sealed record CcittGroup4Options
{
    /// <summary>The defaults: 1 bits are white (the <c>Mono1</c> convention), MSB-first, unaligned rows, EOFB written.</summary>
    public static CcittGroup4Options Default { get; } = new();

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

    /// <summary>When true, every coded row starts on a byte boundary (PDF <c>/EncodedByteAlign true</c>).</summary>
    public bool EncodedByteAlign { get; init; }

    /// <summary>
    /// Encoder only: when true (the default) the stream ends with the end-of-facsimile-block marker (two EOL codes).
    /// The decoder always accepts streams with or without it.
    /// </summary>
    public bool EndOfBlock { get; init; } = true;

    /// <summary>
    /// Decoder only: when true, invalid or truncated coded data (a stream that ends in the middle of a row, an invalid
    /// code) ends decoding instead of throwing. The rows decoded before the damage are kept, the damaged row and every
    /// row after it stay white, and <see cref="CcittGroup4DecodeResult.StopReason"/> is
    /// <see cref="CcittGroup4StopReason.CorruptData"/>. Buffer and size checks are unaffected.
    /// </summary>
    public bool Lenient { get; init; }
}
