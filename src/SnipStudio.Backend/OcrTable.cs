#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Net;
using System.Text;

namespace SnipStudio.WinUI.Backend;

public sealed class OcrTableSnapshot
{
    private readonly string[][] cells;
    public int RowCount => cells.Length;
    public int ColumnCount => cells[0].Length;

    internal OcrTableSnapshot(string[][] cells) => this.cells = cells;

    // A plain-text paste target has no text-cell type. Omit that representation
    // when it could interpret a cell as a formula or split it into extra cells.
    public string? TabSeparatedText => cells.All(row => row.All(CanPasteAsPlainText))
        ? string.Join("\r\n", cells.Select(row => string.Join("\t", row))) : null;

    internal string ReadingText => string.Join("\r\n", cells.Select(row =>
        string.Join(" ", row.Where(cell => cell.Length > 0))));

    public string Html
    {
        get
        {
            var html = new StringBuilder("<table xmlns:x=\"urn:schemas-microsoft-com:office:excel\">");
            foreach (string[] row in cells)
            {
                html.Append("<tr>");
                foreach (string cell in row)
                {
                    html.Append("<td x:str=\"\" style='mso-number-format:\"\\@\";white-space:pre-wrap'>")
                        .Append(WebUtility.HtmlEncode(cell)).Append("</td>");
                }
                html.Append("</tr>");
            }
            return html.Append("</table>").ToString();
        }
    }

    private static bool CanPasteAsPlainText(string cell)
    {
        if (cell.Any(character => char.IsControl(character) || character == '"')) return false;
        foreach (char character in cell)
        {
            if (char.IsWhiteSpace(character) || char.GetUnicodeCategory(character) == System.Globalization.UnicodeCategory.Format)
                continue;
            return character is not ('=' or '+' or '-' or '@' or '\'' or '＝' or '＋' or '－' or '＠');
        }
        return true;
    }
}

public sealed partial class EditorSession
{
    private const float StandardTableGutter = 6;

    private sealed class OcrTableCell(string text, RectangleF bounds)
    {
        internal string Text { get; } = text;
        internal RectangleF Bounds { get; } = bounds;
        internal float Middle => Bounds.Top + Bounds.Height / 2;
        internal int Row { get; set; }
        internal int Column { get; set; }
    }

    /// <summary>Copies geometry-backed rows without synthesizing cell values.</summary>
    public OcrTableSnapshot? PrepareRecognizedTable(OcrSnapshot source, OcrSelectionSnapshot? selection = null)
    {
        VerifyAccess();
        RequireCurrentOcr(source);
        if (selection != null && !ReferenceEquals(selection.Source, source))
            throw new InvalidOperationException("This selection belongs to an earlier recognition. Select the text again.");
        if (!source.Available) return null;

        IReadOnlyList<int> indices = selection?.LineIndices ?? source.Lines.Select(line => line.Index).ToArray();
        if (indices.Count > 4096) return null;

        var cells = new List<OcrTableCell>();
        var detected = selection is null ? source.NativeResult.DetectedGrid : null;
        long characters = 0;
        foreach (int index in indices)
        {
            var line = source.NativeResult.Lines[index];
            if (string.IsNullOrWhiteSpace(line.Text)) continue;
            characters += line.Text.Length;
            if (characters > 512 * 1024 || !TryAddTableCells(line, index, selection, cells, detected) || cells.Count > 16384)
                return null;
        }
        if (cells.Count < (selection is null ? 4 : 2)) return null;
        if (detected != null && ReadRuledTable(cells, detected) is { } ruled) return ruled;

        int rowCount = AssignTableRows(cells);
        if (rowCount < 2) return null;

        int columnCount = AssignTableColumns(cells, rowCount);
        columnCount = AlignNumericHeadings(cells, rowCount, columnCount);
        if (columnCount is < 1 or > 32 || rowCount * columnCount > 16384) return null;
        if (columnCount == 1 && selection is null) return null;

        var result = new string[rowCount][];
        var columnSupport = new int[columnCount];
        var rowSupport = new int[rowCount];
        for (int i = 0; i < rowCount; i++) result[i] = new string[columnCount];
        bool driveList = cells.Where(cell => cell.Column == 0 && HasDriveRoot(cell.Text))
            .Select(cell => cell.Row).Distinct().Take(3).Count() == 3;
        OcrTableCell? previousCell = null;
        foreach (OcrTableCell cell in cells.OrderBy(cell => cell.Row).ThenBy(cell => cell.Column).ThenBy(cell => cell.Bounds.Left))
        {
            if (previousCell != null && previousCell.Row == cell.Row && previousCell.Column == cell.Column)
            {
                if (!global::SnipStudio.RecognizedTextRecovery.CanJoinAdjacentRuns(previousCell.Text, previousCell.Bounds, cell.Bounds))
                {
                    if (!driveList || cell.Column != 0 || !HasDriveRoot(result[cell.Row][0]) ||
                        !TryPathBoundary(previousCell, cell, out string separator)) return null;
                    result[cell.Row][0] += separator;
                }
                result[cell.Row][cell.Column] += cell.Text;
            }
            else
            {
                result[cell.Row][cell.Column] = cell.Text;
                columnSupport[cell.Column]++;
                rowSupport[cell.Row]++;
            }
            previousCell = cell;
        }
        // A shared gutter needs support on multiple rows. A stray word or one
        // indented row is insufficient evidence for a column.
        if ((columnCount > 1 && rowSupport.Count(count => count > 1) < 2) ||
            (columnSupport.Any(count => count < 2) && !SupportsEmptyBodyColumns(result[0], columnSupport, rowSupport)))
            return null;
        foreach (string[] row in result)
            for (int col = 0; col < columnCount; col++)
                row[col] ??= "";
        return new OcrTableSnapshot(result);
    }

    // Native readers may deliver columns top to bottom, and later recovery
    // may append a missed cell. Reorder existing regions before selections
    // get their indices, but only when one whole numeric table is evident.
    internal static void OrderDenseTableRows(global::SnipStudio.TextRecognitionResult result)
    {
        if (!result.Available || result.IsCodeLayout || result.DetectedGrid != null ||
            Math.Abs(result.TextAngle ?? 0) > 1 || result.Lines.Count is < 12 or > 2048) return;
        var cells = new List<OcrTableCell>(result.Lines.Count);
        for (int i = 0; i < result.Lines.Count; i++)
        {
            var line = result.Lines[i];
            if (string.IsNullOrWhiteSpace(line.Text) || line.Text.Length > 512 ||
                line.Words.Any(word => word.Footprint != null) ||
                !TryAddTableCells(line, i, null, cells, null) || cells.Count != i + 1) return;
        }
        int rows = AssignTableRows(cells);
        if (rows < 4 || cells.Count < rows * 2) return;
        int columns = AlignNumericHeadings(cells, rows, AssignTableColumns(cells, rows));
        if (columns is < 3 or > 16 || cells.Count * 4 < rows * columns * 3) return;
        var bands = cells.GroupBy(c => c.Row).OrderBy(g => g.Key).ToArray();
        if (bands[0].Count() != columns || bands[0].Any(c => !c.Text.Any(char.IsLetter)) ||
            bands.Any(g => g.Count() * 3 < columns * 2 || !g.Any(c => c.Column == 0) ||
                g.Select(c => c.Column).Distinct().Count() != g.Count())) return;
        float[] centers = bands.Select(g => g.Average(c => c.Middle)).ToArray();
        float pitch = (centers[^1] - centers[0]) / (rows - 1);
        if (pitch < 4) return;
        for (int i = 1; i < centers.Length; i++)
            if (Math.Abs(centers[i] - centers[i - 1] - pitch) > pitch * .25f) return;
        bool numeric = false;
        var body = cells.Where(c => c.Row > 0).GroupBy(c => c.Column).ToArray();
        if (body.Length != columns) return;
        // Event logs can have an optional fault column. Two complete,
        // independently aligned clock columns establish the row structure
        // even when fewer than half the rows contain a fault.
        bool pairedClocks = body.Count(g => g.Count() == rows - 1 &&
            g.All(c => global::SnipStudio.OcrFontProof.IsClockCell(c.Text))) >= 2;
        foreach (var group in body)
        {
            if ((group.Count() * 2 < rows - 1 && (!pairedClocks || group.Count() < 3)) ||
                (group.Max(c => c.Bounds.Left) - group.Min(c => c.Bounds.Left) > 4 &&
                 group.Max(c => c.Bounds.Right) - group.Min(c => c.Bounds.Right) > 4)) return;
            if (group.Key == 0 && group.Count() == rows - 1 &&
                group.All(c => global::SnipStudio.OcrFontProof.IsClockCell(c.Text))) numeric = true;
            if (group.Key != 0 && group.Count() >= 3 && group.All(c => char.IsAsciiDigit(c.Text[0])) &&
                group.Max(c => c.Bounds.Right) - group.Min(c => c.Bounds.Right) <= 4) numeric = true;
            // A count column often starts at the same left edge whether it
            // contains one digit or two. Require both outer columns to be
            // occupied, and all values to be digits, before using this cue.
            if (group.Key > 0 && group.Key < columns - 1 && group.Count() >= 3 &&
                group.All(c => c.Text.All(char.IsAsciiDigit)) &&
                group.Max(c => c.Bounds.Left) - group.Min(c => c.Bounds.Left) <= 3 &&
                bands.All(row => row.Any(c => c.Column == columns - 1))) numeric = true;
        }
        if (!numeric) return;
        var ordered = cells.Select((cell, index) => (cell, line: result.Lines[index]))
            .OrderBy(pair => pair.cell.Row).ThenBy(pair => pair.cell.Column).Select(pair => pair.line).ToArray();
        if (result.Lines.SequenceEqual(ordered)) return;
        result.Lines.Clear();
        result.Lines.AddRange(ordered);
        result.Text = string.Join(Environment.NewLine, ordered.Select(line => line.Text));
    }

    private static int AssignTableRows(List<OcrTableCell> cells)
    {
        OcrTableCell? rowAnchor = null;
        int rowCount = 0;
        foreach (var cell in cells.OrderBy(item => item.Middle).ThenBy(item => item.Bounds.Left))
        {
            if (rowAnchor is null || !ShareTableRow(rowAnchor, cell))
            {
                rowAnchor = cell;
                rowCount++;
            }
            else if (cell.Bounds.Height > rowAnchor.Bounds.Height) rowAnchor = cell;
            cell.Row = rowCount - 1;
        }
        return rowCount;
    }

    private static bool HasDriveRoot(string text) =>
        text.Length >= 3 && char.IsAsciiLetter(text[0]) && text[1] == ':' && text[2] == '\\';

    // A long Windows path sometimes comes back as adjacent text runs, even
    // mid-component. Require a repeated drive column and tight baseline fit.
    private static bool TryPathBoundary(OcrTableCell left, OcrTableCell right, out string separator)
    {
        separator = "";
        float gap = right.Bounds.Left - left.Bounds.Right;
        float height = Math.Min(left.Bounds.Height, right.Bounds.Height);
        if (gap < 0 || gap > Math.Min(StandardTableGutter, height * .55f) ||
            Math.Abs(left.Middle - right.Middle) > height * .25f || HasDriveRoot(right.Text))
            return false;
        if (gap > 2)
        {
            if (!char.IsLetterOrDigit(left.Text[^1]) || !char.IsLetterOrDigit(right.Text[0]) ||
                !right.Text.Contains('\\')) return false;
            separator = " ";
        }
        return true;
    }

    /// <summary>Reads detected tables across each visible row for plain-text copy.</summary>
    public string PrepareRecognizedTextForCopy(OcrSnapshot source)
    {
        VerifyAccess();
        RequireCurrentOcr(source);
        if (source.IsCodeLayout) return OcrCodeLayout.WithIndentation(source.Lines) ?? source.Text;
        // A form's aligned fields and footer buttons are individual controls,
        // even when their left edges happen to line up like table columns.
        if (source.HasFormControls || source.NativeResult.IsCaptionedDialog) return source.Text;
        return PrepareRecognizedTable(source) is { RowCount: >= 3 } table ? table.ReadingText : source.Text;
    }

    private static OcrTableSnapshot? ReadRuledTable(List<OcrTableCell> cells, global::SnipStudio.OcrGridRecovery.Grid grid)
    {
        // Use the actual grid for wrapped headers and entirely blank columns.
        // A crop or partial selection still uses the general table inference.
        var result = Enumerable.Range(0, grid.Y.Length - 1)
            .Select(_ => Enumerable.Repeat("", grid.X.Length - 1).ToArray()).ToArray();
        foreach (var cell in cells)
        {
            (cell.Column, cell.Row) = grid.Locate(cell.Bounds);
            if (cell.Column < 0 || cell.Row < 0) return null;
            RectangleF clip = grid.Cell(cell.Column, cell.Row);
            clip.Inflate(2, 2);
            if (!clip.Contains(cell.Bounds)) return null;
        }
        foreach (var group in cells.GroupBy(cell => (cell.Row, cell.Column)))
        {
            var parts = group.OrderBy(cell => cell.Middle).ThenBy(cell => cell.Bounds.Left).ToList();
            if (parts.Count > 256) return null;
            var text = new StringBuilder();
            while (parts.Count > 0)
            {
                var anchor = parts[0];
                var row = parts.Where(part => part == anchor || ShareTableRow(anchor, part))
                    .OrderBy(part => part.Bounds.Left).ToArray();
                OcrTableCell? previous = null;
                foreach (var part in row)
                {
                    if (text.Length > 0 && (previous == null ||
                        !global::SnipStudio.RecognizedTextRecovery.CanJoinAdjacentRuns(previous.Text, previous.Bounds, part.Bounds)))
                        text.Append(' ');
                    text.Append(part.Text);
                    parts.Remove(part);
                    previous = part;
                }
            }
            result[group.Key.Row][group.Key.Column] = text.ToString();
        }
        return result.Count(row => row.Count(value => value.Length > 0) >= 2) >= 2
            ? new OcrTableSnapshot(result) : null;
    }

    private static bool SupportsEmptyBodyColumns(string[] header, int[] columnSupport, int[] rowSupport)
    {
        if (rowSupport.Skip(1).Count(count => count > 1) < 2) return false;

        // A label between two established headers can name a column whose
        // body contains only icons or blanks. Keep that label and empty cells.
        int[] established = Enumerable.Range(0, header.Length)
            .Where(column => header[column] is not null && columnSupport[column] >= 3).ToArray();
        if (established.Length < 2) return false;

        for (int column = 0; column < header.Length; column++)
        {
            if (columnSupport[column] < 2 &&
                (header[column] is null || column <= established[0] || column >= established[^1]))
                return false;
        }
        return true;
    }

    private static int AssignTableColumns(List<OcrTableCell> cells, int rowCount)
    {
        var ordered = cells.OrderBy(cell => cell.Bounds.Left).ToArray();
        var previousOnRow = new OcrTableCell?[rowCount];
        int columnCount = 0;
        float edge = float.NegativeInfinity;
        for (int index = 0; index < ordered.Length; index++)
        {
            OcrTableCell cell = ordered[index];
            float gap = cell.Bounds.Left - edge;
            if (gap > StandardTableGutter ||
                (gap >= 1 && HasSupportedNarrowGutter(ordered, index, columnCount - 1, previousOnRow)))
            {
                columnCount++;
                edge = cell.Bounds.Right;
            }
            else edge = Math.Max(edge, cell.Bounds.Right);
            cell.Column = columnCount - 1;
            previousOnRow[cell.Row] = cell;
        }
        return columnCount;
    }

    // A short, left-aligned label and right-aligned numbers may share no
    // horizontal ink. Merge only complementary columns with repeated evidence.
    // A separate heading above the numbers always protects a blank column.
    private static int AlignNumericHeadings(List<OcrTableCell> cells, int rowCount, int columnCount)
    {
        static bool IsNumericValue(string text)
        {
            int space = text.IndexOf(' ');
            if (space >= 0)
            {
                if (text[(space+1)..] is not ("B" or "KB" or "MB" or "GB" or "TB" or
                    "KiB" or "MiB" or "GiB" or "TiB" or "bytes")) return false;
                text = text[..space];
            }
            return text.Any(char.IsAsciiDigit) &&
                text.All(ch => char.IsAsciiDigit(ch) || ch is '.' or ',' or '%' or '-' or '+');
        }

        // A wide list view may leave more than three character heights
        // between the final heading and the widest file size. Require
        // explicit storage units and a larger gutter on the left. An
        // empty intermediate column or an independent heading wins.
        static bool WithinHeading(OcrTableCell heading, OcrTableCell[] group, OcrTableCell[][] columns, int index)
        {
            float gap = group.Min(c => c.Bounds.Left) - heading.Bounds.Right;
            if (gap <= 3 * heading.Bounds.Height) return true;
            if (index != columns.Length - 1 || index < 3 || gap > 8 * heading.Bounds.Height ||
                !group.All(c => c.Text.Contains(' '))) return false;
            var preceding = columns[index - 2];
            return preceding.Any(c => c.Row == 0) && preceding.Length >= 3 &&
                heading.Bounds.Left - preceding.Max(c => c.Bounds.Right) > gap;
        }

        if (rowCount < 4 || columnCount is < 3 or > 64) return columnCount;
        var columns = cells.GroupBy(c => c.Column).OrderBy(g => g.Key).Select(g => g.ToArray()).ToArray();
        if (!columns.Any(group => group.Length >= 3 && group.Any(c => c.Row == 0))) return columnCount;
        int next = 0;
        for (int i = 0; i < columns.Length; i++)
        {
            var group = columns[i];
            if (i > 0 && columns[i - 1] is [{ Row: 0 } heading] &&
                heading.Text.Any(char.IsLetter) && group.Length >= 3 && group.Length * 2 >= rowCount - 1 &&
                group.All(c => c.Row > 0 && IsNumericValue(c.Text)) &&
                group.Select(c => c.Row).Distinct().Count() == group.Length &&
                group.Max(c => c.Bounds.Right) - group.Min(c => c.Bounds.Right) <= 3 &&
                WithinHeading(heading, group, columns, i))
                next--;
            foreach (var cell in group) cell.Column = next;
            next++;
        }
        return next;
    }

    private static bool HasSupportedNarrowGutter(OcrTableCell[] ordered, int start, int leftColumn,
        OcrTableCell?[] previousOnRow)
    {
        // One long filename can nearly fill a fixed column. Use the normal
        // clearances from at least two other rows to confirm its narrow gap.
        float rightStart = ordered[start].Bounds.Left;
        var seenRows = new HashSet<int>();
        int supportedRows = 0;
        for (int index = start; index < ordered.Length; index++)
        {
            OcrTableCell right = ordered[index];
            if (right.Bounds.Left - rightStart > StandardTableGutter) break;
            if (!seenRows.Add(right.Row) || previousOnRow[right.Row] is not { } left || left.Column != leftColumn) continue;
            if (global::SnipStudio.RecognizedTextRecovery.CanJoinAdjacentRuns(left.Text, left.Bounds, right.Bounds))
                return false;
            if (right.Bounds.Left - left.Bounds.Right > StandardTableGutter) supportedRows++;
        }
        return supportedRows >= 2;
    }

    private static bool ShareTableRow(OcrTableCell anchor, OcrTableCell other)
    {
        float shorter = Math.Min(anchor.Bounds.Height, other.Bounds.Height);
        float overlap = Math.Min(anchor.Bounds.Bottom, other.Bounds.Bottom) - Math.Max(anchor.Bounds.Top, other.Bounds.Top);
        return overlap >= shorter * .5f && Math.Abs(anchor.Middle - other.Middle) <= Math.Max(anchor.Bounds.Height, other.Bounds.Height) * .5f;
    }

    private static bool TryAddTableCells(global::SnipStudio.TextLineRegion line, int lineIndex,
        OcrSelectionSnapshot? selection, List<OcrTableCell> cells, global::SnipStudio.OcrGridRecovery.Grid? grid)
    {
        int cursor = 0, cellStart = -1, cellEnd = 0;
        RectangleF cellBounds = RectangleF.Empty, previous = RectangleF.Empty;
        for (int index = 0; index < line.Words.Count; index++)
        {
            var word = line.Words[index];
            if (string.IsNullOrWhiteSpace(word.Text) || !ValidOcrBounds(word.Bounds)) return false;
            int start = line.Text.IndexOf(word.Text, cursor, StringComparison.Ordinal);
            if (start < 0) return false;
            int priorEnd = cursor;
            cursor = start + word.Text.Length;
            if (selection != null && !selection.IncludesWord(lineIndex, index))
            {
                FinishCell();
                continue;
            }
            if (cellStart < 0)
            {
                cellStart = index == 0 ? 0 : start;
            }
            else if (((grid != null && grid.Locate(previous) != grid.Locate(word.Bounds)) ||
                word.Bounds.Left - previous.Right >= Math.Max(12, Math.Min(previous.Height, word.Bounds.Height) * 1.8f))
                && line.Text.AsSpan(priorEnd, start - priorEnd).Trim().IsEmpty)
            {
                FinishCell();
                cellStart = start;
            }
            cellEnd = index == line.Words.Count - 1 ? line.Text.Length : cursor;
            cellBounds = cellBounds.IsEmpty ? word.Bounds : RectangleF.Union(cellBounds, word.Bounds);
            previous = word.Bounds;
        }
        FinishCell();
        return cursor != 0;

        void FinishCell()
        {
            if (cellStart < 0) return;
            cells.Add(new OcrTableCell(line.Text[cellStart..cellEnd], cellBounds));
            cellStart = -1;
            cellBounds = RectangleF.Empty;
        }
    }
}
