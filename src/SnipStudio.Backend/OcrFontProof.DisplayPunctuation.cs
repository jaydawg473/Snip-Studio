#nullable enable
using System;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // Typographic anti-aliasing uses different advances and edges from GDI.
    // Keep the provider's spelling unless the entire strip, not just the
    // disputed character, is uniquely reproduced in all three color channels.
    internal static void RecoverDisplayPunctuation(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        if (!result.Available || result.IsCodeLayout || result.DetectedGrid != null ||
            result.Lines.Count > 120 || !(Math.Abs(result.TextAngle ?? 0) <= .25)) return;
        var frame = new Rectangle(Point.Empty, source.Size);
        int remaining = 4;
        bool changed = false;
        foreach (var line in result.Lines)
        {
            token.ThrowIfCancellationRequested();
            if (line.Text.Length is < 3 or > 160 || line.Words.Count is < 1 or > 40 ||
                line.Bounds.Width is < 15 or > 1200 || line.Bounds.Height is < 10 or > 32 ||
                !line.RecognitionClipBounds.IsEmpty || !line.ExcludedGraphicBounds.IsEmpty ||
                line.Words.Any(w => w.Footprint != null)) continue;
            bool quotes = line.Text.Count(c => c == '"') == 2;
            var stems = line.Words.Skip(1).SkipLast(1).Where(w => w.Text is "I" or "l" or "1").ToArray();
            if ((!quotes && stems.Length != 1) || string.Join(" ", line.Words.Select(w => w.Text)) != line.Text)
                continue;
            var box = Rectangle.Ceiling(RectangleF.Inflate(line.Bounds, 4, 4));
            if (!frame.Contains(box) || result.ProtectedGraphics.Any(b => b.IntersectsWith(box)) ||
                result.Lines.Any(other => other != line && (other.Bounds.IntersectsWith(box) ||
                    other.ExcludedGraphicBounds.IntersectsWith(box))) ||
                Crop(source, line, box) is not { } strip || strip.H is < 10 or > 29) continue;

            string[] choices;
            if (quotes)
            {
                // The quote substitution is the first variant for a single pair.
                choices = [line.Text, TypesetVariants(line.Text).First()];
            }
            else
            {
                var stem = stems[0];
                if (stem.Bounds.Width > .35 * strip.H ||
                    Math.Abs(stem.Bounds.Top - strip.Area.Top) > 2 ||
                    Math.Abs(stem.Bounds.Bottom - strip.Area.Bottom) > 2) continue;
                choices = new[] { "|", "I", "l", "1" }.Select(mark =>
                    string.Join(" ", line.Words.Select(w => w == stem ? mark : w.Text))).ToArray();
            }
            if (--remaining < 0) break;
            string? winner = MatchDisplayPunctuation(source, strip, choices, token);
            if (winner == null || (!quotes && !winner.Contains('|'))) continue;
            var words = winner.Split(' ');
            if (words.Length != line.Words.Count) continue;
            for (int i = 0; i < words.Length; i++) line.Words[i].Text = words[i];
            line.Text = winner;
            changed = true;
        }
        if (changed) result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
    }

    private static string? MatchDisplayPunctuation(Bitmap source, Strip strip, string[] choices, CancellationToken token)
    {
        using var format = CreateProofFormat(StringFormatFlags.NoWrap);
        using var canvas = new Bitmap(strip.W + 64, Cell);
        using var g = Graphics.FromImage(canvas);
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        byte[] original = TextRecognition.ReadPixels(source, strip.Area);
        int ink = Array.IndexOf(strip.Ink, strip.Pen);
        var paper = source.GetPixel(strip.Area.Left - 1, strip.Area.Top);
        if (ink < 0 || paper.A != 255 || paper.G != strip.Paper) return null;
        using var brush = new SolidBrush(Color.FromArgb(BitConverter.ToInt32(original, ink * 4)));
        string? match = null;
        foreach (string family in new[] { "Segoe UI", "Segoe UI Semibold", "Arial", "Calibri", "Georgia", "Times New Roman" })
        foreach (var style in new[] { FontStyle.Regular, FontStyle.Bold })
        {
            token.ThrowIfCancellationRequested();
            using var sample = new Font(family, strip.H, style, GraphicsUnit.Pixel);
            if (sample.Name != family) continue;
            // Use the text advance only to narrow the size search. Ink bearings
            // and font hinting can change the estimate by a pixel or two.
            double estimate = strip.H * strip.W / g.MeasureString(choices[0], sample, 4096, format).Width;
            if (!double.IsFinite(estimate) || estimate is < 8 or > 32) continue;
            int center = (int)Math.Round(estimate);
            for (int px = Math.Max(9, center - 2); px <= Math.Min(30, center + 2); px++)
            {
                using var font = new Font(family, px, style, GraphicsUnit.Pixel);
                foreach (string proposal in choices)
                {
                    var extent = g.MeasureString(proposal, font, 4096, format);
                    if (extent.Height + Pad > Cell || Math.Abs(extent.Width - strip.W) > px * .6 + 3 ||
                        !Reproduces(proposal, font)) continue;
                    if (proposal == strip.Row.Text || match != null && match != proposal) return null;
                    match = proposal;
                }
            }
        }
        return match;

        bool Reproduces(string text, Font font)
        {
            g.Clear(paper);
            g.DrawString(text, font, brush, Pad, Pad, format);
            g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
            byte[] raster = TextRecognition.ReadPixels(canvas);
            var box = Bounds(raster, canvas.Width, 0, canvas.Width, strip.Paper);
            if (box.Size != strip.Area.Size || box.Bottom >= Cell) return false;
            int edges = 0;
            for (int y = 0; y < strip.H; y++)
            for (int x = 0; x < strip.W; x++)
            {
                int a = 4 * (y * strip.W + x);
                int b = 4 * ((box.Top + y) * canvas.Width + box.Left + x);
                if (original.AsSpan(a, 4).SequenceEqual(raster.AsSpan(b, 4))) continue;

                // Repeated renders can differ by one of GDI+'s 16 grayscale
                // levels on a neighboring letter. Keep the ink footprint and
                // the disputed marks exact, including all neighboring spaces.
                if (++edges > 4 || original[a + 1] == strip.Paper || original[a + 1] == strip.Pen ||
                    raster[b + 1] == strip.Paper || raster[b + 1] == strip.Pen ||
                    original[a + 3] != raster[b + 3] || NearMark(x + strip.Area.X)) return false;
                for (int c = 0; c < 3; c++)
                    if (Math.Abs(original[a + c] - raster[b + c]) > 16) return false;
            }
            return true;
        }

        bool NearMark(int x)
        {
            foreach (var word in strip.Row.Words)
            {
                if (x < word.Bounds.Left - 2 || x > word.Bounds.Right + 2) continue;
                if (word.Text is "I" or "1" or "l") return true;
                if (!word.Text.Contains('"')) continue;
                if (word.Text.StartsWith('"') && x - word.Bounds.Left <= strip.H ||
                    word.Text.EndsWith('"') && word.Bounds.Right - x <= strip.H ||
                    word.Text.Length > 2 && word.Text[1..^1].Contains('"')) return true;
            }
            return false;
        }
    }
}
