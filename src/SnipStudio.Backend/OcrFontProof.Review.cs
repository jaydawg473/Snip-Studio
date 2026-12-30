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
        if (!new Rectangle(Point.Empty, image.Size).Contains(box) ||
            Crop(image, line, box) is not { } run) return null;
        using var canvas = new Bitmap(run.W + 80, Cell);
        token.ThrowIfCancellationRequested();
        if (PrepareNativeInk(image, run, canvas, box) is not { } prepared) return null;
        using var g = Graphics.FromImage(canvas);
        using var format = CreateProofFormat();
        foreach (string name in new[] { "Segoe UI", "Arial", "Calibri", "Tahoma", "Consolas", "Georgia", "Cambria", "Times New Roman" })
        {
            token.ThrowIfCancellationRequested();
            using var basis = new Font(name, 16, GraphicsUnit.Pixel);
            float width = g.MeasureString(word.Text, basis, 4096, format).Width;
            if (width < 1) continue;
            int estimate = (int)Math.Round(run.W * 16 / width);
            // Narrow tokens have unreliable width estimates due to side bearings.
            int radius = word.Text.Length <= 4 ? 5 : 2;
            for (int step = 0; step <= radius * 2; step++)
            {
                int size = estimate + (step % 2 == 0 ? step / 2 : -(step + 1) / 2);
                if (size is < 8 or > 30 || run.H < .38 * size || run.H > 1.2 * size) continue;
                using var font = new Font(name, size, GraphicsUnit.Pixel);
                bool Matches(string text, StringFormat? layout) =>
                    VerifyPreparedInk(prepared, text, font, g, format: layout);
                foreach (var layout in new StringFormat?[] { null, format })
                {
                    // TextRenderer derives the GDI font quality from the
                    // graphics context. Do not carry a GDI+ hint into GDI.
                    g.TextRenderingHint = layout == null ? TextRenderingHint.SystemDefault : TextRenderingHint.AntiAliasGridFit;
                    string? found = Matches(word.Text, layout) ? word.Text : null;
                    foreach (string candidate in alternatives)
                    {
                        if (!Matches(candidate, layout)) continue;
                        if (found != null) return null;
                        found = candidate;
                    }
                    if (found != null) return found;
                }
            }
        }
        return null;
    }
}
