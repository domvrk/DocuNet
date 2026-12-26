namespace DocuNet.Pdf.Html;

/// <summary>
/// Table formatting: places cells in a grid (<c>colspan</c>/<c>rowspan</c>), sizes columns with an automatic
/// table-layout algorithm (min/max-content widths, fixed and percentage widths), lays out rows with vertical
/// alignment, and paginates between rows, repeating header rows on each new page.
/// </summary>
internal sealed class TableLayout(LayoutContext context, LayoutEngine engine)
{
    /// <summary>The most columns a table may have; cells beyond are dropped.</summary>
    private const int MaxColumns = 1000;

    public (double Min, double Max) Intrinsic(TableBox table)
    {
        int columns = PlaceCells(table);
        TableFrame frame = Frame(table, columns);
        (double[] min, double[] max, _, _) = ColumnWidths(table, columns, frame.Spacing);
        double extras = frame.HorizontalExtras + (frame.Spacing * (columns + 1));
        double minTotal = min.Sum() + extras;
        double maxTotal = max.Sum() + extras;
        foreach (BlockBox caption in table.Captions)
        {
            (double captionMin, _) = engine.IntrinsicMarginBox(caption);
            minTotal = Math.Max(minTotal, captionMin);
        }

        if (table.Style.Width.Kind == CssLengthKind.Points)
        {
            double width = Math.Max(table.Style.Width.Value, minTotal);
            return (width, width);
        }

        return (minTotal, Math.Max(minTotal, maxTotal));
    }

    /// <summary>Lays out <paramref name="table"/> with its border box starting at <paramref name="y"/>; returns the height used.</summary>
    public double Layout(TableBox table, double x, double y, double width)
    {
        double cursor = y;
        foreach (LayoutBox fostered in table.Fostered)
        {
            cursor += engine.LayoutBlockLevel(fostered, x, cursor, width);
        }

        int columns = PlaceCells(table);
        TableFrame frame = Frame(table, columns);
        double spacing = frame.Spacing;
        (double[] colMin, double[] colMax, bool[] fixedColumns, double[] percent) = ColumnWidths(table, columns, spacing);
        double extras = frame.HorizontalExtras + (spacing * (columns + 1));
        double tableWidth = TableWidth(table.Style, width, colMin.Sum() + extras, colMax.Sum() + extras);
        BoxMetrics metrics = LayoutEngine.ResolveHorizontal(table.Style, width, tableWidth);
        double tableX = x + metrics.MarginLeft;
        double[] widths = Distribute(colMin, colMax, fixedColumns, percent, Math.Max(0, tableWidth - extras), table.Style.Width.IsDefinite);

        foreach (BlockBox caption in table.Captions)
        {
            cursor += engine.LayoutBlockLevel(caption, tableX, cursor, tableWidth);
        }

        double tableTop = cursor;
        BoxDecorationDisplay? decoration = engine.AddDecoration(table.Style);
        if (columns == 0)
        {
            double empty = frame.Top + frame.Bottom;
            decoration?.Set(tableX, tableTop, tableWidth, empty, table.Style, frame.Collapse, backgroundOnly: false);
            return tableTop + empty - y;
        }

        var geometry = new Geometry(widths, ColumnPositions(tableX + frame.Left, widths, spacing), spacing, frame.Collapse);
        double rowsTop = tableTop + frame.Top + spacing;
        double rowsBottom = LayoutRows(table, geometry, rowsTop, ref tableTop);
        double tableBottom = rowsBottom + frame.Bottom;
        decoration?.Set(tableX, tableTop, tableWidth, tableBottom - tableTop, table.Style, frame.Collapse, backgroundOnly: false);
        return tableBottom - y;
    }

    /// <summary>Lays out all rows from <paramref name="top"/>, paginating between row groups; returns the bottom of the last row plus spacing.</summary>
    private double LayoutRows(TableBox table, Geometry geometry, double top, ref double tableTop)
    {
        int headerCount = table.HeaderRowCount;
        bool repeatHeader = headerCount > 0 && headerCount < table.Rows.Count;
        double headerHeight = 0;
        int headerMark = context.Items.Count;
        double headerTop = top;
        double cursor = top;
        int r = 0;
        while (r < table.Rows.Count)
        {
            int limit = r < headerCount ? headerCount : table.Rows.Count;
            int end = GroupEnd(table, r, limit);
            int mark = context.Items.Count;
            double height = LayoutGroup(table, r, end, cursor, geometry, paginate: false);
            if (context.Paginate && context.Crosses(cursor, height) && context.AtPageTop(cursor))
            {
                // A row group taller than a page that already starts at a page top: moving it cannot help, so lay its
                // cells out again with pagination inside them.
                context.Truncate(mark);
                height = LayoutGroup(table, r, end, cursor, geometry, paginate: true);
            }
            else if (context.Paginate && context.Crosses(cursor, height))
            {
                int page = context.PageIndex(cursor);
                bool atTableStart = context.PageIndex(tableTop) == page
                    && (r == 0 || (r == headerCount && context.PageIndex(headerTop) == page));
                // On the fresh page the group starts below the leading border-spacing (and any repeated header).
                double withHeader = geometry.Spacing + height + (repeatHeader && r >= headerCount ? headerHeight + geometry.Spacing : 0);
                if (atTableStart && cursor - tableTop + height <= context.PageHeight && !context.AtPageTop(tableTop))
                {
                    // Nothing of the table body is on this page yet: move the table (and its header) to the next page.
                    double delta = context.NextPageTop(tableTop) - tableTop;
                    context.Shift(r == 0 ? mark : headerMark, 0, delta);
                    tableTop += delta;
                    headerTop += delta;
                    cursor += delta;
                }
                else if (withHeader <= context.PageHeight)
                {
                    double newCursor = context.NextPageTop(cursor) + geometry.Spacing;
                    if (repeatHeader && r >= headerCount)
                    {
                        context.Truncate(mark);
                        newCursor += LayoutGroup(table, 0, headerCount, newCursor, geometry, paginate: false) + geometry.Spacing;
                        height = LayoutGroup(table, r, end, newCursor, geometry, paginate: false);
                    }
                    else
                    {
                        context.Shift(mark, 0, newCursor - cursor);
                    }

                    cursor = newCursor;
                }
                else
                {
                    // A row group taller than a page: lay its cells out again with pagination inside them.
                    context.Truncate(mark);
                    height = LayoutGroup(table, r, end, cursor, geometry, paginate: true);
                }
            }

            if (r == 0 && headerCount > 0)
            {
                headerMark = mark;
                headerTop = cursor;
            }

            cursor += height + geometry.Spacing;
            if (r < headerCount)
            {
                headerHeight += (r > 0 ? geometry.Spacing : 0) + height;
            }

            r = end;
        }

        return cursor;
    }

    /// <summary>The end (exclusive) of the smallest run of rows starting at <paramref name="start"/> that no row span crosses, clamped to <paramref name="limit"/>.</summary>
    private static int GroupEnd(TableBox table, int start, int limit)
    {
        int end = start + 1;
        for (int r = start; r < end && r < limit; r++)
        {
            foreach (TableCell cell in table.Rows[r].Cells)
            {
                end = Math.Max(end, Math.Min(limit, r + cell.RowSpan));
            }
        }

        return end;
    }

    /// <summary>Lays out rows <paramref name="from"/>..<paramref name="to"/> at <paramref name="top"/>; returns their height including inner spacing.</summary>
    private double LayoutGroup(TableBox table, int from, int to, double top, Geometry geometry, bool paginate)
    {
        bool savedPaginate = context.Paginate;
        context.Paginate = paginate && savedPaginate;
        try
        {
            int count = to - from;
            var heights = new double[count];
            var rowTops = new double[count];
            var rowDecorations = new BoxDecorationDisplay?[count];
            var cells = new List<CellLayout>();
            double rowTop = top;
            for (int i = 0; i < count; i++)
            {
                TableRowBox row = table.Rows[from + i];
                rowTops[i] = rowTop;
                rowDecorations[i] = engine.AddDecoration(row.Style);
                double rowHeight = row.Style.Height.Kind == CssLengthKind.Points ? row.Style.Height.Value : 0;
                foreach (TableCell cell in row.Cells)
                {
                    CellLayout? layout = LayoutCell(cell, i, count, rowTop, geometry);
                    if (layout is null)
                    {
                        continue;
                    }

                    cells.Add(layout);
                    if (layout.RowSpan == 1)
                    {
                        rowHeight = Math.Max(rowHeight, layout.Height);
                    }
                }

                heights[i] = rowHeight;
                rowTop += rowHeight + geometry.Spacing;
            }

            DistributeRowSpans(cells, heights, geometry.Spacing);
            RecomputeTops(rowTops, heights, top, geometry.Spacing);
            foreach (CellLayout cell in cells)
            {
                FinishCell(cell, rowTops, heights, geometry, align: !context.Paginate);
            }

            for (int i = 0; i < count; i++)
            {
                TableRowBox row = table.Rows[from + i];
                double rowX = geometry.Positions[0];
                double rowWidth = geometry.Positions[^1] + geometry.Widths[^1] - rowX;
                rowDecorations[i]?.Set(rowX, rowTops[i], rowWidth, heights[i], row.Style, geometry.Collapse, backgroundOnly: !geometry.Collapse);
            }

            return rowTops[count - 1] + heights[count - 1] - top;
        }
        finally
        {
            context.Paginate = savedPaginate;
        }
    }

    private CellLayout? LayoutCell(TableCell cell, int rowIndex, int rowCount, double rowTop, Geometry geometry)
    {
        if (cell.Column < 0 || cell.Column >= geometry.Widths.Length)
        {
            return null;
        }

        int span = Math.Min(cell.ColumnSpan, geometry.Widths.Length - cell.Column);
        double cellX = geometry.Positions[cell.Column];
        double cellWidth = geometry.Positions[cell.Column + span - 1] + geometry.Widths[cell.Column + span - 1] - cellX;
        int start = context.Items.Count;

        // A break-after at the end of one cell's content must not break the page before the neighbouring cell.
        engine.ClearPendingBreakAfter();
        double height = engine.LayoutBlockBox(cell.Box, cellX, rowTop, cellWidth, cellWidth);
        engine.ClearPendingBreakAfter();
        BoxDecorationDisplay? decoration = LayoutEngine.HasDecoration(cell.Box.Style) ? (BoxDecorationDisplay)context.Items[start] : null;
        if (cell.Box.Style.Height.Kind == CssLengthKind.Points)
        {
            height = Math.Max(height, cell.Box.Style.Height.Value);
        }

        return new CellLayout(
            cell, rowIndex, Math.Min(cell.RowSpan, rowCount - rowIndex), cellX, rowTop, cellWidth, height, decoration, decoration is null ? start : start + 1, context.Items.Count);
    }

    private static void DistributeRowSpans(List<CellLayout> cells, double[] heights, double spacing)
    {
        foreach (CellLayout cell in cells)
        {
            if (cell.RowSpan <= 1)
            {
                continue;
            }

            double available = spacing * (cell.RowSpan - 1);
            for (int i = cell.Row; i < cell.Row + cell.RowSpan; i++)
            {
                available += heights[i];
            }

            if (cell.Height > available)
            {
                heights[cell.Row + cell.RowSpan - 1] += cell.Height - available;
            }
        }
    }

    private static void RecomputeTops(double[] rowTops, double[] heights, double top, double spacing)
    {
        double rowTop = top;
        for (int i = 0; i < rowTops.Length; i++)
        {
            rowTops[i] = rowTop;
            rowTop += heights[i] + spacing;
        }
    }

    /// <summary>Stretches a cell's background to its rows' height and applies <c>vertical-align</c>.</summary>
    private void FinishCell(CellLayout cell, double[] rowTops, double[] heights, Geometry geometry, bool align)
    {
        double top = rowTops[cell.Row];
        int lastRow = cell.Row + cell.RowSpan - 1;
        double height = rowTops[lastRow] + heights[lastRow] - top;
        double offset = top - cell.Top;
        if (align)
        {
            double free = height - cell.Height;
            offset += cell.Cell.Box.Style.VerticalAlign switch
            {
                VerticalAlignKind.Middle => free / 2,
                VerticalAlignKind.Bottom => free,
                _ => 0,
            };
        }

        if (offset > 0)
        {
            for (int i = cell.ContentStart; i < cell.ContentEnd && i < context.Items.Count; i++)
            {
                context.Items[i].Shift(0, offset);
            }
        }

        cell.Decoration?.Set(cell.X, top, cell.Width, height, cell.Cell.Box.Style, geometry.Collapse, backgroundOnly: false);
    }

    /// <summary>Assigns each cell its first grid column; returns the column count.</summary>
    private static int PlaceCells(TableBox table)
    {
        var occupied = new List<int>();
        int columns = 0;
        for (int r = 0; r < table.Rows.Count; r++)
        {
            int column = 0;
            foreach (TableCell cell in table.Rows[r].Cells)
            {
                while (column < occupied.Count && occupied[column] > 0)
                {
                    column++;
                }

                if (column >= MaxColumns)
                {
                    cell.Column = -1;
                    continue;
                }

                cell.Column = column;
                int span = Math.Min(cell.ColumnSpan, MaxColumns - column);
                int rows = Math.Min(cell.RowSpan, table.Rows.Count - r);
                while (occupied.Count < column + span)
                {
                    occupied.Add(0);
                }

                for (int c = column; c < column + span; c++)
                {
                    occupied[c] = Math.Max(occupied[c], rows);
                }

                column += span;
            }

            columns = Math.Max(columns, occupied.Count);
            for (int c = 0; c < occupied.Count; c++)
            {
                occupied[c] = Math.Max(0, occupied[c] - 1);
            }
        }

        table.ColumnCount = columns;
        return columns;
    }

    /// <summary>Per-column min/max widths (cell border boxes), whether a column has a fixed width, and percentage widths.</summary>
    private (double[] Min, double[] Max, bool[] Fixed, double[] Percent) ColumnWidths(TableBox table, int columns, double spacing)
    {
        var min = new double[columns];
        var max = new double[columns];
        var isFixed = new bool[columns];
        var percent = new double[columns];
        var spanning = new List<TableCell>();
        foreach (TableCell cell in table.Rows.SelectMany(row => row.Cells))
        {
            if (cell.Column < 0)
            {
                continue;
            }

            if (Math.Min(cell.ColumnSpan, columns - cell.Column) > 1)
            {
                spanning.Add(cell);
                continue;
            }

            (double cellMin, double cellMax) = engine.Intrinsic(cell.Box);
            int c = cell.Column;
            min[c] = Math.Max(min[c], cellMin);
            max[c] = Math.Max(max[c], cellMax);
            CssLength cssWidth = cell.Box.Style.Width;
            if (cssWidth.Kind == CssLengthKind.Points)
            {
                isFixed[c] = true;
            }
            else if (cssWidth.Kind == CssLengthKind.Percent)
            {
                percent[c] = Math.Max(percent[c], cssWidth.Value);
            }
        }

        foreach (TableCell cell in spanning)
        {
            int span = Math.Min(cell.ColumnSpan, columns - cell.Column);
            (double cellMin, double cellMax) = engine.Intrinsic(cell.Box);
            Spread(min, cell.Column, span, cellMin - (spacing * (span - 1)), max);
            Spread(max, cell.Column, span, cellMax - (spacing * (span - 1)), max);
        }

        for (int c = 0; c < columns; c++)
        {
            max[c] = Math.Max(max[c], min[c]);
        }

        return (min, max, isFixed, percent);
    }

    /// <summary>Grows columns <paramref name="start"/>..+<paramref name="span"/> so they total at least <paramref name="needed"/>, in proportion to <paramref name="weights"/>.</summary>
    private static void Spread(double[] widths, int start, int span, double needed, double[] weights)
    {
        double current = 0;
        double weightSum = 0;
        for (int c = start; c < start + span; c++)
        {
            current += widths[c];
            weightSum += weights[c];
        }

        double deficit = needed - current;
        if (deficit <= 0)
        {
            return;
        }

        for (int c = start; c < start + span; c++)
        {
            widths[c] += weightSum > 0 ? deficit * weights[c] / weightSum : deficit / span;
        }
    }

    /// <summary>Distributes <paramref name="available"/> width among the columns.</summary>
    private static double[] Distribute(double[] min, double[] max, bool[] isFixed, double[] percent, double available, bool fill)
    {
        int columns = min.Length;
        var lower = (double[])min.Clone();
        var upper = (double[])max.Clone();
        var locked = (bool[])isFixed.Clone();
        for (int c = 0; c < columns; c++)
        {
            if (percent[c] > 0)
            {
                lower[c] = upper[c] = Math.Max(min[c], percent[c] * available / 100);
                locked[c] = true;
            }
        }

        double minSum = lower.Sum();
        double maxSum = upper.Sum();
        var widths = new double[columns];
        if (available <= minSum)
        {
            double scale = minSum > 0 ? available / minSum : 0;
            for (int c = 0; c < columns; c++)
            {
                widths[c] = minSum > 0 ? lower[c] * scale : available / columns;
            }

            return widths;
        }

        if (available < maxSum)
        {
            double ratio = (available - minSum) / (maxSum - minSum);
            for (int c = 0; c < columns; c++)
            {
                widths[c] = lower[c] + ((upper[c] - lower[c]) * ratio);
            }

            return widths;
        }

        Array.Copy(upper, widths, columns);
        double extra = available - maxSum;
        if (extra <= 0 || !fill)
        {
            return widths;
        }

        bool anyFlexible = locked.Contains(false);
        double weight = 0;
        for (int c = 0; c < columns; c++)
        {
            weight += !anyFlexible || !locked[c] ? Math.Max(upper[c], 0) : 0;
        }

        for (int c = 0; c < columns; c++)
        {
            bool grows = !anyFlexible || !locked[c];
            if (!grows)
            {
                continue;
            }

            int growing = anyFlexible ? locked.Count(l => !l) : columns;
            widths[c] += weight > 0 ? extra * Math.Max(upper[c], 0) / weight : extra / growing;
        }

        return widths;
    }

    private static double TableWidth(ComputedStyle style, double available, double minWidth, double maxWidth)
    {
        if (style.Width.IsDefinite)
        {
            return Math.Max(style.Width.Resolve(available), minWidth);
        }

        double margins = (style.Margin.Left.IsAuto ? 0 : style.Margin.Left.Resolve(available)) + (style.Margin.Right.IsAuto ? 0 : style.Margin.Right.Resolve(available));
        return Math.Max(Math.Min(available - margins, maxWidth), Math.Min(minWidth, available));
    }

    private static double[] ColumnPositions(double left, double[] widths, double spacing)
    {
        var positions = new double[widths.Length];
        double x = left + spacing;
        for (int c = 0; c < widths.Length; c++)
        {
            positions[c] = x;
            x += widths[c] + spacing;
        }

        return positions;
    }

    private static TableFrame Frame(TableBox table, int columns)
    {
        ComputedStyle style = table.Style;
        bool collapse = style.BorderCollapse;
        double spacing = collapse || columns == 0 ? 0 : style.BorderSpacing;

        // Collapsed borders are centred on the table edge, so only half of them lies inside; padding is ignored.
        double factor = collapse ? 0.5 : 1;
        double padding(CssLength length) => collapse ? 0 : Math.Max(0, length.Resolve(0));
        double left = (style.BorderWidth(3) * factor) + padding(style.Padding.Left);
        double right = (style.BorderWidth(1) * factor) + padding(style.Padding.Right);
        double top = (style.BorderWidth(0) * factor) + padding(style.Padding.Top);
        double bottom = (style.BorderWidth(2) * factor) + padding(style.Padding.Bottom);
        return new TableFrame(collapse, spacing, left, right, top, bottom);
    }

    private sealed record TableFrame(bool Collapse, double Spacing, double Left, double Right, double Top, double Bottom)
    {
        public double HorizontalExtras => Left + Right;
    }

    private sealed record Geometry(double[] Widths, double[] Positions, double Spacing, bool Collapse);

    private sealed record CellLayout(
        TableCell Cell, int Row, int RowSpan, double X, double Top, double Width, double Height, BoxDecorationDisplay? Decoration, int ContentStart, int ContentEnd);
}
