#nullable enable
using System;
using System.Drawing;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // RichEdit may distribute rounding across a line. Verify the complete
    // word including margins, where this does not shift later words.
    internal static void RecoverNativeStops(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        if (!result.Available || result.IsCodeLayout || result.DetectedGrid != null ||
            result.Lines.Count > 160 || !(Math.Abs(result.TextAngle ?? 0) <= .25)) return;
        int budget = 12;
        foreach (var line in result.Lines)
        {
            token.ThrowIfCancellationRequested();
            if (line.Words.Count is < 2 or > 64 || !line.ExcludedGraphicBounds.IsEmpty ||
                !line.RecognitionClipBounds.IsEmpty || !string.IsNullOrEmpty(line.AlternativeSpelling) ||
                line.Words.Any(w => w.Footprint != null || string.IsNullOrEmpty(w.Text)) ||
                line.Text != string.Join(" ", line.Words.Select(w => w.Text))) continue;
            for (int i = 0; i < line.Words.Count; i++)
            {
                var word = line.Words[i];
                var text = word.Text;
                if (text.Length is < 3 or > 32 || word.Bounds.Width is < 9 or > 360 ||
                    word.Bounds.Height is < 6 or > 26 || !line.Bounds.Contains(word.Bounds)) continue;
                int dash = text.IndexOf('-');
                string candidate;
                if (dash > 0 && dash + 1 < text.Length && char.IsAsciiDigit(text[dash-1]) &&
                    char.IsAsciiDigit(text[dash+1]) && text.LastIndexOf('-') == dash)
                    candidate = text[..dash] + "." + text[(dash+1)..];
                else if (i + 1 < line.Words.Count && char.IsAsciiLetterUpper(line.Words[i+1].Text[0]) &&
                    text.All(char.IsAsciiLetterLower))
                    candidate = text + ".";
                else continue;

                var box = Rectangle.FromLTRB((int)Math.Floor(word.Bounds.Left) - 2,
                    (int)Math.Floor(word.Bounds.Top) - 2, (int)Math.Ceiling(word.Bounds.Right) + 2,
                    (int)Math.Ceiling(word.Bounds.Bottom) + 2);
                if (!new Rectangle(Point.Empty, source.Size).Contains(box) ||
                    line.Words.Any(w => w != word && w.Bounds.IntersectsWith(box)) ||
                    result.ProtectedGraphics.Any(r => r.IntersectsWith(box)) ||
                    result.Lines.Any(l => l != line && l.Bounds.IntersectsWith(box)) ||
                    Crop(source, line, box) is not { } strip) continue;
                if (--budget < 0) return;
                if (!MatchesStop(source, strip, box, text, candidate, token)) continue;
                word.Text = candidate;
                line.Text = string.Join(" ", line.Words.Select(w => w.Text));
                result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            }
        }
    }

    private static bool MatchesStop(Bitmap image, Strip strip, Rectangle box, string original, string candidate,
        CancellationToken token)
    {
        using var canvas = new Bitmap(strip.W + 64, Cell);
        using var graphics = Graphics.FromImage(canvas);
        bool verified = false;
        foreach (var family in new[] { "Segoe UI", "Arial", "Tahoma", "Calibri", "Georgia", "Verdana" })
        foreach (int pt in Enumerable.Range(8, 10))
        {
            token.ThrowIfCancellationRequested();
            using var font = new Font(family, pt, GraphicsUnit.Point);
            if (font.Name != family) continue;
            if (VerifyNativeInk(image, strip, original, font, canvas, graphics, box)) return false;
            if (VerifyNativeInk(image, strip, candidate, font, canvas, graphics, box)) verified = true;
        }
        return verified;
    }
}
