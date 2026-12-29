#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static class OcrPrintedToken
{
    // Recognized spelling and alternatives compete against the same opaque
    // crop. Require identical green-channel pixels for the entire token.
    // Fail closed if the original or two different alternatives can match.
    internal static string? Match(Bitmap source, Rectangle crop, string original, IReadOnlyList<string> choices,
        CancellationToken token)
    {
        byte[] pixels = TextRecognition.ReadPixels(source, crop);
        int bg = pixels[1], fg = bg;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            if (pixels[i + 3] != 255) return null;
            if (Math.Abs(pixels[i + 1] - bg) > Math.Abs(fg - bg)) fg = pixels[i + 1];
        }
        if (Math.Abs(fg - bg) < 100) return null;
        var ink = Extract(pixels, crop.Width);
        if (ink.IsEmpty) return null;
        using var model = new Bitmap(crop.Width + 48, 64);
        using var g = Graphics.FromImage(model);
        using var brush = new SolidBrush(Color.FromArgb(fg, fg, fg));
        using var format = OcrFontProof.CreateProofFormat();
        string? best = null;
        foreach (string face in new[] { "Segoe UI", "Calibri", "Arial", "Tahoma" })
        for (int size = Math.Max(9, ink.Height - 1); size <= Math.Min(32, ink.Height * 2); size++)
        {
            token.ThrowIfCancellationRequested();
            using var font = new Font(face, size, GraphicsUnit.Pixel);
            foreach (var mode in new[] { TextRenderingHint.ClearTypeGridFit, TextRenderingHint.AntiAliasGridFit })
            {
                g.TextRenderingHint = mode;
                // Measure with the hint being tested, independent of the previous font.
                if (choices.All(s => Math.Abs(g.MeasureString(s, font, 2048, format).Width - ink.Width) > 12)) continue;
                foreach (var text in choices.Prepend(original))
                {
                    g.Clear(Color.FromArgb(bg, bg, bg));
                    g.DrawString(text, font, brush, 6, 3, format);
                    g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
                    byte[] rendered = TextRecognition.ReadPixels(model, new Rectangle(Point.Empty, model.Size));
                    var area = Extract(rendered, model.Width);
                    if (area.Size != ink.Size) continue;
                    bool equal = true;
                    for (int y = 0; y < area.Height && equal; y++)
                    for (int x = 0; x < area.Width; x++)
                        if (pixels[4 * ((ink.Y + y) * crop.Width + ink.X + x) + 1] !=
                            rendered[4 * ((area.Y + y) * model.Width + area.X + x) + 1])
                        { equal = false; break; }
                    if (!equal) continue;
                    if (text == original || best != null && best != text) return null;
                    best = text;
                }
            }
        }
        return best;

        Rectangle Extract(byte[] data, int width)
        {
            int height = data.Length / (4 * width), x0 = width, y0 = height, x1 = -1, y1 = -1;
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                if (data[4 * (y * width + x) + 1] == bg) continue;
                x0 = Math.Min(x, x0);
                x1 = Math.Max(x, x1);
                y0 = Math.Min(y, y0);
                y1 = Math.Max(y, y1);
            }
            return x1 < x0 || x0 == 0 || x1 == width - 1 || y0 == 0 || y1 == height - 1
                ? Rectangle.Empty : Rectangle.FromLTRB(x0, y0, x1 + 1, y1 + 1);
        }
    }
}
