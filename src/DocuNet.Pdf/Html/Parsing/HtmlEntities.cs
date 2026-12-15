using System.Globalization;
using System.Text;

namespace DocuNet.Pdf.Html;

/// <summary>Decodes HTML character references: named entities and decimal/hex numeric references.</summary>
internal static class HtmlEntities
{
    private const int MaxNameLength = 32;

    /// <summary>The Latin-1 entity names for U+00A0..U+00FF, in code point order.</summary>
    private static readonly string[] Latin1Names =
    [
        "nbsp", "iexcl", "cent", "pound", "curren", "yen", "brvbar", "sect", "uml", "copy", "ordf", "laquo", "not", "shy", "reg", "macr",
        "deg", "plusmn", "sup2", "sup3", "acute", "micro", "para", "middot", "cedil", "sup1", "ordm", "raquo", "frac14", "frac12", "frac34", "iquest",
        "Agrave", "Aacute", "Acirc", "Atilde", "Auml", "Aring", "AElig", "Ccedil", "Egrave", "Eacute", "Ecirc", "Euml", "Igrave", "Iacute", "Icirc", "Iuml",
        "ETH", "Ntilde", "Ograve", "Oacute", "Ocirc", "Otilde", "Ouml", "times", "Oslash", "Ugrave", "Uacute", "Ucirc", "Uuml", "Yacute", "THORN", "szlig",
        "agrave", "aacute", "acirc", "atilde", "auml", "aring", "aelig", "ccedil", "egrave", "eacute", "ecirc", "euml", "igrave", "iacute", "icirc", "iuml",
        "eth", "ntilde", "ograve", "oacute", "ocirc", "otilde", "ouml", "divide", "oslash", "ugrave", "uacute", "ucirc", "uuml", "yacute", "thorn", "yuml",
    ];

    private static readonly string[] UpperGreek =
        ["Alpha", "Beta", "Gamma", "Delta", "Epsilon", "Zeta", "Eta", "Theta", "Iota", "Kappa", "Lambda", "Mu", "Nu", "Xi", "Omicron", "Pi", "Rho", "", "Sigma", "Tau", "Upsilon", "Phi", "Chi", "Psi", "Omega"];

    private static readonly string[] LowerGreek =
        ["alpha", "beta", "gamma", "delta", "epsilon", "zeta", "eta", "theta", "iota", "kappa", "lambda", "mu", "nu", "xi", "omicron", "pi", "rho", "sigmaf", "sigma", "tau", "upsilon", "phi", "chi", "psi", "omega"];

    /// <summary>Entities recognised without a trailing semicolon (the common legacy subset browsers accept), longest first.</summary>
    private static readonly string[] LegacyNames = ["nbsp", "copy", "quot", "QUOT", "amp", "reg", "AMP", "REG", "lt", "gt", "LT", "GT"];

    /// <summary>The Windows-1252 characters that numeric references 0x80..0x9F stand for (HTML §13.2.5.80).</summary>
    private static readonly ushort[] Windows1252 =
    [
        0x20AC, 0x81, 0x201A, 0x0192, 0x201E, 0x2026, 0x2020, 0x2021, 0x02C6, 0x2030, 0x0160, 0x2039, 0x0152, 0x8D, 0x017D, 0x8F,
        0x90, 0x2018, 0x2019, 0x201C, 0x201D, 0x2022, 0x2013, 0x2014, 0x02DC, 0x2122, 0x0161, 0x203A, 0x0153, 0x9D, 0x017E, 0x0178,
    ];

    private static readonly Dictionary<string, string> Named = BuildTable();

    /// <summary>Maps a code point of the Windows-1252 C1 range to its character (others unchanged).</summary>
    public static int MapWindows1252(int codePoint) =>
        codePoint is >= 0x80 and <= 0x9F ? Windows1252[codePoint - 0x80] : codePoint;

    /// <summary>Decodes the character references in <paramref name="text"/>.</summary>
    /// <param name="text">Raw text or attribute value.</param>
    /// <param name="inAttribute">Applies the attribute rule: a legacy entity followed by <c>=</c> or a letter/digit is kept literally.</param>
    public static string Decode(string text, bool inAttribute)
    {
        int amp = text.IndexOf('&', StringComparison.Ordinal);
        if (amp < 0)
        {
            return text;
        }

        var builder = new StringBuilder(text.Length);
        builder.Append(text, 0, amp);
        int i = amp;
        while (i < text.Length)
        {
            char c = text[i];
            if (c != '&')
            {
                builder.Append(c);
                i++;
                continue;
            }

            int consumed = TryDecodeReference(text, i, inAttribute, builder);
            if (consumed == 0)
            {
                builder.Append('&');
                i++;
            }
            else
            {
                i += consumed;
            }
        }

        return builder.ToString();
    }

    /// <summary>Decodes the reference at <paramref name="start"/> (an <c>&amp;</c>) into <paramref name="output"/>; returns the characters consumed (0 if none).</summary>
    private static int TryDecodeReference(string text, int start, bool inAttribute, StringBuilder output)
    {
        int i = start + 1;
        if (i < text.Length && text[i] == '#')
        {
            return TryDecodeNumeric(text, start, output);
        }

        int nameStart = i;
        while (i < text.Length && i - nameStart < MaxNameLength && char.IsAsciiLetterOrDigit(text[i]))
        {
            i++;
        }

        if (i == nameStart)
        {
            return 0;
        }

        string name = text[nameStart..i];
        if (i < text.Length && text[i] == ';' && Named.TryGetValue(name, out string? value))
        {
            output.Append(value);
            return i + 1 - start;
        }

        // Legacy entities without a semicolon, matched as the longest prefix of the name (e.g. "&copy2026").
        foreach (string legacy in LegacyNames)
        {
            if (!name.StartsWith(legacy, StringComparison.Ordinal))
            {
                continue;
            }

            int end = nameStart + legacy.Length;
            if (inAttribute && end < text.Length && (char.IsAsciiLetterOrDigit(text[end]) || text[end] == '='))
            {
                return 0;
            }

            output.Append(Named[legacy]);
            return end - start;
        }

        return 0;
    }

    private static int TryDecodeNumeric(string text, int start, StringBuilder output)
    {
        int i = start + 2;
        bool hex = i < text.Length && (text[i] == 'x' || text[i] == 'X');
        if (hex)
        {
            i++;
        }

        int digitsStart = i;
        long value = 0;
        while (i < text.Length && (hex ? char.IsAsciiHexDigit(text[i]) : char.IsAsciiDigit(text[i])))
        {
            int digit = hex ? int.Parse(text.AsSpan(i, 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture) : text[i] - '0';
            value = Math.Min((value * (hex ? 16 : 10)) + digit, 0x110000);
            i++;
        }

        if (i == digitsStart)
        {
            return 0;
        }

        if (i < text.Length && text[i] == ';')
        {
            i++;
        }

        int codePoint = (int)value;
        if (codePoint == 0 || codePoint > 0x10FFFF || codePoint is >= 0xD800 and <= 0xDFFF)
        {
            codePoint = 0xFFFD;
        }

        codePoint = MapWindows1252(codePoint);
        output.Append(char.ConvertFromUtf32(codePoint));
        return i - start;
    }

    private static Dictionary<string, string> BuildTable()
    {
        var table = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < Latin1Names.Length; i++)
        {
            table[Latin1Names[i]] = ((char)(0xA0 + i)).ToString();
        }

        for (int i = 0; i < UpperGreek.Length; i++)
        {
            if (UpperGreek[i].Length > 0)
            {
                table[UpperGreek[i]] = ((char)(0x391 + i)).ToString();
            }

            table[LowerGreek[i]] = ((char)(0x3B1 + i)).ToString();
        }

        (string Name, int CodePoint)[] others =
        [
            ("quot", 34), ("amp", 38), ("apos", 39), ("lt", 60), ("gt", 62), ("QUOT", 34), ("AMP", 38), ("LT", 60), ("GT", 62),
            ("COPY", 0xA9), ("REG", 0xAE), ("Tab", 9), ("NewLine", 10), ("excl", 33), ("num", 35), ("dollar", 36), ("percnt", 37),
            ("lpar", 40), ("rpar", 41), ("ast", 42), ("plus", 43), ("comma", 44), ("period", 46), ("sol", 47), ("colon", 58),
            ("semi", 59), ("equals", 61), ("quest", 63), ("commat", 64), ("lsqb", 91), ("bsol", 92), ("rsqb", 93), ("lowbar", 95),
            ("grave", 96), ("lcub", 123), ("verbar", 124), ("rcub", 125), ("half", 0xBD), ("centerdot", 0xB7),
            ("OElig", 338), ("oelig", 339), ("Scaron", 352), ("scaron", 353), ("Yuml", 376), ("fnof", 402), ("circ", 710), ("tilde", 732),
            ("thetasym", 977), ("upsih", 978), ("piv", 982),
            ("ensp", 8194), ("emsp", 8195), ("thinsp", 8201), ("zwnj", 8204), ("zwj", 8205), ("lrm", 8206), ("rlm", 8207),
            ("hyphen", 8208), ("dash", 8208), ("ndash", 8211), ("mdash", 8212), ("horbar", 8213), ("lsquo", 8216), ("rsquo", 8217),
            ("sbquo", 8218), ("ldquo", 8220), ("rdquo", 8221), ("bdquo", 8222), ("dagger", 8224), ("Dagger", 8225), ("bull", 8226),
            ("bullet", 8226), ("hellip", 8230), ("permil", 8240), ("prime", 8242), ("Prime", 8243), ("lsaquo", 8249), ("rsaquo", 8250),
            ("oline", 8254), ("frasl", 8260), ("euro", 8364), ("image", 8465), ("weierp", 8472), ("real", 8476), ("trade", 8482),
            ("TRADE", 8482), ("alefsym", 8501), ("larr", 8592), ("uarr", 8593), ("rarr", 8594), ("darr", 8595), ("harr", 8596),
            ("crarr", 8629), ("lArr", 8656), ("uArr", 8657), ("rArr", 8658), ("dArr", 8659), ("hArr", 8660), ("forall", 8704),
            ("part", 8706), ("exist", 8707), ("empty", 8709), ("nabla", 8711), ("isin", 8712), ("notin", 8713), ("ni", 8715),
            ("prod", 8719), ("sum", 8721), ("minus", 8722), ("lowast", 8727), ("radic", 8730), ("prop", 8733), ("infin", 8734),
            ("ang", 8736), ("and", 8743), ("or", 8744), ("cap", 8745), ("cup", 8746), ("int", 8747), ("there4", 8756), ("sim", 8764),
            ("cong", 8773), ("asymp", 8776), ("ne", 8800), ("equiv", 8801), ("le", 8804), ("ge", 8805), ("sub", 8834), ("sup", 8835),
            ("nsub", 8836), ("sube", 8838), ("supe", 8839), ("oplus", 8853), ("otimes", 8855), ("perp", 8869), ("sdot", 8901),
            ("lceil", 8968), ("rceil", 8969), ("lfloor", 8970), ("rfloor", 8971), ("lang", 9001), ("rang", 9002), ("loz", 9674),
            ("spades", 9824), ("clubs", 9827), ("hearts", 9829), ("diams", 9830), ("starf", 9733), ("star", 9734), ("check", 10003),
            ("cross", 10007),
        ];

        foreach ((string name, int codePoint) in others)
        {
            table[name] = char.ConvertFromUtf32(codePoint);
        }

        return table;
    }
}
