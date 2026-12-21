#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // A standalone X is valid text. Require the whole window caption, including
    // a colored application icon and a drawn diagonal cross in the button area.
    private static void RecoverWindowCaption(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        int w = source.Width;
        if (result.DetectedGrid != null || result.Lines.Count < 3 || result.ProtectedGraphics.Count > 510 ||
            w is < 160 or > 8192 || source.Height < 80 || Math.Abs(result.TextAngle ?? 0) > 1 ||
            !result.Lines.Any(l => l.Text is "X" or "x" or "×" && l.Bounds.Top < 48 && l.Bounds.Right > w - 80)) return;

        token.ThrowIfCancellationRequested();
        var pixels = TextRecognition.ReadPixels(source, new Rectangle(0, 0, w, 80));
        int Pixel(int x, int y) => BitConverter.ToInt32(pixels, (y * w + x) * 4);
        int paper = Pixel(0, 0);
        int h = 1;
        while (h < 76 && Pixel(0, h) == paper) h++;
        if (h is < 22 or >= 76 || w < 6 * h || source.Height < 3 * h ||
            Pixel(0, h + 3) == paper || (paper >>> 24) != 255) return;
        var caption = result.Lines.Where(l => l.Bounds.Top < h).OrderBy(l => l.Bounds.Left).ToArray();
        if (caption.Length != 2) return;
        var title = caption[0];
        var close = caption[1];
        var box = close.Bounds;
        if (close.Text is not ("X" or "x" or "×") || close.Words.Count != 1 ||
            Math.Abs(box.Top + box.Height / 2 - h / 2f) > h * .12 ||
            Math.Abs(w - box.Right + box.Width / 2 - .7 * h) > h * .18 ||
            box.Width < .22 * h || box.Width > .55 * h || box.Height < .22 * h || box.Height > .55 * h ||
            title.Words.Count == 0 || title.Bounds.Top < h * .12 || title.Bounds.Bottom > h * .9 ||
            title.Bounds.Right > w - 2 * h) return;
        for (int x = 0; x < w; x++)
            if (Pixel(x, 0) != paper || Pixel(x, h - 1) != paper || Pixel(x, h) != Pixel(0, h)) return;

        Rectangle Ink(int start, int end, out int colored)
        {
            colored = 0;
            int left = end, right = start, top = h, bottom = 0;
            for (int y = 0; y < h; y++)
            for (int x = start; x < end; x++)
            {
                int p = Pixel(x, y);
                if (p == paper) continue;
                if (Math.Abs((p & 255) - ((p >> 16) & 255)) > 32) colored++;
                left = Math.Min(left, x);
                right = Math.Max(right, x + 1);
                top = Math.Min(top, y);
                bottom = Math.Max(bottom, y + 1);
            }
            return Rectangle.FromLTRB(left, top, right, bottom);
        }
        var icon = Ink(0, h * 9 / 10, out int color);
        if (color < h * h / 64 || icon.Left < .1 * h || icon.Right >= .9 * h ||
            icon.Width < .3 * h || icon.Width > .65 * h || icon.Height < .3 * h || icon.Height > .65 * h ||
            Math.Abs(icon.Top + icon.Height / 2f - h / 2f) > .15 * h) return;
        var cross = Ink(w - h * 5 / 4, w, out _);
        if (cross.Width < .22 * h || cross.Width > .48 * h || Math.Abs(cross.Width - cross.Height) > 1 ||
            !RectangleF.Inflate(box, 2, 2).Contains(cross)) return;
        for (int y = 0; y < cross.Height; y++)
        {
            double diagonal = y * (cross.Width - 1.0) / (cross.Height - 1);
            bool a = false, b = false;
            for (int x = 0; x < cross.Width; x++)
            {
                if (Pixel(cross.Left + x, cross.Top + y) == paper) continue;
                bool rising = Math.Abs(cross.Width - 1 - x - diagonal) <= .8;
                bool falling = Math.Abs(x - diagonal) <= .8;
                if (!rising && !falling) return;
                a |= rising;
                b |= falling;
            }
            if (!a || !b) return;
        }

        var first = title.Words[0];
        bool prefix = RectangleF.Inflate(icon, 2, 2).Contains(first.Bounds);
        if (prefix && (title.Words.Count < 2 || !title.Text.StartsWith(first.Text + " ", StringComparison.Ordinal) ||
            !title.ExcludedGraphicBounds.IsEmpty)) return;
        float label = title.Words[prefix ? 1 : 0].Bounds.Left;
        if (label < h * .92 || label > h * 1.6 || label < icon.Right + 2) return;
        token.ThrowIfCancellationRequested();
        if (prefix)
        {
            title.Words.RemoveAt(0);
            title.Text = title.Text[first.Text.Length..].TrimStart();
            title.Bounds = title.Words.Select(word => word.Bounds).Aggregate(RectangleF.Union);
            title.ExcludedGraphicBounds = icon;
        }
        result.ProtectedGraphics.Add(icon);
        result.ProtectedGraphics.Add(cross);
        result.Lines.Remove(close);
        if (!result.IsCodeLayout) OrderCaptionedDialog(result, source.Size);
        result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
        if (!result.IsCodeLayout && result.Lines.Count <= 32)
            VerifyWindowRuns(result, source, h, token);
    }

    // Use a separate aligned run to identify the typeface. Publish a join
    // only if the entire combined line renders with exactly one space.
    private static void VerifyWindowRuns(TextRecognitionResult result, Bitmap source, int bar, CancellationToken token)
    {
        var runs = new List<(Strip Strip, TextLineRegion First, TextLineRegion? Second)>();
        bool Eligible(TextLineRegion l) => l.Bounds.Top > bar && l.Bounds.Height is >= 6 and <= 28 &&
            l.Text.Length is >= 1 and <= 110 && l.Text.All(c => c is >= ' ' and <= '~') &&
            l.RecognitionClipBounds.IsEmpty && l.ExcludedGraphicBounds.IsEmpty &&
            l.Words.Count > 0 && l.Words.All(w => w.Footprint == null);
        static float Mid(RectangleF r) => r.Top + r.Height / 2;
        var lines = result.Lines;
        for (int i = 0; i < lines.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var first = lines[i];
            if (!Eligible(first)) continue;
            var bounds = first.Bounds;
            string text = first.Text;
            TextLineRegion? second = null;
            if (text.Length <= 5 &&
                text[^1] is '.' or ')' && text.Length > 1 && text[..^1].All(char.IsAsciiDigit))
            {
                // Native reading order may put all list numbers in their
                // own column. Require a unique neighbor on the same row.
                var neighbors = lines.Where(l => Eligible(l) && l.Bounds.Left - bounds.Right >= 1 &&
                    l.Bounds.Left - bounds.Right < l.Bounds.Height &&
                    Math.Abs(Mid(bounds) - Mid(l.Bounds)) < bounds.Height * .3).ToArray();
                if (neighbors.Length == 1)
                {
                    second = neighbors[0];
                    text += " " + second.Text;
                    bounds = RectangleF.Union(bounds, second.Bounds);
                }
            }
            if (bounds.Width is < 10 or > 900 || text.Length < 3) continue;
            var box = Rectangle.Ceiling(RectangleF.Inflate(bounds, 4, 3));
            if (!new Rectangle(Point.Empty, source.Size).Contains(box) ||
                result.ProtectedGraphics.Any(g => g.IntersectsWith(box)) ||
                lines.Any(l => l != first && l != second && l.Bounds.IntersectsWith(box))) continue;
            if (Crop(source, new TextLineRegion { Text = text }, box) is { } run)
                runs.Add((run, first, second));
        }
        if (runs.Count < 2) return;
        using var canvas = new Bitmap(960, Cell);
        using var g = Graphics.FromImage(canvas);
        using var format = StringFormat.GenericTypographic;
        format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
        var budget = new WorkBudget();
        int attempts = 0;
        var verified = new List<(TextLineRegion First, TextLineRegion? Second, TextLineRegion Row)>();
        var continuations = runs.Where(r => r.Second != null).Select(r => r.Second).ToHashSet();
        foreach (var (run, first, second) in runs)
        {
            if (continuations.Contains(first)) continue;
            token.ThrowIfCancellationRequested();
            if (budget.Exhausted || attempts >= 10) break;
            if (second == null && !first.Text.Any(char.IsAsciiDigit) && !first.Text.Any(char.IsPunctuation)) continue;
            var samples = runs.Where(r => r.Second == null && r.First != first && r.First.Text.Length >= 5 &&
                    r.Strip.Paper == run.Paper && Math.Abs(r.Strip.Pen - run.Pen) < 20 &&
                    Math.Abs(r.Strip.H - run.H) <= 5 &&
                    (Math.Abs(r.Strip.Area.Left - run.Area.Left) <= 3 ||
                     Math.Abs(Mid(r.Strip.Area) - Mid(run.Area)) <= 3))
                .OrderByDescending(r => r.First.Text.Length).Take(2).Select(r => r.Strip).ToArray();
            if (samples.Length == 0) continue;
            attempts++;
            string original = run.Row.Text;
            if (!ReadProportionalCells(new[] { run }, samples, canvas, g, format, budget, token)) continue;
            if (second == null ? run.Row.Text == original : run.Row.Text != original) continue;
            verified.Add((first, second, run.Row));
        }
        if (verified.Count == 0) return;
        token.ThrowIfCancellationRequested();
        foreach (var (first, second, row) in verified)
        {
            first.Text = row.Text;
            first.Bounds = row.Bounds;
            first.Words.Clear();
            first.Words.AddRange(row.Words);
            if (second != null) lines.Remove(second);
        }
        result.Text = string.Join(Environment.NewLine, lines.Select(l => l.Text));
    }

    // Native OCR may read the right side of a dialog as a separate column.
    // Only accept unambiguous non-overlapping rows ending in paired controls.
    private static void OrderCaptionedDialog(TextRecognitionResult result, Size size)
    {
        var lines = result.Lines;
        if (lines.Count is < 5 or > 24) return;
        static float Center(TextLineRegion l) => l.Bounds.Top + l.Bounds.Height / 2;
        var sorted = lines.OrderBy(Center).ToArray();
        int start = 0;
        while (start < sorted.Length)
        {
            int end = start + 1;
            var anchor = sorted[start].Bounds;
            while (end < sorted.Length && Center(sorted[end]) - Center(sorted[start]) <=
                .4 * Math.Min(anchor.Height, sorted[end].Bounds.Height)) end++;
            if (end - start > 3) return;
            Array.Sort(sorted, start, end - start, Comparer<TextLineRegion>.Create(
                (a, b) => a.Bounds.Left.CompareTo(b.Bounds.Left)));
            for (int i = start; i < end; i++)
            {
                var r = sorted[i].Bounds;
                if (i > start && r.Left - sorted[i - 1].Bounds.Right < r.Height ||
                    end < sorted.Length && r.Bottom > sorted[end].Bounds.Top) return;
            }
            if (end == sorted.Length)
            {
                var button = sorted[^1];
                if (end - start != 2 || button.Text.Length > 20 || button.Words.Count > 3 ||
                    size.Width - button.Bounds.Right > button.Bounds.Height * 6 ||
                    size.Height - button.Bounds.Bottom > button.Bounds.Height * 4) return;
            }
            start = end;
        }
        lines.Clear();
        lines.AddRange(sorted);
        result.IsCaptionedDialog = true;
    }
}
