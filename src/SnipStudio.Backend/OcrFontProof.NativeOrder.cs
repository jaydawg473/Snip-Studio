#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // The provider can read a column at a time even when every individual
    // label was correct. Require physical evidence before interleaving them.
    internal static void OrderNativeControls(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        var lines = result.Lines;
        if (!result.Available || result.IsCodeLayout || result.DetectedGrid != null ||
            !(Math.Abs(result.TextAngle ?? 0) <= 1) || lines.Count is < 8 or > 256 ||
            (long)source.Width * source.Height > 4_000_000 ||
            !lines.Zip(lines.Skip(1)).Any(pair => pair.First.Bounds.Top > pair.Second.Bounds.Bottom))
            return;
        token.ThrowIfCancellationRequested();
        var frame = new RectangleF(0, 0, source.Width, source.Height);
        if (lines.Any(l => !frame.Contains(l.Bounds) || l.Bounds.Height is < 6 or > 56 ||
            l.Bounds.Width < 1 || l.Words.Count == 0 ||
            l.Words.Any(word => word.Footprint != null))) return;

        static float Center(TextLineRegion line) => line.Bounds.Top + line.Bounds.Height / 2;
        var sorted = lines.OrderBy(Center).ToArray();
        var rows = new List<TextLineRegion[]>();
        float bottom = 0;
        for (int start = 0; start < sorted.Length;)
        {
            var anchor = sorted[start];
            int end = start + 1;
            while (end < sorted.Length && Center(sorted[end]) - Center(anchor) <=
                .45 * Math.Min(anchor.Bounds.Height, sorted[end].Bounds.Height)) end++;
            var row = sorted[start..end].OrderBy(l => l.Bounds.Left).ToArray();
            if (row.Length > 16 || row.Any(l => l.Bounds.Top < bottom) ||
                row.Zip(row.Skip(1)).Any(pair => pair.First.Bounds.Right + 2 > pair.Second.Bounds.Left)) return;
            rows.Add(row);
            bottom = row.Max(l => l.Bounds.Bottom);
            start = end;
        }
        if (rows.Count is < 4 or > 64) return;
        if (OrderDetailsIcons(result, source, rows, token)) return;
        if (lines.Any(l => !l.RecognitionClipBounds.IsEmpty)) return;
        bool grid = rows[0].Length >= 3 && rows.All(row => row.Length >= 2 && row.Length <= rows[0].Length) &&
            result.ProtectedGraphics.Count == 0 && lines.All(l => l.ExcludedGraphicBounds.IsEmpty);
        bool form = rows.Count <= 24 && rows[0].Length is >= 2 and <= 8 && rows[^1].Length is >= 2 and <= 6 &&
            rows[1].Length == 2 && rows.Skip(1).SkipLast(1).All(row => row.Length is 1 or 2 or 4);
        if (!grid && !form) return;
        var pixels = TextRecognition.ReadPixels(source);
        int At(int x, int y) => BitConverter.ToInt32(pixels, 4 * (y * source.Width + x));
        var clips = new List<(TextLineRegion Line, Rectangle Area)>();

        if (!(grid && (RuledTable() || ListHeader()) || form && FieldPanel())) return;
        token.ThrowIfCancellationRequested();
        foreach (var clip in clips) clip.Line.RecognitionClipBounds = clip.Area;
        // Retain the same objects, bounds, protected controls and word data.
        lines.Clear();
        foreach (var row in rows) lines.AddRange(row);
        result.Text = string.Join(Environment.NewLine, lines.Select(l => l.Text));

        bool RuledTable()
        {
            int left = (int)lines.Min(l => l.Bounds.Left);
            int right = (int)lines.Max(l => l.Bounds.Right);
            int firstRule = -1, headerColor = 0, bodyColor = 0;
            // Column and row rules may change color below the heading.
            for (int i = 1; i < rows.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                int start = (int)Math.Ceiling(rows[i - 1].Max(l => l.Bounds.Bottom));
                int end = (int)rows[i].Min(l => l.Bounds.Top);
                bool found = false;
                for (int y = start; y < end; y++)
                {
                    int color = At(left, y);
                    if (color == At(left, y - 1) || color == At(left, y + 1)) continue;
                    int x = left + 1;
                    while (x < right && At(x, y) == color) x++;
                    if (x < right) continue;
                    if (found || i > 2 && color != bodyColor) return false;
                    if (i == 1) { firstRule = y; headerColor = color; }
                    else bodyColor = color;
                    found = true;
                }
                if (!found) return false;
            }

            int top = (int)Center(rows[0][0]), last = (int)Center(rows[^1][0]);
            var dividers = new List<int>();
            for (int x = left + 1; x < right - 1; x++)
            {
                if (At(x, top) != headerColor || At(x, last) != bodyColor) continue;
                int y = top;
                while (y <= last && At(x, y) == (y <= firstRule ? headerColor : bodyColor)) y++;
                if (y > last) dividers.Add(x);
            }
            if (dividers.Count != rows[0].Length - 1) return false;
            foreach (var row in rows)
            {
                int previous = -1;
                foreach (var item in row)
                {
                    int column = dividers.Count(x => x < item.Bounds.Left);
                    if (column <= previous || column < dividers.Count && item.Bounds.Right > dividers[column])
                        return false;
                    previous = column;
                }
            }
            return true;
        }

        // Native details lists often show dividers only inside the column
        // headings. Keep gaps: map each cell to its own heading, not to
        // its ordinal among the occupied cells on that row.
        bool ListHeader()
        {
            var headings = rows[0];
            if (rows.Count < 5 || headings.Any(l => !l.Text.Any(char.IsLetter))) return false;
            int top = (int)headings.Min(l => l.Bounds.Top) - 1;
            int end = (int)Math.Ceiling(headings.Max(l => l.Bounds.Bottom));
            int body = (int)Center(rows[1][0]);
            if (top < 0 || end >= body) return false;
            int? rule = null;
            var dividers = new List<int>();
            for (int i = 1; i < headings.Length; i++)
            {
                var b = headings[i].Bounds;
                int x = (int)b.Left - 2;
                for (; x > Math.Max(headings[i - 1].Bounds.Right, b.Left - 2 * b.Height); x--)
                {
                    int ink = At(x, top);
                    if (ink == At(x - 1, top) || ink == At(x + 1, top) ||
                        At(x, body) != At(x - 1, body) || At(x, body) != At(x + 1, body)) continue;
                    int y = top + 1;
                    while (y <= end && At(x, y) == ink) y++;
                    if (y <= end || rule.HasValue && rule.Value != ink) continue;
                    rule = ink;
                    dividers.Add(x);
                    break;
                }
                if (dividers.Count != i) return false;
            }
            float pitch = (rows[^1][0].Bounds.Top - rows[1][0].Bounds.Top) / (rows.Count - 2);
            var counts = new int[headings.Length];
            for (int r = 1; r < rows.Count; r++)
            {
                var row = rows[r];
                if (Math.Abs(row[0].Bounds.Top - rows[1][0].Bounds.Top - pitch * (r - 1)) > pitch * .2) return false;
                int previous = -1;
                foreach (var item in row)
                {
                    int col = dividers.Count(x => x < item.Bounds.Left);
                    if (col <= previous || col < dividers.Count && item.Bounds.Right > dividers[col] ||
                        Math.Abs(item.Bounds.Left - headings[col].Bounds.Left) > 3) return false;
                    previous = col;
                    counts[col]++;
                }
            }
            if (counts.Any(n => n == 0) || counts.Count(n => n == rows.Count - 1) < 2) return false;
            LimitListBands(dividers);
            return true;
        }

        // Selection highlights can end inside the normal two-pixel mask
        // padding. Keep that padding off the neighboring row and reserve a
        // matching sample pixel for the editor's strict background check.
        void LimitListBands(List<int> dividers)
        {
            int[] edges = new int[rows.Count];
            int x0 = (int)lines.Min(l => l.Bounds.Left);
            int x1 = (int)Math.Ceiling(lines.Max(l => l.Bounds.Right));
            int probe = dividers[0];
            for (int r = 2; r < rows.Count; r++)
            {
                token.ThrowIfCancellationRequested();
                int start = (int)Math.Ceiling(rows[r - 1].Max(l => l.Bounds.Bottom));
                int end = (int)rows[r].Min(l => l.Bounds.Top);
                for (int y = start; y <= end; y++)
                {
                    int above = At(probe, y - 1), below = At(probe, y);
                    if (above == below || above >>> 24 != 255 || below >>> 24 != 255) continue;
                    int x = x0;
                    while (x < x1 && At(x, y - 1) == above && At(x, y) == below) x++;
                    if (x < x1) continue;
                    if (edges[r] != 0) { edges[r] = 0; break; }
                    edges[r] = y;
                }
            }
            for (int r = 1; r < rows.Count; r++)
            {
                int top = edges[r], bottom = r + 1 < rows.Count ? edges[r + 1] : 0;
                if (top == 0 && bottom == 0) continue;
                if (bottom == 0) bottom = source.Height;
                else if (top != 0) { top++; bottom--; }
                foreach (var item in rows[r])
                {
                    int col = dividers.Count(x => x < item.Bounds.Left);
                    int left = col == 0 ? 0 : dividers[col - 1] + 1;
                    int right = col == dividers.Count ? source.Width : dividers[col];
                    var area = Rectangle.FromLTRB(left, top, right, bottom);
                    if (((RectangleF)area).Contains(item.Bounds)) clips.Add((item, area));
                }
            }
        }

        bool FieldPanel()
        {
            var actions = rows[^1];
            float h = actions.Max(l => l.Bounds.Height);
            if (bottom < source.Height - 4 * h || actions.Min(l => l.Bounds.Top) <
                rows[^2].Max(l => l.Bounds.Bottom) + h ||
                actions.Any(l => l.Text.Length > 32 || l.Words.Count > 5)) return false;
            if (rows.Skip(1).SkipLast(1).Any(row => row.Length != 2)) return PairedInputs();
            // A form needs repeated framed values next to aligned labels.
            // Any remaining option rows must have independently protected
            // controls. Bare aligned columns of prose aren't a dialog.
            int inputs = 0;
            Rectangle first = Rectangle.Empty;
            for (int i = 1; i < rows.Count - 1; i++)
            {
                token.ThrowIfCancellationRequested();
                var pair = rows[i];
                if (pair.Any(HasChoice)) continue;
                var box = InputFrame(pair[1].Bounds);
                if (box.IsEmpty || pair[0].Bounds.Right >= box.Left) return false;
                if (inputs == 0) first = box;
                else if (first.Left != box.Left || first.Size != box.Size ||
                    Math.Abs(rows[1][0].Bounds.Left - pair[0].Bounds.Left) > h / 2) return false;
                inputs++;
            }
            return inputs >= 2;
        }

        // A full-width input can be followed by a stack of two-up fields.
        // Reorder the prefix only if both columns align with framed inputs
        // and the remaining multiline description and actions stay in order.
        bool PairedInputs()
        {
            if (rows.Count < 5 || rows[0].Length != 2 || rows[2].Length != 4) return false;
            var first = InputFrame(rows[1][1].Bounds);
            if (first.IsEmpty || rows[1][0].Bounds.Right >= first.Left) return false;
            int i = 2;
            for (; i < rows.Count - 1 && rows[i].Length == 4; i++)
            {
                var row = rows[i];
                var a = InputFrame(row[1].Bounds);
                var b = InputFrame(row[3].Bounds, rounded: true);
                if (a.IsEmpty || b.IsEmpty || a.Left != first.Left || b.Right != first.Right ||
                    a.Top != b.Top || a.Height != first.Height || b.Height != first.Height ||
                    row[0].Bounds.Right >= a.Left || row[2].Bounds.Left <= a.Right || row[2].Bounds.Right >= b.Left ||
                    Math.Abs(row[0].Bounds.Left - rows[1][0].Bounds.Left) > 3 ||
                    Math.Abs(row[2].Bounds.Left - rows[2][2].Bounds.Left) > 3) return false;
            }
            if (i < 4) return false;
            if (i < rows.Count - 1 && rows[i].Length == 2)
            {
                var note = InputFrame(rows[i][1].Bounds, multiline: true);
                if (note.IsEmpty || note.Left != first.Left || note.Right != first.Right ||
                    rows[i][0].Bounds.Right >= note.Left) return false;
            }
            var tail = rows.Skip(i).SelectMany(row => row).ToArray();
            // The first label on the notes row can belong to the provider's
            // left column. Never rearrange the wrapped text itself.
            int skip = rows[i].Length == 2 && i < rows.Count - 1 ? 1 : 0;
            return lines.TakeLast(tail.Length - skip).SequenceEqual(tail.Skip(skip));
        }

        bool HasChoice(TextLineRegion label)
        {
            var mark = label.ExcludedGraphicBounds;
            return mark.Width is >= 9 and <= 36 && mark.Height == mark.Width &&
                result.ProtectedGraphics.Contains(mark) && label.Bounds.Left - mark.Right is >= 1 and <= 16 &&
                Math.Abs(mark.Top + mark.Height / 2 - Center(label)) <= mark.Height / 3;
        }

        Rectangle InputFrame(RectangleF value, bool rounded = false, bool multiline = false)
        {
            int cy = (int)(value.Top + value.Height / 2);
            for (int x = (int)value.Left - 1; x >= Math.Max(1, value.Left - value.Height); x--)
            {
                int color = At(x, cy);
                if (color == At(x - 1, cy) || color == At(x + 1, cy)) continue;
                int t = cy, b = cy;
                while (t > 0 && At(x, t - 1) == color) t--;
                while (b + 1 < source.Height && At(x, b + 1) == color) b++;
                if (t >= value.Top || b <= value.Bottom || b - t > (multiline ? 16 : 3) * value.Height) continue;
                if (rounded && t >= 2 && b + 2 < source.Height && x + 2 < source.Width &&
                    At(x + 2, t - 2) == color && At(x + 2, b + 2) == color)
                {
                    // Rounded combo-box corners interrupt the outer two
                    // pixels. Check both full straight edges and the far side.
                    int end = x + 2;
                    while (end + 1 < source.Width && At(end + 1, t - 2) == color && At(end + 1, b + 2) == color) end++;
                    if (end + 2 < source.Width && end > value.Right && end - x >= 3 * (b - t) &&
                        Enumerable.Range(t, b - t + 1).All(y => At(end + 2, y) == color))
                        return Rectangle.FromLTRB(x, t - 2, end + 3, b + 3);
                }
                int r = x;
                while (r + 1 < source.Width && At(r + 1, t) == color && At(r + 1, b) == color) r++;
                if (r <= value.Right || r - x < 3 * (b - t)) continue;
                int y = t;
                while (y <= b && At(r, y) == color) y++;
                if (y > b) return Rectangle.FromLTRB(x, t, r + 1, b + 1);
            }
            return Rectangle.Empty;
        }
    }
}
