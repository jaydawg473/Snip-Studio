#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // The native reader can skip a two-letter field label entirely. Use
    // consecutive ruled fields to locate it. Both intact labels must prove
    // the same font and the new label must reproduce every channel itself.
    internal static void RecoverFieldLabels(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        if (result.IsCodeLayout || result.DetectedGrid != null || result.Lines.Count is < 5 or > 80 ||
            source.Width is < 140 or > 3200 || result.Lines.Any(l => l.Words.Any(w => w.Footprint != null))) return;
        var rows = new List<List<TextLineRegion>>();
        foreach (var line in result.Lines.OrderBy(l => l.Bounds.Top))
        {
            var box = line.Bounds;
            if (box.Height is < 5 or > 40 || box.Width < 1) return;
            if (rows.Count == 0 || rows[^1].All(l => l.Bounds.Bottom <= box.Top)) rows.Add([]);
            if (rows[^1].Any(l => l.Bounds.IntersectsWith(box) ||
                Math.Abs(l.Bounds.Top - box.Top) > .45 * box.Height)) return;
            rows[^1].Add(line);
        }
        foreach (var row in rows) row.Sort((a,b) => a.Bounds.Left.CompareTo(b.Bounds.Left));
        if (RecoverAddressFields(result, source, rows, token)) return;
        var frame = new Rectangle(Point.Empty, source.Size);
        for (int i = 0; i + 2 < rows.Count; i++)
        {
            var fields = rows.GetRange(i, 3);
            if (fields.Count(r => r.Count == 2) != 2 || fields.Count(r => r.Count == 1) != 1) continue;
            var values = fields.Select(row => row[^1].Bounds).ToArray();
            var labels = fields.Where(row => row.Count == 2).Select(row => row[0]).ToArray();
            int left = (int)labels.Min(l => l.Bounds.Left);
            int right = (int)values.Min(b => b.Left);
            float pitch = (values[2].Top - values[0].Top) / 2;
            if (pitch is < 19 or > 72 || Math.Abs(values[1].Top - values[0].Top - pitch) > 2 ||
                left < 4 || right - left is < 24 or > 208 ||
                labels.Any(l => l.Bounds.Left - left > 3 || l.Bounds.Right > right - 8 || l.Text.Length > 20) ||
                values.Any(b => b.Left - right > 3 || b.Height > pitch * .65)) continue;
            token.ThrowIfCancellationRequested();
            var strips = new List<Strip>();
            foreach (var row in fields)
            {
                var value = row[^1].Bounds;
                var y = (int)(value.Top + value.Height/2);
                int half = (int)(pitch * .35);
                var crop = Rectangle.FromLTRB(left - 4, y - half, right - 4, y + half);
                if (!frame.Contains(crop) || result.ProtectedGraphics.Any(g => g.IntersectsWith(crop)) ||
                    result.Lines.Any(l => l.ExcludedGraphicBounds.IntersectsWith(crop)) ||
                    !HasFieldRule(source, left, value, pitch)) break;
                var label = row.Count == 1 ? new TextLineRegion { Text = "" } : row[0];
                if (Crop(source, label, crop) is not { } run || Math.Abs(run.Area.Left - left) > 3 ||
                    !label.Bounds.IsEmpty && !crop.Contains(Rectangle.Ceiling(label.Bounds))) break;
                strips.Add(run);
            }
            if (strips.Count != 3) continue;
            var gap = strips.Single(s => s.Row.Bounds.IsEmpty);
            if (gap.W > 100 || result.Lines.Any(l => l.Bounds.IntersectsWith(gap.Area))) continue;
            var seeds = strips.Where(s => !s.Row.Bounds.IsEmpty).ToArray();
            if (ReadFieldLabel(source, gap, seeds, token) is not { } text) return;
            gap.Row.Text = text;
            gap.Row.Bounds = gap.Area;
            gap.Row.Words.Add(new TextWordRegion { Text = text, Bounds = gap.Area });
            token.ThrowIfCancellationRequested();
            result.Lines.Insert(result.Lines.IndexOf(fields.Single(r => r.Count == 1)[0]), gap.Row);
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            return;
        }
    }

    private static bool HasFieldRule(Bitmap image, int left, RectangleF value, float pitch)
    {
        int y = (int)Math.Ceiling(value.Bottom);
        var area = Rectangle.FromLTRB(left, y, (int)value.Right, Math.Min(image.Height, y + (int)(pitch * .45)));
        if (!new Rectangle(Point.Empty, image.Size).Contains(area) || area.Height < 3) return false;
        var pixels = TextRecognition.ReadPixels(image, area);
        var rows = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(pixels.AsSpan());
        for (int j = area.Width; j < rows.Length - area.Width; j += area.Width)
            if (rows[j] != rows[j - area.Width] && rows[j] != rows[j + area.Width] &&
                !rows.Slice(j, area.Width).ContainsAnyExcept(rows[j])) return true;
        return false;
    }

    private static string? ReadFieldLabel(Bitmap source, Strip gap, Strip[] seeds, CancellationToken token)
    {
        using var canvas = new Bitmap(256, Cell);
        using var g = Graphics.FromImage(canvas);
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
        double estimated = seeds.Average(s => s.H) * 1.2;
        var budget = new WorkBudget();
        foreach (int px in Enumerable.Range(10, 16).OrderBy(n => Math.Abs(n-estimated)).Take(7))
        foreach (string family in new[] { "Segoe UI", "Arial", "Calibri", "Tahoma" })
        foreach (var mode in new[] { TextRenderingHint.AntiAliasGridFit, TextRenderingHint.ClearTypeGridFit })
        {
            token.ThrowIfCancellationRequested();
            using var font = new Font(family, px, GraphicsUnit.Pixel);
            g.TextRenderingHint = mode;
            if (!seeds.All(s => VerifyCellColors(source, s, s.Row.Text, font, canvas, g, format))) continue;
            using var brush = new SolidBrush(Gray(gap.Pen));
            var atlas = MakeAtlas(font, mode, gap.Paper, brush, format);
            var found = Decode(gap, atlas, value => VerifyCellColors(source, gap, value, font, canvas, g, format),
                budget, token);
            if (budget.Exhausted) return null;
            if (found is { Length: >= 2 and <= 12 } && found.All(char.IsAsciiLetter)) return found;
        }
        return null;
    }
}
