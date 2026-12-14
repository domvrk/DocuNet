using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace DocuNet.Pdf.Objects;

/// <summary>A PDF dictionary such as <c>&lt;&lt; /Type /Page /MediaBox [0 0 612 792] &gt;&gt;</c>.</summary>
/// <remarks>
/// <para>
/// Keys are names; for convenience they are exposed as plain strings <em>without</em> the leading slash
/// (<c>dict["Type"]</c>, not <c>dict["/Type"]</c>).
/// </para>
/// <para>
/// The <c>TryGetXxx</c> helpers take an optional <see cref="IPdfObjectResolver"/>. Pass the owning
/// <c>PdfDocument</c> and a value stored as <c>5 0 R</c> is transparently followed:
/// <code>
/// if (pageDict.TryGetArray("MediaBox", out var box, document)) { ... }
/// </code>
/// Per the specification, an entry whose value is <c>null</c> is equivalent to an absent entry.
/// </para>
/// </remarks>
public sealed class PdfDictionary : PdfObject, IReadOnlyDictionary<string, PdfObject>
{
    private readonly Dictionary<string, PdfObject> _entries;

    /// <summary>Creates an empty dictionary.</summary>
    public PdfDictionary()
        : this(new Dictionary<string, PdfObject>(StringComparer.Ordinal))
    {
    }

    /// <summary>Creates a dictionary from key/value pairs (keys without the leading slash).</summary>
    public PdfDictionary(IEnumerable<KeyValuePair<string, PdfObject>> entries)
        : this(new Dictionary<string, PdfObject>(entries, StringComparer.Ordinal))
    {
    }

    // The parser hands over its freshly built dictionary without an extra copy.
    internal PdfDictionary(Dictionary<string, PdfObject> entries) => _entries = entries;

    /// <summary>An empty, shared dictionary.</summary>
    public static PdfDictionary Empty { get; } = new();

    /// <summary>The number of entries.</summary>
    public int Count => _entries.Count;

    /// <summary>The keys (names without the leading slash).</summary>
    public IEnumerable<string> Keys => _entries.Keys;

    /// <summary>The values, as stored (indirect references are not followed).</summary>
    public IEnumerable<PdfObject> Values => _entries.Values;

    /// <summary>Returns the value stored under <paramref name="key"/>; throws <see cref="KeyNotFoundException"/> if absent.</summary>
    public PdfObject this[string key] => _entries[key];

    /// <inheritdoc />
    public bool ContainsKey(string key) => _entries.ContainsKey(key);

    /// <summary>Gets the value as stored (indirect references are not followed).</summary>
    public bool TryGetValue(string key, [MaybeNullWhen(false)] out PdfObject value) => _entries.TryGetValue(key, out value);

    /// <summary>
    /// Returns the value for <paramref name="key"/>, following indirect references when a resolver is supplied,
    /// or <c>null</c> when the key is absent.
    /// </summary>
    public PdfObject? Get(string key, IPdfObjectResolver? resolver = null)
    {
        if (!_entries.TryGetValue(key, out PdfObject? value))
        {
            return null;
        }

        return resolver is null ? value : resolver.Resolve(value);
    }

    /// <summary>Gets <paramref name="key"/> as a 32-bit integer.</summary>
    public bool TryGetInt(string key, out int value, IPdfObjectResolver? resolver = null) =>
        PdfObjectConversions.TryGetInt(Raw(key), resolver, out value);

    /// <summary>Gets <paramref name="key"/> as a 64-bit integer.</summary>
    public bool TryGetLong(string key, out long value, IPdfObjectResolver? resolver = null) =>
        PdfObjectConversions.TryGetLong(Raw(key), resolver, out value);

    /// <summary>Gets <paramref name="key"/> as a number (integer or real).</summary>
    public bool TryGetNumber(string key, out double value, IPdfObjectResolver? resolver = null) =>
        PdfObjectConversions.TryGetNumber(Raw(key), resolver, out value);

    /// <summary>Gets <paramref name="key"/> as a boolean.</summary>
    public bool TryGetBoolean(string key, out bool value, IPdfObjectResolver? resolver = null) =>
        PdfObjectConversions.TryGetBoolean(Raw(key), resolver, out value);

    /// <summary>Gets <paramref name="key"/> as a name.</summary>
    public bool TryGetName(string key, out PdfName value, IPdfObjectResolver? resolver = null) =>
        PdfObjectConversions.TryAs(Raw(key), resolver, out value);

    /// <summary>Gets <paramref name="key"/> as a string.</summary>
    public bool TryGetString(string key, out PdfString value, IPdfObjectResolver? resolver = null) =>
        PdfObjectConversions.TryAs(Raw(key), resolver, out value);

    /// <summary>Gets <paramref name="key"/> as an array.</summary>
    public bool TryGetArray(string key, out PdfArray value, IPdfObjectResolver? resolver = null) =>
        PdfObjectConversions.TryAs(Raw(key), resolver, out value);

    /// <summary>Gets <paramref name="key"/> as a dictionary.</summary>
    public bool TryGetDictionary(string key, out PdfDictionary value, IPdfObjectResolver? resolver = null) =>
        PdfObjectConversions.TryAs(Raw(key), resolver, out value);

    /// <summary>Gets <paramref name="key"/> as a stream.</summary>
    public bool TryGetStream(string key, out PdfStream value, IPdfObjectResolver? resolver = null) =>
        PdfObjectConversions.TryAs(Raw(key), resolver, out value);

    /// <summary>Gets <paramref name="key"/> as an (unresolved) indirect reference.</summary>
    public bool TryGetReference(string key, out PdfIndirectReference value) =>
        PdfObjectConversions.TryAs(Raw(key), resolver: null, out value);

    /// <summary>True if <c>/<paramref name="key"/></c> is the name <c>/<paramref name="name"/></c>, e.g. <c>dict.IsName("Type", "Page")</c>.</summary>
    public bool IsName(string key, string name, IPdfObjectResolver? resolver = null) =>
        TryGetName(key, out PdfName value, resolver) && value.Is(name);

    /// <inheritdoc />
    public IEnumerator<KeyValuePair<string, PdfObject>> GetEnumerator() => _entries.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <inheritdoc />
    public override string ToString()
    {
        var builder = new StringBuilder("<<");
        foreach ((string key, PdfObject value) in _entries)
        {
            builder.Append(' ').Append(new PdfName(key)).Append(' ').Append(value);
        }

        return builder.Append(" >>").ToString();
    }

    private PdfObject? Raw(string key) => _entries.TryGetValue(key, out PdfObject? value) ? value : null;
}
