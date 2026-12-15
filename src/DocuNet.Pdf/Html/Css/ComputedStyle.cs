using DocuNet.Core.Imaging;
using DocuNet.Pdf.Writing;

namespace DocuNet.Pdf.Html;

internal enum DisplayKind
{
    None,
    Inline,
    Block,
    InlineBlock,
    ListItem,
    Table,
    TableRow,
    TableCell,
    TableRowGroup,
    TableHeaderGroup,
    TableFooterGroup,
    TableCaption,
}

internal enum FontFamilyKind
{
    Sans,
    Serif,
    Mono,
    Symbol,
    Dingbats,
}

internal enum TextAlignKind
{
    Left,
    Center,
    Right,
    Justify,
}

internal enum WhiteSpaceKind
{
    Normal,
    Pre,
    PreWrap,
    NoWrap,
    PreLine,
}

internal enum VerticalAlignKind
{
    Baseline,
    Sub,
    Super,
    Top,
    Middle,
    Bottom,
}

internal enum ListStyleKind
{
    None,
    Disc,
    Circle,
    Square,
    Decimal,
    DecimalLeadingZero,
    LowerAlpha,
    UpperAlpha,
    LowerRoman,
    UpperRoman,
}

internal enum TextTransformKind
{
    None,
    Uppercase,
    Lowercase,
    Capitalize,
}

internal enum BreakKind
{
    Auto,
    Page,
    Avoid,
}

/// <summary>Four per-side values in CSS order: top, right, bottom, left.</summary>
internal readonly record struct Sides<T>(T Top, T Right, T Bottom, T Left)
{
    public Sides(T all)
        : this(all, all, all, all)
    {
    }

    public T this[int side] => side switch
    {
        0 => Top,
        1 => Right,
        2 => Bottom,
        _ => Left,
    };

    public Sides<T> With(int side, T value) => side switch
    {
        0 => this with { Top = value },
        1 => this with { Right = value },
        2 => this with { Bottom = value },
        _ => this with { Left = value },
    };
}

/// <summary>The computed values of the supported CSS properties for one element (lengths in points).</summary>
internal sealed class ComputedStyle
{
    // ---- Inherited properties ----

    public FontFamilyKind FontFamily { get; set; }

    public bool Bold { get; set; }

    public bool Italic { get; set; }

    public double FontSize { get; set; } = 12;

    public RgbaColor Color { get; set; } = RgbaColor.Black;

    /// <summary>The line height as a multiple of the font size, or null when <see cref="LineHeightPoints"/> applies.</summary>
    public double? LineHeightMultiplier { get; set; } = 1.3;

    public double LineHeightPoints { get; set; }

    public TextAlignKind TextAlign { get; set; }

    public bool Underline { get; set; }

    public bool LineThrough { get; set; }

    public WhiteSpaceKind WhiteSpace { get; set; }

    public bool Hidden { get; set; }

    public ListStyleKind ListStyleType { get; set; } = ListStyleKind.Disc;

    public TextTransformKind TextTransform { get; set; }

    public CssLength TextIndent { get; set; } = CssLength.Zero;

    public bool BorderCollapse { get; set; }

    public double BorderSpacing { get; set; }

    // ---- Non-inherited properties ----

    public DisplayKind Display { get; set; } = DisplayKind.Inline;

    public CssLength Width { get; set; } = CssLength.Auto;

    public CssLength Height { get; set; } = CssLength.Auto;

    public CssLength MinWidth { get; set; } = CssLength.Zero;

    public CssLength MaxWidth { get; set; } = CssLength.None;

    public CssLength MinHeight { get; set; } = CssLength.Zero;

    public CssLength MaxHeight { get; set; } = CssLength.None;

    public Sides<CssLength> Margin { get; set; } = new(CssLength.Zero);

    public Sides<CssLength> Padding { get; set; } = new(CssLength.Zero);

    /// <summary>Declared border widths; the used width is 0 where the style is <c>none</c> (see <see cref="BorderWidth"/>).</summary>
    public Sides<double> DeclaredBorderWidth { get; set; } = new(2.25);

    public Sides<bool> BorderVisible { get; set; } = new(false);

    /// <summary>Border colors; null means <c>currentcolor</c>.</summary>
    public Sides<RgbaColor?> BorderColorDeclared { get; set; } = new((RgbaColor?)null);

    public RgbaColor BackgroundColor { get; set; } = RgbaColor.Transparent;

    public BreakKind BreakBefore { get; set; }

    public BreakKind BreakAfter { get; set; }

    public BreakKind BreakInside { get; set; }

    public VerticalAlignKind VerticalAlign { get; set; }

    public bool BorderBox { get; set; }

    // ---- Derived values ----

    /// <summary>The used line height in points.</summary>
    public double LineHeight => LineHeightMultiplier is { } multiplier ? multiplier * FontSize : LineHeightPoints;

    public PdfStandardFont Font => FontFamily switch
    {
        FontFamilyKind.Serif => Variant(PdfStandardFont.TimesRoman),
        FontFamilyKind.Mono => Variant(PdfStandardFont.Courier),
        FontFamilyKind.Symbol => PdfStandardFont.Symbol,
        FontFamilyKind.Dingbats => PdfStandardFont.ZapfDingbats,
        _ => Variant(PdfStandardFont.Helvetica),
    };

    public bool IsBlockLevel => Display is DisplayKind.Block or DisplayKind.ListItem or DisplayKind.Table or DisplayKind.TableRow
        or DisplayKind.TableCell or DisplayKind.TableRowGroup or DisplayKind.TableHeaderGroup or DisplayKind.TableFooterGroup or DisplayKind.TableCaption;

    /// <summary>The used border width of <paramref name="side"/> (0 when the border style is none or hidden).</summary>
    public double BorderWidth(int side) => BorderVisible[side] ? DeclaredBorderWidth[side] : 0;

    public RgbaColor BorderColor(int side) => BorderColorDeclared[side] ?? Color;

    public bool HasBorder => BorderWidth(0) > 0 || BorderWidth(1) > 0 || BorderWidth(2) > 0 || BorderWidth(3) > 0;

    /// <summary>The style of an element's children before their own declarations: inherited properties copied, others initial.</summary>
    public ComputedStyle CreateInherited() => new()
    {
        FontFamily = FontFamily,
        Bold = Bold,
        Italic = Italic,
        FontSize = FontSize,
        Color = Color,
        LineHeightMultiplier = LineHeightMultiplier,
        LineHeightPoints = LineHeightPoints,
        TextAlign = TextAlign,
        Underline = Underline,
        LineThrough = LineThrough,
        WhiteSpace = WhiteSpace,
        Hidden = Hidden,
        ListStyleType = ListStyleType,
        TextTransform = TextTransform,
        TextIndent = TextIndent,
        BorderCollapse = BorderCollapse,
        BorderSpacing = BorderSpacing,
    };

    /// <summary>The bold/italic variant of a text family: each family lists regular, bold, italic, bold-italic in order.</summary>
    private PdfStandardFont Variant(PdfStandardFont regular) => (PdfStandardFont)((int)regular + (Bold ? 1 : 0) + (Italic ? 2 : 0));

    /// <summary>A copy of every property.</summary>
    public ComputedStyle Clone() => (ComputedStyle)MemberwiseClone();
}
