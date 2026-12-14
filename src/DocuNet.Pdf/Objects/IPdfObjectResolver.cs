namespace DocuNet.Pdf.Objects;

/// <summary>
/// Resolves indirect references (<c>12 0 R</c>) to the objects they point to.
/// </summary>
/// <remarks>
/// Implemented by <c>PdfDocument</c>. The typed lookup helpers on <see cref="PdfDictionary"/> and
/// <see cref="PdfArray"/> accept an optional resolver so that values stored indirectly are found too.
/// </remarks>
public interface IPdfObjectResolver
{
    /// <summary>
    /// Follows <paramref name="obj"/> while it is an indirect reference and returns the direct object it
    /// ends at. Non-reference objects are returned unchanged; missing objects resolve to <see cref="PdfNull"/>.
    /// </summary>
    PdfObject Resolve(PdfObject? obj);
}
