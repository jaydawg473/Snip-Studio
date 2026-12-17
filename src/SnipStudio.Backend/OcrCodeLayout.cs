#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;
using Line = global::SnipStudio.TextLineRegion;
using Word = global::SnipStudio.TextWordRegion;

namespace SnipStudio.WinUI.Backend;

/// <summary>Reconstruct physical code rows from their original word boxes.
/// Only whitespace can change. No token, even a stray symbol, is replaced.</summary>
internal static class OcrCodeLayout
{
    internal static List<Line>? TryArrange(global::SnipStudio.TextRecognitionResult result)
    {
        var lines = result.Lines;
        if (lines.Count is < 2 or > 512 || result.DetectedGrid != null ||
            result.TextAngle is double angle && (!double.IsFinite(angle) || Math.Abs(angle) > 2))
            return null;
        int words = 0;
        foreach (var line in lines)
        {
            if (line == null || string.IsNullOrWhiteSpace(line.Text) || line.Text.Length > 512 ||
                !Valid(line.Bounds) || line.Words.Count == 0 || (words += line.Words.Count) > 4096 ||
                !line.ExcludedGraphicBounds.IsEmpty || !line.RecognitionClipBounds.IsEmpty ||
                line.Words.Any(w => w == null || !Valid(w.Bounds) || string.IsNullOrWhiteSpace(w.Text) ||
                    w.Text.Length > 512 || w.Text.Any(char.IsControl)) ||
                Compact(line.Text) != Compact(string.Concat(line.Words.Select(w => w.Text)))) return null;
        }
        // Reject prose, tabular data and terminal output before doing any fitting.
        if (!lines.Any(l => l.Text.Contains('(')) ||
            !lines.Any(l => l.Text.IndexOfAny([';', '{', '=']) >= 0)) return null;

        double pitch = EstimatePitch(lines.SelectMany(l => l.Words)
            .Select(w => (w.Text, (double)w.Bounds.Left, (double)w.Bounds.Width)));
        if (pitch < 3) return null;

        var sorted = lines.OrderBy(l => CenterY(l.Bounds)).ToArray();
        var rows = new List<Line>();
        int syntaxRows = 0;
        for (int start = 0; start < sorted.Length;)
        {
            int end = start + 1;
            while (end < sorted.Length && CenterY(sorted[end].Bounds) - CenterY(sorted[start].Bounds) < pitch * .95)
                end++;
            var row = new Line();
            foreach (var fragment in sorted[start..end].OrderBy(l => l.Bounds.Left))
            {
                if (row.Words.Count != 0 && (fragment.Bounds.Left - row.Bounds.Right > pitch * 5 ||
                    fragment.Bounds.Left < row.Bounds.Right - pitch * .6)) return null;
                row.Bounds = row.Words.Count == 0 ? fragment.Bounds : RectangleF.Union(row.Bounds, fragment.Bounds);
                row.Words.AddRange(fragment.Words);
            }
            if (result.ProtectedGraphics.Any(g => g.IntersectsWith(row.Bounds))) return null;
            row.Words.Sort((a, b) => a.Bounds.Left.CompareTo(b.Bounds.Left));
            if (row.Words.Count > 256) return null;
            var text = new StringBuilder();
            Word? previous = null;
            foreach (var word in row.Words)
            {
                if (previous != null)
                {
                    // Use center distances: the ink of a comma or quote is
                    // narrower than its cell and an edge gap alone adds spaces.
                    double distance = CenterX(word.Bounds) - CenterX(previous.Bounds);
                    if (distance <= 0 || word.Bounds.Left - previous.Bounds.Right > pitch * 5)
                        return null;
                    double spaces = distance / pitch - (previous.Text.Length + word.Text.Length) / 2d;
                    int gap = Math.Clamp((int)Math.Round(spaces), 0, 4);
                    if (gap == 0 && char.IsLetterOrDigit(previous.Text[^1]) && char.IsLetterOrDigit(word.Text[0]) &&
                        word.Bounds.Left - previous.Bounds.Right > pitch * .65) gap = 1;
                    text.Append(' ', gap);
                }
                text.Append(word.Text);
                previous = word;
            }
            row.Text = text.ToString();
            if (row.Text.EndsWith(';') || row.Text.EndsWith('{') ||
                (row.Text.Contains('(') && row.Text.Contains(')'))) syntaxRows++;
            rows.Add(row);
            start = end;
        }
        return syntaxRows >= 2 ? rows : null;
    }

    // The editable line starts at the first glyph. Add indentation only to
    // plain-text copy, so editing cannot move a row to the right a second time.
    internal static string? WithIndentation(IReadOnlyList<OcrLineSnapshot> lines)
    {
        if (lines.Count == 0) return null;
        double pitch = EstimatePitch(lines.SelectMany(l => l.Words)
            .Select(w => (w.Text, w.Bounds.X, w.Bounds.Width)));
        if (pitch < 3) return null;
        double margin = lines.Min(l => l.Bounds.X);
        return string.Join("\r\n", lines.Select(l =>
        {
            double columns = (l.Bounds.X - margin) / pitch;
            return columns is >= 1.5 and <= 80 ? new string(' ', (int)Math.Round(columns)) + l.Text : l.Text;
        }));
    }

    private static double EstimatePitch(IEnumerable<(string Text, double Left, double Width)> words)
    {
        // Ink bounds omit outer bearings. Start with the upper part of the
        // measured widths and refine using the shared grid of token centers.
        // Even-length tokens center on column edges, odd ones half a cell in.
        var anchors = words.Where(w => w.Text.Length >= 2 && w.Text.Any(char.IsLetterOrDigit))
            .Take(96).ToArray();
        var widths = anchors.Where(w => w.Text.Length >= 4 && w.Text.Count(char.IsLetterOrDigit) >= 3)
            .Select(w => w.Width / w.Text.Length).OrderBy(x => x).ToArray();
        if (widths.Length < 3) return 0;
        double initial = widths[(widths.Length - 1) * 2 / 3];
        if (!double.IsFinite(initial) || initial < 3 ||
            widths.Count(x => Math.Abs(x - initial) <= initial * .21) * 4 < widths.Length * 3)
            return 0;
        double margin = anchors.Min(w => w.Left);
        double best = initial, bestError = double.PositiveInfinity;
        for (int step = -30; step <= 45; step++)
        {
            double pitch = initial * (1 + step / 250d);
            double error = 0;
            foreach (var word in anchors)
            {
                double position = (word.Left + word.Width / 2 - margin) / pitch - word.Text.Length / 2d;
                error += Math.Min(.32, Math.Abs(position - Math.Round(position)));
            }
            if (error < bestError) (best, bestError) = (pitch, error);
        }
        return best;
    }

    private static string Compact(string text) => text.Replace(" ", "");
    private static float CenterX(RectangleF r) => r.Left + r.Width / 2;
    private static float CenterY(RectangleF r) => r.Top + r.Height / 2;
    private static bool Valid(RectangleF r) => r.Left >= 0 && r.Top >= 0 && r.Width > 0 && r.Height > 0 &&
        float.IsFinite(r.Right) && float.IsFinite(r.Bottom);
}
