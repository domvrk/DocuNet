namespace DocuNet.Pdf.Objects;

/// <summary>
/// Base type of the PDF object model (ISO 32000-1, §7.3).
/// </summary>
/// <remarks>
/// PDF has eight basic object types plus indirect references:
/// <list type="bullet">
///   <item><see cref="PdfNull"/> — <c>null</c></item>
///   <item><see cref="PdfBoolean"/> — <c>true</c> / <c>false</c></item>
///   <item><see cref="PdfInteger"/> and <see cref="PdfReal"/> — numbers such as <c>42</c> or <c>-3.5</c></item>
///   <item><see cref="PdfName"/> — atoms such as <c>/Type</c></item>
///   <item><see cref="PdfString"/> — <c>(literal)</c> or <c>&lt;68657820&gt;</c> byte strings</item>
///   <item><see cref="PdfArray"/> — <c>[ ... ]</c></item>
///   <item><see cref="PdfDictionary"/> — <c>&lt;&lt; /Key value ... &gt;&gt;</c></item>
///   <item><see cref="PdfStream"/> — a dictionary followed by <c>stream ... endstream</c> bytes</item>
///   <item><see cref="PdfIndirectReference"/> — <c>12 0 R</c>, a pointer to another object</item>
/// </list>
/// <see cref="object.ToString"/> renders every object back into (approximate) PDF syntax, which makes
/// debugging and learning the format much easier.
/// </remarks>
public abstract class PdfObject
{
    // Only types in this assembly may derive: the object model is a closed set.
    private protected PdfObject()
    {
    }

    /// <summary>True if this object is a number (<see cref="PdfInteger"/> or <see cref="PdfReal"/>).</summary>
    public virtual bool IsNumber => false;

    /// <summary>
    /// Returns the numeric value of a <see cref="PdfInteger"/> or <see cref="PdfReal"/>.
    /// </summary>
    public virtual bool TryGetNumber(out double value)
    {
        value = 0;
        return false;
    }
}
