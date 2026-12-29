#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // An italic bar and slash can look similar. Try each isolated separator
    // independently, with at most one omitted inter-word space. Keep all
    // letters, digits, existing gaps and the order of the text unchanged.
    internal static void RecoverItalicRuns(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        if (!result.Available || result.IsCodeLayout || result.DetectedGrid != null ||
            result.Lines.Count > 200 || Math.Abs(result.TextAngle ?? 0) > 1) return;
        RecoverSerifRuns(result, source, token);
        var frame = new Rectangle(Point.Empty, source.Size);
        int remaining = 6;
        foreach (var line in result.Lines)
        {
            token.ThrowIfCancellationRequested();
            string old = line.Text;
            if (old.Length is < 5 or > 96 || line.Bounds.Width > 1200 || line.Bounds.Height is < 6 or > 30 ||
                !line.RecognitionClipBounds.IsEmpty || !line.ExcludedGraphicBounds.IsEmpty ||
                line.Words.Any(w => w.Footprint != null) || old != string.Join(" ", line.Words.Select(w => w.Text)))
                continue;
            var marks = Enumerable.Range(1, old.Length - 2).Where(i => old[i] is '|' or '/' &&
                old[i - 1] == ' ' && old[i + 1] == ' ').ToArray();
            if (marks.Length is < 1 or > 3) continue;
            var box = Rectangle.Inflate(Rectangle.Ceiling(line.Bounds), 3, 2);
            if (!frame.Contains(box) || result.ProtectedGraphics.Any(r => r.IntersectsWith(box)) ||
                result.Lines.Any(l => l != line && l.Bounds.IntersectsWith(box)) ||
                Crop(source, line, box) is not { } strip || strip.H < 8) continue;
            if (--remaining < 0) break;
            var splits = Enumerable.Range(1, old.Length - 1)
                .Where(i => char.IsLetterOrDigit(old[i - 1]) && char.IsLetterOrDigit(old[i])).Prepend(0).ToArray();
            if ((splits.Length << marks.Length) > 384) continue;
            var candidates = new List<string>();
            for (int mask = 0; mask < (1 << marks.Length); mask++)
            {
                var chars = old.ToCharArray();
                for (int i = 0; i < marks.Length; i++) chars[marks[i]] = (mask & (1 << i)) == 0 ? '/' : '|';
                string text = new(chars);
                foreach (int split in splits) candidates.Add(split == 0 ? text : text.Insert(split, " "));
            }

            using var format = CreateProofFormat();
            using var canvas = new Bitmap(strip.W + 64, Cell);
            using var g = Graphics.FromImage(canvas);
            using var probe = new Bitmap(96, Cell);
            using var small = Graphics.FromImage(probe);
            string? match = null;
            List<TextWordRegion>? words = null;
            bool reject = false;
            foreach (int size in Enumerable.Range(10, 17).OrderBy(n => Math.Abs(n - strip.H * 1.15)))
            foreach (string name in new[] { "Cambria", "Georgia", "Times New Roman", "Calibri", "Segoe UI", "Arial" })
            {
                token.ThrowIfCancellationRequested();
                if (reject) break;
                using var font = new Font(name, size, FontStyle.Italic, GraphicsUnit.Pixel);
                if (font.Name != name || !HasAnchor(strip, old, font,
                    new DesktopFace(name, size, FontStyle.Italic, true, false), probe, small, format)) continue;
                foreach (var candidate in candidates)
                {
                    token.ThrowIfCancellationRequested();
                    if (Math.Abs(CellWidth(g, candidate, font) - strip.W) > size / 2 ||
                        !VerifyCellColors(source, strip, candidate, font, canvas, g)) continue;
                    if (candidate == old || match != null && match != candidate) { reject = true; break; }
                    match = candidate;
                    words ??= Words(strip, match, font, g, format, gdi: true);
                }
            }
            if (reject || match == null || words == null || string.Join(" ", words.Select(w => w.Text)) != match)
                continue;
            token.ThrowIfCancellationRequested();
            line.Text = match;
            line.Bounds = strip.Area;
            line.Words.Clear();
            line.Words.AddRange(words);
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
        }
    }
}
