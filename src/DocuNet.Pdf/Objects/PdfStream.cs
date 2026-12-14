namespace DocuNet.Pdf.Objects;

/// <summary>
/// A PDF stream: a dictionary describing the data, followed by <c>stream</c> ... <c>endstream</c> bytes.
/// </summary>
/// <remarks>
/// <see cref="RawData"/> holds the bytes exactly as stored in the file, i.e. still <em>encoded</em> by the
/// filters listed in <c>/Filter</c>. Use <c>PdfDocument.DecodeStream</c> or
/// <see cref="Filters.PdfFilterPipeline"/> to obtain decoded bytes.
/// </remarks>
public sealed class PdfStream : PdfObject
{
    /// <summary>Creates a stream from its dictionary and raw (encoded) bytes.</summary>
    public PdfStream(PdfDictionary dictionary, ReadOnlyMemory<byte> rawData)
    {
        ArgumentNullException.ThrowIfNull(dictionary);
        Dictionary = dictionary;
        RawData = rawData;
    }

    /// <summary>The stream dictionary (<c>/Length</c>, <c>/Filter</c>, <c>/DecodeParms</c>, ...).</summary>
    public PdfDictionary Dictionary { get; }

    /// <summary>The encoded stream bytes, exactly as they appear between <c>stream</c> and <c>endstream</c>.</summary>
    public ReadOnlyMemory<byte> RawData { get; }

    /// <inheritdoc />
    public override string ToString() => $"{Dictionary} stream[{RawData.Length} bytes]";
}
