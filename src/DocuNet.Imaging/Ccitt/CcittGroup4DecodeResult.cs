namespace DocuNet.Imaging.Ccitt;

/// <summary>Why <see cref="CcittGroup4.DecodeRows(ReadOnlySpan{byte}, Span{byte}, int, int, CcittGroup4Options?)"/> stopped.</summary>
public enum CcittGroup4StopReason
{
    /// <summary>All requested rows were decoded (any EOFB after them is not read).</summary>
    RowCount,

    /// <summary>A complete end-of-facsimile-block marker (two EOL codes) ended the stream before the requested rows.</summary>
    EndOfBlock,

    /// <summary>The data ended on a row boundary (optionally followed by zero fill) without an EOFB marker.</summary>
    EndOfData,

    /// <summary>
    /// Lenient decoding only (<see cref="CcittGroup4Options.Lenient"/>): invalid or truncated data ended decoding; the
    /// rows before it were kept and the rest left white.
    /// </summary>
    CorruptData,
}

/// <summary>The outcome of decoding a CCITT Group 4 stream.</summary>
/// <param name="Rows">The number of rows decoded.</param>
/// <param name="StopReason">Why decoding stopped.</param>
public readonly record struct CcittGroup4DecodeResult(int Rows, CcittGroup4StopReason StopReason);
