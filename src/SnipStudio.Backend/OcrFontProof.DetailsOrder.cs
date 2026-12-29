#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // Selecting an item can recolor the whole icon, including its rim.
    // Use its silhouette and an independently read peer of the same kind.
    private static bool OrderDetailsIcons(TextRecognitionResult result, Bitmap source,
        List<TextLineRegion[]> rows, CancellationToken token)
    {
        int columns = rows[0].Length;
        if (columns < 3 || rows.Count < 5 || rows[0].Any(l => !l.Text.Any(char.IsLetter)) ||
            rows.Any(row => row.Length != columns && row.Length != columns + 1)) return false;
        var extra = rows.Where(row => row.Length > columns).ToArray();
        if (extra.Length is 0 or > 8 || result.ProtectedGraphics.Count + extra.Length > 512) return false;

        // Require a complete details list. A clip from a local cell reread
        // can be retained unchanged, but never cut across the cell's text.
        float left = rows[1][^columns].Bounds.Left;
        foreach (var row in rows.Skip(1))
        {
            for (int i = 0; i < columns; i++)
            {
                var cell = row[row.Length - columns + i];
                if (Math.Abs(cell.Bounds.Left - (i == 0 ? left : rows[0][i].Bounds.Left)) > 3 ||
                    !cell.RecognitionClipBounds.IsEmpty && !cell.RecognitionClipBounds.Contains(cell.Bounds))
                    return false;
            }
        }
        foreach (var row in extra)
        {
            token.ThrowIfCancellationRequested();
            var mark = row[0];
            var box = Rectangle.Round(mark.Bounds);
            var item = row[1];
            if (mark.Text.Length != 1 || !char.IsLetter(mark.Text[0]) || mark.Words.Count != 1 ||
                mark.Words[0].Text != mark.Text || !mark.RecognitionClipBounds.IsEmpty ||
                !mark.ExcludedGraphicBounds.IsEmpty || !item.ExcludedGraphicBounds.IsEmpty ||
                item.Text.Length < 3 || item.Bounds.Left - box.Right is < 2 or > 12 ||
                Math.Abs(box.Left - rows[0][0].Bounds.Left) > box.Width / 2 ||
                box.Width is < 10 or > 36 || box.Width != box.Height ||
                result.ProtectedGraphics.Any(b => b.IntersectsWith(box)) ||
                Disc(box) is not { } shape) return false;
            bool proven = false;
            foreach (var peer in rows.Skip(1).Where(r => r.Length == columns && r[0].Text == item.Text))
            {
                token.ThrowIfCancellationRequested();
                var b = peer[0].Bounds;
                var other = box;
                other.Offset(0, (int)Math.Round(b.Top - item.Bounds.Top));
                if (other.Right + 1 > b.Left || result.Lines.Any(l => l.Bounds.IntersectsWith(other)) ||
                    Disc(other) is not { } copy || !shape.SequenceEqual(copy)) continue;
                proven = true;
                break;
            }
            if (!proven) return false;
        }
        token.ThrowIfCancellationRequested();
        result.Lines.Clear();
        foreach (var row in rows)
        {
            if (row.Length > columns)
            {
                row[1].ExcludedGraphicBounds = row[0].Bounds;
                result.ProtectedGraphics.Add(row[0].Bounds);
            }
            result.Lines.AddRange(row.TakeLast(columns));
        }
        result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
        return true;

        // Require a filled, opaque, saturated round tile with clear corners
        // and a continuous rim. A letter, hollow ring or square won't do.
        int[]? Disc(Rectangle box)
        {
            if (!new Rectangle(Point.Empty, source.Size).Contains(box)) return null;
            byte[] bytes = TextRecognition.ReadPixels(source, box);
            int n = box.Width, paper = BitConverter.ToInt32(bytes), saturated = 0;
            var widths = new int[n];
            for (int y = 0; y < n; y++)
            {
                int start = n, end = -1;
                for (int x = 0; x < n; x++)
                {
                    int pos = 4 * (y * n + x);
                    if (bytes[pos + 3] != 255) return null;
                    if (BitConverter.ToInt32(bytes, pos) == paper) continue;
                    if (end >= 0 && x > end + 1) return null;
                    start = Math.Min(start, x);
                    end = x;
                    int b = bytes[pos], g = bytes[pos + 1], r = bytes[pos + 2];
                    if (Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)) >= 55) saturated++;
                }
                if (end < 0 || Math.Abs(start + end + 1 - n) > 1) return null;
                widths[y] = end - start + 1;
                double dy = y + .5 - n / 2d;
                if (Math.Abs(widths[y] - Math.Sqrt(n * n - 4 * dy * dy)) > 3) return null;
            }
            return widths[0] <= n * .65 && widths[^1] <= n * .65 &&
                widths[n / 2] == n && saturated >= n * n / 5 ? widths : null;
        }
    }
}
