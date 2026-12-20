using System.Text.Unicode;

namespace DocuNet.Core.Imaging;

/// <summary>
/// Minimal, allocation-light edits of a raw XMP packet: only what is needed to keep it consistent with reoriented pixels.
/// The packet is read with a small XML lexical scanner over its UTF-8 bytes (no DOM, no reflection, no System.Xml), so
/// that only real markup is edited; anything that is not well-formed UTF-8 XML is returned unchanged.
/// </summary>
internal static class XmpMetadata
{
    /// <summary>The most digits an orientation value may have (after trimming XML whitespace) to be recognized.</summary>
    private const int MaxValueDigits = 10;

    /// <summary>The deepest element nesting scanned; deeper packets are left unchanged.</summary>
    private const int MaxDepth = 512;

    /// <summary>The most namespace declarations in scope at once; packets with more are left unchanged.</summary>
    private const int MaxBindings = 256;

    private static ReadOnlySpan<byte> TiffNamespace => "http://ns.adobe.com/tiff/1.0/"u8;

    private static ReadOnlySpan<byte> TiffPrefix => "tiff"u8;

    private static ReadOnlySpan<byte> OrientationLocalName => "Orientation"u8;

    /// <summary>
    /// Returns <paramref name="xmp"/> without its TIFF <c>Orientation</c> properties (namespace
    /// <c>http://ns.adobe.com/tiff/1.0/</c>), in attribute form (<c>tiff:Orientation="6"</c>) or element form
    /// (<c>&lt;tiff:Orientation&gt;6&lt;/tiff:Orientation&gt;</c>), each removed with the whitespace before it, as
    /// Pillow's <c>exif_transpose</c> does: once the pixels are reoriented, a viewer that honors the XMP orientation must
    /// not rotate them again. Only markup is edited, never text, attribute values, comments, CDATA sections or processing
    /// instructions, and every other byte is kept. A prefix counts as TIFF when it is bound to the TIFF namespace in
    /// scope, or when it is <c>tiff</c> and not bound at all. Returns the same array when there is nothing to remove, and
    /// also for packets that are not valid UTF-8 or not well-formed (truncated, unbalanced or malformed markup). Never
    /// throws.
    /// </summary>
    public static byte[] RemoveOrientation(byte[] xmp)
    {
        if (xmp.AsSpan().IndexOf(OrientationLocalName) < 0 || !Utf8.IsValid(xmp))
        {
            return xmp;
        }

        var scanner = new Scanner(xmp);
        if (!scanner.Run() || scanner.Cuts.Count == 0)
        {
            return xmp;
        }

        List<(int Start, int End)> cuts = scanner.Cuts;
        int removed = 0;
        foreach ((int start, int end) in cuts)
        {
            removed += end - start;
        }

        byte[] result = new byte[xmp.Length - removed];
        int source = 0;
        int target = 0;
        foreach ((int start, int end) in cuts)
        {
            xmp.AsSpan(source, start - source).CopyTo(result.AsSpan(target));
            target += start - source;
            source = end;
        }

        xmp.AsSpan(source).CopyTo(result.AsSpan(target));
        return result;
    }

    /// <summary>One attribute of a start tag: its leading whitespace, qualified name, value and end (past the quote).</summary>
    private readonly record struct Attribute(int WhitespaceStart, int NameStart, int NameLength, int ValueStart, int ValueLength, int End);

    /// <summary>A namespace declaration (an empty prefix is the default namespace) and the depth it is in scope from.</summary>
    private readonly record struct Binding(int Depth, int PrefixStart, int PrefixLength, int UriStart, int UriLength);

    /// <summary>
    /// A single forward pass over the packet that skips text, comments, CDATA, processing instructions and DOCTYPE,
    /// parses start and end tags with a namespace scope stack, and records the byte ranges to cut.
    /// </summary>
    private sealed class Scanner(byte[] xmp)
    {
        private readonly List<(int Start, int Length)> _open = [];
        private readonly List<Binding> _bindings = [];
        private readonly List<Attribute> _attributes = [];

        /// <summary>The ranges to remove, in order and not overlapping.</summary>
        public List<(int Start, int End)> Cuts { get; } = [];

        /// <summary>Scans the whole packet; false when it is truncated or malformed (and so must be left unchanged).</summary>
        public bool Run()
        {
            int pos = 0;
            while (pos < xmp.Length)
            {
                int lt = xmp.AsSpan(pos).IndexOf((byte)'<');
                if (lt < 0)
                {
                    break; // trailing text
                }

                pos += lt;
                ReadOnlySpan<byte> rest = xmp.AsSpan(pos);
                int next;
                if (rest.StartsWith("<!--"u8))
                {
                    next = SkipPast(pos + 4, "-->"u8);
                }
                else if (rest.StartsWith("<![CDATA["u8))
                {
                    next = SkipPast(pos + 9, "]]>"u8);
                }
                else if (rest.StartsWith("<?"u8))
                {
                    next = SkipPast(pos + 2, "?>"u8);
                }
                else if (rest.StartsWith("<!"u8))
                {
                    next = SkipDeclaration(pos + 2);
                }
                else if (rest.StartsWith("</"u8))
                {
                    next = EndTag(pos);
                }
                else
                {
                    next = StartTag(pos);
                }

                if (next < 0)
                {
                    return false;
                }

                pos = next;
            }

            return _open.Count == 0;
        }

        /// <summary>The position just past the next <paramref name="terminator"/> at or after <paramref name="pos"/>, or -1.</summary>
        private int SkipPast(int pos, ReadOnlySpan<byte> terminator)
        {
            int found = pos <= xmp.Length ? xmp.AsSpan(pos).IndexOf(terminator) : -1;
            return found < 0 ? -1 : pos + found + terminator.Length;
        }

        /// <summary>Skips a <c>&lt;!DOCTYPE ...&gt;</c>-like declaration, honoring quotes and an internal subset in brackets.</summary>
        private int SkipDeclaration(int pos)
        {
            int depth = 0;
            byte quote = 0;
            for (; pos < xmp.Length; pos++)
            {
                byte b = xmp[pos];
                if (quote != 0)
                {
                    if (b == quote)
                    {
                        quote = 0;
                    }
                }
                else if (b == (byte)'<' && xmp.AsSpan(pos).StartsWith("<!--"u8))
                {
                    int end = SkipPast(pos + 4, "-->"u8);
                    if (end < 0)
                    {
                        return -1;
                    }

                    pos = end - 1;
                }
                else if (b == (byte)'<' && xmp.AsSpan(pos).StartsWith("<?"u8))
                {
                    int end = SkipPast(pos + 2, "?>"u8);
                    if (end < 0)
                    {
                        return -1;
                    }

                    pos = end - 1;
                }
                else if (b is (byte)'"' or (byte)'\'')
                {
                    quote = b;
                }
                else if (b == (byte)'[')
                {
                    depth++;
                }
                else if (b == (byte)']')
                {
                    if (--depth < 0)
                    {
                        return -1;
                    }
                }
                else if (b == (byte)'>' && depth == 0)
                {
                    return pos + 1;
                }
            }

            return -1;
        }

        private int ReadName(int pos)
        {
            if (pos >= xmp.Length || !IsNameByte(xmp[pos])
                || xmp[pos] is (>= (byte)'0' and <= (byte)'9') or (byte)'.' or (byte)'-')
            {
                return 0;
            }

            int start = pos++;
            while (pos < xmp.Length && IsNameByte(xmp[pos]))
            {
                pos++;
            }

            return pos - start;
        }

        private int SkipWhitespace(int pos)
        {
            while (pos < xmp.Length && IsWhitespace(xmp[pos]))
            {
                pos++;
            }

            return pos;
        }

        /// <summary>Parses <c>&lt;/name&gt;</c> at <paramref name="pos"/>, closing the innermost open element.</summary>
        private int EndTag(int pos)
        {
            int nameStart = pos + 2;
            int nameLength = ReadName(nameStart);
            int p = SkipWhitespace(nameStart + nameLength);
            if (nameLength == 0 || p >= xmp.Length || xmp[p] != (byte)'>' || _open.Count == 0)
            {
                return -1;
            }

            (int openStart, int openLength) = _open[^1];
            if (!xmp.AsSpan(openStart, openLength).SequenceEqual(xmp.AsSpan(nameStart, nameLength)))
            {
                return -1;
            }

            _open.RemoveAt(_open.Count - 1);
            PopBindings();
            return p + 1;
        }

        /// <summary>
        /// Parses a start tag at <paramref name="pos"/>, records cuts for its TIFF orientation attributes, or for the whole
        /// element when it is a TIFF orientation element with a simple value, and opens it unless it is empty or removed.
        /// </summary>
        private int StartTag(int pos)
        {
            int nameStart = pos + 1;
            int nameLength = ReadName(nameStart);
            if (nameLength == 0)
            {
                return -1;
            }

            _attributes.Clear();
            int p = nameStart + nameLength;
            bool selfClosing;
            while (true)
            {
                int whitespaceStart = p;
                p = SkipWhitespace(p);
                if (p >= xmp.Length)
                {
                    return -1;
                }

                if (xmp[p] == (byte)'>')
                {
                    p++;
                    selfClosing = false;
                    break;
                }

                if (xmp[p] == (byte)'/')
                {
                    if (p + 1 >= xmp.Length || xmp[p + 1] != (byte)'>')
                    {
                        return -1;
                    }

                    p += 2;
                    selfClosing = true;
                    break;
                }

                if (p == whitespaceStart)
                {
                    return -1; // attributes must be separated by whitespace
                }

                int attributeName = p;
                int attributeNameLength = ReadName(p);
                if (attributeNameLength == 0)
                {
                    return -1;
                }

                p = SkipWhitespace(p + attributeNameLength);
                if (p >= xmp.Length || xmp[p] != (byte)'=')
                {
                    return -1;
                }

                p = SkipWhitespace(p + 1);
                if (p >= xmp.Length || xmp[p] is not ((byte)'"' or (byte)'\''))
                {
                    return -1;
                }

                int valueStart = p + 1;
                int valueLength = xmp.AsSpan(valueStart).IndexOf(xmp[p]);
                if (valueLength < 0 || xmp.AsSpan(valueStart, valueLength).Contains((byte)'<'))
                {
                    return -1;
                }

                p = valueStart + valueLength + 1;
                _attributes.Add(new Attribute(whitespaceStart, attributeName, attributeNameLength, valueStart, valueLength, p));
            }

            // Declarations on this tag are in scope for its own name and attributes.
            int depth = _open.Count + 1;
            foreach (Attribute attribute in _attributes)
            {
                ReadOnlySpan<byte> name = xmp.AsSpan(attribute.NameStart, attribute.NameLength);
                if (name.SequenceEqual("xmlns"u8))
                {
                    _bindings.Add(new Binding(depth, attribute.NameStart, 0, attribute.ValueStart, attribute.ValueLength));
                }
                else if (name.StartsWith("xmlns:"u8))
                {
                    _bindings.Add(new Binding(depth, attribute.NameStart + 6, attribute.NameLength - 6, attribute.ValueStart, attribute.ValueLength));
                }

                if (_bindings.Count > MaxBindings)
                {
                    return -1;
                }
            }

            if (_open.Count >= MaxDepth)
            {
                return -1;
            }

            if (!selfClosing && IsTiffOrientation(nameStart, nameLength, isElement: true)
                && TryMatchElementEnd(p, nameStart, nameLength, out int elementEnd))
            {
                int floor = Cuts.Count > 0 ? Cuts[^1].End : 0;
                int start = pos;
                while (start > floor && IsWhitespace(xmp[start - 1]))
                {
                    start--;
                }

                Cuts.Add((start, elementEnd));
                PopBindings(); // this tag's declarations go out of scope with it
                return elementEnd;
            }

            foreach (Attribute attribute in _attributes)
            {
                if (IsTiffOrientation(attribute.NameStart, attribute.NameLength, isElement: false)
                    && IsValue(xmp.AsSpan(attribute.ValueStart, attribute.ValueLength)))
                {
                    Cuts.Add((attribute.WhitespaceStart, attribute.End));
                }
            }

            if (selfClosing)
            {
                PopBindings();
            }
            else
            {
                _open.Add((nameStart, nameLength));
            }

            return p;
        }

        /// <summary>
        /// Matches a simple value then <c>&lt;/name&gt;</c> right after the start tag ending at <paramref name="pos"/>;
        /// anything else (child markup, comments, entity references, no end tag) is not matched.
        /// </summary>
        private bool TryMatchElementEnd(int pos, int nameStart, int nameLength, out int end)
        {
            end = 0;
            int lt = xmp.AsSpan(pos).IndexOf((byte)'<');
            if (lt < 0 || !IsValue(xmp.AsSpan(pos, lt)))
            {
                return false;
            }

            int p = pos + lt;
            if (!xmp.AsSpan(p).StartsWith("</"u8))
            {
                return false;
            }

            p += 2;
            if (ReadName(p) != nameLength || !xmp.AsSpan(p, nameLength).SequenceEqual(xmp.AsSpan(nameStart, nameLength)))
            {
                return false;
            }

            p = SkipWhitespace(p + nameLength);
            if (p >= xmp.Length || xmp[p] != (byte)'>')
            {
                return false;
            }

            end = p + 1;
            return true;
        }

        /// <summary>
        /// True for a qualified name whose local part is <c>Orientation</c> and whose namespace is TIFF. Unprefixed
        /// attributes have no namespace; unprefixed elements take the default namespace.
        /// </summary>
        private bool IsTiffOrientation(int nameStart, int nameLength, bool isElement)
        {
            ReadOnlySpan<byte> name = xmp.AsSpan(nameStart, nameLength);
            int colon = name.IndexOf((byte)':');
            if (!name[(colon + 1)..].SequenceEqual(OrientationLocalName) || (colon < 0 && !isElement))
            {
                return false;
            }

            ReadOnlySpan<byte> prefix = colon < 0 ? [] : name[..colon];
            for (int i = _bindings.Count - 1; i >= 0; i--)
            {
                Binding binding = _bindings[i];
                if (xmp.AsSpan(binding.PrefixStart, binding.PrefixLength).SequenceEqual(prefix))
                {
                    return xmp.AsSpan(binding.UriStart, binding.UriLength).SequenceEqual(TiffNamespace);
                }
            }

            return prefix.SequenceEqual(TiffPrefix);
        }

        /// <summary>True for 1 to <see cref="MaxValueDigits"/> ASCII digits once XML whitespace is trimmed from both ends.</summary>
        private static bool IsValue(ReadOnlySpan<byte> value)
        {
            int start = 0;
            int end = value.Length;
            while (start < end && IsWhitespace(value[start]))
            {
                start++;
            }

            while (end > start && IsWhitespace(value[end - 1]))
            {
                end--;
            }

            if (end == start || end - start > MaxValueDigits)
            {
                return false;
            }

            foreach (byte b in value[start..end])
            {
                if (b is < (byte)'0' or > (byte)'9')
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsWhitespace(byte b) => b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n';

        /// <summary>Name bytes: ASCII letters, digits, <c>_ : - .</c>, and any byte of a multi-byte UTF-8 sequence.</summary>
        private static bool IsNameByte(byte b)
            => b >= 0x80 || b is (>= (byte)'a' and <= (byte)'z') or (>= (byte)'A' and <= (byte)'Z') or (>= (byte)'0' and <= (byte)'9')
                or (byte)'_' or (byte)':' or (byte)'-' or (byte)'.';

        /// <summary>Drops the declarations that are no longer in scope once the open elements are <see cref="_open"/>.</summary>
        private void PopBindings()
        {
            while (_bindings.Count > 0 && _bindings[^1].Depth > _open.Count)
            {
                _bindings.RemoveAt(_bindings.Count - 1);
            }
        }
    }
}
