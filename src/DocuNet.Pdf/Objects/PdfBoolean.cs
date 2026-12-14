namespace DocuNet.Pdf.Objects;

/// <summary>A PDF boolean: <c>true</c> or <c>false</c>. Use <see cref="True"/> / <see cref="False"/>.</summary>
public sealed class PdfBoolean : PdfObject
{
    /// <summary>The <c>true</c> object.</summary>
    public static PdfBoolean True { get; } = new(true);

    /// <summary>The <c>false</c> object.</summary>
    public static PdfBoolean False { get; } = new(false);

    private PdfBoolean(bool value) => Value = value;

    /// <summary>The boolean value.</summary>
    public bool Value { get; }

    /// <summary>Returns the shared instance for <paramref name="value"/>.</summary>
    public static PdfBoolean From(bool value) => value ? True : False;

    /// <inheritdoc />
    public override string ToString() => Value ? "true" : "false";
}
