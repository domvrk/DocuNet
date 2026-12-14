namespace DocuNet.Pdf.Objects;

/// <summary>A PDF integer number, e.g. <c>42</c>, <c>-17</c> or <c>+3</c>.</summary>
public sealed class PdfInteger : PdfObject, IEquatable<PdfInteger>
{
    /// <summary>Creates an integer object.</summary>
    public PdfInteger(long value) => Value = value;

    /// <summary>The integer value. PDF integers are usually 32-bit, but 64 bits keeps huge offsets safe.</summary>
    public long Value { get; }

    /// <inheritdoc />
    public override bool IsNumber => true;

    /// <inheritdoc />
    public override bool TryGetNumber(out double value)
    {
        value = Value;
        return true;
    }

    /// <inheritdoc />
    public bool Equals(PdfInteger? other) => other is not null && other.Value == Value;

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as PdfInteger);

    /// <inheritdoc />
    public override int GetHashCode() => Value.GetHashCode();

    /// <inheritdoc />
    public override string ToString() => Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
