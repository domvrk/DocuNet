namespace DocuNet.Pdf.Filters;

/// <summary>
/// Per-decode settings handed to every <see cref="IPdfStreamFilter"/>: the output budget and how to treat corrupt data.
/// </summary>
/// <remarks>
/// A few hundred bytes of hostile Flate or LZW data can expand to gigabytes ("decompression bombs"), so every
/// filter checks <see cref="MaxDecodedBytes"/> <em>before</em> it grows its output and throws
/// <see cref="PdfFilterException"/> once the budget would be exceeded.
/// </remarks>
public readonly struct PdfFilterContext
{
    private readonly int _maxDecodedBytes;

    /// <summary>Creates a context.</summary>
    /// <param name="maxDecodedBytes">The largest output a single filter may produce (must be positive).</param>
    /// <param name="strict">
    /// True to reject damaged data outright (used for structural streams such as xref and object streams);
    /// false to keep whatever could be recovered (useful for content and image streams).
    /// </param>
    public PdfFilterContext(int maxDecodedBytes, bool strict = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxDecodedBytes);
        _maxDecodedBytes = maxDecodedBytes;
        Strict = strict;
    }

    /// <summary>Lenient decoding with the default budget of <see cref="PdfFilterPipeline.DefaultMaxDecodedStreamBytes"/>.</summary>
    public static PdfFilterContext Default => new(PdfFilterPipeline.DefaultMaxDecodedStreamBytes);

    /// <summary>The largest number of bytes one filter may output (the default budget if this is a <c>default</c> struct).</summary>
    public int MaxDecodedBytes => _maxDecodedBytes > 0 ? _maxDecodedBytes : PdfFilterPipeline.DefaultMaxDecodedStreamBytes;

    /// <summary>True to reject damaged data instead of returning a partial result.</summary>
    public bool Strict { get; }

    /// <summary>The budget shared with other decodes that the output is also counted against, if any.</summary>
    internal PdfDecodeMeter? Meter { get; init; }

    /// <summary>
    /// With <see cref="Strict"/>: accept Flate data whose compressed blocks are complete although its Adler-32 checksum is
    /// wrong or missing, noting that in <see cref="PdfDecodeMeter.ChecksumMismatchFound"/>.
    /// </summary>
    internal bool TolerateChecksum { get; init; }

    /// <summary>
    /// The size of the filter's output (after any predictor) when the caller knows it, e.g. from an image's dimensions;
    /// otherwise 0. It only sizes buffers: the actual output may be shorter or longer, and the budget is unaffected.
    /// </summary>
    internal long ExpectedDecodedBytes { get; init; }

    /// <summary>Throws if an output of <paramref name="size"/> bytes would exceed <see cref="MaxDecodedBytes"/>.</summary>
    /// <exception cref="PdfFilterException">The budget is exceeded.</exception>
    public void EnsureWithinBudget(long size, string filterName)
    {
        if (size > MaxDecodedBytes)
        {
            throw new PdfFilterException($"{filterName}: decoded data exceeds the limit of {MaxDecodedBytes} bytes") { IsLimitExceeded = true };
        }
    }
}
