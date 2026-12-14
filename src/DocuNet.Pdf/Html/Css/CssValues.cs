using System.Globalization;
using DocuNet.Core.Imaging;

namespace DocuNet.Pdf.Html;

internal enum CssLengthKind
{
    Points,
    Percent,
    Auto,
    None,
}

/// <summary>A computed length: absolute points, a percentage still to resolve, <c>auto</c> or <c>none</c>.</summary>
internal readonly record struct CssLength(double Value, CssLengthKind Kind)
{
    public static readonly CssLength Zero = new(0, CssLengthKind.Points);
    public static readonly CssLength Auto = new(0, CssLengthKind.Auto);
    public static readonly CssLength None = new(0, CssLengthKind.None);

    public bool IsAuto => Kind == CssLengthKind.Auto;

    public bool IsNone => Kind == CssLengthKind.None;

    /// <summary>True for a definite length (points, or a percentage).</summary>
    public bool IsDefinite => Kind is CssLengthKind.Points or CssLengthKind.Percent;

    public static CssLength Points(double value) => new(value, CssLengthKind.Points);

    /// <summary>The length in points, resolving percentages against <paramref name="basis"/>; <paramref name="fallback"/> for auto/none.</summary>
    public double Resolve(double basis, double fallback = 0) => Kind switch
    {
        CssLengthKind.Points => Value,
        CssLengthKind.Percent => ResolvePercent(Value, basis),
        _ => fallback,
    };

    /// <summary>A percentage of <paramref name="basis"/>, clamped to ±<see cref="CssValues.MaxLength"/> (NaN becomes 0).</summary>
    private static double ResolvePercent(double percent, double basis)
    {
        double value = percent * basis / 100.0;
        return double.IsNaN(value) ? 0 : Math.Clamp(value, -CssValues.MaxLength, CssValues.MaxLength);
    }
}

/// <summary>Parsing of CSS component values: numbers, lengths and colors.</summary>
internal static class CssValues
{
    /// <summary>Lengths are clamped to ±this many points so extreme input cannot overflow layout arithmetic.</summary>
    public const double MaxLength = 100_000;

    /// <summary>Points per CSS pixel (CSS reference pixel: 96 per inch).</summary>
    public const double PointsPerPixel = 0.75;

    private static readonly Dictionary<string, RgbaColor> NamedColors = BuildNamedColors();

    /// <summary>Splits a value on whitespace outside parentheses and quotes.</summary>
    public static List<string> SplitTokens(string value)
    {
        var tokens = new List<string>();
        int depth = 0;
        int start = -1;
        char quote = '\0';
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (quote != '\0')
            {
                if (c == quote)
                {
                    quote = '\0';
                }

                continue;
            }

            if (c is '"' or '\'')
            {
                quote = c;
                start = start < 0 ? i : start;
                continue;
            }

            if (char.IsWhiteSpace(c) && depth == 0)
            {
                if (start >= 0)
                {
                    tokens.Add(value[start..i]);
                    start = -1;
                }

                continue;
            }

            if (c == '(')
            {
                depth++;
            }
            else if (c == ')' && depth > 0)
            {
                depth--;
            }

            start = start < 0 ? i : start;
        }

        if (start >= 0)
        {
            tokens.Add(value[start..]);
        }

        return tokens;
    }

    public static bool TryParseNumber(string text, out double value)
    {
        if (double.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out value)
            && double.IsFinite(value))
        {
            value = Math.Clamp(value, -MaxLength * 100, MaxLength * 100);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Parses a length or percentage. <c>em</c>/<c>ex</c>/<c>ch</c> resolve against <paramref name="fontSize"/> and
    /// <c>rem</c> against <paramref name="rootFontSize"/>; unitless 0 is accepted (and any unitless number when
    /// <paramref name="unitlessPixels"/>, as in HTML attributes).
    /// </summary>
    public static bool TryParseLength(string text, double fontSize, double rootFontSize, out CssLength length, bool unitlessPixels = false)
    {
        length = CssLength.Zero;
        text = text.Trim();
        if (text.Length == 0)
        {
            return false;
        }

        int unitStart = text.Length;
        while (unitStart > 0 && (char.IsAsciiLetter(text[unitStart - 1]) || text[unitStart - 1] == '%'))
        {
            unitStart--;
        }

        if (!TryParseNumber(text[..unitStart], out double number))
        {
            return false;
        }

        string unit = text[unitStart..].ToLowerInvariant();
        double? points = unit switch
        {
            "" when Math.Abs(number) < 1e-12 => 0,
            "" when unitlessPixels => number * PointsPerPixel,
            "px" => number * PointsPerPixel,
            "pt" => number,
            "pc" => number * 12,
            "in" => number * 72,
            "cm" => number * 72 / 2.54,
            "mm" => number * 72 / 25.4,
            "q" => number * 72 / 101.6,
            "em" => number * fontSize,
            "rem" => number * rootFontSize,
            "ex" or "ch" => number * fontSize * 0.5,
            _ => null,
        };

        if (unit == "%")
        {
            length = new CssLength(Math.Clamp(number, -100_000, 100_000), CssLengthKind.Percent);
            return true;
        }

        if (points is not { } value)
        {
            return false;
        }

        length = CssLength.Points(Math.Clamp(value, -MaxLength, MaxLength));
        return true;
    }

    /// <summary>Parses a CSS color; <paramref name="currentColor"/> is used for <c>currentcolor</c>.</summary>
    public static bool TryParseColor(string text, RgbaColor currentColor, out RgbaColor color)
    {
        color = default;
        text = text.Trim();
        if (text.Length == 0)
        {
            return false;
        }

        if (text[0] == '#')
        {
            return TryParseHex(text.AsSpan(1), out color);
        }

        string lower = text.ToLowerInvariant();
        if (lower == "currentcolor")
        {
            color = currentColor;
            return true;
        }

        int paren = lower.IndexOf('(', StringComparison.Ordinal);
        if (paren > 0 && lower.EndsWith(')'))
        {
            string function = lower[..paren].Trim();
            string arguments = lower[(paren + 1)..^1];
            return function switch
            {
                "rgb" or "rgba" => TryParseRgbFunction(arguments, out color),
                "hsl" or "hsla" => TryParseHslFunction(arguments, out color),
                _ => false,
            };
        }

        return NamedColors.TryGetValue(lower, out color);
    }

    private static bool TryParseHex(ReadOnlySpan<char> hex, out RgbaColor color)
    {
        color = default;
        foreach (char c in hex)
        {
            if (!char.IsAsciiHexDigit(c))
            {
                return false;
            }
        }

        switch (hex.Length)
        {
            case 3 or 4:
                color = new RgbaColor(Nibble(hex[0]), Nibble(hex[1]), Nibble(hex[2]), hex.Length == 4 ? Nibble(hex[3]) : (byte)255);
                return true;
            case 6 or 8:
                color = new RgbaColor(Byte(hex[..2]), Byte(hex[2..4]), Byte(hex[4..6]), hex.Length == 8 ? Byte(hex[6..8]) : (byte)255);
                return true;
            default:
                return false;
        }

        static byte Nibble(char c)
        {
            int v = HexValue(c);
            return (byte)((v << 4) | v);
        }

        static byte Byte(ReadOnlySpan<char> pair) => (byte)((HexValue(pair[0]) << 4) | HexValue(pair[1]));

        static int HexValue(char c) => c <= '9' ? c - '0' : (char.ToLowerInvariant(c) - 'a') + 10;
    }

    /// <summary>Splits function arguments separated by commas, or by spaces with an optional <c>/ alpha</c>.</summary>
    private static List<string> FunctionArguments(string arguments)
    {
        string normalized = arguments.Replace('/', ' ');
        string[] parts = arguments.Contains(',', StringComparison.Ordinal)
            ? arguments.Split(',', StringSplitOptions.TrimEntries)
            : normalized.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return [.. parts];
    }

    private static bool TryParseRgbFunction(string arguments, out RgbaColor color)
    {
        color = default;
        List<string> parts = FunctionArguments(arguments);
        if (parts.Count is < 3 or > 4)
        {
            return false;
        }

        if (!TryChannel(parts[0], out byte r) || !TryChannel(parts[1], out byte g) || !TryChannel(parts[2], out byte b))
        {
            return false;
        }

        byte a = 255;
        if (parts.Count == 4 && !TryAlpha(parts[3], out a))
        {
            return false;
        }

        color = new RgbaColor(r, g, b, a);
        return true;

        static bool TryChannel(string text, out byte value)
        {
            value = 0;
            bool percent = text.EndsWith('%');
            if (!TryParseNumber(percent ? text[..^1] : text, out double number))
            {
                return false;
            }

            value = (byte)Math.Round(Math.Clamp(percent ? number * 255 / 100 : number, 0, 255), MidpointRounding.AwayFromZero);
            return true;
        }
    }

    private static bool TryAlpha(string text, out byte alpha)
    {
        alpha = 255;
        bool percent = text.EndsWith('%');
        if (!TryParseNumber(percent ? text[..^1] : text, out double number))
        {
            return false;
        }

        alpha = (byte)Math.Round(Math.Clamp(percent ? number / 100 : number, 0, 1) * 255, MidpointRounding.AwayFromZero);
        return true;
    }

    private static bool TryParseHslFunction(string arguments, out RgbaColor color)
    {
        color = default;
        List<string> parts = FunctionArguments(arguments);
        if (parts.Count is < 3 or > 4
            || !TryParseNumber(parts[0].Replace("deg", string.Empty, StringComparison.Ordinal), out double hue)
            || !TryParseNumber(parts[1].TrimEnd('%'), out double saturation)
            || !TryParseNumber(parts[2].TrimEnd('%'), out double lightness))
        {
            return false;
        }

        byte a = 255;
        if (parts.Count == 4 && !TryAlpha(parts[3], out a))
        {
            return false;
        }

        double h = ((hue % 360) + 360) % 360 / 360;
        double s = Math.Clamp(saturation / 100, 0, 1);
        double l = Math.Clamp(lightness / 100, 0, 1);
        double q = l < 0.5 ? l * (1 + s) : l + s - (l * s);
        double p = (2 * l) - q;
        color = new RgbaColor(ToByte(Hue(p, q, h + (1.0 / 3))), ToByte(Hue(p, q, h)), ToByte(Hue(p, q, h - (1.0 / 3))), a);
        return true;

        static double Hue(double p, double q, double t)
        {
            if (t < 0)
            {
                t++;
            }
            else if (t > 1)
            {
                t--;
            }

            if (t < 1.0 / 6)
            {
                return p + ((q - p) * 6 * t);
            }

            if (t < 0.5)
            {
                return q;
            }

            return t < 2.0 / 3 ? p + ((q - p) * ((2.0 / 3) - t) * 6) : p;
        }

        static byte ToByte(double v) => (byte)Math.Round(Math.Clamp(v, 0, 1) * 255, MidpointRounding.AwayFromZero);
    }

    private static Dictionary<string, RgbaColor> BuildNamedColors()
    {
        (string Name, int Rgb)[] colors =
        [
            ("aliceblue", 0xF0F8FF), ("antiquewhite", 0xFAEBD7), ("aqua", 0x00FFFF), ("aquamarine", 0x7FFFD4), ("azure", 0xF0FFFF),
            ("beige", 0xF5F5DC), ("bisque", 0xFFE4C4), ("black", 0x000000), ("blanchedalmond", 0xFFEBCD), ("blue", 0x0000FF),
            ("blueviolet", 0x8A2BE2), ("brown", 0xA52A2A), ("burlywood", 0xDEB887), ("cadetblue", 0x5F9EA0), ("chartreuse", 0x7FFF00),
            ("chocolate", 0xD2691E), ("coral", 0xFF7F50), ("cornflowerblue", 0x6495ED), ("cornsilk", 0xFFF8DC), ("crimson", 0xDC143C),
            ("cyan", 0x00FFFF), ("darkblue", 0x00008B), ("darkcyan", 0x008B8B), ("darkgoldenrod", 0xB8860B), ("darkgray", 0xA9A9A9),
            ("darkgreen", 0x006400), ("darkgrey", 0xA9A9A9), ("darkkhaki", 0xBDB76B), ("darkmagenta", 0x8B008B), ("darkolivegreen", 0x556B2F),
            ("darkorange", 0xFF8C00), ("darkorchid", 0x9932CC), ("darkred", 0x8B0000), ("darksalmon", 0xE9967A), ("darkseagreen", 0x8FBC8F),
            ("darkslateblue", 0x483D8B), ("darkslategray", 0x2F4F4F), ("darkslategrey", 0x2F4F4F), ("darkturquoise", 0x00CED1),
            ("darkviolet", 0x9400D3), ("deeppink", 0xFF1493), ("deepskyblue", 0x00BFFF), ("dimgray", 0x696969), ("dimgrey", 0x696969),
            ("dodgerblue", 0x1E90FF), ("firebrick", 0xB22222), ("floralwhite", 0xFFFAF0), ("forestgreen", 0x228B22), ("fuchsia", 0xFF00FF),
            ("gainsboro", 0xDCDCDC), ("ghostwhite", 0xF8F8FF), ("gold", 0xFFD700), ("goldenrod", 0xDAA520), ("gray", 0x808080),
            ("green", 0x008000), ("greenyellow", 0xADFF2F), ("grey", 0x808080), ("honeydew", 0xF0FFF0), ("hotpink", 0xFF69B4),
            ("indianred", 0xCD5C5C), ("indigo", 0x4B0082), ("ivory", 0xFFFFF0), ("khaki", 0xF0E68C), ("lavender", 0xE6E6FA),
            ("lavenderblush", 0xFFF0F5), ("lawngreen", 0x7CFC00), ("lemonchiffon", 0xFFFACD), ("lightblue", 0xADD8E6), ("lightcoral", 0xF08080),
            ("lightcyan", 0xE0FFFF), ("lightgoldenrodyellow", 0xFAFAD2), ("lightgray", 0xD3D3D3), ("lightgreen", 0x90EE90), ("lightgrey", 0xD3D3D3),
            ("lightpink", 0xFFB6C1), ("lightsalmon", 0xFFA07A), ("lightseagreen", 0x20B2AA), ("lightskyblue", 0x87CEFA),
            ("lightslategray", 0x778899), ("lightslategrey", 0x778899), ("lightsteelblue", 0xB0C4DE), ("lightyellow", 0xFFFFE0),
            ("lime", 0x00FF00), ("limegreen", 0x32CD32), ("linen", 0xFAF0E6), ("magenta", 0xFF00FF), ("maroon", 0x800000),
            ("mediumaquamarine", 0x66CDAA), ("mediumblue", 0x0000CD), ("mediumorchid", 0xBA55D3), ("mediumpurple", 0x9370DB),
            ("mediumseagreen", 0x3CB371), ("mediumslateblue", 0x7B68EE), ("mediumspringgreen", 0x00FA9A), ("mediumturquoise", 0x48D1CC),
            ("mediumvioletred", 0xC71585), ("midnightblue", 0x191970), ("mintcream", 0xF5FFFA), ("mistyrose", 0xFFE4E1), ("moccasin", 0xFFE4B5),
            ("navajowhite", 0xFFDEAD), ("navy", 0x000080), ("oldlace", 0xFDF5E6), ("olive", 0x808000), ("olivedrab", 0x6B8E23),
            ("orange", 0xFFA500), ("orangered", 0xFF4500), ("orchid", 0xDA70D6), ("palegoldenrod", 0xEEE8AA), ("palegreen", 0x98FB98),
            ("paleturquoise", 0xAFEEEE), ("palevioletred", 0xDB7093), ("papayawhip", 0xFFEFD5), ("peachpuff", 0xFFDAB9), ("peru", 0xCD853F),
            ("pink", 0xFFC0CB), ("plum", 0xDDA0DD), ("powderblue", 0xB0E0E6), ("purple", 0x800080), ("rebeccapurple", 0x663399),
            ("red", 0xFF0000), ("rosybrown", 0xBC8F8F), ("royalblue", 0x4169E1), ("saddlebrown", 0x8B4513), ("salmon", 0xFA8072),
            ("sandybrown", 0xF4A460), ("seagreen", 0x2E8B57), ("seashell", 0xFFF5EE), ("sienna", 0xA0522D), ("silver", 0xC0C0C0),
            ("skyblue", 0x87CEEB), ("slateblue", 0x6A5ACD), ("slategray", 0x708090), ("slategrey", 0x708090), ("snow", 0xFFFAFA),
            ("springgreen", 0x00FF7F), ("steelblue", 0x4682B4), ("tan", 0xD2B48C), ("teal", 0x008080), ("thistle", 0xD8BFD8),
            ("tomato", 0xFF6347), ("turquoise", 0x40E0D0), ("violet", 0xEE82EE), ("wheat", 0xF5DEB3), ("white", 0xFFFFFF),
            ("whitesmoke", 0xF5F5F5), ("yellow", 0xFFFF00), ("yellowgreen", 0x9ACD32),
        ];

        var table = new Dictionary<string, RgbaColor>(colors.Length + 1, StringComparer.Ordinal)
        {
            ["transparent"] = RgbaColor.Transparent,
        };
        foreach ((string name, int rgb) in colors)
        {
            table[name] = new RgbaColor((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        }

        return table;
    }
}
