using DocuNet.Imaging;
using DocuNet.Pdf.Objects;

namespace DocuNet.Pdf.Rendering;

/// <summary>The text operators (§9.3–§9.4).</summary>
internal sealed partial class ContentInterpreter
{
    private readonly List<Polyline> _textClip = [];
    private PdfMatrix _textMatrix = PdfMatrix.Identity;
    private PdfMatrix _lineMatrix = PdfMatrix.Identity;
    private bool _hasTextClip;
    private long _textClipPoints;

    private bool ExecuteText(ContentOperator op)
    {
        switch (op)
        {
            case ContentOperator.BeginText:
                _textMatrix = _lineMatrix = PdfMatrix.Identity;
                ResetTextClip();
                return true;
            case ContentOperator.EndText:
                EndText();
                return true;
            case ContentOperator.CharSpacing when TryNumber(out double tc):
                _state.CharSpacing = tc;
                return true;
            case ContentOperator.WordSpacing when TryNumber(out double tw):
                _state.WordSpacing = tw;
                return true;
            case ContentOperator.HorizontalScaling when TryNumber(out double tz):
                _state.HorizontalScaling = tz / 100;
                return true;
            case ContentOperator.Leading when TryNumber(out double tl):
                _state.Leading = tl;
                return true;
            case ContentOperator.RenderMode when TryNumber(out double tr) && tr is >= 0 and <= 7:
                _state.TextRenderMode = (int)tr;
                return true;
            case ContentOperator.Rise when TryNumber(out double ts):
                _state.TextRise = ts;
                return true;
            case ContentOperator.Font:
                SetFont();
                return true;
            case ContentOperator.MoveText or ContentOperator.MoveTextSetLeading or ContentOperator.TextMatrix or ContentOperator.NextLine:
                PositionText(op);
                return true;
            case ContentOperator.ShowText or ContentOperator.ShowTextArray or ContentOperator.NextLineShowText
                or ContentOperator.NextLineShowTextSpacing:
                ShowTextOperator(op);
                return true;
            default:
                // Text state operators with bad operands are ignored; everything else is not a text operator.
                return op is ContentOperator.CharSpacing or ContentOperator.WordSpacing or ContentOperator.HorizontalScaling
                    or ContentOperator.Leading or ContentOperator.RenderMode or ContentOperator.Rise;
        }
    }

    /// <summary><c>/F1 12 Tf</c>: an unknown font name keeps a usable default font.</summary>
    private void SetFont()
    {
        if (_operandCount < 2 || _operands[_operandCount - 2].Value is not string name || !TryNumber(out double size))
        {
            return;
        }

        _state.Font = TryGetResource("Font", name, out PdfDictionary font) ? _context.GetFont(font) : PdfFont.Default;
        _state.FontSize = size;
    }

    /// <summary>
    /// <c>ET</c>: when the text object was shown in a clipping mode (<c>4</c>–<c>7 Tr</c>), its glyph outlines are
    /// added to the clipping path (§9.3.6); a clipping text object that showed no glyphs clips everything away.
    /// </summary>
    private void EndText()
    {
        if (_hasTextClip)
        {
            _state.Clip = Device.IntersectClipPolygons(_textClip, _state);
            _state.IsClipped = true;
        }

        ResetTextClip();
    }

    private void ResetTextClip()
    {
        _textClip.Clear();
        _hasTextClip = false;
        _textClipPoints = 0;
    }

    /// <summary>Adds a glyph outline (mapped to page space) to the text clip of the current text object.</summary>
    private void AddToTextClip(GlyphOutline glyph, PdfMatrix glyphToUser)
    {
        PdfMatrix glyphToPage = glyphToUser.Multiply(_state.Ctm);
        if (!glyphToPage.IsFinite)
        {
            return;
        }

        foreach (Polyline polygon in glyph.Polygons)
        {
            _textClipPoints += polygon.Count;
            if (_textClipPoints > RenderBudget.MaxPathSegments)
            {
                throw ImageCodecException.LimitExceeded($"PDF: a text clip has more than {RenderBudget.MaxPathSegments} points");
            }

            _textClip.Add(polygon.Transform(glyphToPage));
        }

        _context.Budget.AddWork(glyph.Polygons.Count);
    }

    private void PositionText(ContentOperator op)
    {
        Span<double> t = stackalloc double[6];
        switch (op)
        {
            case ContentOperator.MoveText when TryNumbers(t[..2]):
                MoveText(t[0], t[1]);
                break;
            case ContentOperator.MoveTextSetLeading when TryNumbers(t[..2]):
                _state.Leading = -t[1];
                MoveText(t[0], t[1]);
                break;
            case ContentOperator.TextMatrix when TryNumbers(t):
                var matrix = new PdfMatrix(t[0], t[1], t[2], t[3], t[4], t[5]);
                if (matrix.IsFinite)
                {
                    _textMatrix = _lineMatrix = matrix;
                }

                break;
            case ContentOperator.NextLine:
                MoveText(0, -_state.Leading);
                break;
            default:
                break;
        }
    }

    private void MoveText(double tx, double ty)
    {
        _lineMatrix = PdfMatrix.Translation(tx, ty).Multiply(_lineMatrix);
        _textMatrix = _lineMatrix;
    }

    private void ShowTextOperator(ContentOperator op)
    {
        if (_operandCount == 0)
        {
            return;
        }

        bool clips = _state.TextRenderMode is >= 4 and <= 7;
        object? last = _operands[_operandCount - 1].Value;
        switch (op)
        {
            case ContentOperator.ShowText when last is byte[] text:
                if (clips)
                {
                    _hasTextClip = true;
                }

                ShowText(text);
                break;
            case ContentOperator.NextLineShowText when last is byte[] text:
                if (clips)
                {
                    _hasTextClip = true;
                }

                MoveText(0, -_state.Leading);
                ShowText(text);
                break;
            case ContentOperator.NextLineShowTextSpacing when last is byte[] text && _operandCount >= 3
                && _operands[_operandCount - 3] is { IsNumber: true, Number: var aw } && double.IsFinite(aw)
                && _operands[_operandCount - 2] is { IsNumber: true, Number: var ac } && double.IsFinite(ac):
                if (clips)
                {
                    _hasTextClip = true;
                }

                _state.WordSpacing = aw;
                _state.CharSpacing = ac;
                MoveText(0, -_state.Leading);
                ShowText(text);
                break;
            case ContentOperator.ShowTextArray when last is PdfArray array:
                if (clips)
                {
                    _hasTextClip = true;
                }

                ShowTextArray(array);
                break;
            default:
                break;
        }
    }

    /// <summary><c>[(Kerning ) -80 (test)] TJ</c>: strings are shown, numbers move the text position back (thousandths of an em).</summary>
    private void ShowTextArray(PdfArray array)
    {
        foreach (PdfObject element in array)
        {
            switch (element)
            {
                case PdfString text:
                    ShowText(text.Bytes.ToArray());
                    break;
                case PdfInteger or PdfReal when element.TryGetNumber(out double adjustment) && double.IsFinite(adjustment):
                    double tx = -adjustment / 1000 * _state.FontSize * _state.HorizontalScaling;
                    _textMatrix = PdfMatrix.Translation(tx, 0).Multiply(_textMatrix);
                    break;
                default:
                    break;
            }
        }
    }

    /// <summary>Draws every glyph of a string and advances the text matrix (§9.4.4).</summary>
    private void ShowText(byte[] text)
    {
        PdfFont font = _state.Font ?? PdfFont.Default;
        double size = _state.FontSize;
        double scaling = _state.HorizontalScaling;
        int mode = _state.TextRenderMode;
        bool clips = mode is >= 4 and <= 7;
        bool draws = (clips || mode is not 3) && Math.Abs(size) > 1e-9;
        int step = font.IsTwoByte ? 2 : 1;
        var textToGlyphs = new PdfMatrix(size * scaling, 0, 0, size, 0, _state.TextRise);

        for (int i = 0; i + step <= text.Length; i += step)
        {
            int code = step == 2 ? (text[i] << 8) | text[i + 1] : text[i];
            double width = font.Width(code);
            _context.Budget.AddWork(1);

            if (draws)
            {
                DrawGlyph(font, code, width, textToGlyphs.Multiply(_textMatrix), mode);
            }

            double wordSpacing = step == 1 && code == ' ' ? _state.WordSpacing : 0;
            double advance = ((width / 1000 * size) + _state.CharSpacing + wordSpacing) * scaling;
            if (double.IsFinite(advance))
            {
                _textMatrix = PdfMatrix.Translation(advance, 0).Multiply(_textMatrix);
            }
        }
    }

    /// <summary>Draws one glyph of the built-in font, fitted to the PDF font's advance width.</summary>
    private void DrawGlyph(PdfFont font, int code, double width, PdfMatrix textRendering, int mode)
    {
        GlyphOutline glyph = BuiltInFont.GetGlyph(font.Face, font.GlyphChar(code));
        if (glyph.IsEmpty)
        {
            return;
        }

        // Proportional faces are stretched to the font's width; monospace glyphs keep their shape and are centered.
        PdfMatrix fit = PdfMatrix.Identity;
        if (width > 0)
        {
            fit = BuiltInFont.IsMonospace(font.Face)
                ? PdfMatrix.Translation((width - glyph.Advance) / 2, 0)
                : PdfMatrix.Scaling(Math.Clamp(width / glyph.Advance, 0.25, 4), 1);
        }

        PdfMatrix glyphToUser = fit.Multiply(PdfMatrix.Scaling(0.001, 0.001)).Multiply(textRendering);
        if (mode is >= 4 and <= 7)
        {
            AddToTextClip(glyph, glyphToUser);
        }

        bool fill = mode is 0 or 2 or 4 or 6;
        bool stroke = mode is 1 or 2 or 5 or 6;
        if (fill)
        {
            Device.FillGlyph(glyph, glyphToUser, _state, useStrokeColor: false);
        }

        if (stroke)
        {
            // The built-in glyphs are monoline shapes: stroking paints the same shape in the stroke color.
            Device.FillGlyph(glyph, glyphToUser, _state, useStrokeColor: true);
        }
    }
}
