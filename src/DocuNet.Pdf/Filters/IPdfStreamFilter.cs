using DocuNet.Pdf.Objects;

namespace DocuNet.Pdf.Filters;

/// <summary>
/// A stream filter (ISO 32000-1, §7.4) that reverses one encoding step listed in a stream's <c>/Filter</c> entry.
/// </summary>
/// <remarks>
/// Filters are registered explicitly in a <see cref="PdfFilterPipeline"/> (no reflection), which keeps the
/// library trimming- and Native-AOT-friendly. Implementations must be stateless and thread-safe, and must enforce
/// <see cref="PdfFilterContext.MaxDecodedBytes"/> before allocating or growing their output.
/// </remarks>
public interface IPdfStreamFilter
{
    /// <summary>The canonical filter name without slash, e.g. <c>"FlateDecode"</c>.</summary>
    string Name { get; }

    /// <summary>Decodes <paramref name="input"/>.</summary>
    /// <param name="input">The encoded bytes.</param>
    /// <param name="decodeParms">The filter's <c>/DecodeParms</c> dictionary (already resolved), or null.</param>
    /// <param name="context">The output budget and strictness.</param>
    /// <returns>The decoded bytes.</returns>
    /// <exception cref="PdfFilterException">The data is malformed beyond recovery or exceeds the budget.</exception>
    byte[] Decode(ReadOnlyMemory<byte> input, PdfDictionary? decodeParms, PdfFilterContext context);
}
