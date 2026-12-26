using DocuNet.Pdf.Objects;

namespace DocuNet.Pdf.Filters;

/// <summary>
/// What a caller's own filters made of structural streams while a document was being opened, so that opening it again
/// (after the first attempt needed bytes that were not held) does not run them again. Results are found by the data and
/// parameters given to the filters, never by position, so they also hold when the input changed in between.
/// </summary>
/// <remarks>Limit violations and cancellations are not kept: they end the opening. Not thread-safe.</remarks>
internal sealed class PdfDecodeMemo
{
    private readonly Dictionary<Key, Result> _results = [];

    /// <summary>Returns the result kept for the same input, charging <paramref name="meter"/> as the first time, or runs <paramref name="decode"/>.</summary>
    /// <exception cref="PdfFilterException">The stream cannot be decoded, now or the first time.</exception>
    public PdfDecodedStream GetOrDecode(
        ReadOnlyMemory<byte> data, IReadOnlyList<PdfFilterStep> filters, bool tolerateChecksum, PdfDecodeMeter meter, Func<PdfDecodedStream> decode)
    {
        var key = new Key(data, filters, tolerateChecksum);
        if (_results.TryGetValue(key, out Result? kept))
        {
            meter.Charge(kept.Charged);
            if (kept.ChecksumMismatch)
            {
                meter.ReportChecksumMismatch();
            }

            return kept.Decoded ?? throw new PdfFilterException(kept.Failure!.Message, kept.Failure);
        }

        long used = meter.Used;
        bool mismatchBefore = meter.ChecksumMismatchFound;
        PdfDecodedStream? decoded = null;
        PdfFilterException? failure = null;
        try
        {
            decoded = decode();
            return decoded;
        }
        catch (PdfFilterException ex) when (!ex.IsLimitExceeded)
        {
            failure = ex;
            throw;
        }
        finally
        {
            if (decoded is not null || failure is not null)
            {
                // The key must not keep the whole parse window alive.
                Key stored = Parsing.PdfByteSource.IsSmallSliceOfLargerArray(data) ? key with { Data = data.ToArray() } : key;
                _results[stored] = new Result(decoded, failure, meter.Used - used, !mismatchBefore && meter.ChecksumMismatchFound);
            }
        }
    }

    private sealed record Result(PdfDecodedStream? Decoded, PdfFilterException? Failure, long Charged, bool ChecksumMismatch);

    private readonly record struct Key(ReadOnlyMemory<byte> Data, IReadOnlyList<PdfFilterStep> Filters, bool TolerateChecksum)
    {
        public bool Equals(Key other) =>
            TolerateChecksum == other.TolerateChecksum
            && Filters.Count == other.Filters.Count
            && Data.Span.SequenceEqual(other.Data.Span)
            && Filters.Zip(other.Filters).All(p => p.First.Name == p.Second.Name && AreSame(p.First.DecodeParms, p.Second.DecodeParms));

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.AddBytes(Data.Span);
            hash.Add(Filters.Count);
            return hash.ToHashCode();
        }

        /// <summary>Whether two parsed objects have the same content (their nesting is bounded by the parser).</summary>
        private static bool AreSame(PdfObject? a, PdfObject? b) => (a, b) switch
        {
            (PdfDictionary x, PdfDictionary y) => x.Count == y.Count && x.All(e => y.TryGetValue(e.Key, out PdfObject? value) && AreSame(e.Value, value)),
            (PdfArray x, PdfArray y) => x.Count == y.Count && x.Zip(y).All(p => AreSame(p.First, p.Second)),
            (PdfString x, PdfString y) => x.IsHex == y.IsHex && x.Bytes.Span.SequenceEqual(y.Bytes.Span),
            _ => Equals(a, b),
        };
    }
}
