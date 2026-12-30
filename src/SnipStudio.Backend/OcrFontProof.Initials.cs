#nullable enable
using System;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // OCR sometimes marks a leading initial as an icon and also retains
    // it in the text. Never loosen the edit mask. Resolve the conflict
    // only when the whole caption, including that initial, matches in RGB.
    internal static void VerifyInitials(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        if (result.IsCodeLayout || result.ProtectedGraphics.Count is 0 or > 256 ||
            result.Lines.Count > 512 || Math.Abs(result.TextAngle ?? 0) > 1) return;
        int probes = 0;
        foreach (var row in result.Lines)
        {
            token.ThrowIfCancellationRequested();
            if (row.Words.Count != 2 || row.Words[0].Text is not [>= 'A' and <= 'Z', '.'] ||
                row.Text != row.Words[0].Text + " " + row.Words[1].Text ||
                row.Words.Any(w => w.Footprint != null) || row.Bounds.Width is < 20 or > 320 ||
                row.Bounds.Height is < 6 or > 24 || !row.RecognitionClipBounds.IsEmpty ||
                !row.ExcludedGraphicBounds.IsEmpty) continue;
            var initial = row.Words[0].Bounds;
            var mark = result.ProtectedGraphics.FirstOrDefault(initial.IntersectsWith);
            if (mark.IsEmpty || !RectangleF.Inflate(initial, 1, 1).Contains(mark) ||
                !RectangleF.Inflate(mark, 1, 1).Contains(initial)) continue;
            var box = Rectangle.Inflate(Rectangle.Round(row.Bounds), 3, 3);
            if (!new Rectangle(Point.Empty, source.Size).Contains(box) ||
                result.Lines.Any(l => l != row && l.Bounds.IntersectsWith(box) ||
                    !l.ExcludedGraphicBounds.IsEmpty && l.ExcludedGraphicBounds.IntersectsWith(box)) ||
                result.ProtectedGraphics.Any(g => g != mark && g.IntersectsWith(box)) ||
                Crop(source, row, box) is not { } strip || !((RectangleF)strip.Area).Contains(mark)) continue;
            if (++probes > 8) return;
            using var canvas = new Bitmap(strip.W + 32, Cell);
            using var draw = Graphics.FromImage(canvas);
            draw.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            using var face = FindCellFont(strip, canvas, draw, token);
            if (face != null && VerifyNativeInk(source, strip, row.Text, face, canvas, draw, box))
                result.ProtectedGraphics.Remove(mark);
        }
    }
}
