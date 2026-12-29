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
    // Compact ClearType labels can have a one-pixel gap between words.
    // Retain all characters. Test a single space at each possible boundary
    // only after two other full labels establish the same printed face.
    internal static void RecoverWordSpacing(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!result.Available || result.IsCodeLayout || result.DetectedGrid != null ||
            result.Lines.Count is < 6 or > 160 || Math.Abs(result.TextAngle ?? 0) > 1) return;
        var strips = new List<Strip>();
        foreach (var line in result.Lines)
        {
            if (line.Text.Length is < 4 or > 36 || line.Bounds.Width is < 20 or > 260 ||
                line.Bounds.Height is < 7 or > 17 || line.Text.Count(char.IsAsciiLetter) < 3 ||
                line.Text.Any(c => c is < ' ' or > '~') || line.Text.Contains("  ", StringComparison.Ordinal) ||
                !line.RecognitionClipBounds.IsEmpty || line.Words.Any(w => w.Footprint != null) ||
                line.Text != string.Join(" ", line.Words.Select(w => w.Text))) continue;
            var box = Rectangle.Inflate(Rectangle.Ceiling(line.Bounds), 4, 4);
            if (!new Rectangle(Point.Empty, source.Size).Contains(box) ||
                line.ExcludedGraphicBounds.IntersectsWith(box) ||
                result.ProtectedGraphics.Any(mark => mark.IntersectsWith(box)) ||
                result.Lines.Any(other => other != line && other.Bounds.IntersectsWith(box)) ||
                Crop(source, line, box) is not { } s || s.Ink.Distinct().Take(9).Count() is < 5 or > 8)
                continue;
            strips.Add(s);
        }
        if (strips.Count < 3) return;
        using var format = CreateProofFormat(StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces);
        using var canvas = new Bitmap(strips.Max(s => s.W) + 64, Cell);
        using var g = Graphics.FromImage(canvas);
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        var updates = new List<(Strip Strip, string Value, List<TextWordRegion> Words)>();
        int remaining = 480;
        foreach (var group in strips.GroupBy(s => (s.Paper, s.Pen)).Where(g => g.Count() >= 3)
                     .OrderByDescending(g => g.Count()).Take(2))
        {
            token.ThrowIfCancellationRequested();
            var cells = group.ToList();
            if (Identify(cells, format, token) is not { Hint: TextRenderingHint.ClearTypeGridFit } face) continue;
            using var font = new Font(face.Family, face.Size, GraphicsUnit.Pixel);
            using var brush = new SolidBrush(Gray(group.Key.Pen));
            float space = g.MeasureString(" ", font, 4096, format).Width;
            var pending = new List<(Strip Cell, byte[] Pixels)>();
            var samples = cells.Select(s => (Cell: s, Pixels: TextRecognition.ReadPixels(source, s.Area))).ToArray();
            // A fully covered ClearType edge can extend one shade past
            // the brush. Test both brushes against the unchanged pixels.
            foreach (var tone in Tones(cells[0], face.Hint))
            {
                brush.Color = Gray(tone.Pen);
                var anchors = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (s, pixels) in samples)
                {
                    token.ThrowIfCancellationRequested();
                    if (Matches(s, pixels, s.Row.Text, -1)) anchors.Add(s.Row.Text);
                    else pending.Add((s, pixels));
                }
                if (anchors.Count >= 2) break;
                pending.Clear();
            }
            foreach (var (s, pixels) in pending)
            {
                string raw = s.Row.Text;
                if (remaining < raw.Length || Math.Abs(g.MeasureString(raw, font, 4096, format).Width +
                        space - s.W) > 4) continue;
                string? selected = null;
                for (int i = 1; i < raw.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    if (raw[i - 1] == ' ' || raw[i] == ' ') continue;
                    string value = raw.Insert(i, " ");
                    if (!Matches(s, pixels, value, i)) continue;
                    if (selected != null) { selected = null; break; }
                    selected = value;
                }
                if (selected == null || Words(s, selected, font, g, format) is not { Count: > 1 } words ||
                    string.Join(" ", words.Select(w => w.Text)) != selected) continue;
                updates.Add((s, selected, words));
            }

            bool Matches(Strip s, byte[] pixels, string value, int split)
            {
                if (--remaining < 0) return false;
                g.Clear(Gray(s.Paper));
                g.DrawString(value, font, brush, Pad, Pad, format);
                g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
                int width = s.W + 32;
                var proof = TextRecognition.ReadPixels(canvas, new Rectangle(0, 0, width, Cell));
                var box = Bounds(proof, width, 0, width, s.Paper);
                if (box.Size != s.Area.Size || box.Right >= width - 1 || box.Bottom >= Cell - 1) return false;
                // Require every channel at and around the gap. A small
                // ClearType shift elsewhere can only affect existing ink
                // in unchanged characters. Anchors must match exactly.
                float gap = split < 0 ? 0 : Pad - box.Left + space / 2 +
                    g.MeasureString(value[..split], font, 4096, format).Width;
                int edges = 0;
                for (int y = 0; y < s.H; y++)
                for (int x = 0; x < s.W; x++)
                {
                    int a = 4 * (y * s.W + x), b = 4 * ((box.Y + y) * width + box.X + x);
                    if (pixels.AsSpan(a, 4).SequenceEqual(proof.AsSpan(b, 4))) continue;
                    if (split < 0 || Math.Abs(x - gap) <= Math.Max(4, space * 1.5) || ++edges > 4 ||
                        pixels[a + 3] != 255 || proof[b + 3] != 255 ||
                        pixels.AsSpan(a, 3).IndexOfAnyExcept(s.Paper) < 0 ||
                        proof.AsSpan(b, 3).IndexOfAnyExcept(s.Paper) < 0) return false;
                    for (int k = 0; k < 3; k++)
                        if (Math.Abs(pixels[a + k] - proof[b + k]) * 4 > Math.Abs(s.Pen - s.Paper)) return false;
                }
                return true;
            }
        }
        token.ThrowIfCancellationRequested();
        foreach (var (strip, value, words) in updates)
        {
            strip.Row.Text = value;
            strip.Row.Bounds = strip.Area;
            strip.Row.Words.Clear();
            strip.Row.Words.AddRange(words);
        }
        if (updates.Count != 0) result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
    }
}
