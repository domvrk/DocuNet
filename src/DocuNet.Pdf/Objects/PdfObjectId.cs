namespace DocuNet.Pdf.Objects;

/// <summary>
/// Identifies an indirect object: its object number plus generation number (e.g. <c>12 0</c>).
/// </summary>
/// <param name="Number">The object number (positive).</param>
/// <param name="Generation">The generation number (0 for objects that were never deleted and reused).</param>
public readonly record struct PdfObjectId(int Number, int Generation)
{
    /// <inheritdoc />
    public override string ToString() => $"{Number} {Generation}";
}
