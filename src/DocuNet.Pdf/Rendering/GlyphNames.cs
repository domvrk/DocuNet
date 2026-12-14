using System.Collections.Frozen;

namespace DocuNet.Pdf.Rendering;

/// <summary>Maps the Adobe standard glyph names of printable ASCII (and common typographic look-alikes) to characters.</summary>
internal static class GlyphNames
{
    private static readonly FrozenDictionary<string, char> Names = Build();

    /// <summary>The character for glyph <paramref name="name"/>; <c>'�'</c> when unknown.</summary>
    public static char ToChar(string name)
    {
        if (Names.TryGetValue(name, out char c))
        {
            return c;
        }

        // "uniXXXX" names carry the code point directly.
        if (name.Length == 7 && name.StartsWith("uni", StringComparison.Ordinal)
            && int.TryParse(name.AsSpan(3), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out int code))
        {
            return (char)code;
        }

        return name.Length == 1 && char.IsAsciiLetter(name[0]) ? name[0] : '�';
    }

    private static FrozenDictionary<string, char> Build()
    {
        var names = new Dictionary<string, char>(StringComparer.Ordinal)
        {
            ["space"] = ' ', ["exclam"] = '!', ["quotedbl"] = '"', ["numbersign"] = '#', ["dollar"] = '$', ["percent"] = '%',
            ["ampersand"] = '&', ["quotesingle"] = '\'', ["quoteright"] = '\'', ["parenleft"] = '(', ["parenright"] = ')',
            ["asterisk"] = '*', ["plus"] = '+', ["comma"] = ',', ["hyphen"] = '-', ["period"] = '.', ["slash"] = '/',
            ["zero"] = '0', ["one"] = '1', ["two"] = '2', ["three"] = '3', ["four"] = '4', ["five"] = '5', ["six"] = '6',
            ["seven"] = '7', ["eight"] = '8', ["nine"] = '9', ["colon"] = ':', ["semicolon"] = ';', ["less"] = '<',
            ["equal"] = '=', ["greater"] = '>', ["question"] = '?', ["at"] = '@', ["bracketleft"] = '[',
            ["backslash"] = '\\', ["bracketright"] = ']', ["asciicircum"] = '^', ["underscore"] = '_', ["grave"] = '`',
            ["quoteleft"] = '\'', ["braceleft"] = '{', ["bar"] = '|', ["braceright"] = '}', ["asciitilde"] = '~',
            ["minus"] = '-', ["endash"] = '-', ["emdash"] = '-', ["quotedblleft"] = '"', ["quotedblright"] = '"',
            ["bullet"] = '.', ["periodcentered"] = '.', ["ellipsis"] = '.', ["nbspace"] = ' ', ["multiply"] = 'x',
        };

        return names.ToFrozenDictionary(StringComparer.Ordinal);
    }
}
