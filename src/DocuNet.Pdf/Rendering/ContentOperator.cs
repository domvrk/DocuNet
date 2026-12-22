using System.Collections.Frozen;
using System.Text;

namespace DocuNet.Pdf.Rendering;

/// <summary>The content stream operators (Annex A) the interpreter distinguishes.</summary>
internal enum ContentOperator
{
    Unknown = 0,

    // Graphics state
    Save,
    Restore,
    Concat,
    LineWidth,
    LineCap,
    LineJoin,
    MiterLimit,
    Dash,
    ExtGState,

    // Path construction
    MoveTo,
    LineTo,
    CurveTo,
    CurveToV,
    CurveToY,
    ClosePath,
    Rectangle,

    // Path painting and clipping
    Stroke,
    CloseStroke,
    Fill,
    FillEvenOdd,
    FillStroke,
    FillStrokeEvenOdd,
    CloseFillStroke,
    CloseFillStrokeEvenOdd,
    EndPath,
    Clip,
    ClipEvenOdd,

    // Color
    StrokeColorSpace,
    FillColorSpace,
    StrokeColor,
    StrokeColorN,
    FillColor,
    FillColorN,
    StrokeGray,
    FillGray,
    StrokeRgb,
    FillRgb,
    StrokeCmyk,
    FillCmyk,

    // Text
    BeginText,
    EndText,
    CharSpacing,
    WordSpacing,
    HorizontalScaling,
    Leading,
    Font,
    RenderMode,
    Rise,
    MoveText,
    MoveTextSetLeading,
    TextMatrix,
    NextLine,
    ShowText,
    ShowTextArray,
    NextLineShowText,
    NextLineShowTextSpacing,

    // Shadings (recognised only to report that they are not painted)
    ShadingFill,

    // XObjects and inline images
    PaintXObject,
    BeginInlineImage,
}

/// <summary>Maps operator keywords (at most three bytes) to <see cref="ContentOperator"/> without allocating.</summary>
internal static class ContentOperators
{
    private static readonly FrozenDictionary<int, ContentOperator> Table = Build();

    /// <summary>The operator spelled by <paramref name="keyword"/>; <see cref="ContentOperator.Unknown"/> otherwise.</summary>
    public static ContentOperator Lookup(ReadOnlySpan<byte> keyword) =>
        keyword.Length is > 0 and <= 3 && Table.TryGetValue(Key(keyword), out ContentOperator op) ? op : ContentOperator.Unknown;

    private static int Key(ReadOnlySpan<byte> keyword)
    {
        int key = 0;
        foreach (byte b in keyword)
        {
            key = (key << 8) | b;
        }

        return key;
    }

    private static FrozenDictionary<int, ContentOperator> Build()
    {
        (string Keyword, ContentOperator Op)[] entries =
        [
            ("q", ContentOperator.Save), ("Q", ContentOperator.Restore), ("cm", ContentOperator.Concat),
            ("w", ContentOperator.LineWidth), ("J", ContentOperator.LineCap), ("j", ContentOperator.LineJoin),
            ("M", ContentOperator.MiterLimit), ("d", ContentOperator.Dash), ("gs", ContentOperator.ExtGState),
            ("m", ContentOperator.MoveTo), ("l", ContentOperator.LineTo), ("c", ContentOperator.CurveTo),
            ("v", ContentOperator.CurveToV), ("y", ContentOperator.CurveToY), ("h", ContentOperator.ClosePath),
            ("re", ContentOperator.Rectangle),
            ("S", ContentOperator.Stroke), ("s", ContentOperator.CloseStroke), ("f", ContentOperator.Fill),
            ("F", ContentOperator.Fill), ("f*", ContentOperator.FillEvenOdd), ("B", ContentOperator.FillStroke),
            ("B*", ContentOperator.FillStrokeEvenOdd), ("b", ContentOperator.CloseFillStroke),
            ("b*", ContentOperator.CloseFillStrokeEvenOdd), ("n", ContentOperator.EndPath), ("W", ContentOperator.Clip),
            ("W*", ContentOperator.ClipEvenOdd),
            ("CS", ContentOperator.StrokeColorSpace), ("cs", ContentOperator.FillColorSpace), ("SC", ContentOperator.StrokeColor),
            ("SCN", ContentOperator.StrokeColorN), ("sc", ContentOperator.FillColor), ("scn", ContentOperator.FillColorN),
            ("G", ContentOperator.StrokeGray), ("g", ContentOperator.FillGray), ("RG", ContentOperator.StrokeRgb),
            ("rg", ContentOperator.FillRgb), ("K", ContentOperator.StrokeCmyk), ("k", ContentOperator.FillCmyk),
            ("BT", ContentOperator.BeginText), ("ET", ContentOperator.EndText), ("Tc", ContentOperator.CharSpacing),
            ("Tw", ContentOperator.WordSpacing), ("Tz", ContentOperator.HorizontalScaling), ("TL", ContentOperator.Leading),
            ("Tf", ContentOperator.Font), ("Tr", ContentOperator.RenderMode), ("Ts", ContentOperator.Rise),
            ("Td", ContentOperator.MoveText), ("TD", ContentOperator.MoveTextSetLeading), ("Tm", ContentOperator.TextMatrix),
            ("T*", ContentOperator.NextLine), ("Tj", ContentOperator.ShowText), ("TJ", ContentOperator.ShowTextArray),
            ("'", ContentOperator.NextLineShowText), ("\"", ContentOperator.NextLineShowTextSpacing),
            ("sh", ContentOperator.ShadingFill), ("Do", ContentOperator.PaintXObject), ("BI", ContentOperator.BeginInlineImage),
        ];

        return entries.ToFrozenDictionary(e => Key(Encoding.ASCII.GetBytes(e.Keyword)), e => e.Op);
    }
}
