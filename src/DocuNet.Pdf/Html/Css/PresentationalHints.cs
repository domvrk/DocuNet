using System.Globalization;

namespace DocuNet.Pdf.Html;

/// <summary>
/// Maps legacy presentational attributes (<c>align</c>, <c>bgcolor</c>, <c>width</c>, table <c>border</c>,
/// <c>cellpadding</c>, <c>cellspacing</c>, <c>&lt;font&gt;</c>, ...) to CSS declarations that sit just above the
/// user-agent style sheet in the cascade.
/// </summary>
internal static class PresentationalHints
{
    private const string TextAlign = "text-align";
    private const string Width = "width";
    private const string Height = "height";

    private static readonly List<CssDeclaration> NoHints = [];

    public static List<CssDeclaration> Collect(HtmlElement element)
    {
        if (element.Attributes.Count == 0 && element.Name is not ("td" or "th"))
        {
            return NoHints;
        }

        var hints = new List<CssDeclaration>();
        switch (element.Name)
        {
            case "table":
                AddTableHints(element, hints);
                break;
            case "td" or "th":
                AddCellHints(element, hints);
                break;
            case "img":
                AddDimension(element, Width, hints);
                AddDimension(element, Height, hints);
                break;
            case "font":
                AddFontHints(element, hints);
                break;
            case "ol" or "ul" or "li":
                AddListType(element, hints);
                break;
            case "hr":
                AddDimension(element, Width, hints);
                if (element.GetAttribute("color") is { } hrColor)
                {
                    Add(hints, "border-top-color", hrColor);
                }

                break;
            case "body":
                if (element.GetAttribute("text") is { } text)
                {
                    Add(hints, "color", text);
                }

                break;
        }

        if (element.Name is "p" or "div" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or "tr" or "thead" or "tbody" or "tfoot" or "caption"
            && element.GetAttribute("align") is { } align)
        {
            AddAlign(align, hints);
        }

        if (element.Name is "body" or "tr" or "thead" or "tbody" or "tfoot" && element.GetAttribute("bgcolor") is { } background)
        {
            Add(hints, "background-color", background);
        }

        if (element.Name is "tr" or "thead" or "tbody" or "tfoot" && element.GetAttribute("valign") is { } valign)
        {
            Add(hints, "vertical-align", valign);
        }

        return hints;
    }

    private static void AddTableHints(HtmlElement table, List<CssDeclaration> hints)
    {
        AddDimension(table, Width, hints);
        AddDimension(table, Height, hints);
        if (table.GetAttribute("bgcolor") is { } background)
        {
            Add(hints, "background-color", background);
        }

        if (table.GetAttribute("align") is { } align)
        {
            string lower = align.Trim().ToLowerInvariant();
            if (lower == "center")
            {
                Add(hints, "margin-left", "auto");
                Add(hints, "margin-right", "auto");
            }
            else if (lower == "right")
            {
                Add(hints, "margin-left", "auto");
            }
        }

        if (TableBorder(table) is { } border)
        {
            CssShorthands.Expand("border", border > 0 ? Px(border) + " outset #808080" : "none", important: false, hints);
        }

        if (ParsePixels(table.GetAttribute("cellspacing")) is { } spacing)
        {
            Add(hints, "border-spacing", Px(spacing));
        }
    }

    private static void AddCellHints(HtmlElement cell, List<CssDeclaration> hints)
    {
        AddDimension(cell, Width, hints);
        AddDimension(cell, Height, hints);
        if (cell.GetAttribute("align") is { } align)
        {
            AddAlign(align, hints);
        }

        if (cell.GetAttribute("valign") is { } valign)
        {
            Add(hints, "vertical-align", valign);
        }

        if (cell.GetAttribute("bgcolor") is { } background)
        {
            Add(hints, "background-color", background);
        }

        if (cell.GetAttribute("nowrap") is not null)
        {
            Add(hints, "white-space", "nowrap");
        }

        HtmlElement? table = cell.Parent;
        while (table is not null && table.Name != "table")
        {
            table = table.Parent;
        }

        if (table is null)
        {
            return;
        }

        if (TableBorder(table) is > 0)
        {
            CssShorthands.Expand("border", "1px inset #808080", important: false, hints);
        }

        if (ParsePixels(table.GetAttribute("cellpadding")) is { } padding)
        {
            CssShorthands.Expand("padding", Px(padding), important: false, hints);
        }
    }

    private static void AddFontHints(HtmlElement font, List<CssDeclaration> hints)
    {
        if (font.GetAttribute("color") is { } color)
        {
            Add(hints, "color", color);
        }

        if (font.GetAttribute("face") is { } face)
        {
            Add(hints, "font-family", face);
        }

        if (font.GetAttribute("size") is { } sizeText && sizeText.Trim() is { Length: > 0 } trimmed)
        {
            bool relative = trimmed[0] is '+' or '-';
            if (int.TryParse(trimmed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int size))
            {
                int level = (int)Math.Clamp(relative ? 3L + size : size, 1, 7); // long: size="+2147483647" must not wrap
                string[] keywords = ["x-small", "small", "medium", "large", "x-large", "xx-large", "xxx-large"];
                Add(hints, "font-size", keywords[level - 1]);
            }
        }
    }

    private static void AddListType(HtmlElement element, List<CssDeclaration> hints)
    {
        string? type = element.GetAttribute("type");
        string? style = type switch
        {
            "1" => "decimal",
            "a" => "lower-alpha",
            "A" => "upper-alpha",
            "i" => "lower-roman",
            "I" => "upper-roman",
            _ => type?.Trim().ToLowerInvariant() switch
            {
                "disc" => "disc",
                "circle" => "circle",
                "square" => "square",
                "none" => "none",
                _ => null,
            },
        };

        if (style is not null)
        {
            Add(hints, "list-style-type", style);
        }
    }

    private static void AddAlign(string align, List<CssDeclaration> hints)
    {
        string lower = align.Trim().ToLowerInvariant();
        if (lower is "left" or "right" or "center" or "justify")
        {
            Add(hints, TextAlign, lower);
        }
        else if (lower == "middle")
        {
            Add(hints, TextAlign, "center");
        }
    }

    /// <summary>Adds a <c>width</c>/<c>height</c> from an attribute: a number of pixels or a percentage.</summary>
    private static void AddDimension(HtmlElement element, string attribute, List<CssDeclaration> hints)
    {
        string? value = element.GetAttribute(attribute)?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            return;
        }

        if (value.EndsWith('%'))
        {
            if (CssValues.TryParseNumber(value[..^1], out double percent) && percent >= 0)
            {
                Add(hints, attribute, percent.ToString(CultureInfo.InvariantCulture) + "%");
            }

            return;
        }

        if (ParsePixels(value) is { } pixels)
        {
            Add(hints, attribute, Px(pixels));
        }
    }

    /// <summary>The table's <c>border</c> attribute in pixels; a bare <c>border</c> means 1.</summary>
    private static double? TableBorder(HtmlElement table)
    {
        string? border = table.GetAttribute("border");
        return border is not null && border.Trim().Length == 0 ? 1 : ParsePixels(border);
    }

    /// <summary>Parses a non-negative number of pixels (an optional trailing <c>px</c> is accepted).</summary>
    private static double? ParsePixels(string? value)
    {
        if (value is null)
        {
            return null;
        }

        string trimmed = value.Trim();
        if (trimmed.EndsWith("px", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^2];
        }

        if (trimmed.Length == 0)
        {
            return 0;
        }

        return CssValues.TryParseNumber(trimmed, out double number) && number >= 0 ? number : null;
    }

    private static string Px(double pixels) => pixels.ToString(CultureInfo.InvariantCulture) + "px";

    private static void Add(List<CssDeclaration> hints, string property, string value) => hints.Add(new CssDeclaration(property, value, Important: false));
}
