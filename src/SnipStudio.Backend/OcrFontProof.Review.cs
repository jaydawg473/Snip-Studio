#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // A fresh read can overrule an earlier vote only if one spelling
    // reproduces all pixels in the crop. Ties preserve existing warnings.
    internal static string? VerifyReviewWord(Bitmap image, TextLineRegion line, TextWordRegion word,
        HashSet<string> alternatives, CancellationToken token)
    {
        if (word.Footprint != null || word.Bounds.Width is < 2 or > 600 ||
            word.Bounds.Height is < 5 or > 28 || word.Text.Length > 80) return null;
        var box = Rectangle.Inflate(Rectangle.Round(word.Bounds), 2, 2);
        if (!new Rectangle(Point.Empty, image.Size).Contains(box)) return null;
        token.ThrowIfCancellationRequested();
        var run = Crop(image, line, box);
        if (run == null)
        {
            // A neighboring glyph can reach the outside of the two-pixel
            // padding. Only discard that column across an opaque, uniform
            // gutter outside the word. Never trim the word to make it fit.
            bool Gutter(int x)
            {
                var paper = image.GetPixel(x, box.Top);
                if (paper.A != 255) return false;
                for (int y = box.Top + 1; y < box.Bottom; y++)
                    if (image.GetPixel(x, y) != paper) return false;
                return true;
            }
            int left = box.Left, right = box.Right;
            if (left + 2 <= word.Bounds.Left && Gutter(left + 1)) left++;
            if (right - 2 >= word.Bounds.Right && Gutter(right - 2)) right--;
            if (left == box.Left && right == box.Right) return null;
            box = Rectangle.FromLTRB(left, box.Top, right, box.Bottom);
            run = Crop(image, line, box);
            if (run == null) return null;
        }
        using var canvas = new Bitmap(run.W + 80, Cell);
        if (PrepareNativeInk(image, run, canvas, box) is not { } prepared) return null;
        using var g = Graphics.FromImage(canvas);
        using var format = CreateProofFormat();

        bool TryLayout(Font font, TextRenderingHint hint, out string? match)
        {
            g.TextRenderingHint = hint;
            StringFormat? layout = hint == TextRenderingHint.SystemDefault ? null : format;
            bool Matches(string text) => VerifyPreparedInk(prepared, text, font, g, format: layout);
            match = Matches(word.Text) ? word.Text : null;
            foreach (string candidate in alternatives)
            {
                if (!Matches(candidate)) continue;
                if (match != null)
                {
                    match = null;
                    return true; // indistinguishable, retain the warning
                }
                match = candidate;
            }
            return match != null;
        }

        foreach (string name in new[] { "Segoe UI", "Arial", "Calibri", "Tahoma", "Consolas", "Georgia", "Cambria", "Times New Roman" })
        {
            token.ThrowIfCancellationRequested();
            using var basis = new Font(name, 16, GraphicsUnit.Pixel);
            g.TextRenderingHint = TextRenderingHint.SystemDefault;
            float width = g.MeasureString(word.Text, basis, 4096, format).Width;
            if (width < 1) continue;
            int estimate = (int)Math.Round(run.W * 16 / width);
            int radius = word.Text.Length <= 4 ? 5 : 2;
            for (int step = 0; step <= radius * 2; step++)
            {
                int size = estimate + (step % 2 == 0 ? step / 2 : -(step + 1) / 2);
                if (size is < 8 or > 30 || run.H < .38 * size || run.H > 1.2 * size) continue;
                using var font = new Font(name, size, GraphicsUnit.Pixel);
                if (TryLayout(font, TextRenderingHint.SystemDefault, out var match) ||
                    TryLayout(font, TextRenderingHint.AntiAliasGridFit, out match) ||
                    name == "Segoe UI" && TryLayout(font, TextRenderingHint.ClearTypeGridFit, out match))
                    return match;
            }
            // Native rich text often mixes regular body text and bold labels.
            // Try only plausible sizes and still compare every ARGB pixel.
            if (name != "Segoe UI") continue;
            for (int size = Math.Max(8, run.H); size <= Math.Min(30, run.H + 6); size++)
            {
                token.ThrowIfCancellationRequested();
                using var font = new Font(name, size, FontStyle.Bold, GraphicsUnit.Pixel);
                g.TextRenderingHint = TextRenderingHint.SystemDefault;
                if (Math.Abs(CellWidth(g, word.Text, font) - run.W) <= 6 &&
                    TryLayout(font, TextRenderingHint.SystemDefault, out var match)) return match;
            }
        }
        return null;
    }
}
