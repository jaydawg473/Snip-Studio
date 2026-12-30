#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // A tall insertion bar or a switch can displace short words. Establish
    // the graphic independently, then read only the pixels beside it.
    internal static void RecoverEndControls(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        var lines = result.Lines;
        var frame = new Rectangle(Point.Empty, source.Size);
        if (!result.Available || result.DetectedGrid != null || result.IsCodeLayout ||
            !(Math.Abs(result.TextAngle ?? 0) <= 1) || lines.Count is < 2 or > 128 ||
            result.ProtectedGraphics.Count >= 512 || lines.Any(l => l.Bounds.Height < 1 ||
                l.Bounds.Width < 1 || !((RectangleF)frame).Contains(l.Bounds))) return;
        token.ThrowIfCancellationRequested();
        var budget = new WorkBudget { Nodes = 4200, Renders = 64 };
        var atlases = new Dictionary<(string, int, byte, byte), Atlas>();
        if (TryPrompt() || TrySwitches())
            result.Text = string.Join(Environment.NewLine, lines.Select(l => l.Text));

        static bool Free(TextLineRegion line) => line.RecognitionClipBounds.IsEmpty &&
            line.ExcludedGraphicBounds.IsEmpty && string.IsNullOrEmpty(line.AlternativeSpelling) &&
            line.Words.All(w => w.Footprint == null);
        bool Clear(Rectangle r, TextLineRegion? own) => frame.Contains(r) &&
            !result.ProtectedGraphics.Any(g => g.IntersectsWith(r)) &&
            !lines.Any(l => l != own && (l.Bounds.IntersectsWith(r) || l.ExcludedGraphicBounds.IntersectsWith(r)));

        bool TryPrompt()
        {
            var line = lines[^1];
            if (!Free(line) || line.Words.Count != 2 || line.Words[1].Text is not ("I" or "|" or "l" or "1") ||
                line.Text != line.Words[0].Text + " " + line.Words[1].Text ||
                line.Bounds.Width is < 28 or > 480 || lines.Any(l => l != line && l.Bounds.Bottom > line.Bounds.Top))
                return false;
            var first = line.Words[0];
            var bar = line.Words[1].Bounds;
            if (bar.Width is < 1 or > 5 || bar.Height is < 12 or > 36 ||
                !line.Bounds.Contains(bar) || !line.Bounds.Contains(first.Bounds) ||
                bar.Top > first.Bounds.Top - 1 || bar.Bottom < first.Bounds.Bottom + 1 ||
                bar.Left - first.Bounds.Right < bar.Height) return false;
            var area = Rectangle.Inflate(Rectangle.Round(bar), 3, 3);
            if (!Clear(area, line) || Crop(source, line, area) is not { } stem ||
                stem.W > 3 || stem.H < 1.35 * first.Bounds.Height || stem.H > 2.5 * first.Bounds.Height) return false;
            var caret = stem.Area;
            var pixels = TextRecognition.ReadPixels(source, area);
            int background = BitConverter.ToInt32(pixels, 0);
            var pen = source.GetPixel(caret.Left, caret.Top);
            for (int y = 0; y < area.Height; y++)
            for (int x = 0; x < area.Width; x++)
                if (BitConverter.ToInt32(pixels, 4 * (y * area.Width + x)) !=
                    (caret.Contains(area.X + x, area.Y + y) ? pen.ToArgb() : background)) return false;

            var field = Rectangle.FromLTRB((int)line.Bounds.Left - 4, area.Top, caret.Left, area.Bottom);
            if (!Clear(field, line) || Crop(source, line, field) is not { } s ||
                s.Paper != stem.Paper || s.Pen != stem.Pen || s.Area.Top <= caret.Top ||
                s.Area.Bottom >= caret.Bottom || caret.Left - s.Area.Right is < 3 or > 32 ||
                Math.Abs(s.Area.Left - first.Bounds.Left) > 2 ||
                Read(s, field, true, pen) is not { } prompt || prompt.Words.Count < 2 ||
                prompt.Words[0].Text != first.Text || !prompt.Words[0].Bounds.IntersectsWith(first.Bounds) ||
                !lines.Any(l => l != line && Math.Abs(l.Bounds.Left - prompt.Bounds.Left) <= 2 &&
                    l.Text.StartsWith(prompt.Text + " ", StringComparison.Ordinal))) return false;
            token.ThrowIfCancellationRequested();
            prompt.ExcludedGraphicBounds = caret;
            result.ProtectedGraphics.Add(caret);
            lines[^1] = prompt;
            return true;
        }

        bool TrySwitches()
        {
            static float Mid(TextLineRegion l) => l.Bounds.Top + l.Bounds.Height / 2;
            var labels = lines.Where(l => l.Bounds.Left > source.Width / 2 && l.Bounds.Height is >= 7 and <= 22 &&
                l.Words.Count == 1 && l.Text.Length is >= 2 and <= 8 && l.Text.All(char.IsAsciiLetter) &&
                l.Text == l.Words[0].Text && Free(l)).Take(25).ToArray();
            if (labels.Length is < 2 or > 24) return false;
            int probes = 0;
            foreach (var seed in labels)
            {
                if (!labels.Any(l => l != seed && Math.Abs(l.Bounds.Left - seed.Bounds.Left) <= 2)) continue;
                int x = (int)Math.Ceiling(seed.Bounds.Right) + 3, y = (int)Mid(seed);
                if (x >= source.Width - 24) continue;
                int paper = source.GetPixel(x, y).ToArgb();
                while (x < source.Width && x < seed.Bounds.Right + 56 && source.GetPixel(x,y).ToArgb() == paper) x++;
                if (x >= seed.Bounds.Right + 56 || SwitchAt(x, y) is not { } sample) continue;
                var rows = new List<(TextLineRegion Title, TextLineRegion Label, Rectangle Control)>();
                foreach (var title in lines)
                {
                    token.ThrowIfCancellationRequested();
                    // A verified icon to the left of a title is independent of
                    // the switch. Keep that original line and its exclusion.
                    if (title.Bounds.Right > seed.Bounds.Left - 16 || title.Bounds.Height is < 7 or > 26 ||
                        !title.RecognitionClipBounds.IsEmpty || title.Words.Any(w => w.Footprint != null) ||
                        !title.ExcludedGraphicBounds.IsEmpty && title.ExcludedGraphicBounds.Right > title.Bounds.Left ||
                        !title.Text.Any(char.IsLetter)) continue;
                    if (++probes > 64) return false;
                    if (SwitchAt(x, (int)Mid(title)) is not { } control || control.Size != sample.Size ||
                        rows.Any(r => r.Control.IntersectsWith(control))) continue;
                    var box = Rectangle.FromLTRB((int)seed.Bounds.Left - 5, control.Top, control.Left - 3, control.Bottom);
                    var old = labels.FirstOrDefault(l => l.Bounds.IntersectsWith(box));
                    if (box.Width is < 12 or > 128 || !Clear(box, old) || !Clear(control, null) ||
                        Crop(source, new TextLineRegion(), box) is not { } s ||
                        Math.Abs(s.Area.Left - seed.Bounds.Left) > 2 || s.H is < 7 or > 20 ||
                        Math.Abs(s.Area.Top + s.H * .5 - Mid(title)) > 4 ||
                        Read(s, box, false, null) is not { } read || read.Text.Length is < 2 or > 8 ||
                        !read.Text.All(char.IsAsciiLetter) || old != null && old.Text != read.Text) continue;
                    rows.Add((title, old ?? read, control));
                }
                if (rows.Count < 2 || rows.Count + result.ProtectedGraphics.Count > 512 ||
                    rows.Count(r => lines.Contains(r.Label)) < 2 ||
                    rows.Any(r => Math.Abs(r.Title.Bounds.Left - rows[0].Title.Bounds.Left) > 3)) continue;
                token.ThrowIfCancellationRequested();
                foreach (var (title, label, control) in rows)
                {
                    lines.Remove(label);
                    lines.Insert(lines.IndexOf(title) + 1, label);
                    label.ExcludedGraphicBounds = control;
                    result.ProtectedGraphics.Add(control);
                }
                result.HasVerifiedSwitches = true;
                return true;
            }
            return false;
        }

        Rectangle? SwitchAt(int x, int y)
        {
            if (x < 2 || x >= source.Width - 24 || y < 8 || y >= source.Height - 8) return null;
            int At(int u, int v) => source.GetPixel(u, v).ToArgb();
            int paper = At(x - 1, y);
            int right = x;
            while (right < source.Width && right - x < 100 && At(right, y) != paper) right++;
            int w = right - x - 1;
            if (w is < 24 or > 96) return null;
            int cx = x + w / 2, top = y, bottom = y;
            while (top > 0 && y - top < 24 && At(cx, top - 1) != paper) top--;
            while (bottom + 1 < source.Height && bottom - y < 24 && At(cx, bottom + 1) != paper) bottom++;
            int h = bottom - top;
            if (h is < 12 or > 40 || h % 2 != 0 || w < h * 1.75 || w > h * 3 ||
                Math.Abs(top + bottom - 2 * y) > 6) return null;
            var control = new Rectangle(x, top, w + 1, h + 1);
            var boundary = Rectangle.Inflate(control, 1, 1);
            if (!frame.Contains(boundary)) return null;
            int cy = top + h / 2, fill = At(cx, cy);
            int thumb = At(x + h / 2, cy) != fill ? x + h / 2 : x + w - h / 2;
            int knob = At(thumb, cy);
            if (knob == fill || fill == paper) return null;
            int radius = 1;
            while (radius < h / 2 && At(thumb - radius, cy) != fill) radius++;
            radius--;
            if (radius < h / 5 || radius >= h / 2 - 1) return null;
            using var sample = new Bitmap(boundary.Width, boundary.Height);
            using var graphics = Graphics.FromImage(sample);
            using var track = new SolidBrush(Color.FromArgb(fill));
            using var button = new SolidBrush(Color.FromArgb(knob));
            graphics.Clear(Color.FromArgb(paper));
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.FillEllipse(track, 1, 1, h, h);
            graphics.SmoothingMode = SmoothingMode.None;
            graphics.FillRectangle(track, 1 + h/2, 1, w - h, h + 1);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.FillEllipse(track, 1 + w - h, 1, h, h);
            graphics.FillEllipse(button, thumb - x + 1 - radius, h/2 + 1 - radius, 2 * radius, 2 * radius);
            graphics.Flush(FlushIntention.Sync);
            return TextRecognition.ReadPixels(sample).AsSpan().SequenceEqual(TextRecognition.ReadPixels(source, boundary))
                ? control : null;
        }

        TextLineRegion? Read(Strip s, Rectangle box, bool mono, Color? pen)
        {
            using var canvas = new Bitmap(s.W + 48, Cell);
            using var g = Graphics.FromImage(canvas);
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            using var format = CreateProofFormat();
            using var brush = new SolidBrush(Gray(s.Pen));
            string family = mono ? "Consolas" : "Segoe UI";
            TextLineRegion? winner = null;
            foreach (int px in Enumerable.Range(10, 16).Where(n => Math.Abs(n * (mono ? .8 : .72) - s.H) <= 1.7))
            {
                token.ThrowIfCancellationRequested();
                using var font = new Font(family, px, GraphicsUnit.Pixel);
                var key = (family, px, s.Paper, s.Pen);
                if (!atlases.TryGetValue(key, out var atlas))
                {
                    if (atlases.Count >= 16) return null;
                    atlases[key] = atlas = MakeAtlas(font, g.TextRenderingHint, s.Paper, brush, format, true);
                }
                int Pair(char a, char b) => CellWidth(g, string.Concat(a,b), font) -
                    CellWidth(g, a.ToString(), font) - CellWidth(g, b.ToString(), font);
                bool matched = false;
                bool Proof(string value)
                {
                    if (!VerifyNativeInk(source, s, value, font, canvas, g, box, pen, header: true)) return false;
                    matched = true;
                    return true;
                }
                var text = Decode(s, atlas, Proof, budget, token, Pair);
                if (budget.Exhausted || matched && text == null) return null;
                if (text == null) continue;
                if (winner != null && winner.Text != text ||
                    Words(s, text, font, g, format, true) is not { Count: > 0 } words) return null;
                winner = new TextLineRegion { Text = text, Bounds = s.Area, RecognitionClipBounds = box };
                winner.Words.AddRange(words);
            }
            return winner;
        }
    }
}
