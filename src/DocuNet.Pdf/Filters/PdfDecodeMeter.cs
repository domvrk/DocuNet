namespace DocuNet.Pdf.Filters;

/// <summary>
/// Counts the bytes produced by stream decodes that share one budget (every filter step counts, also of a decode that
/// fails later) and stops them once <paramref name="limit"/> is exceeded or <see cref="CancellationToken"/> is cancelled.
/// </summary>
/// <param name="limit">The most bytes all decodes together may produce.</param>
/// <param name="cancellationToken">Stops decoding when cancelled.</param>
internal sealed class PdfDecodeMeter(long limit, CancellationToken cancellationToken = default)
{
    /// <summary>The bytes produced so far.</summary>
    public long Used { get; set; }

    /// <summary>The token checked while decoding.</summary>
    public CancellationToken CancellationToken { get; set; } = cancellationToken;

    /// <summary>
    /// True (lenient documents) when object streams may have a wrong or missing Adler-32 checksum after complete data.
    /// </summary>
    public bool TolerateObjectStreamChecksums { get; init; }

    /// <summary>True once data with a wrong or missing checksum was accepted (see <see cref="PdfFilterContext.TolerateChecksum"/>).</summary>
    public bool ChecksumMismatchFound { get; set; }

    /// <summary>Keeps the results of a caller's filters while a document that may have to be opened twice is opened, else null.</summary>
    public PdfDecodeMemo? Memo { get; set; }

    /// <summary>Notes that data with a wrong or missing checksum was accepted.</summary>
    public void ReportChecksumMismatch() => ChecksumMismatchFound = true;

    /// <summary>A meter that only observes <paramref name="cancellationToken"/>, or null when it can never be cancelled.</summary>
    public static PdfDecodeMeter? ForCancellation(CancellationToken cancellationToken) =>
        cancellationToken.CanBeCanceled ? new PdfDecodeMeter(long.MaxValue, cancellationToken) : null;

    /// <summary>Counts <paramref name="bytes"/> decoded bytes.</summary>
    /// <exception cref="PdfFilterException">The budget is exceeded (a limit violation).</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public void Charge(long bytes)
    {
        CancellationToken.ThrowIfCancellationRequested();
        Used = Math.Min(Used, long.MaxValue - bytes) + bytes;
        if (Used > limit)
        {
            throw new PdfFilterException(
                $"The object and cross-reference streams of the document exceed the total limit of {limit} decoded bytes")
            {
                IsLimitExceeded = true,
            };
        }
    }
}
