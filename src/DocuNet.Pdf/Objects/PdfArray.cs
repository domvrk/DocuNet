using System.Collections;
using System.Text;

namespace DocuNet.Pdf.Objects;

/// <summary>A PDF array such as <c>[0 0 612 792]</c> or <c>[/ASCII85Decode /FlateDecode]</c>.</summary>
/// <remarks>
/// Elements may be of any type, including indirect references. The <c>TryGetXxx</c> helpers take an
/// optional <see cref="IPdfObjectResolver"/> (e.g. a <c>PdfDocument</c>) so that indirect elements are
/// followed transparently.
/// </remarks>
public sealed class PdfArray : PdfObject, IReadOnlyList<PdfObject>
{
    private readonly PdfObject[] _items;

    /// <summary>Creates an array from a sequence of objects.</summary>
    public PdfArray(IEnumerable<PdfObject> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        _items = [.. items];
    }

    /// <summary>Creates an array from objects.</summary>
    public PdfArray(params ReadOnlySpan<PdfObject> items) => _items = items.ToArray();

    /// <summary>The number of elements.</summary>
    public int Count => _items.Length;

    /// <summary>Returns the element at <paramref name="index"/> as stored (indirect references are not followed).</summary>
    public PdfObject this[int index] => _items[index];

    /// <summary>Returns the element at <paramref name="index"/>, following indirect references when a resolver is supplied.</summary>
    public PdfObject Get(int index, IPdfObjectResolver? resolver = null) =>
        resolver is null ? _items[index] : resolver.Resolve(_items[index]);

    /// <summary>Gets element <paramref name="index"/> as a 32-bit integer.</summary>
    public bool TryGetInt(int index, out int value, IPdfObjectResolver? resolver = null) =>
        PdfObjectConversions.TryGetInt(ElementOrNull(index), resolver, out value);

    /// <summary>Gets element <paramref name="index"/> as a 64-bit integer.</summary>
    public bool TryGetLong(int index, out long value, IPdfObjectResolver? resolver = null) =>
        PdfObjectConversions.TryGetLong(ElementOrNull(index), resolver, out value);

    /// <summary>Gets element <paramref name="index"/> as a number (integer or real).</summary>
    public bool TryGetNumber(int index, out double value, IPdfObjectResolver? resolver = null) =>
        PdfObjectConversions.TryGetNumber(ElementOrNull(index), resolver, out value);

    /// <summary>Gets element <paramref name="index"/> as a name.</summary>
    public bool TryGetName(int index, out PdfName value, IPdfObjectResolver? resolver = null) =>
        PdfObjectConversions.TryAs(ElementOrNull(index), resolver, out value);

    /// <summary>Gets element <paramref name="index"/> as a string.</summary>
    public bool TryGetString(int index, out PdfString value, IPdfObjectResolver? resolver = null) =>
        PdfObjectConversions.TryAs(ElementOrNull(index), resolver, out value);

    /// <summary>Gets element <paramref name="index"/> as an array.</summary>
    public bool TryGetArray(int index, out PdfArray value, IPdfObjectResolver? resolver = null) =>
        PdfObjectConversions.TryAs(ElementOrNull(index), resolver, out value);

    /// <summary>Gets element <paramref name="index"/> as a dictionary.</summary>
    public bool TryGetDictionary(int index, out PdfDictionary value, IPdfObjectResolver? resolver = null) =>
        PdfObjectConversions.TryAs(ElementOrNull(index), resolver, out value);

    /// <summary>Gets element <paramref name="index"/> as a stream.</summary>
    public bool TryGetStream(int index, out PdfStream value, IPdfObjectResolver? resolver = null) =>
        PdfObjectConversions.TryAs(ElementOrNull(index), resolver, out value);

    /// <summary>Gets element <paramref name="index"/> as an (unresolved) indirect reference.</summary>
    public bool TryGetReference(int index, out PdfIndirectReference value) =>
        PdfObjectConversions.TryAs(ElementOrNull(index), resolver: null, out value);

    /// <summary>
    /// Converts an all-numeric array (e.g. <c>/MediaBox</c>, <c>/Matrix</c>, <c>/Decode</c>) into doubles.
    /// Returns false if any element is not a number.
    /// </summary>
    public bool TryGetNumbers(out double[] values, IPdfObjectResolver? resolver = null)
    {
        values = new double[_items.Length];
        for (int i = 0; i < _items.Length; i++)
        {
            if (!PdfObjectConversions.TryGetNumber(_items[i], resolver, out values[i]))
            {
                values = [];
                return false;
            }
        }

        return true;
    }

    /// <inheritdoc />
    public IEnumerator<PdfObject> GetEnumerator() => ((IEnumerable<PdfObject>)_items).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <inheritdoc />
    public override string ToString()
    {
        var builder = new StringBuilder("[");
        for (int i = 0; i < _items.Length; i++)
        {
            if (i > 0)
            {
                builder.Append(' ');
            }

            builder.Append(_items[i]);
        }

        return builder.Append(']').ToString();
    }

    private PdfObject? ElementOrNull(int index) => (uint)index < (uint)_items.Length ? _items[index] : null;
}
