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
    // A column of labels on the right can cause the provider to interpret
    // short amounts on its left as repeated icons. Locate the field from a
    // right-aligned header and several independent values, including rows
    // where the following column is empty. Do not infer a value from a peer.
    private static void ReviewInteriorStorage(TextRecognitionResult result, Bitmap source,
        List<TextLineRegion> header, List<TextLineRegion>[] body, float pitch, CancellationToken token)
    {
        var fields = body.SelectMany(row => row.Skip(1)).Where(l => StorageSize.IsMatch(l.Text)).ToList();
        if (fields.Count < 4 || fields.Count * 2 < body.Length || fields.Count > body.Length) return;
        int right = (int)Math.Ceiling(fields.Max(l => l.Bounds.Right));
        int left = (int)fields.Min(l => l.Bounds.Left) - 6;
        if (left < 2 || right - left > 180 || fields.Any(l => right - l.Bounds.Right > 4)) return;
        var heading = header.Skip(1).SkipLast(1).FirstOrDefault(l => Math.Abs(l.Bounds.Right - right) <= 4);
        if (heading == null || body.Count(row => row.Any(l => l.Bounds.Left > right + 4)) < 3 ||
            body.Any(row => row.Count(fields.Contains) > 1)) return;

        var frame = new Rectangle(Point.Empty, source.Size);
        var pending = new List<(List<TextLineRegion> Row, Strip Run, RectangleF Mark, bool Missing)>();
        var samples = new List<Strip>();
        foreach (var row in body.Prepend(header))
        {
            token.ThrowIfCancellationRequested();
            int y = (int)Math.Round(row.Average(l => l.Bounds.Top + l.Bounds.Height / 2));
            int half = (int)(pitch * .4);
            var box = Rectangle.FromLTRB(row == header ? (int)heading.Bounds.Left - 4 : left,
                y - half, right + 4, y + half);
            if (box.Width is < 10 or > 200 || !frame.Contains(box)) continue;
            var line = row == header ? heading : row.FirstOrDefault(fields.Contains);
            if (result.Lines.Any(l => l != line && l.Bounds.IntersectsWith(box)) ||
                line != null && !box.Contains(Rectangle.Ceiling(line.Bounds))) continue;
            var marks = result.ProtectedGraphics.Where(p => p.IntersectsWith(box)).ToArray();
            if (marks.Length > 1 || line != null && marks.Length == 0 && samples.Count >= 6) continue;
            if (Crop(source, line ?? new TextLineRegion { Text = "" }, box) is not { } strip ||
                strip.Area.Left < 2 || Math.Abs(strip.Area.Right - right) > 4) continue;
            if (line != null && row != header) samples.Add(strip);
            if (line != null && marks.Length == 0) continue;
            var mark = marks.FirstOrDefault();
            // A graphic must lie wholly within the ink being independently
            // verified. Never release a neighboring badge or an outside claim.
            if (!mark.IsEmpty && !((RectangleF)strip.Area).Contains(mark) ||
                result.Lines.Any(l => l.ExcludedGraphicBounds.IntersectsWith(box) &&
                    (l.ExcludedGraphicBounds != mark || !row.Contains(l) || l.Bounds.Left <= right))) continue;
            pending.Add((row, strip, mark, line == null));
        }
        if (pending.Count is 0 or > 32 || samples.Count < 3) return;
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
        using var canvas = new Bitmap(256, Cell);
        using var g = Graphics.FromImage(canvas);
        // Measuring a prefix alone can shift the last digit by a pixel.
        // Learn the typeface from a complete, independently read amount.
        Face? IdentifyAmount()
        {
            var seeds = samples.DistinctBy(s => s.Row.Text).Take(3).ToArray();
            double guess = samples.Average(s => s.H) * 1.25;
            foreach (int px in Enumerable.Range(10, 17).OrderBy(n => Math.Abs(n - guess)))
            foreach (string family in new[] { "Segoe UI", "Tahoma", "Calibri", "Arial", "Consolas" })
            {
                token.ThrowIfCancellationRequested();
                if (Math.Abs(px - guess) > 5) return null;
                using var trial = new Font(family, px, GraphicsUnit.Pixel);
                foreach (var hint in new[] { TextRenderingHint.ClearTypeGridFit, TextRenderingHint.AntiAliasGridFit })
                {
                    g.TextRenderingHint = hint;
                    if (seeds.Any(s => VerifyCellColors(source, s, s.Row.Text, trial, canvas, g, format)))
                        return new Face(family, px, hint);
                }
            }
            return null;
        }
        var face = IdentifyAmount();
        g.TextRenderingHint = face?.Hint ?? TextRenderingHint.SystemDefault;
        using var font = face == null ? FindColumnFont(source, fields, canvas, g, token, out _) :
            new Font(face.Family, face.Size, GraphicsUnit.Pixel);
        if (font == null) return;
        using var bold = new Font(font, FontStyle.Bold);
        var units = fields.Where(l => l.Text.Contains(' ')).Select(l => l.Text[l.Text.IndexOf(' ')..])
            .Distinct(StringComparer.Ordinal).Take(5).ToArray();
        // Bound the extra work. A missing single digit is accepted only if
        // exactly one full amount, gap and unit reproduce the source in RGB.
        var candidates = units.SelectMany(unit => "0123456789".Select(d => d + unit)).ToArray();
        var budget = new WorkBudget();
        foreach (var (row, strip, mark, missing) in pending)
        {
            // A ClearType edge can be darker in one channel than the brush
            // itself. Use an actual repeated ink colour for the heading.
            // The full RGB comparison, including every edge, remains exact.
            Color? headingInk = null;
            if (row == header)
            {
                var pixels = TextRecognition.ReadPixels(source, strip.Area);
                headingInk = Enumerable.Range(0, strip.Ink.Length).Where(i => strip.Ink[i] == strip.Pen)
                    .GroupBy(i => Color.FromArgb(pixels[4*i+2], pixels[4*i+1], pixels[4*i]))
                    .MaxBy(group => group.Count())?.Key;
            }
            bool Matches(string text, Font style)
            {
                token.ThrowIfCancellationRequested();
                return --budget.Renders >= 0 && VerifyCellColors(source, strip, text, style, canvas, g,
                    face == null ? null : format, headingInk);
            }
            if (missing)
            {
                var matches = candidates.Where(value => Matches(value, font)).Take(2).ToArray();
                if (budget.Exhausted || matches.Length != 1 ||
                    Words(strip, matches[0], font, g, format, face == null) is not { Count: 2 } words) continue;
                strip.Row.Text = matches[0];
                strip.Row.Bounds = strip.Area;
                strip.Row.Words.AddRange(words);
                strip.Row.RecognitionClipBounds = Rectangle.Inflate(strip.Area, 1, 1);
                row.Insert(row.FindLastIndex(l => l.Bounds.Right < strip.Area.Left) + 1, strip.Row);
                result.Lines.Add(strip.Row);
            }
            else if (!Matches(strip.Row.Text, font) && (row != header || !Matches(strip.Row.Text, bold))) continue;
            if (mark.IsEmpty) continue;
            result.ProtectedGraphics.Remove(mark);
            foreach (var owner in row.Where(l => l.ExcludedGraphicBounds == mark))
                owner.ExcludedGraphicBounds = RectangleF.Empty;
        }
        result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
    }
}
