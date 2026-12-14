using System.Text;

namespace DocuNet.Pdf.Objects;

/// <summary>
/// A PDF name such as <c>/Type</c> or <c>/FlateDecode</c>: an atomic, case-sensitive identifier.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Value"/> holds the name <em>without</em> the leading slash and with <c>#XX</c> escapes
/// already decoded (so <c>/A#20B</c> has the value <c>"A B"</c>).
/// </para>
/// <para>
/// Names are raw byte sequences in PDF. We map each byte to one <see cref="char"/> (Latin-1), which is
/// lossless and keeps comparisons with ASCII names such as <c>"Type"</c> trivial.
/// </para>
/// </remarks>
public sealed class PdfName : PdfObject, IEquatable<PdfName>
{
    /// <summary>Creates a name from its decoded value (without the leading <c>/</c>).</summary>
    public PdfName(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        Value = value;
    }

    /// <summary>The decoded name, without the leading slash.</summary>
    public string Value { get; }

    /// <summary>Creates a name from raw (already <c>#XX</c>-decoded) bytes.</summary>
    public static PdfName FromBytes(ReadOnlySpan<byte> bytes) => new(DecodeValue(bytes));

    /// <summary>Converts raw (already <c>#XX</c>-decoded) name bytes to the <see cref="Value"/> string (Latin-1).</summary>
    public static string DecodeValue(ReadOnlySpan<byte> bytes) => Encoding.Latin1.GetString(bytes);

    /// <summary>True if this name equals <paramref name="value"/> (ordinal, case-sensitive).</summary>
    public bool Is(string value) => string.Equals(Value, value, StringComparison.Ordinal);

    /// <inheritdoc />
    public bool Equals(PdfName? other) => other is not null && string.Equals(other.Value, Value, StringComparison.Ordinal);

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as PdfName);

    /// <inheritdoc />
    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Value);

    /// <summary>Renders the name in PDF syntax, re-escaping delimiters, whitespace and non-printable bytes as <c>#XX</c>.</summary>
    public override string ToString()
    {
        var builder = new StringBuilder(Value.Length + 1).Append('/');
        foreach (char c in Value)
        {
            bool needsEscape = c is < '!' or > '~' or '#' or '/' or '%' or '(' or ')' or '<' or '>' or '[' or ']' or '{' or '}';
            if (needsEscape)
            {
                builder.Append('#').Append(((int)c & 0xFF).ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
            }
            else
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }
}
