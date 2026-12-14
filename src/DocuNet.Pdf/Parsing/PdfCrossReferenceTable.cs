using DocuNet.Pdf.Objects;

namespace DocuNet.Pdf.Parsing;

/// <summary>
/// The merged cross-reference data of a whole file: one entry per object number plus the trailer.
/// </summary>
/// <remarks>
/// A file that was updated incrementally contains several xref sections chained by <c>/Prev</c>.
/// <see cref="PdfXrefReader"/> merges them so that <b>the newest entry for each object number wins</b>;
/// this class exposes the result.
/// </remarks>
internal sealed class PdfCrossReferenceTable
{
    private readonly Dictionary<int, PdfXrefEntry> _entries;

    internal PdfCrossReferenceTable(Dictionary<int, PdfXrefEntry> entries, PdfDictionary trailer, bool wasRebuilt)
    {
        _entries = entries;
        Entries = entries.AsReadOnly();
        Trailer = trailer;
        WasRebuilt = wasRebuilt;
    }

    /// <summary>
    /// The trailer dictionary (<c>/Root</c>, <c>/Info</c>, <c>/Size</c>, <c>/ID</c>, ...). For incremental updates
    /// the newest trailer's keys take precedence; keys only present in older trailers are kept.
    /// </summary>
    public PdfDictionary Trailer { get; }

    /// <summary>True if the xref data was damaged and was reconstructed by scanning the file for objects.</summary>
    public bool WasRebuilt { get; }

    /// <summary>The number of object numbers with an entry.</summary>
    public int Count => _entries.Count;

    /// <summary>All entries, keyed by object number.</summary>
    public IReadOnlyDictionary<int, PdfXrefEntry> Entries { get; }

    /// <summary>Looks up the entry for <paramref name="objectNumber"/>.</summary>
    public bool TryGetEntry(int objectNumber, out PdfXrefEntry entry) => _entries.TryGetValue(objectNumber, out entry);
}
