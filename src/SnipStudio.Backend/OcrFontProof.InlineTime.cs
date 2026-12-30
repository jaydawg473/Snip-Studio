#nullable enable
using System;
using System.Drawing;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // A colon and two narrow digits can be split into different OCR words.
    // The shape substitutions only propose a spelling. Prove both digits,
    // the colon, the hour and the intervening spacing together.
    internal static void ReviewInlineTimes(TextRecognitionResult result, Bitmap source,
        CancellationToken token, bool warnOnly)
    {
        token.ThrowIfCancellationRequested();
        if (!result.Available || result.IsCodeLayout || result.DetectedGrid != null ||
            result.Lines.Count > 256 || !(Math.Abs(result.TextAngle ?? 0) <= 1)) return;
        int remaining = 4;
        var frame = new Rectangle(Point.Empty, source.Size);
        foreach (var line in result.Lines)
        {
            token.ThrowIfCancellationRequested();
            if (line.Words.Count is < 2 or > 64 || line.Text.Length > 512 ||
                !line.Text.Contains(':') || !line.RecognitionClipBounds.IsEmpty ||
                !line.ExcludedGraphicBounds.IsEmpty || !string.IsNullOrEmpty(line.AlternativeSpelling) ||
                line.Text != string.Join(" ", line.Words.Select(w => w.Text))) continue;
            for (int i = 1; i < line.Words.Count; i++)
            {
                var hour = line.Words[i - 1];
                var minute = line.Words[i];
                string prefix = hour.Text;
                if (prefix.Length is < 2 or > 3 || prefix[^1] != ':' ||
                    !prefix[..^1].All(char.IsAsciiDigit) || (prefix.Length == 3 &&
                    (prefix[0] > '2' || prefix[0] == '2' && prefix[1] > '3')) ||
                    minute.Text.Length != 2 || hour.Footprint != null || minute.Footprint != null) continue;
                char a = Digit(minute.Text[0]), b = Digit(minute.Text[1]);
                if (a is < '0' or > '5' || !char.IsAsciiDigit(b)) continue;
                var left = hour.Bounds;
                var right = minute.Bounds;
                if (left.Width < 3 || right.Width < 3 || left.Height < 5 || right.Height < 5 ||
                    right.Left < left.Right - 1 || right.Left > left.Right + left.Height * .6 ||
                    Math.Abs(left.Bottom - right.Bottom) > 3) continue;
                var union = RectangleF.Union(left, right);
                if (!((RectangleF)frame).Contains(union) || union.Height > 28 || union.Width > 140) continue;
                var box = Rectangle.FromLTRB((int)Math.Floor(union.Left) - 2, (int)Math.Floor(union.Top) - 2,
                    (int)Math.Ceiling(union.Right) + 2, (int)Math.Ceiling(union.Bottom) + 2);
                if (!frame.Contains(box) || result.ProtectedGraphics.Any(g => g.IntersectsWith(box)) ||
                    result.Lines.Any(other => other != line && other.Bounds.IntersectsWith(union))) continue;
                if (remaining-- == 0) return;
                string candidate = prefix + a + b;
                if (!ProvenTime(source, line, box, candidate, prefix + " " + minute.Text, token)) continue;
                token.ThrowIfCancellationRequested();
                if (warnOnly)
                {
                    if (minute.Text[0] != a) Flag(minute, result, 0);
                    if (minute.Text[1] != b) Flag(minute, result, 1);
                    if (minute.Text[0] == a && minute.Text[1] == b)
                    {
                        Flag(hour, result, prefix.Length - 1);
                        Flag(minute, result, 0);
                    }
                    continue;
                }
                hour.Text = candidate;
                hour.Bounds = union;
                line.Words.RemoveAt(i);
                line.Text = string.Join(" ", line.Words.Select(w => w.Text));
                result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            }
        }

        static char Digit(char c) => c switch
        {
            'O' or 'o' => '0', 'I' or 'l' => '1', 'S' or 's' => '5', 'B' => '8', _ => c
        };
    }

    private static bool ProvenTime(Bitmap source, TextLineRegion line, Rectangle box, string candidate,
        string original, CancellationToken token)
    {
        if (Crop(source, line, box) is not { } run) return false;
        using var canvas = new Bitmap(run.W + 80, Cell);
        if (PrepareNativeInk(source, run, canvas, box) is not { } prepared) return false;
        using var g = Graphics.FromImage(canvas);
        foreach (var family in new[] { "Segoe UI", "Arial", "Tahoma", "Calibri", "Georgia", "Verdana", "Consolas" })
        for (int size = Math.Max(8, run.H); size <= Math.Min(28, run.H + 8); size++)
        {
            token.ThrowIfCancellationRequested();
            using var font = new Font(family, size, GraphicsUnit.Pixel);
            if (Math.Abs(CellWidth(g, candidate, font) - run.W) > 6 ||
                !VerifyPreparedInk(prepared, candidate, font, g)) continue;
            return !VerifyPreparedInk(prepared, original, font, g);
        }
        return false;
    }
}
