using System.Text;
using DocuNet.Imaging;
using DocuNet.Pdf.Filters;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;

namespace DocuNet.Pdf.Rendering;

/// <summary>
/// Executes a content stream (§8–§9): tracks the graphics state, builds paths, selects colors and fonts, lays out
/// text, and hands every painting operation to an <see cref="IRenderDevice"/>.
/// </summary>
/// <remarks>
/// <para>
/// The interpreter is lenient like common viewers: operators with missing or mistyped operands are ignored, an
/// unbalanced <c>Q</c> is ignored, and malformed syntax ends the stream (what was painted before is kept). Missing
/// resources and undecodable images or forms are skipped.
/// </para>
/// <para>
/// It is also bounded: the <see cref="RenderBudget"/> limits the number of operators, the <c>q</c> nesting depth, the
/// size of each path, the number of image draws and the nesting of form XObjects, and exceeding a limit throws
/// <see cref="ImageCodecException"/>.
/// </para>
/// </remarks>
internal sealed partial class ContentInterpreter
{
    /// <summary>Operands kept for one operator (the most any operator takes is 33: <c>scn</c> with 32 components).</summary>
    private const int MaxOperands = 48;

    private readonly RenderContext _context;
    private readonly PdfDictionary _resources;
    private readonly int _formDepth;
    private readonly Stack<GraphicsState> _stack = new();
    private readonly Operand[] _operands = new Operand[MaxOperands];
    private readonly PdfPath _path = new();
    private int _operandCount;
    private FillRule? _pendingClip;
    private GraphicsState _state;

    /// <param name="context">The page's shared render state.</param>
    /// <param name="resources">The resource dictionary names are looked up in.</param>
    /// <param name="state">The initial graphics state (owned by the interpreter from now on).</param>
    /// <param name="formDepth">0 for the page, 1 for a form drawn by the page, ...</param>
    public ContentInterpreter(RenderContext context, PdfDictionary resources, GraphicsState state, int formDepth)
    {
        _context = context;
        _resources = resources;
        _state = state;
        _formDepth = formDepth;
    }

    private PdfDocument Document => _context.Document;

    private IRenderDevice Device => _context.Device;

    /// <summary>
    /// Executes content made of several streams in order with one graphics state, lexing each stream on its own: a
    /// stream that ends mid-token (an unterminated string or array) ends only that stream.
    /// </summary>
    /// <exception cref="ImageCodecException">The content exceeds a limit of the render budget.</exception>
    public void Run(IReadOnlyList<byte[]> streams)
    {
        foreach (byte[] content in streams)
        {
            Run(content);
        }
    }

    /// <summary>Executes <paramref name="content"/>.</summary>
    /// <exception cref="ImageCodecException">The content exceeds a limit of the render budget.</exception>
    public void Run(byte[] content)
    {
        // Charge each invocation's raw byte length against the work budget so replaying cached forms full of
        // whitespace or comments cannot perform unbounded lexing without advancing the operator count.
        _context.Budget.AddWork(Math.Max(1, content.Length / 64));

        // The scan budget has no limit of its own (content is bounded by its decode budget): it cancels long tokens.
        CancellationToken cancellationToken = _context.Budget.CancellationToken;
        var lexer = new PdfLexer(content)
        {
            ScanBudget = cancellationToken.CanBeCanceled ? new PdfScanBudget(long.MaxValue, cancellationToken) : null,
        };
        var parser = new PdfObjectParser(lexer);
        try
        {
            while (true)
            {
                PdfToken token = lexer.NextToken();
                if (token.Kind == PdfTokenKind.EndOfInput)
                {
                    return;
                }

                ProcessToken(token, lexer, parser);
            }
        }
        catch (PdfParseException ex) when (!ex.IsInputFailure)
        {
            // Malformed syntax ends the stream; everything painted before it stays.
            _context.Warnings.Add($"Malformed content ended a content stream early ({ex.Message})");
        }
    }

    private void ProcessToken(PdfToken token, PdfLexer lexer, PdfObjectParser parser)
    {
        switch (token.Kind)
        {
            case PdfTokenKind.Integer or PdfTokenKind.Real:
                Push(new Operand(token.RealValue, null));
                break;
            case PdfTokenKind.Name:
                Push(new Operand(0, Encoding.Latin1.GetString(token.Bytes)));
                break;
            case PdfTokenKind.LiteralString or PdfTokenKind.HexString:
                Push(new Operand(0, token.Bytes.ToArray()));
                break;
            case PdfTokenKind.ArrayStart or PdfTokenKind.DictionaryStart:
                lexer.Position = token.Offset;
                Push(new Operand(0, parser.ParseObject()));
                break;
            case PdfTokenKind.Keyword when token.IsKeyword("true"u8):
                Push(new Operand(0, PdfBoolean.True));
                break;
            case PdfTokenKind.Keyword when token.IsKeyword("false"u8):
                Push(new Operand(0, PdfBoolean.False));
                break;
            case PdfTokenKind.Keyword when token.IsKeyword("null"u8):
                Push(new Operand(0, PdfNull.Instance));
                break;
            case PdfTokenKind.Keyword:
                Execute(ContentOperators.Lookup(token.Raw.Span), lexer, parser);
                _operandCount = 0;
                break;
            default:
                _operandCount = 0; // a stray ] or >>
                break;
        }
    }

    /// <summary>Keeps the last <see cref="MaxOperands"/> operands (no operator takes more).</summary>
    private void Push(Operand operand)
    {
        if (_operandCount == MaxOperands)
        {
            Array.Copy(_operands, 1, _operands, 0, MaxOperands - 1);
            _operandCount--;
        }

        _operands[_operandCount++] = operand;
    }

    private void Execute(ContentOperator op, PdfLexer lexer, PdfObjectParser parser)
    {
        _context.Budget.CountOperator();
        try
        {
            bool handled = ExecuteGraphicsState(op) || ExecutePath(op) || ExecuteColor(op) || ExecuteText(op);
            if (!handled)
            {
                ExecuteObject(op, lexer, parser);
            }
        }
        catch (PdfFilterException ex) when (!ex.IsLimitExceeded)
        {
            // A resource with an undecodable stream (e.g. a malformed filter chain) is skipped; a budget violation is not.
        }
    }

    private bool ExecuteGraphicsState(ContentOperator op)
    {
        switch (op)
        {
            case ContentOperator.Save:
                if (_stack.Count >= RenderBudget.MaxGraphicsStateDepth)
                {
                    throw ImageCodecException.LimitExceeded($"PDF: graphics state nesting (q) exceeds the limit of {RenderBudget.MaxGraphicsStateDepth}");
                }

                _stack.Push(_state);
                _state = _state.Clone();
                return true;
            case ContentOperator.Restore:
                if (_stack.Count > 0)
                {
                    _state = _stack.Pop(); // an unbalanced Q is ignored
                }

                return true;
            case ContentOperator.Concat:
                Span<double> m = stackalloc double[6];
                if (TryNumbers(m))
                {
                    var matrix = new PdfMatrix(m[0], m[1], m[2], m[3], m[4], m[5]);
                    if (matrix.IsFinite)
                    {
                        _state.Ctm = matrix.Multiply(_state.Ctm);
                    }
                }

                return true;
            case ContentOperator.LineWidth:
                if (TryNumber(out double width) && width >= 0)
                {
                    _state.LineWidth = width; // a negative width is an error and is ignored
                }

                return true;
            case ContentOperator.LineCap:
                if (TryNumber(out double cap) && cap is >= 0 and <= 2)
                {
                    _state.LineCap = (LineCap)(int)cap;
                }

                return true;
            case ContentOperator.LineJoin:
                if (TryNumber(out double join) && join is >= 0 and <= 2)
                {
                    _state.LineJoin = (LineJoin)(int)join;
                }

                return true;
            case ContentOperator.MiterLimit:
                if (TryNumber(out double limit) && limit >= 1)
                {
                    _state.MiterLimit = limit;
                }

                return true;
            case ContentOperator.Dash:
                SetDash();
                return true;
            case ContentOperator.ExtGState:
                if (LastName() is { } name && TryGetResource("ExtGState", name, out PdfDictionary extGState))
                {
                    ApplyExtGState(extGState);
                }

                return true;
            default:
                return false;
        }
    }

    private bool ExecutePath(ContentOperator op)
    {
        switch (op)
        {
            case ContentOperator.MoveTo or ContentOperator.LineTo or ContentOperator.CurveTo or ContentOperator.CurveToV
                or ContentOperator.CurveToY or ContentOperator.ClosePath or ContentOperator.Rectangle:
                BuildPath(op);
                return true;
            case ContentOperator.Clip:
                _pendingClip = FillRule.NonZero;
                return true;
            case ContentOperator.ClipEvenOdd:
                _pendingClip = FillRule.EvenOdd;
                return true;
            case ContentOperator.Stroke:
                PaintPath(fill: null, stroke: true, close: false);
                return true;
            case ContentOperator.CloseStroke:
                PaintPath(fill: null, stroke: true, close: true);
                return true;
            case ContentOperator.Fill:
                PaintPath(FillRule.NonZero, stroke: false, close: false);
                return true;
            case ContentOperator.FillEvenOdd:
                PaintPath(FillRule.EvenOdd, stroke: false, close: false);
                return true;
            case ContentOperator.FillStroke:
                PaintPath(FillRule.NonZero, stroke: true, close: false);
                return true;
            case ContentOperator.FillStrokeEvenOdd:
                PaintPath(FillRule.EvenOdd, stroke: true, close: false);
                return true;
            case ContentOperator.CloseFillStroke:
                PaintPath(FillRule.NonZero, stroke: true, close: true);
                return true;
            case ContentOperator.CloseFillStrokeEvenOdd:
                PaintPath(FillRule.EvenOdd, stroke: true, close: true);
                return true;
            case ContentOperator.EndPath:
                PaintPath(fill: null, stroke: false, close: false);
                return true;
            default:
                return false;
        }
    }

    private void BuildPath(ContentOperator op)
    {
        Span<double> p = stackalloc double[6];
        switch (op)
        {
            case ContentOperator.MoveTo when TryNumbers(p[..2]):
                _path.MoveTo(p[0], p[1]);
                break;
            case ContentOperator.LineTo when TryNumbers(p[..2]):
                _path.LineTo(p[0], p[1]);
                break;
            case ContentOperator.CurveTo when TryNumbers(p):
                _path.CurveTo(p[0], p[1], p[2], p[3], p[4], p[5]);
                break;
            case ContentOperator.CurveToV when TryNumbers(p[..4]):
                _path.CurveToV(p[0], p[1], p[2], p[3]);
                break;
            case ContentOperator.CurveToY when TryNumbers(p[..4]):
                _path.CurveToY(p[0], p[1], p[2], p[3]);
                break;
            case ContentOperator.ClosePath:
                _path.Close();
                break;
            case ContentOperator.Rectangle when TryNumbers(p[..4]):
                _path.Rectangle(p[0], p[1], p[2], p[3]);
                break;
            default:
                break;
        }

        if (_path.CommandCount > RenderBudget.MaxPathSegments)
        {
            throw ImageCodecException.LimitExceeded($"PDF: a path has more than {RenderBudget.MaxPathSegments} segments");
        }
    }

    /// <summary>Paints (and/or clips with) the current path, then starts a new one.</summary>
    private void PaintPath(FillRule? fill, bool stroke, bool close)
    {
        if (close)
        {
            _path.Close();
        }

        if (fill is { } rule)
        {
            Device.FillPath(_path, _state, rule);
        }

        if (stroke)
        {
            Device.StrokePath(_path, _state);
        }

        // The clip takes effect after painting (§8.5.4).
        if (_pendingClip is { } clipRule)
        {
            _state.Clip = Device.IntersectClip(_path, _state, clipRule);
            _state.IsClipped = true;
        }

        _pendingClip = null;
        _path.Clear();
    }

    private bool ExecuteColor(ContentOperator op)
    {
        switch (op)
        {
            case ContentOperator.StrokeColorSpace or ContentOperator.FillColorSpace:
                SetColorSpace(stroke: op == ContentOperator.StrokeColorSpace);
                return true;
            case ContentOperator.StrokeColor or ContentOperator.StrokeColorN:
                SetColor(stroke: true, _state.StrokeSpace);
                return true;
            case ContentOperator.FillColor or ContentOperator.FillColorN:
                SetColor(stroke: false, _state.FillSpace);
                return true;
            case ContentOperator.StrokeGray or ContentOperator.FillGray:
                SetDeviceColor(op == ContentOperator.StrokeGray, PdfColorSpace.DeviceGray);
                return true;
            case ContentOperator.StrokeRgb or ContentOperator.FillRgb:
                SetDeviceColor(op == ContentOperator.StrokeRgb, PdfColorSpace.DeviceRgb);
                return true;
            case ContentOperator.StrokeCmyk or ContentOperator.FillCmyk:
                SetDeviceColor(op == ContentOperator.StrokeCmyk, PdfColorSpace.DeviceCmyk);
                return true;
            default:
                return false;
        }
    }

    private void SetColorSpace(bool stroke)
    {
        if (_operandCount == 0 || _operands[_operandCount - 1].Value is not string name
            || _context.GetColorSpace(name, _resources) is not { } space)
        {
            return;
        }

        if (stroke)
        {
            _state.StrokeSpace = space;
            _state.StrokeColor = space.InitialColor;
        }
        else
        {
            _state.FillSpace = space;
            _state.FillColor = space.InitialColor;
        }
    }

    /// <summary><c>sc</c> / <c>scn</c>: the trailing numeric operands are the components (a pattern name is ignored).</summary>
    private void SetColor(bool stroke, PdfColorSpace space)
    {
        if (space.IsPattern)
        {
            _context.Warnings.Add("Pattern colors (tiling and shading patterns) are not supported: what they fill or stroke was not painted");
            return;
        }

        int count = 0;
        while (count < _operandCount && count < space.Components && _operands[_operandCount - 1 - count].IsNumber)
        {
            count++;
        }

        if (count == 0)
        {
            return;
        }

        Span<double> components = stackalloc double[MaxOperands];
        components = components[..count];
        for (int i = 0; i < count; i++)
        {
            components[i] = _operands[_operandCount - count + i].Number;
        }

        RgbColor color = space.ToRgb(components);
        if (stroke)
        {
            _state.StrokeColor = color;
        }
        else
        {
            _state.FillColor = color;
        }
    }

    private void SetDeviceColor(bool stroke, PdfColorSpace space)
    {
        Span<double> components = stackalloc double[4];
        components = components[..space.Components];
        if (!TryNumbers(components))
        {
            return;
        }

        if (stroke)
        {
            _state.StrokeSpace = space;
            _state.StrokeColor = space.ToRgb(components);
        }
        else
        {
            _state.FillSpace = space;
            _state.FillColor = space.ToRgb(components);
        }
    }

    /// <summary><c>[array] phase d</c>.</summary>
    private void SetDash()
    {
        if (_operandCount < 2 || _operands[_operandCount - 2].Value is not PdfArray array || !_operands[_operandCount - 1].IsNumber)
        {
            return;
        }

        if (TryReadDash(array, _operands[_operandCount - 1].Number, out double[] dash, out double phase))
        {
            _state.Dash = dash;
            _state.DashPhase = phase;
        }
    }

    private bool TryReadDash(PdfArray array, double phase, out double[] dash, out double outPhase)
    {
        outPhase = double.IsFinite(phase) ? phase : 0;
        if (array.Count > 64 || !array.TryGetNumbers(out dash, Document))
        {
            dash = [];
            return false;
        }

        return true;
    }

    /// <summary>Applies the supported entries of an <c>/ExtGState</c> dictionary (§8.4.5).</summary>
    private void ApplyExtGState(PdfDictionary gs)
    {
        PdfDocument document = Document;
        if (gs.TryGetNumber("LW", out double lw, document) && double.IsFinite(lw) && lw >= 0)
        {
            _state.LineWidth = lw;
        }

        if (gs.TryGetInt("LC", out int lc, document) && lc is >= 0 and <= 2)
        {
            _state.LineCap = (LineCap)lc;
        }

        if (gs.TryGetInt("LJ", out int lj, document) && lj is >= 0 and <= 2)
        {
            _state.LineJoin = (LineJoin)lj;
        }

        if (gs.TryGetNumber("ML", out double ml, document) && double.IsFinite(ml) && ml >= 1)
        {
            _state.MiterLimit = ml;
        }

        if (gs.TryGetNumber("CA", out double strokeAlpha, document) && double.IsFinite(strokeAlpha))
        {
            _state.StrokeAlpha = Math.Clamp(strokeAlpha, 0, 1);
        }

        if (gs.TryGetNumber("ca", out double fillAlpha, document) && double.IsFinite(fillAlpha))
        {
            _state.FillAlpha = Math.Clamp(fillAlpha, 0, 1);
        }

        if (gs.TryGetArray("D", out PdfArray d, document) && d.TryGetArray(0, out PdfArray pattern, document)
            && d.TryGetNumber(1, out double phase, document) && TryReadDash(pattern, phase, out double[] dash, out double outPhase))
        {
            _state.Dash = dash;
            _state.DashPhase = outPhase;
        }

        if (gs.Get("BM", document) is { } blendMode and not PdfNull)
        {
            _state.HasNonDefaultBlendMode = !IsNormalBlendMode(blendMode, document);
            if (_state.HasNonDefaultBlendMode)
            {
                _context.Warnings.Add("Blend modes (/ExtGState /BM) other than /Normal are not supported: /Normal was used instead");
            }
        }

        if (gs.Get("SMask", document) is { } softMask)
        {
            _state.HasSoftMask = softMask is not (PdfNull or PdfName { Value: "None" });
            if (_state.HasSoftMask)
            {
                _context.Warnings.Add("Soft masks of the graphics state (/ExtGState /SMask) are not supported: the mask was ignored");
            }
        }

        if (gs.TryGetArray("Font", out PdfArray font, document) && font.TryGetDictionary(0, out PdfDictionary fontDictionary, document)
            && font.TryGetNumber(1, out double size, document) && double.IsFinite(size))
        {
            _state.Font = _context.GetFont(fontDictionary);
            _state.FontSize = size;
        }
    }

    /// <summary>
    /// True for the <c>/Normal</c> blend mode (or its synonym <c>/Compatible</c>), alone or as the first choice of an
    /// array of blend modes (§11.3.5).
    /// </summary>
    private static bool IsNormalBlendMode(PdfObject value, PdfDocument document)
    {
        if (value is PdfArray array)
        {
            if (array.Count == 0)
            {
                return true; // an empty list selects nothing: the default stays in effect
            }

            value = array.Get(0, document);
        }

        return value is PdfName { Value: "Normal" or "Compatible" };
    }

    /// <summary>Looks up <c>/Resources /<paramref name="category"/> /<paramref name="name"/></c> as a dictionary.</summary>
    private bool TryGetResource(string category, string name, out PdfDictionary value)
    {
        if (_resources.TryGetDictionary(category, out PdfDictionary entries, Document) && entries.TryGetDictionary(name, out value, Document))
        {
            return true;
        }

        value = PdfDictionary.Empty;
        return false;
    }

    private bool TryNumber(out double value)
    {
        if (_operandCount > 0 && _operands[_operandCount - 1] is { IsNumber: true } operand && double.IsFinite(operand.Number))
        {
            value = operand.Number;
            return true;
        }

        value = 0;
        return false;
    }

    /// <summary>
    /// Fills <paramref name="values"/> with the last <c>values.Length</c> operands as finite numbers; false if there are
    /// fewer or another type.
    /// </summary>
    private bool TryNumbers(Span<double> values)
    {
        int count = values.Length;
        if (_operandCount < count)
        {
            return false;
        }

        for (int i = 0; i < count; i++)
        {
            Operand operand = _operands[_operandCount - count + i];
            if (!operand.IsNumber || !double.IsFinite(operand.Number))
            {
                return false;
            }

            values[i] = operand.Number;
        }

        return true;
    }

    private string? LastName() => _operandCount > 0 ? _operands[_operandCount - 1].Value as string : null;

    /// <summary>
    /// One operand: a number (<see cref="Value"/> null), a name (<see cref="string"/>), a string (<c>byte[]</c>) or
    /// another object (<see cref="PdfObject"/>: arrays, dictionaries, booleans).
    /// </summary>
    private readonly record struct Operand(double Number, object? Value)
    {
        public bool IsNumber => Value is null;
    }
}
