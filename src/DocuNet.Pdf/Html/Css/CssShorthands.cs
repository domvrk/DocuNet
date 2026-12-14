using DocuNet.Core.Imaging;

namespace DocuNet.Pdf.Html;

/// <summary>Expands shorthand properties (<c>margin</c>, <c>border</c>, <c>font</c>, ...) into longhands.</summary>
internal static class CssShorthands
{
    private const string Top = "top";
    private const string Right = "right";
    private const string Bottom = "bottom";
    private const string Left = "left";
    private const string Inherit = "inherit";

    private static readonly string[] Sides = [Top, Right, Bottom, Left];

    private static readonly HashSet<string> BorderStyles = new(StringComparer.Ordinal)
    {
        "none", "hidden", "dotted", "dashed", "solid", "double", "groove", "ridge", "inset", "outset",
    };

    private static readonly HashSet<string> CssWideKeywords = new(StringComparer.Ordinal) { Inherit, "initial", "unset" };

    public static void Expand(string name, string value, bool important, List<CssDeclaration> output)
    {
        switch (name)
        {
            case "margin" or "padding":
                ExpandBox(value, important, output, side => $"{name}-{side}");
                break;
            case "border-width" or "border-style" or "border-color":
                string kind = name[7..];
                ExpandBox(value, important, output, side => $"border-{side}-{kind}");
                break;
            case "border":
                foreach (string side in Sides)
                {
                    ExpandBorderSide(side, value, important, output);
                }

                break;
            case "border-top" or "border-right" or "border-bottom" or "border-left":
                ExpandBorderSide(name[7..], value, important, output);
                break;
            case "background":
                ExpandBackground(value, important, output);
                break;
            case "font":
                ExpandFont(value, important, output);
                break;
            case "list-style":
                ExpandListStyle(value, important, output);
                break;
            case "break-before" or "break-after" or "break-inside":
                output.Add(new("page-" + name, value.ToLowerInvariant(), important));
                break;
            case "text-decoration-line":
                output.Add(new("text-decoration", value.ToLowerInvariant(), important));
                break;
            default:
                output.Add(new(name, value, important));
                break;
        }
    }

    /// <summary>Expands a 1-4 value box shorthand (top, right, bottom, left).</summary>
    private static void ExpandBox(string value, bool important, List<CssDeclaration> output, Func<string, string> longhand)
    {
        List<string> parts = CssValues.SplitTokens(value);
        if (parts.Count is < 1 or > 4)
        {
            return;
        }

        string top = parts[0];
        string right = parts.Count > 1 ? parts[1] : top;
        string bottom = parts.Count > 2 ? parts[2] : top;
        string left = parts.Count > 3 ? parts[3] : right;
        output.Add(new(longhand(Top), top, important));
        output.Add(new(longhand(Right), right, important));
        output.Add(new(longhand(Bottom), bottom, important));
        output.Add(new(longhand(Left), left, important));
    }

    private static void ExpandBorderSide(string side, string value, bool important, List<CssDeclaration> output)
    {
        string prefix = "border-" + side;
        string lower = value.ToLowerInvariant();
        if (CssWideKeywords.Contains(lower))
        {
            output.Add(new(prefix + "-width", lower, important));
            output.Add(new(prefix + "-style", lower, important));
            output.Add(new(prefix + "-color", lower, important));
            return;
        }

        string width = "medium";
        string style = "none";
        string color = "currentcolor";
        foreach (string token in CssValues.SplitTokens(lower))
        {
            if (BorderStyles.Contains(token))
            {
                style = token;
            }
            else if (token is "thin" or "medium" or "thick" || char.IsAsciiDigit(token[0]) || token[0] is '.' or '-' or '+')
            {
                width = token;
            }
            else
            {
                color = token;
            }
        }

        output.Add(new(prefix + "-width", width, important));
        output.Add(new(prefix + "-style", style, important));
        output.Add(new(prefix + "-color", color, important));
    }

    private static void ExpandBackground(string value, bool important, List<CssDeclaration> output)
    {
        string lower = value.ToLowerInvariant();
        if (CssWideKeywords.Contains(lower))
        {
            output.Add(new("background-color", lower, important));
            return;
        }

        // The color is the only component rendered; other components (images, positions) are ignored.
        string color = "transparent";
        foreach (string token in CssValues.SplitTokens(value))
        {
            if (CssValues.TryParseColor(token, RgbaColor.Black, out _))
            {
                color = token;
            }
        }

        output.Add(new("background-color", color, important));
    }

    private static void ExpandListStyle(string value, bool important, List<CssDeclaration> output)
    {
        foreach (string token in CssValues.SplitTokens(value.ToLowerInvariant()))
        {
            if (token is not ("inside" or "outside") && !token.StartsWith("url(", StringComparison.Ordinal))
            {
                output.Add(new("list-style-type", token, important));
                return;
            }
        }
    }

    /// <summary>Expands <c>font: [style] [variant] [weight] size[/line-height] family</c>.</summary>
    private static void ExpandFont(string value, bool important, List<CssDeclaration> output)
    {
        List<string> tokens = CssValues.SplitTokens(value);
        string style = "normal";
        string weight = "normal";
        for (int i = 0; i < tokens.Count; i++)
        {
            string token = tokens[i];
            string lower = token.ToLowerInvariant();
            if (lower is "italic" or "oblique")
            {
                style = lower;
                continue;
            }

            if (lower is "bold" or "bolder" or "lighter" || (lower.Length == 3 && lower.All(char.IsAsciiDigit)))
            {
                weight = lower;
                continue;
            }

            if (lower is "normal" or "small-caps")
            {
                continue;
            }

            // The first other token is the size (optionally "/line-height"); the rest is the family list.
            string size = token;
            string? lineHeight = null;
            int slash = token.IndexOf('/', StringComparison.Ordinal);
            int familyStart = i + 1;
            if (slash >= 0)
            {
                size = token[..slash];
                lineHeight = token[(slash + 1)..];
                if (lineHeight.Length == 0 && familyStart < tokens.Count)
                {
                    lineHeight = tokens[familyStart++];
                }
            }
            else if (familyStart < tokens.Count && tokens[familyStart].StartsWith('/'))
            {
                string next = tokens[familyStart];
                familyStart++;
                if (next.Length > 1)
                {
                    lineHeight = next[1..];
                }
                else if (familyStart < tokens.Count)
                {
                    lineHeight = tokens[familyStart];
                    familyStart++;
                }
            }

            if (familyStart >= tokens.Count)
            {
                return; // A family is required.
            }

            output.Add(new("font-style", style, important));
            output.Add(new("font-weight", weight, important));
            output.Add(new("font-size", size, important));
            output.Add(new("line-height", lineHeight ?? "normal", important));
            output.Add(new("font-family", string.Join(' ', tokens.Skip(familyStart)), important));
            return;
        }
    }
}
