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
    // Grid fitting can change the advance of a long proportional line
    // without changing its face. Require a matching prefix and a complete
    // color raster before accepting a single local edit.
    private static void RecoverSerifRuns(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        var frame = new Rectangle(Point.Empty, source.Size);
        int remaining = 20, renders = 1024;
        using var format = CreateProofFormat(StringFormatFlags.MeasureTrailingSpaces);
        using var sample = new Bitmap(96, Cell);
        using var small = Graphics.FromImage(sample);
        small.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        foreach (var line in result.Lines)
        {
            token.ThrowIfCancellationRequested();
            if (line.Text.Length is < 20 or > 140 || line.Words.Count is < 4 or > 30 ||
                line.Bounds.Width > 1400 || !line.RecognitionClipBounds.IsEmpty ||
                !line.ExcludedGraphicBounds.IsEmpty || line.Words.Any(w => w.Footprint != null) ||
                line.Text != string.Join(" ", line.Words.Select(w => w.Text))) continue;
            var box = Rectangle.Inflate(Rectangle.Ceiling(line.Bounds), 4, 2);
            if (!frame.Contains(box) || result.ProtectedGraphics.Any(r => r.IntersectsWith(box)) ||
                result.Lines.Any(l => l != line && l.Bounds.IntersectsWith(box)) ||
                Crop(source, line, box) is not { } strip || strip.H is < 9 or > 24) continue;
            if (--remaining < 0 || renders <= 0) break;
            bool bars = line.Words.Skip(1).SkipLast(1).Count(w => w.Text is "I" or "l" or "/" or "|") >= 2;
            if (!bars && line.Text.Count(char.IsLetter) < 20) continue;
            using var canvas = new Bitmap(strip.W + 96, Cell);
            using var g = Graphics.FromImage(canvas);
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            var style = bars ? FontStyle.Italic : FontStyle.Regular;
            bool updated = false;
            foreach (var name in new[] { "Georgia", "Cambria", "Times New Roman" })
            foreach (int size in Enumerable.Range(10, 16).OrderBy(n => Math.Abs(n - strip.H)).Take(6))
            {
                token.ThrowIfCancellationRequested();
                if (updated) break;
                using var font = new Font(name, size, style, GraphicsUnit.Pixel);
                if (font.Name != name || !HasAnchor(strip, line.Text, font,
                    new DesktopFace(name, size, style, false, false), sample, small, format)) continue;
                if (bars)
                {
                    updated = ReadSerifBars(source, strip, font, canvas, g, format);
                    continue;
                }
                var original = TextRecognition.ReadPixels(source, strip.Area);
                var bg = source.GetPixel(strip.Area.X - 2, strip.Area.Y);
                int darkest = Enumerable.Range(0, strip.Ink.Length).Where(i => strip.Ink[i] == strip.Pen)
                    .GroupBy(i => BitConverter.ToInt32(original, i * 4)).MaxBy(group => group.Count())!.First();
                using var brush = new SolidBrush(Color.FromArgb(BitConverter.ToInt32(original, darkest * 4)));
                var faces = new Dictionary<int, Font>();
                string? found = null;
                int changed = -1;
                bool reject = false;
                try
                {
                    foreach (var (index, word) in SerifAlternates(line, font, g, format))
                    {
                        token.ThrowIfCancellationRequested();
                        if (reject || renders <= 0) break;
                        string value = string.Join(" ", line.Words.Select((w, i) => i == index ? word : w.Text));
                        float measure = g.MeasureString(value, font, 4096, format).Width;
                        if (Math.Abs(measure - strip.W) > size) continue;
                        int estimate = (int)Math.Round(20 * size * strip.W / measure);
                        foreach (int units in new[] { estimate, estimate - 1, estimate + 1, size * 20 }.Distinct())
                        {
                            if (Math.Abs(units - size * 20) > 9) continue;
                            if (--renders < 0) { reject = true; break; }
                            if (!faces.TryGetValue(units, out var fit))
                                faces.Add(units, fit = new Font(name, units / 20f, GraphicsUnit.Pixel));
                            g.Clear(bg);
                            g.DrawString(value, fit, brush, Pad, Pad, format);
                            g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
                            if (!SerifPixels(strip, original, bg, canvas)) continue;
                            if (index < 0 || found != null && (found != word || changed != index))
                                reject = true;
                            found = word;
                            changed = index;
                            break;
                        }
                    }
                }
                finally { foreach (var fit in faces.Values) fit.Dispose(); }
                if (reject || found == null || changed < 0 || renders <= 0) continue;
                var old = line.Words[changed];
                int split = found.IndexOf(' ');
                if (split > 0)
                {
                    float ratio = (g.MeasureString(found[..split], font, 4096, format).Width +
                        g.MeasureString(" ", font, 4096, format).Width / 2) /
                        g.MeasureString(found, font, 4096, format).Width;
                    var bounds = old.Bounds;
                    float x = (float)Math.Round(bounds.Left + bounds.Width * ratio);
                    if (x <= bounds.Left || x >= bounds.Right) continue;
                    old.Text = found[..split];
                    old.Bounds = RectangleF.FromLTRB(bounds.Left, bounds.Top, x, bounds.Bottom);
                    line.Words.Insert(changed + 1, new TextWordRegion { Text = found[(split + 1)..],
                        Bounds = RectangleF.FromLTRB(x, bounds.Top, bounds.Right, bounds.Bottom) });
                }
                else old.Text = found;
                updated = true;
            }
            if (!updated) continue;
            line.Text = string.Join(" ", line.Words.Select(w => w.Text));
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
        }
    }

    private static IEnumerable<(int Index, string Word)> SerifAlternates(TextLineRegion line,
        Font font, Graphics g, StringFormat format)
    {
        yield return (-1, "");
        for (int i = 0; i < line.Words.Count; i++)
        {
            var item = line.Words[i];
            string word = item.Text;
            if (word.Length is < 2 or > 20 || !word.Any(char.IsLetter) || word.Any(char.IsDigit)) continue;
            bool gap = item.Bounds.Width - g.MeasureString(word, font, 4096, format).Width >= 2.5;
            for (int j = 1; j < word.Length; j++)
            {
                bool pair = char.IsLetter(word[j - 1]) != char.IsLetter(word[j]) && j < word.Length - 1;
                if (!pair && (!gap || !char.IsLetter(word[j]) || !char.IsLetter(word[j - 1]))) continue;
                if (!pair) yield return (i, word.Insert(j, " "));
                for (char c = 'a'; c <= 'z'; c++)
                {
                    string trial = pair ? word[..(j - 1)] + c + word[(j + 1)..] : word.Insert(j, c.ToString());
                    if (Math.Abs(g.MeasureString(trial, font, 4096, format).Width - item.Bounds.Width) <= 1.6)
                        yield return (i, trial);
                }
            }
        }
    }

    // Shading can vary at two adjacent subpixel samples on a curved edge.
    // A differing paper/ink decision in any pixel invalidates the line.
    private static bool SerifPixels(Strip s, byte[] original, Color bg, Bitmap canvas)
    {
        var pixels = TextRecognition.ReadPixels(canvas);
        var rect = Bounds(pixels, canvas.Width, 0, canvas.Width, s.Paper);
        if (rect.Size != s.Area.Size) return false;
        int changes = 0;
        for (int y = 0; y < s.H; y++)
        for (int x = 0; x < s.W; x++)
        {
            int a = 4 * (y * s.W + x), b = 4 * ((rect.Y + y) * canvas.Width + rect.X + x);
            if (original.AsSpan(a, 3).SequenceEqual(pixels.AsSpan(b, 3))) continue;
            bool Paper(byte[] p, int k) => p[k] == bg.B && p[k + 1] == bg.G && p[k + 2] == bg.R;
            if (Paper(original, a) || Paper(pixels, b) || ++changes > 8) return false;
            for (int c = 0; c < 3; c++)
                if (Math.Abs(original[a + c] - pixels[b + c]) * 3 > Math.Abs(s.Pen - s.Paper)) return false;
        }
        return true;
    }

    // Independent words can have different advances. Require direct
    // color matches on two neighbour words and each individual separator.
    private static bool ReadSerifBars(Bitmap image, Strip strip, Font face, Bitmap canvas,
        Graphics g, StringFormat format)
    {
        // A thin bar may have no solid pixel of its own. Recover the
        // brush from the repeated interior shade of the whole line.
        var data = TextRecognition.ReadPixels(image, strip.Area);
        var ink = Color.FromArgb(Enumerable.Range(0, strip.Ink.Length).Where(i => strip.Ink[i] == strip.Pen)
            .GroupBy(i => BitConverter.ToInt32(data, i * 4)).MaxBy(group => group.Count())!.Key);
        var words = strip.Row.Words;
        int verified = 0;
        var replace = new List<TextWordRegion>();
        for (int i = 0; i < words.Count; i++)
        {
            var word = words[i];
            int x0 = i == 0 ? strip.Area.Left - 2 : (int)((words[i - 1].Bounds.Right + word.Bounds.Left) / 2);
            int x1 = i == words.Count - 1 ? strip.Area.Right + 2 :
                (int)Math.Ceiling((word.Bounds.Right + words[i + 1].Bounds.Left) / 2);
            if (x0 < 0 || x1 > image.Width || x1 - x0 < 3 || strip.Area.Top < 1 || strip.Area.Bottom >= image.Height ||
                Crop(image, strip.Row, Rectangle.FromLTRB(x0, strip.Area.Top - 1, x1, strip.Area.Bottom + 1))
                    is not { } cell) continue;
            bool Match(string text) => VerifyCellColors(image, cell, text, face, canvas, g, format, ink);
            if (word.Text.Length >= 2 && Match(word.Text)) verified++;
            if (i > 0 && i < words.Count - 1 && word.Text is "I" or "l" or "/" && Match("|") &&
                !new[] { "I", "l", "1", "/" }.Any(Match)) replace.Add(word);
        }
        if (verified < 2 || replace.Count == 0) return false;
        foreach (var word in replace) word.Text = "|";
        return true;
    }
}
