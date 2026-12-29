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
    // In compact list views an isolated digit can disappear even when
    // both neighboring labels survive. Require an established numeric
    // column, two occupied flanks, and an exact rendering of each digit.
    // Neither a blank nor an unreadable cell has a default value.
    internal static void RecoverCounts(TextRecognitionResult result, Bitmap image, CancellationToken token)
    {
        var lines = result.Lines;
        if (!result.Available || result.IsCodeLayout || result.IsCaptionedDialog ||
            result.DetectedGrid != null || lines.Count is < 12 or > 256) return;
        static float Mid(TextLineRegion l) => l.Bounds.Top + l.Bounds.Height / 2;
        var digits = lines.Where(l => l.Text.Length is 1 or 2 && l.Text.All(char.IsAsciiDigit) &&
            l.Words.Count == 1 && l.Words[0].Footprint == null && l.RecognitionClipBounds.IsEmpty &&
            l.ExcludedGraphicBounds.IsEmpty && l.Bounds.Height is >= 7 and <= 24)
            .OrderBy(l => l.Bounds.Left).ToArray();
        var frame = new Rectangle(Point.Empty, image.Size);
        int probes = 0;
        for (int i = 0, end; i < digits.Length; i = end)
        {
            token.ThrowIfCancellationRequested();
            end = i + 1;
            while (end < digits.Length && digits[end].Bounds.Left - digits[i].Bounds.Left <= 3) end++;
            if (end - i < 3) continue;
            var peers = digits[i..end];
            int x = (int)Math.Round(peers.Average(l => l.Bounds.Left));
            int h = (int)Math.Round(peers.Average(l => l.Bounds.Height));
            if (x < 3*h || image.Width - x < 4*h ||
                peers.Any(l => Math.Abs(l.Bounds.Height - h) > 2) ||
                !lines.Any(l => l.Bounds.Bottom < peers.Min(Mid) &&
                    Math.Abs(l.Bounds.Left - x) < h && l.Text.Any(char.IsLetter))) continue;
            var rights = lines.Where(l => l.Bounds.Left > x + 2*h).ToArray();
            var right = rights.Where(l => peers.Any(p => Math.Abs(Mid(p) - Mid(l)) < h*.45))
                .MinBy(l => l.Bounds.Left);
            if (right == null || peers.Count(p => rights.Any(l =>
                Math.Abs(l.Bounds.Left - right.Bounds.Left) <= 3 && Math.Abs(Mid(p) - Mid(l)) < h*.45)) < 3)
                continue;
            var gaps = new List<(Strip Cell, TextLineRegion Next)>();
            foreach (var label in rights.Where(l => Math.Abs(l.Bounds.Left - right.Bounds.Left) <= 3))
            {
                int center = (int)Math.Round(Mid(label));
                if (!lines.Any(l => l.Bounds.Right < x - h && Math.Abs(Mid(l) - center) < h*.45)) continue;
                var area = Rectangle.FromLTRB(x - h, center - h, Math.Min(x + 3*h, (int)label.Bounds.Left - 3), center + h);
                if (!frame.Contains(area) || lines.Any(l => l.Bounds.IntersectsWith(area)) ||
                    result.ProtectedGraphics.Any(g => g.IntersectsWith(area)) ||
                    Crop(image, new TextLineRegion(), area) is not { } gap ||
                    !frame.Contains(Rectangle.Inflate(gap.Area, 2, 1)) ||
                    Math.Abs(gap.Area.Left - x) > 2 || Math.Abs(gap.H - h) > 2 || gap.W > h ||
                    Math.Abs(gap.Area.Top + gap.H / 2f - center) > h*.4) continue;
                gaps.Add((gap, label));
            }
            if (gaps.Count is 0 or > 48 || ++probes > 3) continue;
            var seeds = new List<Strip>();
            foreach (var p in peers.OrderByDescending(l => l.Text.Length).Take(5))
            {
                var area = Rectangle.Inflate(Rectangle.Ceiling(p.Bounds), 4, 3);
                if (frame.Contains(area) && Crop(image, p, area) is { } cell &&
                    frame.Contains(Rectangle.Inflate(cell.Area, 2, 1))) seeds.Add(cell);
            }
            if (seeds.Count < 3 || seeds.Select(s => s.Row.Text).Distinct().Count() < 2) continue;
            ReadCountGaps(seeds, gaps, image, result, token);
        }
    }

    private static void ReadCountGaps(List<Strip> seeds, List<(Strip Cell, TextLineRegion Next)> gaps, Bitmap image,
        TextRecognitionResult result, CancellationToken token)
    {
        var seed = seeds[0];
        var paper = image.GetPixel(seed.Area.Left - 1, seed.Area.Top);
        if (paper.R != paper.G || paper.B != paper.G ||
            seeds.Any(s => s.Paper != seed.Paper || s.Pen != seed.Pen)) return;
        using var canvas = new Bitmap(80, Cell);
        using var g = Graphics.FromImage(canvas);
        using var ink = new SolidBrush(Gray(seed.Pen));
        using var format = CreateProofFormat(StringFormatFlags.NoWrap);
        // Include two pixels of antialiasing fringe on both sides. Compare
        // every color channel, including clear space between the strokes.
        byte[] Sample(Strip run) => TextRecognition.ReadPixels(image, Rectangle.Inflate(run.Area, 2, 1));
        var samples = seeds.Select(Sample).ToArray();
        byte[]? Render(string text, Font font, Size size)
        {
            g.Clear(paper);
            g.DrawString(text, font, ink, Pad, Pad, format);
            g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
            var pixels = TextRecognition.ReadPixels(canvas);
            var box = Bounds(pixels, canvas.Width, 0, canvas.Width, paper.G);
            if (box.Size != size || box.Left < 2 || box.Top < 1 || box.Right + 2 > canvas.Width ||
                box.Bottom >= canvas.Height) return null;
            return TextRecognition.ReadPixels(canvas, Rectangle.Inflate(box, 2, 1));
        }
        foreach (var family in new[] { "Segoe UI", "Tahoma", "Arial", "Calibri" })
        foreach (var hint in new[] { TextRenderingHint.ClearTypeGridFit, TextRenderingHint.AntiAliasGridFit })
        foreach (int size in Enumerable.Range(9, 20).Where(n => seed.H >= .55*n && seed.H <= .9*n))
        {
            token.ThrowIfCancellationRequested();
            g.TextRenderingHint = hint;
            using var font = new Font(family, size, GraphicsUnit.Pixel);
            if (seeds.Where((s, i) => !samples[i].AsSpan().SequenceEqual(Render(s.Row.Text, font, s.Area.Size))).Any())
                continue;
            var replacements = new List<(TextLineRegion Digit, TextLineRegion Next)>();
            foreach (var (s, label) in gaps)
            {
                token.ThrowIfCancellationRequested();
                if (s.Paper != seed.Paper || s.Pen != seed.Pen) continue;
                var pixels = Sample(s);
                string? value = null;
                foreach (char c in "0123456789")
                {
                    if (!pixels.AsSpan().SequenceEqual(Render(c.ToString(), font, s.Area.Size))) continue;
                    if (value != null) { value = null; break; }
                    value = c.ToString();
                }
                if (value == null || replacements.Any(pair => pair.Digit.Bounds.IntersectsWith(s.Area))) continue;
                var line = new TextLineRegion { Text = value, Bounds = s.Area };
                line.Words.Add(new TextWordRegion { Text = value, Bounds = s.Area });
                replacements.Add((line, label));
            }
            token.ThrowIfCancellationRequested();
            if (replacements.Count == 0) return;
            // Reports with an extra heading can legitimately skip the
            // dense-table reorder. Keep each digit on its own row either way.
            foreach (var (digit, next) in replacements)
                result.Lines.Insert(result.Lines.IndexOf(next), digit);
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            return;
        }
    }
}
