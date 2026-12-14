namespace DocuNet.Pdf.Objects;

/// <summary>
/// An indirect reference such as <c>12 0 R</c>: a pointer to the indirect object <c>12 0 obj ... endobj</c>.
/// </summary>
/// <remarks>
/// References are resolved through the cross-reference table, e.g. with <c>PdfDocument.Resolve</c>.
/// </remarks>
public sealed class PdfIndirectReference : PdfObject, IEquatable<PdfIndirectReference>
{
    /// <summary>Creates a reference to object <paramref name="objectNumber"/> generation <paramref name="generation"/>.</summary>
    public PdfIndirectReference(int objectNumber, int generation)
    {
        ObjectNumber = objectNumber;
        Generation = generation;
    }

    /// <summary>The referenced object number.</summary>
    public int ObjectNumber { get; }

    /// <summary>The referenced generation number.</summary>
    public int Generation { get; }

    /// <summary>The referenced object id.</summary>
    public PdfObjectId Id => new(ObjectNumber, Generation);

    /// <inheritdoc />
    public bool Equals(PdfIndirectReference? other) =>
        other is not null && other.ObjectNumber == ObjectNumber && other.Generation == Generation;

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as PdfIndirectReference);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(ObjectNumber, Generation);

    /// <inheritdoc />
    public override string ToString() => $"{ObjectNumber} {Generation} R";
}
