namespace DocuNet.Pdf.Filters;

/// <summary>The result of running a stream through a <see cref="PdfFilterPipeline"/>.</summary>
/// <remarks>
/// Decoding stops in front of image codecs such as <c>/DCTDecode</c> (JPEG) or <c>/JPXDecode</c> (JPEG 2000):
/// those bytes are complete image files meant for an image decoder, not for the PDF filter chain. In that case
/// <see cref="Data"/> contains the codec's input (e.g. the raw JPEG bytes, <c>FF D8 ... FF D9</c>) and
/// <see cref="RemainingFilters"/> lists the codec filter(s) still to be applied.
/// </remarks>
public sealed class PdfDecodedStream
{
    internal PdfDecodedStream(byte[] data, IReadOnlyList<PdfFilterStep> remainingFilters)
    {
        Data = data;
        RemainingFilters = remainingFilters;
    }

    /// <summary>The decoded bytes (or the input of the first remaining image codec).</summary>
    public byte[] Data { get; }

    /// <summary>Filters not applied because they are image codecs; empty when fully decoded.</summary>
    public IReadOnlyList<PdfFilterStep> RemainingFilters { get; }

    /// <summary>True when every filter was applied.</summary>
    public bool IsFullyDecoded => RemainingFilters.Count == 0;
}
