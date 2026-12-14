using DocuNet.Imaging;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;

namespace DocuNet.Pdf.Rendering;

/// <summary>XObjects (<c>Do</c>, §8.8) and inline images (<c>BI</c> … <c>ID</c> … <c>EI</c>, §8.9.7).</summary>
internal sealed partial class ContentInterpreter
{
    private const int MaxInlineImageEntries = 64;

    private void ExecuteObject(ContentOperator op, PdfLexer lexer, PdfObjectParser parser)
    {
        if (op == ContentOperator.PaintXObject && LastName() is { } name)
        {
            PaintXObject(name);
        }
        else if (op == ContentOperator.BeginInlineImage)
        {
            InlineImage(lexer, parser);
        }

        // Everything else (shadings, marked content, compatibility sections, Type 3 metrics, ...) paints nothing here.
    }

    private void PaintXObject(string name)
    {
        if (!_resources.TryGetDictionary("XObject", out PdfDictionary xobjects, Document)
            || !xobjects.TryGetStream(name, out PdfStream stream, Document))
        {
            return;
        }

        PdfDictionary dictionary = stream.Dictionary;
        if (dictionary.IsName("Subtype", "Image", Document))
        {
            _context.Budget.CountImageDraw();
            Device.DrawImage(new PdfImageXObject(Document, name, stream), _state, isInline: false);
        }
        else if (dictionary.IsName("Subtype", "Form", Document))
        {
            PaintForm(stream);
        }
    }

    /// <summary>
    /// Executes a form XObject (§8.10): its <c>/Matrix</c> is concatenated to the CTM, its <c>/BBox</c> clips, and its
    /// own <c>/Resources</c> (or the caller's) are used. A form that draws itself (a cycle) is skipped; nesting deeper
    /// than <see cref="RenderBudget.MaxFormDepth"/> is a limit violation.
    /// </summary>
    /// <exception cref="ImageCodecException">Forms are nested deeper than <see cref="RenderBudget.MaxFormDepth"/>.</exception>
    private void PaintForm(PdfStream form)
    {
        if (_context.ActiveForms.Contains(form))
        {
            return; // a direct or indirect cycle: the form is already being drawn
        }

        if (_formDepth + 1 > RenderBudget.MaxFormDepth)
        {
            throw ImageCodecException.LimitExceeded($"PDF: form XObjects are nested deeper than the limit of {RenderBudget.MaxFormDepth}");
        }

        _context.Budget.AddWork(RenderBudget.FormInvocationWork);
        _context.ActiveForms.Add(form);

        try
        {
            if (_context.GetFormContent(form) is not { } content)
            {
                return;
            }

            PdfDictionary dictionary = form.Dictionary;
            GraphicsState state = _state.Clone();
            if (dictionary.TryGetArray("Matrix", out PdfArray matrixArray, Document)
                && matrixArray.Count == 6
                && matrixArray.TryGetNumbers(out double[] values, Document)
                && PdfMatrix.TryFromArray(values, out PdfMatrix matrix))
            {
                state.Ctm = matrix.Multiply(state.Ctm);
            }

            if (PdfRectangle.TryFromArray(dictionary.Get("BBox", Document), out PdfRectangle box, Document))
            {
                var clip = new PdfPath();
                clip.Rectangle(box.Left, box.Bottom, box.Width, box.Height);
                state.Clip = Device.IntersectClip(clip, state, FillRule.NonZero);
                state.IsClipped = true;
            }

            PdfDictionary resources = dictionary.TryGetDictionary("Resources", out PdfDictionary own, Document) ? own : _resources;
            new ContentInterpreter(_context, resources, state, _formDepth + 1).Run(content);
        }
        catch (ImageCodecException ex) when (_context.Warnings.Lenient && !ex.IsLimitExceeded)
        {
            // Lenient: a corrupt element inside the form ends just this form; what it painted before stays.
            _context.Warnings.Add($"A form XObject was cut short by corrupt data ({ex.Message})");
        }
        finally
        {
            _context.ActiveForms.Remove(form);
        }
    }

    /// <summary>Reads <c>BI</c> &lt;entries&gt; <c>ID</c> &lt;data&gt; <c>EI</c> and paints the image.</summary>
    /// <exception cref="PdfParseException">The image dictionary is malformed (ends the content stream).</exception>
    private void InlineImage(PdfLexer lexer, PdfObjectParser parser)
    {
        var entries = new Dictionary<string, PdfObject>(StringComparer.Ordinal);
        while (true)
        {
            PdfToken token = lexer.NextToken();
            if (token.Kind == PdfTokenKind.EndOfInput)
            {
                return;
            }

            if (token.IsKeyword("ID"u8))
            {
                break;
            }

            if (token.Kind == PdfTokenKind.Name && entries.Count < MaxInlineImageEntries)
            {
                string key = ExpandInlineKey(PdfName.DecodeValue(token.Bytes));
                entries[key] = parser.ParseObject();
            }
        }

        // Resolve named ColorSpace resources before computing expected unfiltered inline sample length.
        if (entries.TryGetValue("ColorSpace", out PdfObject? colorSpace) && colorSpace is PdfName named
            && _resources.TryGetDictionary("ColorSpace", out PdfDictionary spaces, Document) && spaces.Get(named.Value) is { } resolved)
        {
            entries["ColorSpace"] = Document.Resolve(resolved);
        }

        bool hasExplicitLength = entries.TryGetValue("Length", out PdfObject? lengthEntry) && lengthEntry is PdfInteger { Value: >= 0 };
        ReadOnlyMemory<byte> data = ReadInlineImageData(lexer, ExpectedInlineLength(entries), hasExplicitLength, _context.Warnings.Lenient);

        entries["Subtype"] = new PdfName("Image");
        var stream = new PdfStream(new PdfDictionary(entries), data);
        _context.Budget.CountImageDraw();
        Device.DrawImage(new PdfImageXObject(Document, "inline", stream), _state, isInline: true);
    }

    /// <summary>The abbreviated inline image keys of Table 92.</summary>
    private static string ExpandInlineKey(string key) => key switch
    {
        "BPC" => "BitsPerComponent",
        "CS" => "ColorSpace",
        "D" => "Decode",
        "DP" => "DecodeParms",
        "F" => "Filter",
        "H" => "Height",
        "IM" => "ImageMask",
        "I" => "Interpolate",
        "W" => "Width",
        "L" => "Length",
        _ => key,
    };

    /// <summary>
    /// The byte count of the inline image data when it is known: the <c>/L</c> (<c>/Length</c>) entry, or else the size
    /// of unfiltered samples. Otherwise -1.
    /// </summary>
    private static long ExpectedInlineLength(Dictionary<string, PdfObject> entries)
    {
        if (entries.TryGetValue("Length", out PdfObject? lengthEntry) && lengthEntry is PdfInteger { Value: >= 0 } length)
        {
            return length.Value;
        }

        if (entries.ContainsKey("Filter") || !TryInt(entries, "Width", out int width) || !TryInt(entries, "Height", out int height)
            || width <= 0 || height <= 0)
        {
            return -1;
        }

        bool mask = entries.TryGetValue("ImageMask", out PdfObject? im) && im is PdfBoolean { Value: true };
        int bpc = 1;
        int components = 1;
        if (!mask)
        {
            bpc = TryInt(entries, "BitsPerComponent", out int b) ? b : 8;
            components = ComponentCount(entries.GetValueOrDefault("ColorSpace"));
        }

        if (components <= 0 || bpc is not (1 or 2 or 4 or 8 or 16))
        {
            return -1;
        }

        // width, components and bpc are bounded (int, 4, 16), so the row size fits a long; the total may not.
        long rowBytes = (((long)width * components * bpc) + 7) / 8;
        return rowBytes > long.MaxValue / height ? -1 : rowBytes * height;
    }

    private static int ComponentCount(PdfObject? colorSpace) => colorSpace switch
    {
        PdfName { Value: "G" or "DeviceGray" or "CalGray" } => 1,
        PdfName { Value: "RGB" or "DeviceRGB" or "CalRGB" } => 3,
        PdfName { Value: "CMYK" or "DeviceCMYK" } => 4,
        PdfArray { Count: > 0 } array when array[0] is PdfName { Value: "I" or "Indexed" } => 1,
        _ => -1,
    };

    private static bool TryInt(Dictionary<string, PdfObject> entries, string key, out int value)
    {
        if (entries.TryGetValue(key, out PdfObject? obj) && obj is PdfInteger { Value: >= 0 and <= int.MaxValue } integer)
        {
            value = (int)integer.Value;
            return true;
        }

        value = 0;
        return false;
    }

    /// <summary>
    /// Returns the data after <c>ID</c> and moves the lexer past the <c>EI</c> that ends it. <c>EI</c> must be a whole
    /// token preceded by whitespace; when the unfiltered length is known, the search starts after the data. In lenient
    /// mode, when no <c>EI</c> follows the expected length (truncated data), the search falls back to the start of the
    /// data so the image cannot swallow the rest of the content stream.
    /// </summary>
    private static ReadOnlyMemory<byte> ReadInlineImageData(PdfLexer lexer, long expectedLength, bool hasExplicitLength, bool lenient)
    {
        ReadOnlySpan<byte> data = lexer.Data.Span;
        int start = Math.Min(lexer.Position + 1, data.Length); // a single whitespace byte follows ID

        // When /L is explicitly declared and lands on a valid EI terminator, slice that exact length.
        if (hasExplicitLength && expectedLength >= 0 && expectedLength <= data.Length - start)
        {
            int end = start + (int)expectedLength;
            int afterWs = end;
            while (afterWs < data.Length && PdfLexer.IsWhitespace(data[afterWs]))
            {
                afterWs++;
            }

            if (afterWs + 1 < data.Length && data[afterWs] == (byte)'E' && data[afterWs + 1] == (byte)'I'
                && (afterWs + 2 >= data.Length || !PdfLexer.IsRegular(data[afterWs + 2])))
            {
                lexer.Position = afterWs + 2;
                return lexer.Data[start..end];
            }
        }

        int searchFrom = expectedLength >= 0 && expectedLength <= data.Length - start ? start + (int)expectedLength : start;
        int ei = FindInlineImageEnd(data, Math.Max(searchFrom, start + 1));
        if (ei < 0 && lenient && searchFrom > start)
        {
            ei = FindInlineImageEnd(data, start + 1); // truncated data: EI comes before the expected end
        }

        if (ei >= 0)
        {
            lexer.Position = ei + 2;
            return lexer.Data[start..(ei - 1)];
        }

        lexer.Position = data.Length;
        return lexer.Data[start..];
    }

    /// <summary>The offset of the first whitespace-preceded, delimited <c>EI</c> at or after <paramref name="from"/>; -1 if none.</summary>
    private static int FindInlineImageEnd(ReadOnlySpan<byte> data, int from)
    {
        for (int i = from; i + 1 < data.Length; i++)
        {
            bool before = PdfLexer.IsWhitespace(data[i - 1]);
            bool after = i + 2 >= data.Length || !PdfLexer.IsRegular(data[i + 2]);
            if (data[i] == (byte)'E' && data[i + 1] == (byte)'I' && before && after)
            {
                return i;
            }
        }

        return -1;
    }
}
