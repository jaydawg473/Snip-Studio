#nullable enable
using System;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // A caption can be split into two lines halfway through a word. The
    // bounding boxes only suggest a join. Require every pixel, including
    // bearings, spacing and the outer margins, to match the joined text.
    internal static void ReviewSplitCaption(TextRecognitionResult result, Bitmap source, CancellationToken token, bool warnOnly = false)
    {
        if (!result.Available || result.IsCodeLayout || result.DetectedGrid != null ||
            result.HasUncertainClippedText || result.Lines.Count is < 2 or > 256 ||
            !(Math.Abs(result.TextAngle ?? 0) <= 1)) return;
        int attempts = 0;
        for (int i = 1; i < result.Lines.Count + (warnOnly ? 1 : 0); i++)
        {
            token.ThrowIfCancellationRequested();
            var left = result.Lines[i-1];
            // During final review, reading order may have interleaved a
            // different column. Look for a neighbor in image coordinates.
            var right = warnOnly
                ? result.Lines.FirstOrDefault(l => l != left && l.Bounds.Left > left.Bounds.Left &&
                    l.Bounds.Left - left.Bounds.Right is >= -2 and <= 3 &&
                    Math.Abs(l.Bounds.Bottom - left.Bounds.Bottom) <= 5)
                : result.Lines[i];
            if (right == null) continue;
            if (!Eligible(left) || !Eligible(right) || !char.IsAsciiLetter(left.Text[^1]) ||
                !char.IsAsciiLetter(right.Text[0])) continue;
            var a = left.Words[^1];
            var b = right.Words[0];
            if (b.Bounds.Left - a.Bounds.Right is < -2 or > 3 ||
                Math.Abs(a.Bounds.Bottom - b.Bounds.Bottom) > 4 ||
                Math.Min(a.Bounds.Bottom, b.Bounds.Bottom) - Math.Max(a.Bounds.Top, b.Bounds.Top) < 5) continue;
            var full = RectangleF.Union(left.Bounds, right.Bounds);
            var box = Rectangle.Inflate(Rectangle.Round(full), 3, 2);
            if (box.Width is < 24 or > 1024 || box.Height is < 10 or > 33 ||
                !new Rectangle(Point.Empty, source.Size).Contains(box) ||
                result.ProtectedGraphics.Any(p => p.IntersectsWith(box)) ||
                result.Lines.Any(l => l != left && l != right && l.Bounds.IntersectsWith(box)) ||
                Crop(source, left, box) is not { } row) continue;
            if (++attempts > 4) return;
            string candidate = left.Text + right.Text;
            if (!Matches(row, box, candidate)) continue;
            token.ThrowIfCancellationRequested();
            if (warnOnly)
            {
                Flag(a, result, a.Text.Length - 1);
                Flag(b, result, 0);
                continue;
            }
            a.Text += b.Text;
            a.Bounds = RectangleF.Union(a.Bounds, b.Bounds);
            left.Words.AddRange(right.Words.Skip(1));
            left.Text = candidate;
            left.Bounds = full;
            result.Lines.RemoveAt(i);
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
        }

        static bool Eligible(TextLineRegion line) => line.Text.Length is > 0 and <= 100 &&
            line.Words.Count is > 0 and <= 20 && line.RecognitionClipBounds.IsEmpty &&
            line.ExcludedGraphicBounds.IsEmpty && string.IsNullOrEmpty(line.AlternativeSpelling) &&
            line.Words.All(w => w.Footprint == null && w.Text.Length != 0) &&
            line.Text == string.Join(" ", line.Words.Select(w => w.Text));

        bool Matches(Strip row, Rectangle box, string value)
        {
            using var canvas = new Bitmap(row.W + 64, Cell);
            using var draw = Graphics.FromImage(canvas);
            draw.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            using var normal = StringFormat.GenericDefault;
            foreach (string family in new[] { "Segoe UI", "Arial", "Calibri", "Tahoma" })
            foreach (FontStyle style in new[] { FontStyle.Bold, FontStyle.Regular })
            foreach (int px in Enumerable.Range(10, 18).OrderBy(n => Math.Abs(n - row.H * 1.1)).Take(8))
            {
                token.ThrowIfCancellationRequested();
                using var font = new Font(family, px, style, GraphicsUnit.Pixel);
                if (Math.Abs(draw.MeasureString(value, font).Width - row.W) > 20) continue;
                if (VerifyNativeInk(source, row, value, font, canvas, draw, box, format: normal) ||
                    VerifyNativeInk(source, row, value, font, canvas, draw, box)) return true;
            }
            return false;
        }
    }
}
