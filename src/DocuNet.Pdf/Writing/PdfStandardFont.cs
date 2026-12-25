using System.Text;

namespace DocuNet.Pdf.Writing;

/// <summary>
/// The PDF Standard 14 Type 1 fonts (ISO 32000-1 §9.6.2.2). Every conforming PDF viewer provides these fonts itself,
/// so documents that use them need no embedded font program and no fonts installed on the machine that creates or
/// displays them (Linux, Windows or macOS).
/// </summary>
/// <remarks>
/// The text families (<c>Helvetica*</c>, <c>Times*</c>, <c>Courier*</c>) are written with <c>/WinAnsiEncoding</c>
/// (Windows-1252), which covers ASCII, Latin-1 accented letters and typographic punctuation such as smart quotes,
/// dashes, <c>€</c>, <c>•</c> and <c>©</c>. <see cref="Symbol"/> and <see cref="ZapfDingbats"/> use their own built-in
/// encodings and accept only printable ASCII codes, which select their symbol glyphs.
/// </remarks>
public enum PdfStandardFont
{
    /// <summary>Helvetica: the default sans-serif font.</summary>
    Helvetica,

    /// <summary>Helvetica-Bold.</summary>
    HelveticaBold,

    /// <summary>Helvetica-Oblique.</summary>
    HelveticaOblique,

    /// <summary>Helvetica-BoldOblique.</summary>
    HelveticaBoldOblique,

    /// <summary>Times-Roman: a serif font.</summary>
    TimesRoman,

    /// <summary>Times-Bold.</summary>
    TimesBold,

    /// <summary>Times-Italic.</summary>
    TimesItalic,

    /// <summary>Times-BoldItalic.</summary>
    TimesBoldItalic,

    /// <summary>Courier: a monospace font (every character is 600/1000 em wide).</summary>
    Courier,

    /// <summary>Courier-Bold.</summary>
    CourierBold,

    /// <summary>Courier-Oblique.</summary>
    CourierOblique,

    /// <summary>Courier-BoldOblique.</summary>
    CourierBoldOblique,

    /// <summary>Symbol: Greek letters and mathematical symbols, selected by ASCII codes.</summary>
    Symbol,

    /// <summary>ZapfDingbats: ornaments and dingbats, selected by ASCII codes.</summary>
    ZapfDingbats,
}

/// <summary>
/// Built-in metrics and encoding for the <see cref="PdfStandardFont"/> fonts: <c>/BaseFont</c> names, the Adobe AFM
/// advance widths and Windows-1252 (<c>/WinAnsiEncoding</c>) text encoding, all in managed code with no OS font or
/// code-page lookups, so text measures and wraps identically on every platform.
/// </summary>
public static class PdfStandardFontMetrics
{
    /// <summary>The first and last character code written in a text font's <c>/Widths</c> array.</summary>
    internal const int FirstCode = 0x20;

    internal const int LastCode = 0xFF;

    /// <summary>The replacement for characters a font cannot encode.</summary>
    private const byte Replacement = (byte)'?';

    /// <summary>Unicode values of WinAnsiEncoding codes <c>0x80</c>–<c>0x9F</c>; <c>'\0'</c> marks the five unused codes.</summary>
    private static readonly char[] WinAnsiHigh =
    [
        '€', '\0', '‚', 'ƒ', '„', '…', '†', '‡',
        'ˆ', '‰', 'Š', '‹', 'Œ', '\0', 'Ž', '\0',
        '\0', '‘', '’', '“', '”', '•', '–', '—',
        '˜', '™', 'š', '›', 'œ', '\0', 'ž', 'Ÿ',
    ];

    private static readonly Dictionary<char, byte> WinAnsiReverse = BuildWinAnsiReverse();

    // Advance widths in 1/1000 em, from the Adobe Core 14 AFM files, for codes 0x20-0x7E in WinAnsiEncoding
    // (0x27 is quotesingle and 0x60 is grave, unlike StandardEncoding's curly quotes).
    private static readonly short[] HelveticaAscii =
    [
        278, 278, 355, 556, 556, 889, 667, 191, 333, 333, 389, 584, 278, 333, 278, 278,
        556, 556, 556, 556, 556, 556, 556, 556, 556, 556, 278, 278, 584, 584, 584, 556,
        1015, 667, 667, 722, 722, 667, 611, 778, 722, 278, 500, 667, 556, 833, 722, 778,
        667, 778, 722, 667, 611, 722, 667, 944, 667, 667, 611, 278, 278, 278, 469, 556,
        333, 556, 556, 500, 556, 556, 278, 556, 556, 222, 222, 500, 222, 833, 556, 556,
        556, 556, 333, 500, 278, 556, 500, 722, 500, 500, 500, 334, 260, 334, 584,
    ];

    private static readonly short[] HelveticaBoldAscii =
    [
        278, 333, 474, 556, 556, 889, 722, 238, 333, 333, 389, 584, 278, 333, 278, 278,
        556, 556, 556, 556, 556, 556, 556, 556, 556, 556, 333, 333, 584, 584, 584, 611,
        975, 722, 722, 722, 722, 667, 611, 778, 722, 278, 556, 722, 611, 833, 722, 778,
        667, 778, 722, 667, 611, 722, 667, 944, 667, 667, 611, 333, 278, 333, 584, 556,
        333, 556, 611, 556, 611, 556, 333, 611, 611, 278, 278, 556, 278, 889, 611, 611,
        611, 611, 389, 556, 333, 611, 556, 778, 556, 556, 500, 389, 280, 389, 584,
    ];

    private static readonly short[] TimesRomanAscii =
    [
        250, 333, 408, 500, 500, 833, 778, 180, 333, 333, 500, 564, 250, 333, 250, 278,
        500, 500, 500, 500, 500, 500, 500, 500, 500, 500, 278, 278, 564, 564, 564, 444,
        921, 722, 667, 667, 722, 611, 556, 722, 722, 333, 389, 722, 611, 889, 722, 722,
        556, 722, 667, 556, 611, 722, 722, 944, 722, 722, 611, 333, 278, 333, 469, 500,
        333, 444, 500, 444, 500, 444, 333, 500, 500, 278, 278, 500, 278, 778, 500, 500,
        500, 500, 333, 389, 278, 500, 500, 722, 500, 500, 444, 480, 200, 480, 541,
    ];

    private static readonly short[] TimesBoldAscii =
    [
        250, 333, 555, 500, 500, 1000, 833, 278, 333, 333, 500, 570, 250, 333, 250, 278,
        500, 500, 500, 500, 500, 500, 500, 500, 500, 500, 333, 333, 570, 570, 570, 500,
        930, 722, 667, 722, 722, 667, 611, 778, 778, 389, 500, 778, 667, 944, 722, 778,
        611, 778, 722, 556, 667, 722, 722, 1000, 722, 722, 667, 333, 278, 333, 581, 500,
        333, 500, 556, 444, 556, 444, 333, 500, 556, 278, 333, 556, 278, 833, 556, 500,
        556, 556, 444, 389, 333, 556, 500, 722, 500, 500, 444, 394, 220, 394, 520,
    ];

    private static readonly short[] TimesItalicAscii =
    [
        250, 333, 420, 500, 500, 833, 778, 214, 333, 333, 500, 675, 250, 333, 250, 278,
        500, 500, 500, 500, 500, 500, 500, 500, 500, 500, 333, 333, 675, 675, 675, 500,
        920, 611, 611, 667, 722, 611, 611, 722, 722, 333, 444, 667, 556, 833, 667, 722,
        611, 722, 611, 500, 556, 722, 611, 833, 611, 556, 556, 389, 278, 389, 422, 500,
        333, 500, 500, 444, 500, 444, 278, 500, 500, 278, 278, 444, 278, 722, 500, 500,
        500, 500, 389, 389, 278, 500, 444, 667, 444, 444, 389, 400, 275, 400, 541,
    ];

    private static readonly short[] TimesBoldItalicAscii =
    [
        250, 389, 555, 500, 500, 833, 778, 278, 333, 333, 500, 570, 250, 333, 250, 278,
        500, 500, 500, 500, 500, 500, 500, 500, 500, 500, 333, 333, 570, 570, 570, 500,
        832, 667, 667, 667, 722, 667, 667, 722, 778, 389, 500, 667, 611, 889, 722, 722,
        611, 722, 667, 556, 611, 722, 667, 889, 667, 611, 611, 333, 278, 333, 570, 500,
        333, 500, 500, 444, 500, 444, 333, 500, 556, 278, 278, 500, 278, 778, 556, 500,
        500, 500, 389, 389, 278, 556, 444, 667, 500, 444, 389, 348, 220, 348, 570,
    ];

    // Widths of WinAnsi codes 0x80-0xBF. The unused codes 0x81, 0x8D, 0x8F, 0x90 and 0x9D hold 0 here and are given the
    // bullet's width by BuildWinAnsi (ISO 32000-1 Annex D.2, note 6: viewers show them as bullets).
    private static readonly short[] HelveticaHigh =
    [
        556, 0, 222, 556, 333, 1000, 556, 556, 333, 1000, 667, 333, 1000, 0, 611, 0,
        0, 222, 222, 333, 333, 350, 556, 1000, 333, 1000, 500, 333, 944, 0, 500, 667,
        278, 333, 556, 556, 556, 556, 260, 556, 333, 737, 370, 556, 584, 333, 737, 333,
        400, 584, 333, 333, 333, 556, 537, 278, 333, 333, 365, 556, 834, 834, 834, 611,
    ];

    private static readonly short[] HelveticaBoldHigh =
    [
        556, 0, 278, 556, 500, 1000, 556, 556, 333, 1000, 667, 333, 1000, 0, 611, 0,
        0, 278, 278, 500, 500, 350, 556, 1000, 333, 1000, 556, 333, 944, 0, 500, 667,
        278, 333, 556, 556, 556, 556, 280, 556, 333, 737, 370, 556, 584, 333, 737, 333,
        400, 584, 333, 333, 333, 611, 556, 278, 333, 333, 365, 556, 834, 834, 834, 611,
    ];

    private static readonly short[] TimesRomanHigh =
    [
        500, 0, 333, 500, 444, 1000, 500, 500, 333, 1000, 556, 333, 889, 0, 611, 0,
        0, 333, 333, 444, 444, 350, 500, 1000, 333, 980, 389, 333, 722, 0, 444, 722,
        250, 333, 500, 500, 500, 500, 200, 500, 333, 760, 276, 500, 564, 333, 760, 333,
        400, 564, 300, 300, 333, 500, 453, 250, 333, 300, 310, 500, 750, 750, 750, 444,
    ];

    private static readonly short[] TimesBoldHigh =
    [
        500, 0, 333, 500, 500, 1000, 500, 500, 333, 1000, 556, 333, 1000, 0, 667, 0,
        0, 333, 333, 500, 500, 350, 500, 1000, 333, 1000, 389, 333, 722, 0, 444, 722,
        250, 333, 500, 500, 500, 500, 220, 500, 333, 747, 300, 500, 570, 333, 747, 333,
        400, 570, 300, 300, 333, 556, 540, 250, 333, 300, 330, 500, 750, 750, 750, 500,
    ];

    private static readonly short[] TimesItalicHigh =
    [
        500, 0, 333, 500, 556, 889, 500, 500, 333, 1000, 500, 333, 944, 0, 556, 0,
        0, 333, 333, 556, 556, 350, 500, 889, 333, 980, 389, 333, 667, 0, 389, 556,
        250, 389, 500, 500, 500, 500, 275, 500, 333, 760, 276, 500, 675, 333, 760, 333,
        400, 675, 300, 300, 333, 500, 523, 250, 333, 300, 310, 500, 750, 750, 750, 500,
    ];

    private static readonly short[] TimesBoldItalicHigh =
    [
        500, 0, 333, 500, 500, 1000, 500, 500, 333, 1000, 556, 333, 944, 0, 611, 0,
        0, 333, 333, 500, 500, 350, 500, 1000, 333, 1000, 389, 333, 722, 0, 389, 611,
        250, 389, 500, 500, 500, 500, 220, 500, 333, 747, 266, 500, 606, 333, 747, 333,
        400, 570, 300, 300, 333, 576, 500, 250, 333, 300, 300, 500, 750, 750, 750, 500,
    ];

    // Widths of the Latin-1 letters without an ASCII base letter, in this order:
    // AE (C6), Eth (D0), multiply (D7), Oslash (D8), Thorn (DE), germandbls (DF),
    // ae (E6), eth (F0), divide (F7), oslash (F8), thorn (FE).
    private static readonly short[] HelveticaLatin = [1000, 722, 584, 778, 667, 611, 889, 556, 584, 611, 556];
    private static readonly short[] HelveticaBoldLatin = [1000, 722, 584, 778, 667, 611, 889, 611, 584, 611, 611];
    private static readonly short[] TimesRomanLatin = [889, 722, 564, 722, 556, 500, 667, 500, 564, 500, 500];
    private static readonly short[] TimesBoldLatin = [1000, 722, 570, 778, 611, 556, 722, 500, 570, 500, 556];
    private static readonly short[] TimesItalicLatin = [889, 722, 675, 722, 611, 500, 667, 500, 675, 500, 500];
    private static readonly short[] TimesBoldItalicLatin = [944, 722, 570, 722, 611, 500, 722, 500, 570, 500, 500];

    /// <summary>
    /// Helvetica (and Helvetica-Oblique) draw <c>ì í î ï</c> (<c>0xEC</c>–<c>0xEF</c>) on the 278-wide dotless i, not on
    /// the 222-wide <c>i</c>: the Adobe AFMs give <c>igrave</c>, <c>iacute</c>, <c>icircumflex</c> and <c>idieresis</c> 278.
    /// </summary>
    private static readonly (byte Code, short Width)[] HelveticaAccentedI = [(0xEC, 278), (0xED, 278), (0xEE, 278), (0xEF, 278)];

    /// <summary>The five codes WinAnsiEncoding leaves unused (shown as bullets by viewers).</summary>
    private static readonly byte[] WinAnsiUnusedCodes = [0x81, 0x8D, 0x8F, 0x90, 0x9D];

    /// <summary>The WinAnsi code of the bullet (<c>•</c>), whose width the unused codes take.</summary>
    private const int BulletCode = 0x95;

    /// <summary>The Latin-1 codes in the order of the <c>*Latin</c> tables.</summary>
    private static readonly byte[] LatinSpecialCodes = [0xC6, 0xD0, 0xD7, 0xD8, 0xDE, 0xDF, 0xE6, 0xF0, 0xF7, 0xF8, 0xFE];

    /// <summary>The ASCII base letter of each Latin-1 code <c>0xC0</c>–<c>0xFF</c> ('\0' for the special letters).</summary>
    private const string LatinBaseLetters = "AAAAAA\0CEEEEIIII\0NOOOOO\0\0UUUUY\0\0aaaaaa\0ceeeeiiii\0nooooo\0\0uuuuy\0y";

    /// <summary>Symbol widths for codes 0x20-0x7E (its built-in encoding).</summary>
    private static readonly short[] SymbolAscii =
    [
        250, 333, 713, 500, 549, 833, 778, 439, 333, 333, 500, 549, 250, 549, 250, 278,
        500, 500, 500, 500, 500, 500, 500, 500, 500, 500, 278, 278, 549, 549, 549, 444,
        549, 722, 667, 722, 612, 611, 763, 603, 722, 333, 631, 722, 686, 889, 722, 722,
        768, 741, 556, 592, 611, 690, 439, 768, 645, 795, 611, 333, 863, 333, 658, 500,
        500, 631, 549, 549, 494, 439, 521, 411, 603, 329, 603, 549, 549, 576, 521, 549,
        549, 521, 549, 603, 439, 576, 713, 686, 493, 686, 494, 480, 200, 480, 549,
    ];

    /// <summary>ZapfDingbats widths for codes 0x20-0x7E (its built-in encoding).</summary>
    private static readonly short[] ZapfDingbatsAscii =
    [
        278, 974, 961, 974, 980, 719, 789, 790, 791, 690, 960, 939, 549, 855, 911, 933,
        911, 945, 974, 755, 846, 762, 761, 571, 677, 763, 760, 759, 754, 494, 552, 537,
        577, 692, 786, 788, 788, 790, 793, 794, 816, 823, 789, 841, 823, 833, 816, 831,
        923, 744, 723, 749, 790, 792, 695, 776, 768, 792, 759, 707, 708, 682, 701, 826,
        815, 789, 789, 707, 687, 696, 689, 786, 787, 713, 791, 785, 791, 873, 761, 762,
        762, 759, 759, 892, 892, 788, 784, 438, 138, 277, 415, 392, 392, 668, 668,
    ];

    /// <summary>Widths indexed by <c>code - 0x20</c> for codes 0x20-0xFF, one table per metric family.</summary>
    private static readonly short[] HelveticaWidths = BuildWinAnsi(HelveticaAscii, HelveticaHigh, HelveticaLatin, HelveticaAccentedI);
    private static readonly short[] HelveticaBoldWidths = BuildWinAnsi(HelveticaBoldAscii, HelveticaBoldHigh, HelveticaBoldLatin);
    private static readonly short[] TimesRomanWidths = BuildWinAnsi(TimesRomanAscii, TimesRomanHigh, TimesRomanLatin);
    private static readonly short[] TimesBoldWidths = BuildWinAnsi(TimesBoldAscii, TimesBoldHigh, TimesBoldLatin);
    private static readonly short[] TimesItalicWidths = BuildWinAnsi(TimesItalicAscii, TimesItalicHigh, TimesItalicLatin);
    private static readonly short[] TimesBoldItalicWidths = BuildWinAnsi(TimesBoldItalicAscii, TimesBoldItalicHigh, TimesBoldItalicLatin);
    private static readonly short[] CourierWidths = BuildCourier();

    /// <summary>The exact PDF <c>/BaseFont</c> name of <paramref name="font"/>, e.g. <c>Helvetica-Bold</c>.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="font"/> is not a defined value.</exception>
    public static string GetBaseFontName(PdfStandardFont font) => font switch
    {
        PdfStandardFont.Helvetica => "Helvetica",
        PdfStandardFont.HelveticaBold => "Helvetica-Bold",
        PdfStandardFont.HelveticaOblique => "Helvetica-Oblique",
        PdfStandardFont.HelveticaBoldOblique => "Helvetica-BoldOblique",
        PdfStandardFont.TimesRoman => "Times-Roman",
        PdfStandardFont.TimesBold => "Times-Bold",
        PdfStandardFont.TimesItalic => "Times-Italic",
        PdfStandardFont.TimesBoldItalic => "Times-BoldItalic",
        PdfStandardFont.Courier => "Courier",
        PdfStandardFont.CourierBold => "Courier-Bold",
        PdfStandardFont.CourierOblique => "Courier-Oblique",
        PdfStandardFont.CourierBoldOblique => "Courier-BoldOblique",
        PdfStandardFont.Symbol => "Symbol",
        PdfStandardFont.ZapfDingbats => "ZapfDingbats",
        _ => throw new ArgumentOutOfRangeException(nameof(font), font, "Unknown standard font."),
    };

    /// <summary>True for the text fonts written with <c>/WinAnsiEncoding</c>; false for Symbol and ZapfDingbats.</summary>
    public static bool UsesWinAnsiEncoding(PdfStandardFont font)
    {
        EnsureDefined(font);
        return font is not (PdfStandardFont.Symbol or PdfStandardFont.ZapfDingbats);
    }

    /// <summary>
    /// The advance width of <paramref name="c"/> in thousandths of an em, as the character is encoded for
    /// <paramref name="font"/> (an unencodable character measures as the <c>?</c> that replaces it).
    /// </summary>
    /// <remarks>
    /// Consistent with <see cref="Encode"/> and <see cref="MeasureText"/>: a tab measures as a space, and line breaks
    /// and other control characters (which are never drawn) measure 0.
    /// </remarks>
    public static double GetCharWidth(PdfStandardFont font, char c)
    {
        short[] widths = Widths(font);
        if (c == '\t')
        {
            c = ' ';
        }
        else if (IsDroppedControl(c))
        {
            return 0;
        }

        byte code = EncodeChar(font, c);
        return widths[code - FirstCode];
    }

    /// <summary>
    /// The width of <paramref name="text"/> in points when drawn with <paramref name="font"/> at
    /// <paramref name="fontSize"/> points, exactly as <see cref="PdfPageBuilder.DrawText"/> lays it out (on one line;
    /// tabs count as a space, other control characters and line breaks are ignored).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="fontSize"/> is not a positive, finite number.</exception>
    public static double MeasureText(string text, double fontSize, PdfStandardFont font = PdfStandardFont.Helvetica)
    {
        ArgumentNullException.ThrowIfNull(text);
        ValidateFontSize(fontSize, nameof(fontSize));
        short[] widths = Widths(font);
        long total = 0;
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (TryEncodeRune(font, rune, out byte code))
            {
                total += widths[code - FirstCode];
            }
        }

        return total * fontSize / 1000.0;
    }

    /// <summary>
    /// Encodes <paramref name="text"/> as the single-byte character codes written for <paramref name="font"/>:
    /// Windows-1252 for the text fonts, printable ASCII for Symbol and ZapfDingbats. Characters the font cannot show
    /// (emoji, CJK, ...) become one <c>?</c> each (a surrogate pair counts as one character); tabs become spaces and
    /// other control characters, including line breaks, are dropped.
    /// </summary>
    public static byte[] Encode(PdfStandardFont font, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        EnsureDefined(font);
        if (!text.AsSpan().ContainsAnyExceptInRange(' ', '~'))
        {
            return Encoding.ASCII.GetBytes(text); // every font writes printable ASCII as it is
        }

        var bytes = new List<byte>(text.Length);
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (TryEncodeRune(font, rune, out byte code))
            {
                bytes.Add(code);
            }
        }

        return [.. bytes];
    }

    /// <summary>The widths written as <c>/Widths</c> for codes <see cref="FirstCode"/>..<see cref="LastCode"/> (text fonts only).</summary>
    internal static ReadOnlySpan<short> WidthTable(PdfStandardFont font) => Widths(font);

    /// <summary>
    /// Throws unless <paramref name="fontSize"/> is finite and at least <see cref="PdfPageSize.MinimumDimension"/>, so it
    /// is never written as <c>0 Tf</c>.
    /// </summary>
    internal static void ValidateFontSize(double fontSize, string paramName)
    {
        if (!double.IsFinite(fontSize) || fontSize < PdfPageSize.MinimumDimension)
        {
            throw new ArgumentOutOfRangeException(
                paramName, fontSize, "The font size must be a finite number of at least 0.001 points.");
        }
    }

    /// <summary>The Adobe AFM font-wide metrics written in <paramref name="font"/>'s <c>/FontDescriptor</c>.</summary>
    internal static FontDescriptorMetrics GetDescriptor(PdfStandardFont font) => font switch
    {
        // Flags (ISO 32000-1 Table 123): 1 FixedPitch, 2 Serif, 4 Symbolic, 32 Nonsymbolic, 64 Italic.
        PdfStandardFont.Helvetica => new(32, -166, -225, 1000, 931, 0, 718, -207, 718, 88),
        PdfStandardFont.HelveticaBold => new(32, -170, -228, 1003, 962, 0, 718, -207, 718, 140),
        PdfStandardFont.HelveticaOblique => new(96, -170, -225, 1116, 931, -12, 718, -207, 718, 88),
        PdfStandardFont.HelveticaBoldOblique => new(96, -174, -228, 1114, 962, -12, 718, -207, 718, 140),
        PdfStandardFont.TimesRoman => new(34, -168, -218, 1000, 898, 0, 683, -217, 662, 84),
        PdfStandardFont.TimesBold => new(34, -168, -218, 1000, 935, 0, 683, -217, 676, 139),
        PdfStandardFont.TimesItalic => new(98, -169, -217, 1010, 883, -15.5, 683, -217, 653, 76),
        PdfStandardFont.TimesBoldItalic => new(98, -200, -218, 996, 921, -15, 683, -217, 669, 121),
        PdfStandardFont.Courier => new(35, -23, -250, 715, 805, 0, 629, -157, 562, 51),
        PdfStandardFont.CourierBold => new(35, -113, -250, 749, 801, 0, 629, -157, 562, 106),
        PdfStandardFont.CourierOblique => new(99, -27, -250, 849, 805, -12, 629, -157, 562, 51),
        PdfStandardFont.CourierBoldOblique => new(99, -57, -250, 869, 801, -12, 629, -157, 562, 106),

        // The Symbol and ZapfDingbats AFMs give no ascender, descender or cap height: use the bounding box.
        PdfStandardFont.Symbol => new(4, -180, -293, 1090, 1010, 0, 1010, -293, 1010, 85),
        PdfStandardFont.ZapfDingbats => new(4, -1, -143, 981, 820, 0, 820, -143, 820, 90),
        _ => throw new ArgumentOutOfRangeException(nameof(font), font, "Unknown standard font."),
    };

    /// <summary>C0/C1 controls and DEL: never drawn by <see cref="Encode"/> (tabs are handled before this).</summary>
    private static bool IsDroppedControl(char c) => c < 0x20 || c == 0x7F || c is >= '\u0080' and < '\u00A0';

    internal static void EnsureDefined(PdfStandardFont font)
    {
        if (font is < PdfStandardFont.Helvetica or > PdfStandardFont.ZapfDingbats)
        {
            throw new ArgumentOutOfRangeException(nameof(font), font, "Unknown standard font.");
        }
    }

    /// <summary>The code written for <paramref name="rune"/>, or false when it is dropped.</summary>
    private static bool TryEncodeRune(PdfStandardFont font, Rune rune, out byte code)
    {
        if (rune.Value is >= ' ' and <= '~')
        {
            code = (byte)rune.Value;
            return true;
        }

        if (rune.Value == '\t')
        {
            code = (byte)' ';
            return true;
        }

        if (!rune.IsBmp)
        {
            code = Replacement;
            return true;
        }

        // C0/C1 controls (and line breaks, which DrawText splits on) have no glyph.
        bool dropped = IsDroppedControl((char)rune.Value);
        code = dropped ? default : EncodeChar(font, (char)rune.Value);
        return !dropped;
    }

    private static byte EncodeChar(PdfStandardFont font, char c)
    {
        if (c is >= ' ' and <= '~')
        {
            return (byte)c;
        }

        if (!UsesWinAnsiEncoding(font))
        {
            return Replacement;
        }

        if (c is >= ' ' and <= 'ÿ')
        {
            return (byte)c;
        }

        return WinAnsiReverse.TryGetValue(c, out byte code) ? code : Replacement;
    }

    private static short[] Widths(PdfStandardFont font) => font switch
    {
        PdfStandardFont.Helvetica or PdfStandardFont.HelveticaOblique => HelveticaWidths,
        PdfStandardFont.HelveticaBold or PdfStandardFont.HelveticaBoldOblique => HelveticaBoldWidths,
        PdfStandardFont.TimesRoman => TimesRomanWidths,
        PdfStandardFont.TimesBold => TimesBoldWidths,
        PdfStandardFont.TimesItalic => TimesItalicWidths,
        PdfStandardFont.TimesBoldItalic => TimesBoldItalicWidths,
        PdfStandardFont.Courier or PdfStandardFont.CourierBold or PdfStandardFont.CourierOblique or PdfStandardFont.CourierBoldOblique => CourierWidths,
        PdfStandardFont.Symbol => SymbolWidths.Value,
        PdfStandardFont.ZapfDingbats => ZapfDingbatsWidths.Value,
        _ => throw new ArgumentOutOfRangeException(nameof(font), font, "Unknown standard font."),
    };

    private static readonly Lazy<short[]> SymbolWidths = new(() => PadAscii(SymbolAscii));
    private static readonly Lazy<short[]> ZapfDingbatsWidths = new(() => PadAscii(ZapfDingbatsAscii));

    /// <summary>Extends an ASCII-only table to the full 0x20-0xFF range (codes above 0x7E are never emitted).</summary>
    private static short[] PadAscii(short[] ascii)
    {
        short[] widths = new short[LastCode - FirstCode + 1];
        ascii.CopyTo(widths, 0);
        return widths;
    }

    private static short[] BuildWinAnsi(short[] ascii, short[] high, short[] latin, (byte Code, short Width)[]? overrides = null)
    {
        short[] widths = new short[LastCode - FirstCode + 1];
        ascii.CopyTo(widths, 0);

        // 0x7F is unused in WinAnsiEncoding (commonly rendered as a bullet): use the bullet width.
        widths[0x7F - FirstCode] = high[0x95 - 0x80];
        high.CopyTo(widths, 0x80 - FirstCode);

        for (int code = 0xC0; code <= 0xFF; code++)
        {
            char baseLetter = LatinBaseLetters[code - 0xC0];
            widths[code - FirstCode] = baseLetter != '\0'
                ? ascii[baseLetter - FirstCode]
                : latin[Array.IndexOf(LatinSpecialCodes, (byte)code)];
        }

        foreach ((byte code, short width) in overrides ?? [])
        {
            widths[code - FirstCode] = width;
        }

        FillUnusedWithBullet(widths);
        return widths;
    }

    private static short[] BuildCourier()
    {
        short[] widths = new short[LastCode - FirstCode + 1];
        Array.Fill(widths, (short)600);
        FillUnusedWithBullet(widths);
        return widths;
    }

    /// <summary>
    /// Gives the unused WinAnsi codes the bullet's width (ISO 32000-1 Annex D.2: they display as bullets). They are
    /// never emitted by <see cref="Encode"/>, but the written <c>/Widths</c> must match what a viewer would draw.
    /// </summary>
    private static void FillUnusedWithBullet(short[] widths)
    {
        short bullet = widths[BulletCode - FirstCode];
        foreach (byte unused in WinAnsiUnusedCodes)
        {
            widths[unused - FirstCode] = bullet;
        }
    }

    private static Dictionary<char, byte> BuildWinAnsiReverse()
    {
        var map = new Dictionary<char, byte>();
        for (int i = 0; i < WinAnsiHigh.Length; i++)
        {
            if (WinAnsiHigh[i] != '\0')
            {
                map[WinAnsiHigh[i]] = (byte)(0x80 + i);
            }
        }

        return map;
    }
}

/// <summary>
/// The font-wide metrics of a Standard 14 font's <c>/FontDescriptor</c> (ISO 32000-1 Table 122), from the Adobe AFMs,
/// in thousandths of an em.
/// </summary>
internal readonly record struct FontDescriptorMetrics(
    int Flags,
    short BBoxLeft,
    short BBoxBottom,
    short BBoxRight,
    short BBoxTop,
    double ItalicAngle,
    short Ascent,
    short Descent,
    short CapHeight,
    short StemV);
