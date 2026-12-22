namespace DocuNet.Pdf.Parsing;

/// <summary>
/// The work budget of a scan that parses speculatively, where one malformed construct (an unterminated string, a
/// comment without a line end, a stream without <c>endstream</c>) can make every attempt read to the end of the file:
/// lexers and searches sharing it count the bytes they look at.
/// </summary>
/// <param name="limit">The most bytes to look at in total.</param>
/// <param name="cancellationToken">Stops the scan when cancelled.</param>
internal sealed class PdfScanBudget(long limit, CancellationToken cancellationToken = default)
{
    private long _used;

    /// <summary>True once the limit was exceeded; recovery code must then stop rather than try the next candidate.</summary>
    public bool IsExhausted => _used > limit;

    /// <summary>Counts <paramref name="bytes"/> examined bytes.</summary>
    /// <exception cref="PdfParseException">The budget is exceeded (<see cref="IsExhausted"/> is then true).</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public void Charge(long bytes)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _used += Math.Max(0, bytes);
        if (IsExhausted)
        {
            throw new PdfParseException("The file is too damaged: rebuilding its cross-reference data exceeds the work limit");
        }
    }
}
