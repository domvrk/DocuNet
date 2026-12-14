namespace DocuNet.Pdf.Objects;

/// <summary>The PDF <c>null</c> object. A singleton: use <see cref="Instance"/>.</summary>
/// <remarks>
/// Per the specification, a reference to an object that does not exist is treated as <c>null</c>,
/// and a dictionary entry whose value is <c>null</c> is equivalent to the entry being absent.
/// </remarks>
public sealed class PdfNull : PdfObject
{
    /// <summary>The one and only <c>null</c> object.</summary>
    public static PdfNull Instance { get; } = new();

    private PdfNull()
    {
    }

    /// <inheritdoc />
    public override string ToString() => "null";
}
