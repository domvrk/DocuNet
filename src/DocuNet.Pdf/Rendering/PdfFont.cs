using DocuNet.Pdf.Filters;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;

namespace DocuNet.Pdf.Rendering;

/// <summary>
/// What the renderer needs to know about a PDF font resource (§9.6, §9.7): how to split a string into character
/// codes, each code's advance width, the character it stands for, and which built-in face draws it.
/// </summary>
/// <remarks>
/// Embedded font programs are not parsed: every font is drawn with <see cref="BuiltInFont"/>, choosing a monospace
/// face for Courier-like fonts and a bold face for bold ones. Advance widths come from the font's <c>/Widths</c>
/// (or <c>/W</c> for composite fonts), so the layout of the text matches the original font. Codes map to characters
/// through <c>/ToUnicode</c>, the <c>/Encoding /Differences</c> glyph names or the standard encodings.
/// </remarks>
internal sealed class PdfFont
{
    private const int MaxCMapBytes = 1 << 20;
    private const int MaxMappings = 65_536;

    /// <summary>WinAnsiEncoding <c>0x80</c>–<c>0x9F</c> (Annex D), as Unicode.</summary>
    private const string WinAnsiHigh =
        "€�‚ƒ„…†‡ˆ‰Š‹Œ�Ž�" +
        "�‘’“”•–—˜™š›œ�žŸ";

    /// <summary>ASCII stand-ins for Latin-1 letters <c>U+00C0</c>–<c>U+00FF</c> (accents dropped).</summary>
    private const string LatinBase = "AAAAAAACEEEEIIIIDNOOOOOxOUUUUYPsaaaaaaaceeeeiiiidnooooo/ouuuuypy";

    private readonly double[]? _widths;
    private readonly int _firstChar;
    private readonly double _missingWidth;
    private readonly Dictionary<int, double>? _cidWidths;
    private readonly Dictionary<int, char>? _toUnicode;
    private readonly Dictionary<int, char>? _differences;
    private readonly double _widthScale;

    private PdfFont(
        BuiltInFace face,
        bool isTwoByte,
        double[]? widths,
        int firstChar,
        double missingWidth,
        Dictionary<int, double>? cidWidths,
        Dictionary<int, char>? toUnicode,
        Dictionary<int, char>? differences,
        double widthScale)
    {
        Face = face;
        IsTwoByte = isTwoByte;
        _widths = widths;
        _firstChar = firstChar;
        _missingWidth = missingWidth;
        _cidWidths = cidWidths;
        _toUnicode = toUnicode;
        _differences = differences;
        _widthScale = widthScale;
    }

    /// <summary>Plain Helvetica, used when no usable font is selected.</summary>
    public static PdfFont Default { get; } = new(BuiltInFace.Sans, false, null, 0, 0, null, null, null, 1);

    /// <summary>The built-in face that draws this font.</summary>
    public BuiltInFace Face { get; }

    /// <summary>True for composite (<c>/Type0</c>) fonts, whose codes are two bytes.</summary>
    public bool IsTwoByte { get; }

    /// <summary>Reads a font dictionary; never throws (malformed entries fall back to defaults).</summary>
    public static PdfFont FromDictionary(PdfDictionary font, PdfDocument document)
    {
        bool isType0 = font.IsName("Subtype", "Type0", document);
        PdfDictionary metricsFont = font;
        if (isType0 && font.TryGetArray("DescendantFonts", out PdfArray descendants, document)
            && descendants.TryGetDictionary(0, out PdfDictionary descendant, document))
        {
            metricsFont = descendant;
        }

        PdfDictionary? descriptor = metricsFont.TryGetDictionary("FontDescriptor", out PdfDictionary d, document) ? d : null;
        string baseFont = font.TryGetName("BaseFont", out PdfName name, document) ? name.Value : string.Empty;
        BuiltInFace face = ChooseFace(baseFont, descriptor, document);

        double missing = descriptor is not null && descriptor.TryGetNumber("MissingWidth", out double mw, document) && double.IsFinite(mw) ? mw : 0;
        double scale = WidthScale(font, document);
        Dictionary<int, char>? toUnicode = ReadToUnicode(font, document);

        if (isType0)
        {
            double dw = metricsFont.TryGetNumber("DW", out double value, document) && double.IsFinite(value) ? value : 1000;
            return new PdfFont(face, true, null, 0, dw, ReadCidWidths(metricsFont, document), toUnicode, null, 1);
        }

        double[]? widths = null;
        int first = 0;
        if (font.TryGetArray("Widths", out PdfArray array, document) && array.Count <= 256 && font.TryGetInt("FirstChar", out first, document)
            && first is >= 0 and <= 255)
        {
            widths = new double[array.Count];
            for (int i = 0; i < widths.Length; i++)
            {
                widths[i] = array.TryGetNumber(i, out double w, document) && double.IsFinite(w) ? w : missing;
            }
        }

        return new PdfFont(face, false, widths, first, missing, null, toUnicode, ReadDifferences(font, document), scale);
    }

    /// <summary>The advance width of <paramref name="code"/> in glyph units (thousandths of the font size).</summary>
    public double Width(int code)
    {
        if (IsTwoByte)
        {
            return _cidWidths is not null && _cidWidths.TryGetValue(code, out double w) ? w : _missingWidth;
        }

        if (_widths is not null)
        {
            int index = code - _firstChar;
            return ((uint)index < (uint)_widths.Length ? _widths[index] : _missingWidth) * _widthScale;
        }

        return BuiltInFont.Advance(Face, GlyphChar(code));
    }

    /// <summary>The Unicode character <paramref name="code"/> stands for (best effort).</summary>
    public char Unicode(int code)
    {
        if (_toUnicode is not null && _toUnicode.TryGetValue(code, out char mapped))
        {
            return mapped;
        }

        if (_differences is not null && _differences.TryGetValue(code, out char named))
        {
            return named;
        }

        if (IsTwoByte)
        {
            return '�';
        }

        return code is >= 0x80 and <= 0x9F ? WinAnsiHigh[code - 0x80] : (char)code;
    }

    /// <summary>The character whose built-in glyph draws <paramref name="code"/> (an ASCII look-alike, or a box).</summary>
    public char GlyphChar(int code) => ToAscii(Unicode(code));

    /// <summary>Maps a character to its printable ASCII look-alike; <c>'\0'</c> when there is none.</summary>
    public static char ToAscii(char c) => c switch
    {
        >= BuiltInFont.FirstChar and <= BuiltInFont.LastChar => c,
        ' ' or ' ' or ' ' or ' ' => ' ',
        '‘' or '’' or '‚' or '′' => '\'',
        '“' or '”' or '„' or '″' => '"',
        '‐' or '‑' or '‒' or '–' or '—' or '−' or '­' => '-',
        '•' or '·' or '…' => '.',
        '‹' => '<',
        '›' => '>',
        '×' => 'x',
        >= 'À' and <= 'ÿ' => LatinBase[c - 'À'],
        _ => '\0',
    };

    private static BuiltInFace ChooseFace(string baseFont, PdfDictionary? descriptor, PdfDocument document)
    {
        string lower = baseFont.ToLowerInvariant();
        int flags = descriptor is not null && descriptor.TryGetInt("Flags", out int f, document) ? f : 0;
        double weight = descriptor is not null && descriptor.TryGetNumber("FontWeight", out double fw, document) ? fw : 0;

        bool mono = (flags & 1) != 0 || lower.Contains("courier", StringComparison.Ordinal) || lower.Contains("mono", StringComparison.Ordinal)
            || lower.Contains("consol", StringComparison.Ordinal);
        bool bold = (flags & (1 << 18)) != 0 || weight >= 600 || lower.Contains("bold", StringComparison.Ordinal)
            || lower.Contains("black", StringComparison.Ordinal) || lower.Contains("heavy", StringComparison.Ordinal)
            || lower.Contains("demi", StringComparison.Ordinal);

        if (mono)
        {
            return bold ? BuiltInFace.MonoBold : BuiltInFace.Mono;
        }

        return bold ? BuiltInFace.SansBold : BuiltInFace.Sans;
    }

    /// <summary>Type 3 widths are in glyph space; convert them with the <c>/FontMatrix</c> to thousandths of an em.</summary>
    private static double WidthScale(PdfDictionary font, PdfDocument document)
    {
        if (font.IsName("Subtype", "Type3", document) && font.TryGetArray("FontMatrix", out PdfArray matrix, document)
            && matrix.TryGetNumber(0, out double a, document) && double.IsFinite(a) && Math.Abs(a) > 1e-9)
        {
            return Math.Abs(a) * 1000;
        }

        return 1;
    }

    /// <summary>Reads a composite font's <c>/W</c> array: <c>c [w1 w2 ...]</c> and <c>cFirst cLast w</c> entries.</summary>
    private static Dictionary<int, double>? ReadCidWidths(PdfDictionary font, PdfDocument document)
    {
        if (!font.TryGetArray("W", out PdfArray w, document))
        {
            return null;
        }

        // Writes (not distinct entries) are counted, so overlapping ranges repeated many times stay bounded.
        var widths = new Dictionary<int, double>();
        int ops = 0;
        int i = 0;
        while (i + 1 < w.Count && ops < MaxMappings)
        {
            if (!w.TryGetInt(i, out int first, document))
            {
                break;
            }

            if (w.TryGetArray(i + 1, out PdfArray list, document))
            {
                for (int k = 0; k < list.Count && ops < MaxMappings; k++, ops++)
                {
                    if (list.TryGetNumber(k, out double value, document) && double.IsFinite(value))
                    {
                        widths[(int)Math.Min((long)first + k, int.MaxValue)] = value;
                    }
                }

                i += 2;
            }
            else if (i + 2 < w.Count && w.TryGetInt(i + 1, out int last, document) && w.TryGetNumber(i + 2, out double value, document))
            {
                if (double.IsFinite(value))
                {
                    for (long c = first; c <= last && ops < MaxMappings; c++, ops++)
                    {
                        widths[(int)c] = value;
                    }
                }

                ops++; // an empty or skipped range still costs one step
                i += 3;
            }
            else
            {
                break;
            }
        }

        return widths;
    }

    /// <summary>Reads <c>/Encoding &lt;&lt; /Differences [code /name /name ...] &gt;&gt;</c> for names with ASCII look-alikes.</summary>
    private static Dictionary<int, char>? ReadDifferences(PdfDictionary font, PdfDocument document)
    {
        if (!font.TryGetDictionary("Encoding", out PdfDictionary encoding, document)
            || !encoding.TryGetArray("Differences", out PdfArray differences, document))
        {
            return null;
        }

        var map = new Dictionary<int, char>();
        int code = 0;
        for (int i = 0; i < differences.Count && i < 4096; i++)
        {
            if (differences.TryGetInt(i, out int start, document))
            {
                code = start;
            }
            else if (differences.TryGetName(i, out PdfName glyph, document))
            {
                if (code is >= 0 and <= 255)
                {
                    map[code] = GlyphNames.ToChar(glyph.Value);
                }

                code++;
            }
        }

        return map;
    }

    /// <summary>Parses the <c>bfchar</c> and <c>bfrange</c> sections of a <c>/ToUnicode</c> CMap (first UTF-16 unit).</summary>
    private static Dictionary<int, char>? ReadToUnicode(PdfDictionary font, PdfDocument document)
    {
        if (!font.TryGetStream("ToUnicode", out PdfStream stream, document))
        {
            return null;
        }

        byte[] data;
        try
        {
            data = document.DecodeStreamDetailed(stream, MaxCMapBytes).Data;
        }
        catch (PdfFilterException ex) when (!ex.IsLimitExceeded)
        {
            return null;
        }

        var map = new Dictionary<int, char>();
        try
        {
            ParseCMap(new PdfLexer(data), map);
        }
        catch (PdfParseException)
        {
            // Keep the mappings read before the malformed part.
        }

        return map;
    }

    private static void ParseCMap(PdfLexer lexer, Dictionary<int, char> map)
    {
        // Writes (not distinct entries) are counted, so ranges that overwrite the same codes stay bounded.
        var strings = new List<byte[]>();
        PdfArray? pendingArray = null;
        bool inChar = false, inRange = false;
        int ops = 0;
        while (ops < MaxMappings)
        {
            PdfToken token = lexer.NextToken();
            switch (token.Kind)
            {
                case PdfTokenKind.EndOfInput:
                    return;
                case PdfTokenKind.HexString or PdfTokenKind.LiteralString:
                    strings.Add(token.Bytes.ToArray());
                    break;
                case PdfTokenKind.ArrayStart:
                    lexer.Position = token.Offset;
                    pendingArray = new PdfObjectParser(lexer).ParseObject() as PdfArray;
                    break;
                case PdfTokenKind.Keyword:
                    inChar = token.IsKeyword("beginbfchar"u8) || (inChar && !token.IsKeyword("endbfchar"u8));
                    inRange = token.IsKeyword("beginbfrange"u8) || (inRange && !token.IsKeyword("endbfrange"u8));
                    strings.Clear();
                    pendingArray = null;
                    continue;
                default:
                    break;
            }

            if (inChar && strings.Count == 2)
            {
                AddMapping(map, Code(strings[0]), strings[1], 0);
                ops++;
                strings.Clear();
            }
            else if (inRange && (strings.Count == 3 || (strings.Count == 2 && pendingArray is not null)))
            {
                ops += AddRange(map, strings, pendingArray, MaxMappings - ops);
                strings.Clear();
                pendingArray = null;
            }
        }
    }

    /// <summary>Adds the mappings of one <c>bfrange</c> entry (at most <paramref name="maxWrites"/>); returns the steps taken (at least 1).</summary>
    private static int AddRange(Dictionary<int, char> map, List<byte[]> strings, PdfArray? destinations, int maxWrites)
    {
        int low = Code(strings[0]);
        int high = Math.Min(Code(strings[1]), low + MaxMappings);
        int writes = 0;
        for (int code = low; code <= high && writes < maxWrites; code++, writes++)
        {
            if (destinations is not null)
            {
                if (destinations.TryGetString(code - low, out PdfString destination))
                {
                    AddMapping(map, code, destination.Bytes.ToArray(), 0);
                }
            }
            else
            {
                AddMapping(map, code, strings[2], code - low);
            }
        }

        return Math.Max(1, writes);
    }

    private static void AddMapping(Dictionary<int, char> map, int code, byte[] utf16, int increment)
    {
        if (utf16.Length >= 2)
        {
            map[code] = (char)(((utf16[0] << 8) | utf16[1]) + increment);
        }
        else if (utf16.Length == 1)
        {
            map[code] = (char)(utf16[0] + increment);
        }
    }

    private static int Code(byte[] bytes)
    {
        int code = 0;
        for (int i = 0; i < bytes.Length && i < 3; i++)
        {
            code = (code << 8) | bytes[i];
        }

        return code;
    }
}
