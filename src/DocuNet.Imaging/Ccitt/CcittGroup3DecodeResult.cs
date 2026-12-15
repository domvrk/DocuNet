namespace DocuNet.Imaging.Ccitt;

/// <summary>Why <see cref="CcittGroup3.DecodeRows(ReadOnlySpan{byte}, Span{byte}, int, int, CcittGroup3Options?)"/> stopped.</summary>
public enum CcittGroup3StopReason
{
    /// <summary>All requested rows were decoded (anything after them, such as RTC, is not read).</summary>
    RowCount,

    /// <summary>A return-to-control marker (six consecutive EOL codes) ended the stream before the requested rows.</summary>
    EndOfBlock,

    /// <summary>The data ended on a row boundary (optionally followed by zero fill) without an RTC marker.</summary>
    EndOfData,

    /// <summary>
    /// Lenient decoding only (<see cref="CcittGroup3Options.Lenient"/>): invalid or truncated data ended decoding; the
    /// rows before it were kept and the rest left white.
    /// </summary>
    CorruptData,
}

/// <summary>The outcome of decoding a CCITT Group 3 stream.</summary>
/// <param name="Rows">The number of rows decoded (including concealed damaged rows).</param>
/// <param name="StopReason">Why decoding stopped.</param>
/// <param name="DamagedRows">
/// The rows that could not be decoded (or were empty frames between two EOL codes), were concealed (a copy of the
/// preceding good row, or white for row 0 and for consecutive damaged rows) and skipped up to the next EOL code (at most
/// <see cref="CcittGroup3Options.DamagedRowsBeforeError"/>).
/// </param>
public readonly record struct CcittGroup3DecodeResult(int Rows, CcittGroup3StopReason StopReason, int DamagedRows = 0);
