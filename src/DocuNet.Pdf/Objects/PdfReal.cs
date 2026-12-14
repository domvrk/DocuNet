using System.Globalization;

namespace DocuNet.Pdf.Objects;

/// <summary>A PDF real number, e.g. <c>3.14</c>, <c>-.5</c> or <c>4.</c>. PDF never uses exponent notation.</summary>
public sealed class PdfReal : PdfObject, IEquatable<PdfReal>
{
    /// <summary>Creates a real-number object.</summary>
    public PdfReal(double value) => Value = value;

    /// <summary>The numeric value.</summary>
    public double Value { get; }

    /// <inheritdoc />
    public override bool IsNumber => true;

    /// <inheritdoc />
    public override bool TryGetNumber(out double value)
    {
        value = Value;
        return true;
    }

    /// <inheritdoc />
    public bool Equals(PdfReal? other) => other is not null && other.Value.Equals(Value);

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as PdfReal);

    /// <inheritdoc />
    public override int GetHashCode() => Value.GetHashCode();

    /// <inheritdoc />
    public override string ToString() => Value.ToString("0.######", CultureInfo.InvariantCulture);
}
