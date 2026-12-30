#nullable enable
using System;
using System.Drawing;
using System.Linq;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // Some fonts use old-style numerals. A zero may be the same height as
    // a lowercase o. Preserve an existing numeric reading only when the
    // original token reproduces the whole crop and its alternative does not.
    internal static bool WouldReplaceVerifiedNumber(TextLineRegion prior, TextLineRegion replacement, Bitmap? source)
    {
        if (source == null || prior.Text.Length != replacement.Text.Length ||
            prior.Words.Count != replacement.Words.Count) return false;
        int pos = prior.Text.AsSpan().CommonPrefixLength(replacement.Text);
        if (pos == prior.Text.Length || prior.Text[pos] != '0' || replacement.Text[pos] is not ('o' or 'O') ||
            !prior.Text.AsSpan(pos + 1).SequenceEqual(replacement.Text.AsSpan(pos + 1))) return false;

        for (int i = 0; i < prior.Words.Count; i++)
        {
            var original = prior.Words[i];
            var other = replacement.Words[i];
            if (original.Text == other.Text) continue;
            string digits = original.Text;
            if (digits.Length is < 2 or > 16 || !digits.All(char.IsAsciiDigit) ||
                other.Text.Length != digits.Length || original.Footprint != null ||
                other.Bounds.Width is < 5 or > 240 || other.Bounds.Height is < 5 or > 26) return false;
            int diff = digits.AsSpan().CommonPrefixLength(other.Text);
            if (digits[diff] != '0' || other.Text[diff] is not ('o' or 'O') ||
                !digits.AsSpan(diff + 1).SequenceEqual(other.Text.AsSpan(diff + 1))) return false;

            var intersection = RectangleF.Intersect(original.Bounds, other.Bounds);
            if (intersection.Width < other.Bounds.Width * .7f || intersection.Height < other.Bounds.Height * .7f)
                return false;
            var box = Rectangle.Inflate(Rectangle.Round(other.Bounds), 2, 2);
            if (!new Rectangle(Point.Empty, source.Size).Contains(box) ||
                Crop(source, prior, box) is not { } run) return false;

            using var canvas = new Bitmap(run.W + 48, Cell);
            using var g = Graphics.FromImage(canvas);
            foreach (int size in Enumerable.Range(9, 20).Where(n => run.H >= .45 * n && run.H <= .86 * n))
            foreach (string name in new[] { "Segoe UI", "Arial", "Calibri", "Georgia", "Cambria", "Times New Roman" })
            {
                using var font = new Font(name, size, GraphicsUnit.Pixel);
                if (VerifyNativeInk(source, run, digits, font, canvas, g, box))
                    return !VerifyNativeInk(source, run, other.Text, font, canvas, g, box);
            }
            return false;
        }
        return false;
    }
}
