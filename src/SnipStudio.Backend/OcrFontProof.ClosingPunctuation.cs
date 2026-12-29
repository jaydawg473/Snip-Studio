#nullable enable
using System;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // A closing quote or bracket can leave an isolated period outside the
    // provider's last word. Never infer punctuation from grammar. Require
    // the entire printed line, including the mark, to agree in all channels.
    internal static void RecoverClosingPunctuation(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        if (!result.Available || result.IsCodeLayout || result.DetectedGrid != null ||
            result.Lines.Count > 200 || !(Math.Abs(result.TextAngle ?? 0) <= .25)) return;
        var frame = new Rectangle(Point.Empty, source.Size);
        int candidateBudget = 4;
        foreach (var line in result.Lines)
        {
            token.ThrowIfCancellationRequested();
            if (line.Text.Length is < 3 or > 160 || line.Text[^1] is not ('"' or '”' or '’' or ')' or ']') ||
                line.Words.Count is < 1 or > 36 || !line.RecognitionClipBounds.IsEmpty ||
                !line.ExcludedGraphicBounds.IsEmpty || line.Words.Any(w => w.Footprint != null) ||
                line.Text != string.Join(" ", line.Words.Select(w => w.Text))) continue;

            var last = line.Words[^1];
            var box = Rectangle.Round(line.Bounds);
            if (!frame.Contains(box) || box.Width is < 12 or > 1120 || box.Height is < 7 or > 28 ||
                !line.Bounds.Contains(last.Bounds) || Math.Abs(last.Bounds.Right - box.Right) > 1) continue;
            var search = Rectangle.FromLTRB(box.Left - 4, box.Top - 4,
                box.Right + Math.Max(8, box.Height / 2), box.Bottom + 4);
            if (!frame.Contains(search) || result.ProtectedGraphics.Any(g => g.IntersectsWith(search)) ||
                result.Lines.Any(other => other != line && other.Bounds.IntersectsWith(search)) ||
                Crop(source, line, search) is not { } strip ||
                strip.Area.Right - box.Right is < 2 or > 9 ||
                Math.Abs(strip.Area.Left - box.Left) > 2 || Math.Abs(strip.Area.Top - box.Top) > 2 ||
                Math.Abs(strip.Area.Bottom - box.Bottom) > 2) continue;
            if (--candidateBudget < 0) break;
            if (!MatchesClosingPeriod(source, strip, line.Text + ".", token)) continue;

            var mark = Rectangle.Empty;
            for (int x = box.Right; x < strip.Area.Right; x++)
            for (int y = strip.Area.Top; y < strip.Area.Bottom; y++)
            {
                if (strip.Ink[(y - strip.Area.Y) * strip.W + x - strip.Area.X] == strip.Paper) continue;
                var pixel = new Rectangle(x, y, 1, 1);
                mark = mark.IsEmpty ? pixel : Rectangle.Union(mark, pixel);
            }
            if (mark.IsEmpty || mark.Top < box.Top + box.Height / 2) continue;
            last.Text += ".";
            last.Bounds = RectangleF.Union(last.Bounds, mark);
            line.Text += ".";
            line.Bounds = RectangleF.Union(line.Bounds, last.Bounds);
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
        }
    }

    private static bool MatchesClosingPeriod(Bitmap source, Strip strip, string printed, CancellationToken token)
    {
        // ClearType can push one color channel past the solid ink color at
        // an edge. Sample a real, repeated interior color for the re-render.
        var pixels = TextRecognition.ReadPixels(source, strip.Area);
        int ink = Enumerable.Range(0, strip.Ink.Length).Where(i => strip.Ink[i] == strip.Pen)
            .GroupBy(i => BitConverter.ToInt32(pixels, i * 4)).MaxBy(group => group.Count())!.Key;
        using var canvas = new Bitmap(strip.W + 48, Cell);
        using var graphics = Graphics.FromImage(canvas);
        using var format = CreateProofFormat(StringFormatFlags.NoWrap);
        foreach (int size in Enumerable.Range(10, 17).Where(n => n >= strip.H - 1 && n <= strip.H * 1.55)
            .OrderBy(n => Math.Abs(n - strip.H * 1.1)))
        {
            token.ThrowIfCancellationRequested();
            using var font = new Font("Segoe UI", size, GraphicsUnit.Pixel);
            foreach (var hint in new[] { TextRenderingHint.ClearTypeGridFit, TextRenderingHint.AntiAliasGridFit })
            {
                graphics.TextRenderingHint = hint;
                if (VerifyCellColors(source, strip, printed, font, canvas, graphics, format, Color.FromArgb(ink))) return true;
            }
        }
        return false;
    }
}
