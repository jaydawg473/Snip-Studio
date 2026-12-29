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
            if (row.Length is < 2 or > 16 || row.Any(l => l.Bounds.Top < bottom) ||
                row.Zip(row.Skip(1)).Any(pair => pair.First.Bounds.Right + 2 > pair.Second.Bounds.Left)) return;
            rows.Add(row);
            bottom = row.Max(l => l.Bounds.Bottom);
            start = end;
        }
        if (rows.Count is < 4 or > 64) return;
        if (OrderDetailsIcons(result, source, rows, token)) return;
        if (lines.Any(l => !l.RecognitionClipBounds.IsEmpty)) return;
        bool grid = rows[0].Length >= 3 && rows.All(row => row.Length <= rows[0].Length) &&
            result.ProtectedGraphics.Count == 0 && lines.All(l => l.ExcludedGraphicBounds.IsEmpty);
        bool form = rows.Count <= 24 && rows[0].Length <= 8 && rows[^1].Length <= 6 &&
            rows.Skip(1).SkipLast(1).All(row => row.Length == 2);
        if (!grid && !form) return;
        var pixels = TextRecognition.ReadPixels(source);
        int At(int x, int y) => BitConverter.ToInt32(pixels, 4 * (y * source.Width + x));

        if (!(grid && RuledTable() || form && FieldPanel())) return;
        token.ThrowIfCancellationRequested();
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

        bool FieldPanel()
        {
            var actions = rows[^1];
            float h = actions.Max(l => l.Bounds.Height);
            if (bottom < source.Height - 4 * h || actions.Min(l => l.Bounds.Top) <
                rows[^2].Max(l => l.Bounds.Bottom) + h ||
                actions.Any(l => l.Text.Length > 32 || l.Words.Count > 5)) return false;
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

        bool HasChoice(TextLineRegion label)
        {
            var mark = label.ExcludedGraphicBounds;
            return mark.Width is >= 9 and <= 36 && mark.Height == mark.Width &&
                result.ProtectedGraphics.Contains(mark) && label.Bounds.Left - mark.Right is >= 1 and <= 16 &&
                Math.Abs(mark.Top + mark.Height / 2 - Center(label)) <= mark.Height / 3;
        }

        Rectangle InputFrame(RectangleF value)
        {
            int cy = (int)(value.Top + value.Height / 2);
            for (int x = (int)value.Left - 1; x >= Math.Max(1, value.Left - value.Height); x--)
            {
                int color = At(x, cy);
                if (color == At(x - 1, cy) || color == At(x + 1, cy)) continue;
                int t = cy, b = cy;
                while (t > 0 && At(x, t - 1) == color) t--;
                while (b + 1 < source.Height && At(x, b + 1) == color) b++;
                if (t >= value.Top || b <= value.Bottom || b - t > 3 * value.Height) continue;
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
