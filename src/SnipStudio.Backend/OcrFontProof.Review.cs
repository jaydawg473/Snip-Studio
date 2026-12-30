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
        HashSet<string> alternatives, CancellationToken token, int weakOffset = -1)
    {
        if (weakOffset >= word.Text.Length || word.Footprint != null || word.Bounds.Width is < 2 or > 600 ||
            word.Bounds.Height is < 5 or > 28 || word.Text.Length > 80) return null;
        var box = Rectangle.Inflate(Rectangle.Round(word.Bounds), 2, 2);
        if (!new Rectangle(Point.Empty, image.Size).Contains(box)) return null;
        token.ThrowIfCancellationRequested();
        // The outer padding can catch a neighboring subpixel that is
        // invisible in the green channel used by Crop. Trim only across
        // an opaque blank column fully outside the original word.
        bool SeparatedEdge(int edge, int inside)
        {
            var paper = image.GetPixel(inside, box.Top);
            if (paper.A != 255) return false;
            bool neighbor = false;
            for (int y = box.Top; y < box.Bottom; y++)
            {
                if (image.GetPixel(inside, y) != paper) return false;
                neighbor |= image.GetPixel(edge, y) != paper;
            }
            return neighbor;
        }
        int left = box.Left, right = box.Right;
        if (left + 2 <= word.Bounds.Left && SeparatedEdge(left, left + 1)) left++;
        if (right - 2 >= word.Bounds.Right && SeparatedEdge(right - 1, right - 2)) right--;
        box = Rectangle.FromLTRB(left, box.Top, right, box.Bottom);
        if (Crop(image, line, box) is not { } run) return null;
        using var canvas = new Bitmap(run.W + 80, Cell);
        if (PrepareNativeInk(image, run, canvas, box) is not { } prepared) return null;
        using var g = Graphics.FromImage(canvas);
        using var format = CreateProofFormat();

        using var label = StringFormat.GenericDefault;
        bool TryLayout(Font font, TextRenderingHint hint, out string? match, StringFormat? layout = null)
        {
            g.TextRenderingHint = hint;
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
            if (match == null) return false;
            if (weakOffset >= 0)
            {
                // A weak vote has no competing spelling. Do not suppress it
                // if another printable ASCII character could give these pixels.
                // Only test substitutions once the full word already matches.
                var letters = word.Text.ToCharArray();
                for (char c = '!'; c <= '~'; c++)
                {
                    token.ThrowIfCancellationRequested();
                    if (c == word.Text[weakOffset]) continue;
                    letters[weakOffset] = c;
                    if (!Matches(new string(letters))) continue;
                    match = null;
                    break;
                }
            }
            return true;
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
                    TryLayout(font, TextRenderingHint.AntiAliasGridFit, out match, format) ||
                    name == "Segoe UI" && (TryLayout(font, TextRenderingHint.ClearTypeGridFit, out match, format) ||
                        TryLayout(font, TextRenderingHint.ClearTypeGridFit, out match, label)))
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
