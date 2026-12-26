using System.Text;
using DocuNet.Core.Imaging;
using DocuNet.Pdf.Writing;

namespace DocuNet.Pdf.Html;

/// <summary>
/// Inline formatting: breaks inline content into line boxes (greedy, at spaces, hyphens and zero-width spaces, with
/// emergency breaks inside over-long words), aligns and justifies them, and emits text runs, inline backgrounds,
/// decorations, images and inline-blocks. Line boxes are unbreakable for pagination.
/// </summary>
internal sealed class InlineLayout(LayoutContext context, LayoutEngine engine)
{
    private const double Epsilon = 0.001;

    /// <summary>Lays out <paramref name="content"/> in a block whose content box starts at (<paramref name="x"/>, <paramref name="y"/>); returns the height used.</summary>
    public double Layout(InlineContent content, ComputedStyle blockStyle, double x, double y, double width)
    {
        List<Segment> segments = BuildSegments(content, width, intrinsic: false);
        double indent = blockStyle.TextIndent.Resolve(width);

        // Lines are produced one at a time (with one line of lookahead for justification) and placed at once, so the
        // page limit stops runaway content (such as a huge unbroken word on a narrow page) as soon as it is exceeded.
        var breaker = new LineBreaker(segments, width, indent);
        Line? line = breaker.Next();
        double cursor = y;
        while (line is not null)
        {
            context.ThrowIfCancellationRequested();
            context.ChargeLine();
            Line? next = breaker.Next();
            (double ascent, double descent) = LineMetrics(line, blockStyle);
            double height = ascent + descent;
            double top = context.Fit(cursor, height);
            context.EnsurePositionAllowed(top);
            double baseline = top + ascent;
            double lineX = x + (line.First ? indent : 0);
            double available = width - (line.First ? indent : 0);
            EmitLine(line, blockStyle, lineX, available, baseline, top, justify: blockStyle.TextAlign == TextAlignKind.Justify && next is not null && !line.Forced);
            EmitMarkers(baseline, top);
            cursor = top + height;
            line = next;
        }

        return cursor - y;
    }

    /// <summary>The min-content and max-content widths of inline content.</summary>
    public (double Min, double Max) Intrinsic(InlineContent content)
    {
        List<Segment> segments = BuildSegments(content, double.PositiveInfinity, intrinsic: true);
        double min = 0;
        double max = 0;
        double run = 0;
        double line = 0;
        double trailingSpace = 0;
        foreach (Segment segment in segments)
        {
            if (segment.Kind == SegmentKind.Break)
            {
                max = Math.Max(max, line - trailingSpace);
                line = 0;
                run = 0;
                trailingSpace = 0;
                continue;
            }

            if (segment.BreakBefore)
            {
                run = 0;
            }

            if (segment.Kind == SegmentKind.Space && !segment.Preserved)
            {
                run = 0;
                line += segment.Width;
                trailingSpace += segment.Width;
                continue;
            }

            run += segment.Kind == SegmentKind.Atomic ? segment.MinWidth : segment.Width;
            min = Math.Max(min, run);
            line += segment.Width;
            trailingSpace = 0;
        }

        max = Math.Max(max, line - trailingSpace);
        return (min, Math.Max(min, max));
    }

    /// <summary>The ascent (baseline above line top) of a line holding only the block's strut.</summary>
    public static double Ascent(ComputedStyle style)
    {
        (double ascent, _) = TextMetrics(style);
        return ascent;
    }

    /// <summary>Paints the waiting list markers beside the line whose baseline is <paramref name="baseline"/>.</summary>
    public void EmitMarkers(double baseline, double lineTop)
    {
        if (context.PendingMarkers.Count == 0)
        {
            return;
        }

        foreach (PendingMarker marker in context.PendingMarkers)
        {
            ComputedStyle style = marker.Box.Style;
            if (style.Hidden || style.Color.A == 0)
            {
                continue;
            }

            double size = style.FontSize;
            if (marker.Box.MarkerText is { } text)
            {
                PdfStandardFont font = style.Font;
                double textWidth = PdfStandardFontMetrics.MeasureText(text, size, font);
                context.Items.Add(new TextDisplay(marker.ContentX - textWidth - (size * 0.5), baseline, lineTop, text, font, size, style.Color));
                continue;
            }

            double radius = size * 0.17;
            double centerX = marker.ContentX - (size * 0.75);
            double centerY = baseline - (size * 0.32);
            if (style.ListStyleType == ListStyleKind.Square)
            {
                context.Items.Add(new RectDisplay(centerX - radius, centerY - radius, radius * 2, radius * 2, style.Color));
            }
            else
            {
                context.Items.Add(new EllipseDisplay(centerX, centerY, radius, style.Color, style.ListStyleType != ListStyleKind.Circle, lineTop));
            }
        }

        context.PendingMarkers.Clear();
    }

    // ---- Segments -------------------------------------------------------------------------------------------------

    private List<Segment> BuildSegments(InlineContent content, double width, bool intrinsic)
    {
        var segments = new List<Segment>();
        bool breakAfterPrevious = false;
        foreach (IInlineItem item in content.Items)
        {
            switch (item)
            {
                case TextItem text:
                    breakAfterPrevious = AddTextSegments(segments, text, breakAfterPrevious);
                    break;
                case BreakItem lineBreak:
                    segments.Add(new Segment(SegmentKind.Break, string.Empty, lineBreak.Style, null, 0));
                    breakAfterPrevious = false;
                    break;
                case AtomicItem atomic:
                    segments.Add(BuildAtomic(atomic.Box, width, intrinsic));
                    breakAfterPrevious = Wraps(atomic.Box.Style);
                    break;
            }
        }

        return segments;
    }

    /// <summary>Splits text into words and spaces; returns whether a break is allowed after the last segment.</summary>
    private static bool AddTextSegments(List<Segment> segments, TextItem item, bool breakAfterPrevious)
    {
        ComputedStyle style = item.Style;
        bool wraps = Wraps(style);
        PdfStandardFont font = style.Font;
        string text = item.Text.Contains('\u00AD', StringComparison.Ordinal) ? item.Text.Replace("\u00AD", string.Empty, StringComparison.Ordinal) : item.Text;
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == ' ')
            {
                int end = i;
                while (end < text.Length && text[end] == ' ')
                {
                    end++;
                }

                string spaces = text[i..end];
                segments.Add(new Segment(SegmentKind.Space, spaces, style, item.Background, Measure(spaces, style, font))
                {
                    Preserved = item.Preserved,
                    BreakBefore = breakAfterPrevious,
                });
                breakAfterPrevious = wraps;
                i = end;
                continue;
            }

            if (c == '\u200B')
            {
                breakAfterPrevious = wraps;
                i++;
                continue;
            }

            int wordEnd = i;
            while (wordEnd < text.Length && text[wordEnd] is not (' ' or '\u200B'))
            {
                wordEnd++;
                if (text[wordEnd - 1] == '-' && wordEnd - i > 1 && wordEnd < text.Length && char.IsLetterOrDigit(text[wordEnd]))
                {
                    break; // A break opportunity after a hyphen inside a word.
                }
            }

            string word = text[i..wordEnd];
            segments.Add(new Segment(SegmentKind.Word, word, style, item.Background, Measure(word, style, font)) { BreakBefore = breakAfterPrevious });
            breakAfterPrevious = wraps && word.EndsWith('-');
            i = wordEnd;
        }

        return breakAfterPrevious;
    }

    private Segment BuildAtomic(LayoutBox box, double width, bool intrinsic)
    {
        if (intrinsic)
        {
            (double min, double max) = engine.IntrinsicMarginBox(box);
            return new Segment(SegmentKind.Atomic, string.Empty, box.Style, null, max) { Box = box, MinWidth = min, BreakBefore = true };
        }

        if (box is ImageBox image)
        {
            (double w, double h) = engine.ImageSize(image, width);
            BoxMetrics m = LayoutEngine.ResolveHorizontal(image.Style, width, 0);
            double extras = LayoutEngine.HorizontalExtras(m);
            double ml = image.Style.Margin.Left.IsAuto ? 0 : m.MarginLeft;
            double mr = image.Style.Margin.Right.IsAuto ? 0 : m.MarginRight;
            double mt = Math.Max(0, image.Style.Margin.Top.Resolve(width));
            double mb = Math.Max(0, image.Style.Margin.Bottom.Resolve(width));
            return new Segment(SegmentKind.Atomic, string.Empty, box.Style, null, ml + extras + w + mr)
            {
                Box = box,
                BreakBefore = true,
                AtomicHeight = mt + m.Top + h + m.Bottom + mb,
                ImageWidth = w,
                ImageHeight = h,
                ImageMetrics = m with { MarginLeft = ml, MarginRight = mr },
                MarginTop = mt,
            };
        }

        (double blockWidth, double blockHeight, List<IDisplayItem> items) = engine.LayoutInlineBlock((BlockBox)box, width);

        // The baseline of an inline-block is that of its last line box; without one it is the bottom margin edge.
        double? lastBaseline = null;
        foreach (IDisplayItem item in items)
        {
            if (item is TextDisplay text && (lastBaseline is null || text.Baseline > lastBaseline))
            {
                lastBaseline = text.Baseline;
            }
        }

        return new Segment(SegmentKind.Atomic, string.Empty, box.Style, null, blockWidth)
        {
            Box = box,
            BreakBefore = true,
            AtomicHeight = blockHeight,
            AtomicBaseline = lastBaseline is { } b ? Math.Clamp(b, 0, blockHeight) : null,
            Fragment = items,
        };
    }

    private static bool Wraps(ComputedStyle style) => style.WhiteSpace is WhiteSpaceKind.Normal or WhiteSpaceKind.PreWrap or WhiteSpaceKind.PreLine;

    private static double Measure(string text, ComputedStyle style, PdfStandardFont font) =>
        PdfStandardFontMetrics.MeasureText(text, style.FontSize, font);

    // ---- Line breaking --------------------------------------------------------------------------------------------

    /// <summary>
    /// Greedy line breaking that produces one line at a time. An over-long word is broken at character offsets into
    /// the original segment, so a long unbroken word costs time linear in its length (no copying or re-measuring of
    /// the remainder per line).
    /// </summary>
    private sealed class LineBreaker(List<Segment> segments, double width, double indent)
    {
        private int _index;

        /// <summary>The characters of <c>segments[_index]</c> already placed on earlier lines (an emergency word break).</summary>
        private int _offset;

        /// <summary>The width of those characters.</summary>
        private double _offsetWidth;

        private bool _first = true;

        /// <summary>The next line, or null when all segments are placed.</summary>
        public Line? Next()
        {
            if (_offset == 0)
            {
                while (_index < segments.Count && segments[_index].Kind == SegmentKind.Space && !segments[_index].Preserved)
                {
                    _index++;
                }
            }

            if (_index >= segments.Count)
            {
                return null;
            }

            double available = width - (_first ? indent : 0);
            var items = new List<Segment>();
            bool forced = FillLine(items, available);
            var line = new Line(items, forced, _first);
            _first = false;
            return line;
        }

        /// <summary>Adds segments while they fit; returns whether the line ends with a forced break (which is consumed).</summary>
        private bool FillLine(List<Segment> items, double available)
        {
            double lineWidth = 0;
            int start = _index;
            int lastBreak = -1;
            int lastBreakItems = 0;
            while (_index < segments.Count)
            {
                Segment segment = segments[_index];
                if (segment.Kind == SegmentKind.Break)
                {
                    _index++;
                    return true;
                }

                if (_index > start && segment.BreakBefore)
                {
                    lastBreak = _index;
                    lastBreakItems = items.Count;
                }

                // Only the first segment of a line can be the remainder of a word broken on the previous line.
                bool partial = _offset > 0;
                double segmentWidth = partial ? Math.Max(0, segment.Width - _offsetWidth) : segment.Width;
                bool overflows = segment.Kind != SegmentKind.Space && lineWidth + segmentWidth > available + Epsilon;
                if (overflows && Wraps(segment.Style))
                {
                    if (lastBreak > start)
                    {
                        items.RemoveRange(lastBreakItems, items.Count - lastBreakItems);
                        _index = lastBreak;
                        return false;
                    }

                    if (_index > start)
                    {
                        return false; // No break opportunity: break inside the word run (overflow-wrap: anywhere).
                    }

                    if (segment.Kind == SegmentKind.Word && segment.Text.Length - _offset > 1)
                    {
                        items.Add(TakeWordPiece(segment, available - lineWidth));
                        return false;
                    }
                }

                items.Add(partial ? Remainder(segment) : segment);
                lineWidth += segmentWidth;
                _index++;
            }

            return false;
        }

        /// <summary>The unplaced end of a word broken on an earlier line; it completes the segment.</summary>
        private Segment Remainder(Segment segment)
        {
            string tail = segment.Text[_offset..];
            _offset = 0;
            _offsetWidth = 0;
            return segment with { Text = tail, Width = Measure(tail, segment.Style, segment.Style.Font), BreakBefore = true };
        }

        /// <summary>
        /// Takes the longest piece (at least one character) of the word at the current offset that fits
        /// <paramref name="available"/>, advancing the offset past it (and to the next segment if the word is done).
        /// </summary>
        private Segment TakeWordPiece(Segment segment, double available)
        {
            PdfStandardFont font = segment.Style.Font;
            double scale = segment.Style.FontSize / 1000.0;
            string text = segment.Text;
            double pieceWidth = 0;
            int end = _offset;
            while (end < text.Length)
            {
                int next = end + (char.IsHighSurrogate(text[end]) && end + 1 < text.Length ? 2 : 1);
                double charWidth = PdfStandardFontMetrics.GetCharWidth(font, text[end]) * scale;
                if (end > _offset && pieceWidth + charWidth > available)
                {
                    break;
                }

                pieceWidth += charWidth;
                end = next;
            }

            if (end >= text.Length)
            {
                // The rest of the word fits after all.
                Segment rest = _offset > 0 ? Remainder(segment) : segment;
                _index++;
                return rest;
            }

            string piece = text[_offset..end];
            double measured = Measure(piece, segment.Style, font);
            Segment result = segment with { Text = piece, Width = measured, BreakBefore = _offset > 0 || segment.BreakBefore };
            _offset = end;
            _offsetWidth += measured;
            return result;
        }
    }

    // ---- Line boxes -----------------------------------------------------------------------------------------------

    /// <summary>The number of a line's segments before its trailing collapsible spaces.</summary>
    private static int TrimmedEnd(Line line)
    {
        List<Segment> segments = line.Segments;
        int end = segments.Count;
        while (end > 0 && segments[end - 1].Kind == SegmentKind.Space && !segments[end - 1].Preserved)
        {
            end--;
        }

        return end;
    }

    private static (double Ascent, double Descent) LineMetrics(Line line, ComputedStyle blockStyle)
    {
        (double ascent, double descent) = TextMetrics(blockStyle);
        List<Segment> segments = line.Segments;
        int end = TrimmedEnd(line);
        for (int i = 0; i < end; i++)
        {
            Segment segment = segments[i];
            (double a, double d) = segment.Kind == SegmentKind.Atomic ? AtomicMetrics(segment, blockStyle) : TextMetrics(segment.Style);
            ascent = Math.Max(ascent, a);
            descent = Math.Max(descent, d);
        }

        return (ascent, descent);
    }

    /// <summary>The font's ascent and descent (its content area) at the style's size.</summary>
    private static (double Ascent, double Descent) FontExtents(ComputedStyle style)
    {
        FontDescriptorMetrics descriptor = PdfStandardFontMetrics.GetDescriptor(style.Font);
        double size = style.FontSize;
        return (Math.Max((int)descriptor.Ascent, 0) * size / 1000.0, Math.Max(-descriptor.Descent, 0) * size / 1000.0);
    }

    /// <summary>The ascent and descent of a text segment's inline box: the font's content area plus half-leading, shifted for sub/superscripts.</summary>
    private static (double Ascent, double Descent) TextMetrics(ComputedStyle style)
    {
        (double ascent, double descent) = FontExtents(style);
        double halfLeading = (style.LineHeight - (ascent + descent)) / 2;
        double shift = BaselineShift(style);
        return (ascent + halfLeading - shift, descent + halfLeading + shift);
    }

    private static (double Ascent, double Descent) AtomicMetrics(Segment segment, ComputedStyle blockStyle)
    {
        double height = segment.AtomicHeight;
        if (segment.Style.VerticalAlign == VerticalAlignKind.Middle)
        {
            double xHeight = blockStyle.FontSize * 0.25;
            return ((height / 2) + xHeight, (height / 2) - xHeight);
        }

        if (segment.AtomicBaseline is { } baseline)
        {
            return (baseline, height - baseline);
        }

        return (height, 0);
    }

    /// <summary>How far below the baseline sub/superscript text sits (negative is up).</summary>
    private static double BaselineShift(ComputedStyle style) => style.VerticalAlign switch
    {
        VerticalAlignKind.Sub => style.FontSize * 0.3,
        VerticalAlignKind.Super => -style.FontSize * 0.6,
        _ => 0,
    };

    private void EmitLine(Line line, ComputedStyle blockStyle, double x, double available, double baseline, double top, bool justify)
    {
        List<Segment> segments = line.Segments;
        int end = TrimmedEnd(line);
        double lineWidth = 0;
        int spaces = 0;
        for (int i = 0; i < end; i++)
        {
            lineWidth += segments[i].Width;
            spaces += segments[i].Kind == SegmentKind.Space ? 1 : 0;
        }

        double free = available - lineWidth;
        double offset = 0;
        double extraPerSpace = 0;
        if (free > 0)
        {
            switch (blockStyle.TextAlign)
            {
                case TextAlignKind.Center:
                    offset = free / 2;
                    break;
                case TextAlignKind.Right:
                    offset = free;
                    break;
                case TextAlignKind.Justify when justify && spaces > 0:
                    extraPerSpace = free / spaces;
                    break;
            }
        }

        double cursor = x + offset;
        int index = 0;
        while (index < end)
        {
            Segment segment = segments[index];
            if (segment.Kind == SegmentKind.Atomic)
            {
                EmitAtomic(segment, cursor, baseline, blockStyle);
                cursor += segment.Width;
                index++;
                continue;
            }

            // A run of text segments in one style; with justification each space widens, so runs end at spaces.
            int runEnd = index + 1;
            while (runEnd < end && extraPerSpace <= 0 && segments[runEnd].Kind != SegmentKind.Atomic
                && segments[runEnd].Style == segment.Style && segments[runEnd].Background == segment.Background)
            {
                runEnd++;
            }

            var text = new StringBuilder();
            double runWidth = 0;
            for (int i = index; i < runEnd; i++)
            {
                text.Append(segments[i].Text);
                runWidth += segments[i].Width;
            }

            EmitText(text.ToString(), segment, cursor, runWidth, baseline, top);
            cursor += runWidth + (segment.Kind == SegmentKind.Space ? extraPerSpace : 0);
            index = runEnd;
        }
    }

    private void EmitText(string text, Segment segment, double x, double width, double baseline, double top)
    {
        ComputedStyle style = segment.Style;
        if (style.Hidden)
        {
            return;
        }

        double size = style.FontSize;
        double textBaseline = baseline + BaselineShift(style);
        if (segment.Background is { A: > 0 } background)
        {
            (double ascent, double descent) = FontExtents(style);
            context.Items.Add(new RectDisplay(x, textBaseline - ascent, width, ascent + descent, background));
        }

        if (style.Color.A == 0)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(text) && size >= PdfPageSize.MinimumDimension)
        {
            context.Items.Add(new TextDisplay(x, textBaseline, top, text, style.Font, size, style.Color));
        }

        double thickness = Math.Max(size * 0.06, 0.5);
        if (style.Underline)
        {
            context.Items.Add(new RectDisplay(x, textBaseline + (size * 0.1), width, thickness, style.Color));
        }

        if (style.LineThrough)
        {
            context.Items.Add(new RectDisplay(x, textBaseline - (size * 0.3), width, thickness, style.Color));
        }
    }

    private void EmitAtomic(Segment segment, double x, double baseline, ComputedStyle blockStyle)
    {
        (double ascent, _) = AtomicMetrics(segment, blockStyle);
        double top = baseline - ascent;
        if (segment.Box is ImageBox image && segment.ImageMetrics is { } m)
        {
            engine.PaintImage(image, x + m.MarginLeft, top + segment.MarginTop, segment.ImageWidth, segment.ImageHeight, m);
            return;
        }

        if (segment.Fragment is { } fragment)
        {
            foreach (IDisplayItem item in fragment)
            {
                item.Shift(x, top);
                context.Items.Add(item);
            }

            // A fragment is placed once; detach it so a re-layout of the line (break-inside: avoid) rebuilds it.
            segment.Fragment = null;
        }
    }

    private enum SegmentKind
    {
        Word,
        Space,
        Break,
        Atomic,
    }

    private sealed record Segment(SegmentKind Kind, string Text, ComputedStyle Style, RgbaColor? Background, double Width)
    {
        /// <summary>A line may break before this segment.</summary>
        public bool BreakBefore { get; init; }

        /// <summary>A preserved (<c>pre</c>) space: never trimmed at line edges.</summary>
        public bool Preserved { get; init; }

        public LayoutBox? Box { get; init; }

        public double MinWidth { get; init; }

        public double AtomicHeight { get; init; }

        /// <summary>The distance from the top of an inline-block to its baseline (its last line box's), if it has one.</summary>
        public double? AtomicBaseline { get; init; }

        public double ImageWidth { get; init; }

        public double ImageHeight { get; init; }

        public BoxMetrics? ImageMetrics { get; init; }

        public double MarginTop { get; init; }

        public List<IDisplayItem>? Fragment { get; set; }
    }

    /// <param name="Segments">The line's segments (excluding the forced break).</param>
    /// <param name="Forced">The line ends with a forced break.</param>
    /// <param name="First">The first line of the block (text-indent applies).</param>
    private sealed record Line(List<Segment> Segments, bool Forced, bool First);
}
