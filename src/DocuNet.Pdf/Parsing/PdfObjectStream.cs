using DocuNet.Pdf.Filters;
using DocuNet.Pdf.Objects;

namespace DocuNet.Pdf.Parsing;

/// <summary>
/// A decoded object stream (<c>/Type /ObjStm</c>, §7.5.7): many small objects packed into one compressed stream.
/// </summary>
/// <remarks>
/// <para>The decoded data looks like this (for <c>/N 3 /First 14</c>):</para>
/// <code>
/// 2 0 3 30 4 60     &lt;- header: N pairs of "object-number relative-offset"
/// &lt;&lt; /Type /Catalog ... &gt;&gt;   &lt;- object bodies start at byte /First
/// ...
/// </code>
/// <para>
/// Objects inside an object stream have generation 0, are never streams themselves, and are written
/// without <c>obj</c>/<c>endobj</c> wrappers.
/// </para>
/// </remarks>
internal sealed class PdfObjectStream
{
    /// <summary>The shortest possible header pair, e.g. <c>"1 0 "</c> (the last pair may omit the separator).</summary>
    private const int MinBytesPerHeaderPair = 4;

    /// <summary>An <see cref="_index"/> pair and an <see cref="_ends"/> value.</summary>
    private const int IndexBytesPerMember = 12;

    /// <summary>A <see cref="_positions"/> entry (16 bytes) and bucket (4 bytes), with the dictionary's rounding up of its capacity.</summary>
    private const int PositionBytesPerMember = 24;

    private readonly byte[] _data;
    private readonly int _first;
    private readonly (int ObjectNumber, int Offset)[] _index;
    private readonly int[] _ends; // exclusive end offset of each member, relative to _first
    private Dictionary<int, int>? _positions; // object number -> first index, built when an xref index is wrong

    /// <summary>Decodes <paramref name="stream"/> and parses its header.</summary>
    /// <exception cref="PdfParseException">The stream is not a valid object stream.</exception>
    /// <exception cref="PdfFilterException">The stream data cannot be decoded.</exception>
    public PdfObjectStream(PdfStream stream, PdfFilterPipeline filters, IPdfObjectResolver? resolver = null, PdfDecodeMeter? meter = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(filters);

        if (!stream.Dictionary.TryGetInt("N", out int count, resolver) || count < 0
            || !stream.Dictionary.TryGetInt("First", out int first, resolver) || first < 0)
        {
            throw new PdfParseException("Object stream is missing /N or /First");
        }

        _data = filters.DecodeStructural(stream, resolver, meter, tolerateChecksum: meter?.TolerateObjectStreamChecksums == true);
        if (first > _data.Length)
        {
            throw new PdfParseException($"Object stream /First {first} is beyond its {_data.Length} decoded bytes");
        }

        // Each header pair takes at least a few bytes, so /N cannot exceed what /First leaves room for. Checking
        // this before allocating stops a tiny stream claiming /N 100000000 from forcing a huge allocation.
        if (count > ((long)first + 1) / MinBytesPerHeaderPair)
        {
            throw new PdfParseException($"Object stream /N {count} does not fit in a {first}-byte header");
        }

        _first = first;
        int bodyLength = _data.Length - first;

        // Parse the header (bounded to the first /First bytes): N pairs of integers "objectNumber offset".
        var lexer = new PdfLexer(_data.AsMemory(0, first));
        _index = new (int, int)[count];
        for (int i = 0; i < count; i++)
        {
            PdfToken number = lexer.NextToken();
            PdfToken offset = lexer.NextToken();
            if (number.Kind != PdfTokenKind.Integer || offset.Kind != PdfTokenKind.Integer)
            {
                throw new PdfParseException($"Object stream header entry {i} is not a pair of integers");
            }

            if (number.IntegerValue is <= 0 or > int.MaxValue || offset.IntegerValue < 0 || offset.IntegerValue > bodyLength)
            {
                throw new PdfParseException($"Object stream header entry {i} ({number.IntegerValue} {offset.IntegerValue}) is out of range");
            }

            _index[i] = ((int)number.IntegerValue, (int)offset.IntegerValue);
        }

        _ends = ComputeEnds(_index, bodyLength);
    }

    /// <summary>The size of the decoded data held by this instance.</summary>
    internal int DecodedLength => _data.Length;

    /// <summary>
    /// The approximate memory held by this instance: the decoded data, the member index and ends, and the lookup by
    /// object number. That lookup is only built when needed, but always counted, so the size never changes while cached.
    /// </summary>
    internal long RetainedBytes => _data.Length + ((long)_index.Length * (IndexBytesPerMember + PositionBytesPerMember));

    /// <summary>The number of objects in the stream (<c>/N</c>).</summary>
    public int Count => _index.Length;

    /// <summary>The object number stored at <paramref name="index"/>.</summary>
    public int GetObjectNumber(int index) => _index[index].ObjectNumber;

    /// <summary>
    /// Parses the object at position <paramref name="index"/> in the stream. Parsing is confined to that member's
    /// bytes (up to the next member's offset), so a malformed member cannot swallow its neighbours.
    /// </summary>
    /// <exception cref="PdfParseException">The member is malformed.</exception>
    public PdfObject GetObject(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, _index.Length);

        int start = _first + _index[index].Offset;
        int end = _first + _ends[index];
        var parser = new PdfObjectParser(new PdfLexer(_data.AsMemory(start, end - start)));
        return parser.ParseObject();
    }

    /// <summary>
    /// Finds and parses object <paramref name="objectNumber"/>. <paramref name="indexHint"/> (from the xref entry)
    /// is tried first; a search by number covers writers that got the index wrong.
    /// </summary>
    public bool TryGetObject(int objectNumber, int indexHint, out PdfObject value)
    {
        int index = IndexOf(objectNumber, indexHint);
        value = index >= 0 ? GetObject(index) : PdfNull.Instance;
        return index >= 0;
    }

    /// <summary>
    /// The position <see cref="TryGetObject"/> reads object <paramref name="objectNumber"/> from: <paramref name="indexHint"/>
    /// when it holds that object, else its first occurrence; -1 when the stream does not contain it.
    /// </summary>
    internal int IndexOf(int objectNumber, int indexHint)
    {
        if ((uint)indexHint < (uint)_index.Length && _index[indexHint].ObjectNumber == objectNumber)
        {
            return indexHint;
        }

        if (_positions is null)
        {
            _positions = new Dictionary<int, int>(_index.Length);
            for (int i = 0; i < _index.Length; i++)
            {
                _positions.TryAdd(_index[i].ObjectNumber, i);
            }
        }

        return _positions.GetValueOrDefault(objectNumber, -1);
    }

    /// <summary>The length of the member at <paramref name="index"/> without the whitespace around it.</summary>
    internal int MemberLength(int index)
    {
        ReadOnlySpan<byte> member = _data.AsSpan(_first + _index[index].Offset, _ends[index] - _index[index].Offset);
        return member.Trim("\0\t\n\f\r "u8).Length;
    }

    /// <summary>
    /// For each member, the next strictly greater member offset (or the end of the data). Offsets are normally
    /// ascending, but are sorted here so that out-of-order headers are bounded correctly too.
    /// </summary>
    private static int[] ComputeEnds((int ObjectNumber, int Offset)[] index, int bodyLength)
    {
        int[] sorted = new int[index.Length];
        for (int i = 0; i < index.Length; i++)
        {
            sorted[i] = index[i].Offset;
        }

        Array.Sort(sorted);
        for (int i = 1; i < sorted.Length; i++)
        {
            if (sorted[i] == sorted[i - 1])
            {
                throw new PdfParseException($"Object stream has duplicate member offset {sorted[i]}");
            }
        }

        int[] ends = new int[index.Length];
        for (int i = 0; i < index.Length; i++)
        {
            int position = Array.BinarySearch(sorted, index[i].Offset);
            ends[i] = position + 1 < sorted.Length ? sorted[position + 1] : bodyLength;
        }

        return ends;
    }
}
