#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // Windows can report the inner face of an information icon as a word.
    // Re-measure the complete ink on a uniform surface before comparing
    // installed icons. For radio buttons require complementary states of
    // the same size on the same baseline, with a label beside each.
    internal static void ProtectFormChoices(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        var lines = result.Lines;
        if (result.IsCodeLayout || result.DetectedGrid != null || lines.Count is < 2 or > 80 ||
            Math.Abs(result.TextAngle ?? 0) > 1 || result.ProtectedGraphics.Count > 400) return;
        ProtectDrawnClose(result, source, token);
        var buttons = new List<(TextLineRegion Line, Rectangle Mark, int Accent)>();
        int probes = 0;
        foreach (var line in lines)
        {
            token.ThrowIfCancellationRequested();
            // OCR sometimes folds an unchecked box into the first word and
            // leaves a leading space only in the line. Separate the graphic
            // only behind a clean gutter and a verified flat control.
            if (line.Text.StartsWith(' ') && line.ExcludedGraphicBounds.IsEmpty &&
                (line.RecognitionClipBounds.IsEmpty || line.RecognitionClipBounds == new RectangleF(PointF.Empty, source.Size)) &&
                line.Words.Count is > 0 and <= 80 && line.Words.All(w => w.Footprint == null) &&
                line.Text.TrimStart() == string.Join(" ", line.Words.Select(w => w.Text)) &&
                FindInsetChoice(source, line.Words[0].Bounds) is { } inset && Safe(line, inset.Mark))
            {
                Protect(line, inset.Mark, false);
                line.Words[0].Bounds = inset.Caption;
                line.Bounds = line.Words.Select(w => w.Bounds).Aggregate(RectangleF.Union);
                line.Text = line.Text.TrimStart();
                result.Text = string.Join(Environment.NewLine, lines.Select(l => l.Text));
                continue;
            }
            if (!Eligible(line) || line.Words.Count < 2) continue;
            var first = line.Words[0];
            var b = first.Bounds;
            if (first.Text.Length is < 1 or > 2 || first.Text.Any(char.IsDigit) ||
                !line.Text.StartsWith(first.Text + " ", StringComparison.Ordinal) ||
                b.Width is < 8 or > 54 || Math.Abs(b.Width - b.Height) > 2 ||
                line.Words[1].Bounds.Left - b.Right is < 3 or > 40) continue;
            if ((first.Text == "•" || first.Text.Any(char.IsPunctuation)) &&
                RepeatedChecklistMark(result, source, line, token) is { } check &&
                Safe(line, check) && line.Words.Skip(1).All(w => w.Bounds.Left >= check.Right + 2))
            {
                Protect(line, check, true);
                continue;
            }
            int margin = b.Width > 20 ? 6 : 2;
            var crop = Rectangle.Inflate(Rectangle.Round(b), margin, margin);
            if (ChoiceInk(source, crop) is not { } mark || !Safe(line, mark) ||
                line.Words.Skip(1).Any(w => w.Bounds.Left < mark.Right + 2)) continue;
            if (mark.Width >= 20 && ++probes <= 6 && IsSystemDialogIcon(source, mark))
                Protect(line, mark, true);
            else if (RadioAccent(source, mark) is { } accent)
                buttons.Add((line, mark, accent));
        }
        foreach (var selected in buttons.Where(b => b.Accent != 0))
        {
            var peers = buttons.Where(b => b.Mark.Size == selected.Mark.Size &&
                Math.Abs(b.Mark.Y - selected.Mark.Y) <= 1).ToArray();
            if (peers.Length < 2 || peers.Count(b => b.Accent != 0) != 1 ||
                peers.Any(a => peers.Any(b => a.Line != b.Line && a.Line.Bounds.IntersectsWith(b.Line.Bounds)))) continue;
            foreach (var peer in peers) Protect(peer.Line, peer.Mark, true);

            // A checked box may never have reached OCR. Keep that graphic
            // outside later mask expansion as well, without removing text.
            int side = selected.Mark.Width;
            foreach (var line in lines.Where(Eligible))
            {
                token.ThrowIfCancellationRequested();
                int right = (int)line.Bounds.Left - 1, y = (int)(line.Bounds.Top + line.Bounds.Height / 2);
                var crop = Rectangle.FromLTRB(right - side * 2, y - side, right, y + side);
                if (ChoiceInk(source, crop) is not { } mark || mark.Size != selected.Mark.Size ||
                    !Safe(line, mark) || !HasCheckMark(source, mark, selected.Accent)) continue;
                Protect(line, mark, false);
            }
            break;
        }

        static bool Eligible(TextLineRegion line) => line.ExcludedGraphicBounds.IsEmpty &&
            line.RecognitionClipBounds.IsEmpty && line.Words.Count is > 0 and <= 80 &&
            line.Words.All(w => w.Footprint == null);
        bool Safe(TextLineRegion owner, Rectangle mark) =>
            !lines.Any(l => l != owner && l.Bounds.IntersectsWith(mark)) &&
            !result.ProtectedGraphics.Any(g => g.IntersectsWith(mark));
        void Protect(TextLineRegion owner, Rectangle mark, bool remove)
        {
            owner.ExcludedGraphicBounds = mark;
            result.ProtectedGraphics.Add(mark);
            if (!remove) return;
            owner.Text = owner.Text[owner.Words[0].Text.Length..].TrimStart();
            owner.Words.RemoveAt(0);
            owner.Bounds = owner.Words.Select(w => w.Bounds).Aggregate(RectangleF.Union);
            result.Text = string.Join(Environment.NewLine, lines.Select(l => l.Text));
        }
    }

    private static (Rectangle Mark, RectangleF Caption)? FindInsetChoice(Bitmap source, RectangleF first)
    {
        if (first.Height is < 8 or > 28 || first.Width < first.Height * 1.6) return null;
        var crop = Rectangle.Inflate(Rectangle.Round(first), 2, 3);
        crop.Width = Math.Min(crop.Width, 40);
        if (!new Rectangle(Point.Empty, source.Size).Contains(crop)) return null;
        var bytes = TextRecognition.ReadPixels(source, crop);
        int paper = BitConverter.ToInt32(bytes, 0);
        bool Blank(int x)
        {
            for (int y = 0; y < crop.Height; y++)
                if (BitConverter.ToInt32(bytes, 4 * (y * crop.Width + x)) != paper) return false;
            return true;
        }
        int col = 0;
        while (col < crop.Width && Blank(col)) col++;
        if (col is < 1 or > 4) return null;
        while (col < crop.Width && !Blank(col)) col++;
        int end = col;
        while (col < crop.Width && Blank(col)) col++;
        if (col == crop.Width || col - end < 3 || first.Right - crop.Left - col < 3) return null;
        crop.Width = end + 1;
        if (ChoiceInk(source, crop) is not { } mark || mark.Width is < 10 or > 24 ||
            !IsFlatControl(source, mark)) return null;
        return (mark, RectangleF.FromLTRB(crop.Left + col, first.Top, first.Right, first.Bottom));
    }

    // A selected caption can start immediately beside the checkbox. The
    // provider may report its inset as a bullet or its outline as punctuation.
    // Locate the full square
    // in the same gutter as two independently protected neighboring controls.
    private static Rectangle? RepeatedChecklistMark(TextRecognitionResult result, Bitmap source,
        TextLineRegion line, CancellationToken token)
    {
        var bullet = line.Words[0].Bounds;
        if (result.ProtectedGraphics.Count < 2 || !line.Bounds.Contains(bullet) ||
            !line.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).SequenceEqual(line.Words.Select(w => w.Text)))
            return null;
        int probes = 0;
        Rectangle previous = Rectangle.Empty;
        foreach (var peer in result.Lines)
        {
            var clip = peer.ExcludedGraphicBounds;
            if (clip.Width is < 11 or > 26 || Math.Abs(clip.Height - clip.Width) > 2 ||
                !peer.RecognitionClipBounds.IsEmpty || !result.ProtectedGraphics.Contains(clip) ||
                Math.Abs(peer.Bounds.Left - line.Words[1].Bounds.Left) > 2 ||
                Math.Abs(peer.Bounds.Top + peer.Bounds.Height / 2 - clip.Top - clip.Height / 2) > 3 ||
                Math.Abs(clip.Left + clip.Width / 2 - bullet.Left - bullet.Width / 2) > 2 ||
                peer.Bounds.Left < clip.Right + 2) continue;
            token.ThrowIfCancellationRequested();
            if (++probes > 12) break;
            var gutter = Rectangle.Inflate(Rectangle.Round(clip), 0, 2);
            if (ChoiceInk(source, gutter) is not { } sample || sample.Width is < 10 or > 24 ||
                previous.IntersectsWith(sample)) continue;
            gutter.Y = (int)Math.Round(bullet.Top + (bullet.Height - gutter.Height) / 2);
            if (ChoiceInk(source, gutter) is not { } mark || mark.X != sample.X || mark.Size != sample.Size ||
                !CoversControl(source, mark, bullet) || !IsFlatControl(source, mark) ||
                source.GetPixel(mark.Left, mark.Top + mark.Height / 2) ==
                    source.GetPixel(mark.Left + mark.Width / 2, mark.Top + mark.Height / 2)) continue;
            var area = Rectangle.Inflate(mark, 1, 1);
            if (!TextRecognition.ReadPixels(source, area).AsSpan().SequenceEqual(
                    TextRecognition.ReadPixels(source, Rectangle.Inflate(sample, 1, 1)))) continue;
            if (!previous.IsEmpty) return area;
            previous = sample;
        }
        return null;
    }

    // OCR can include the left list border and surrounding padding in its
    // word box. Reject any extra ink except a solid edge at the image boundary.
    private static bool CoversControl(Bitmap source, Rectangle mark, RectangleF word)
    {
        if (((RectangleF)mark).Contains(word)) return true;
        var outer = Rectangle.FromLTRB((int)Math.Floor(word.Left), (int)Math.Floor(word.Top),
            (int)Math.Ceiling(word.Right), (int)Math.Ceiling(word.Bottom));
        if (!Rectangle.Inflate(mark, 3, 3).Contains(outer) ||
            !new Rectangle(Point.Empty, source.Size).Contains(outer) ||
            !Rectangle.Inflate(outer, 1, 1).Contains(mark)) return false;
        int paper = source.GetPixel(mark.Left - 1, mark.Top - 1).ToArgb();
        int border = source.GetPixel(0, outer.Top).ToArgb();
        for (int y = outer.Top; y < outer.Bottom; y++)
        for (int x = outer.Left; x < outer.Right; x++)
            if (!mark.Contains(x, y) && source.GetPixel(x, y).ToArgb() != (x == 0 ? border : paper))
                return false;
        return true;
    }

    private static Rectangle? ChoiceInk(Bitmap source, Rectangle box)
    {
        if (!new Rectangle(Point.Empty, source.Size).Contains(box)) return null;
        var bytes = TextRecognition.ReadPixels(source, box);
        int paper = BitConverter.ToInt32(bytes, 0);
        int left = box.Width, right = -1, top = box.Height, bottom = -1;
        for (int y = 0; y < box.Height; y++)
        for (int x = 0; x < box.Width; x++)
        {
            int offset = 4 * (y * box.Width + x);
            if (bytes[offset + 3] != 255) return null;
            if (BitConverter.ToInt32(bytes, offset) == paper) continue;
            left = Math.Min(left, x); right = Math.Max(right, x);
            top = Math.Min(top, y); bottom = Math.Max(bottom, y);
        }
        if (left == 0 || top == 0 || right >= box.Width - 1 || bottom >= box.Height - 1 ||
            right - left < 8 || right - left != bottom - top) return null;
        return Rectangle.FromLTRB(box.Left + left, box.Top + top, box.Left + right + 1, box.Top + bottom + 1);
    }

    // A real O normally exposes the surrounding paper through its centre.
    // The unselected button has a flat, distinct inset and a thin rim.
    // Its selected peer has a small inset surrounded by a broad accent ring.
    private static int? RadioAccent(Bitmap image, Rectangle mark)
    {
        int n = mark.Width;
        if (n is < 10 or > 24) return null;
        var bytes = TextRecognition.ReadPixels(image, mark);
        int At(int x, int y) => BitConverter.ToInt32(bytes, 4 * (y * n + x));
        int paper = At(0,0), inset = At(n/2,n/2), rim = At(n/2,0);
        var edge = Color.FromArgb(rim);
        int saturation = Math.Max(edge.R, Math.Max(edge.G, edge.B)) - Math.Min(edge.R, Math.Min(edge.G, edge.B));
        bool selected = saturation >= 65;
        if (paper == inset || paper == rim || Math.Abs(Color.FromArgb(inset).G - edge.G) < 55 ||
            At(n/2,n-1) != rim || At(0,n/2) != rim || At(n-1,n/2) != rim) return null;
        double r = n / 2.0, c = r - .5;
        for (int y = 0; y < n; y++)
        for (int x = 0; x < n; x++)
        {
            double d = Math.Sqrt((x-c)*(x-c) + (y-c)*(y-c));
            int pixel = At(x,y);
            if (d > r + .65 && pixel != paper || d < r - .65 && pixel == paper ||
                d <= r * (selected ? .22 : .68) && pixel != inset ||
                selected && d >= r * .57 && d <= r * .80 && pixel != rim) return null;
        }
        return selected ? rim : 0;
    }

    private static bool HasCheckMark(Bitmap source, Rectangle mark, int accent)
    {
        var bytes = TextRecognition.ReadPixels(source, mark);
        int n = mark.Width, solid = 0, middle = 0;
        for (int y = 0; y < n; y++)
        for (int x = 0; x < n; x++)
        {
            if (BitConverter.ToInt32(bytes, 4 * (y * n + x)) == accent) { solid++; continue; }
            if (x >= n/5 && y >= n/5 && x < n - n/5 && y < n - n/5) middle++;
            else if (x >= n/4 && x < n - n/4 || y >= n/4 && y < n - n/4) return false;
        }
        return solid >= n * n * .70 && middle >= n/2;
    }

    // Multi-column form providers may finish a whole column before its
    // neighbour. Require protected choices sharing a row, another control,
    // aligned fields and a detached action row before changing that order.
    internal static bool TryOrderChoiceForm(TextRecognitionResult result, int[] order)
    {
        var lines = result.Lines;
        if (result.IsCodeLayout || result.DetectedGrid != null || lines.Count is < 8 or > 80 ||
            order.Length != lines.Count || result.ProtectedGraphics.Count < 3) return false;
        bool Choice(int i)
        {
            var b = lines[i].Bounds;
            var mark = lines[i].ExcludedGraphicBounds;
            return mark.Width is >= 10 and <= 24 && mark.Height == mark.Width &&
                result.ProtectedGraphics.Contains(mark) && b.Left - mark.Right is >= 2 and <= 15 &&
                Math.Abs(mark.Top + mark.Height/2 - b.Top - b.Height/2) <= 4;
        }
        var rows = new List<int[]>();
        float height = lines.Select(l => l.Bounds.Height).Order().ElementAt(lines.Count / 2);
        float bottom = 0;
        for (int start = 0; start < order.Length;)
        {
            var anchor = lines[order[start]].Bounds;
            int end = start + 1;
            while (end < order.Length)
            {
                var other = lines[order[end]].Bounds;
                if (Math.Min(anchor.Bottom, other.Bottom) - Math.Max(anchor.Top, other.Top) <
                    Math.Min(anchor.Height, other.Height) / 2) break;
                end++;
            }
            var row = order[start..end].OrderBy(i => lines[i].Bounds.Left).ToArray();
            if (row.Length > 5 || row.Any(i => lines[i].Bounds.Top < bottom) ||
                row.Zip(row.Skip(1)).Any(p => lines[p.Second].Bounds.Left - lines[p.First].Bounds.Right < height))
                return false;
            rows.Add(row);
            bottom = row.Max(i => lines[i].Bounds.Bottom);
            start = end;
        }
        if (rows.Count < 5 || rows[^1].Length is < 2 or > 3 ||
            rows[^1].TakeLast(2).Any(i => lines[i].Bounds.Width > 12 * height) ||
            rows[^1].Min(i => lines[i].Bounds.Top) - rows[^2].Max(i => lines[i].Bounds.Bottom) < height ||
            rows.Count(row => row.Any(Choice)) < 2 || !rows.Any(row => row.Count(Choice) >= 2)) return false;
        if (!rows.Zip(rows.Skip(1)).Any(p => p.First.Length >= 2 && p.Second.Length >= 2 &&
            p.First.Zip(p.Second).Take(2).All(pair =>
                Math.Abs(lines[pair.First].Bounds.Left - lines[pair.Second].Bounds.Left) < height))) return false;
        rows.SelectMany(row => row).ToArray().CopyTo(order, 0);
        return true;
    }
}
