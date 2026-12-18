#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static class OcrInlineNumberRecovery
{
    // Inspect only small, unrotated, isolated words. Do not change a digit
    // based on context alone or rely on a dictionary of known versions.
    internal static int Recover(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!result.Available || result.DetectedGrid != null || result.IsCodeLayout ||
            result.Lines.Count > 512 || Math.Abs(result.TextAngle ?? 0) > 2) return 0;
        int budget = 32, changed = 0;
        foreach (var line in result.Lines)
        {
            token.ThrowIfCancellationRequested();
            if (budget == 0) break;
            if (line.Words.Count is < 2 or > 128 || line.Text.Length > 1024 ||
                !line.RecognitionClipBounds.IsEmpty || !line.ExcludedGraphicBounds.IsEmpty) continue;
            bool dirty = false;
            for (int i = 0; i < line.Words.Count && budget > 0; i++)
            {
                var word = line.Words[i];
                string value = word.Text;
                bool clock = value == "9M" && i > 0 &&
                    DateTime.TryParseExact(line.Words[i - 1].Text, "h:mm", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out _);
                if (!clock && (value.Length is < 4 or > 12 || value[0] == '.' || value[^1] == '.' ||
                    value.Count(c => c == '.') != 1 || !value.All(c => char.IsAsciiDigit(c) || c == '.'))) continue;
                budget--;
                if (!dirty && line.Text != string.Join(" ", line.Words.Select(w => w.Text))) break;
                if (result.ProtectedGraphics.Any(g => g.IntersectsWith(word.Bounds))) continue;
                var replacement = Inspect(source, word.Bounds, value, clock);
                if (replacement == null) continue;
                word.Text = replacement;
                dirty = true;
            }
            if (!dirty) continue;
            line.Text = string.Join(" ", line.Words.Select(w => w.Text));
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            changed++;
        }
        return changed;
    }

    private static string? Inspect(Bitmap source, RectangleF bounds, string value, bool clock)
    {
        if (bounds.Width is < 10 or > 210 || bounds.Height is < 8 or > 26 ||
            !new RectangleF(Point.Empty, source.Size).Contains(bounds)) return null;
        var area = Rectangle.Inflate(Rectangle.Round(bounds), 2, 2);
        if (!new Rectangle(Point.Empty, source.Size).Contains(area)) return null;
        byte[] pixels = TextRecognition.ReadPixels(source, area);
        int background = pixels[1], peak = 0;
        int Contrast(int x, int y) => Math.Abs(pixels[(y * area.Width + x) * 4 + 1] - background);
        for (int y = 0; y < area.Height; y++)
        for (int x = 0; x < area.Width; x++)
        {
            int contrast = Contrast(x, y);
            if (pixels[(y * area.Width + x) * 4 + 3] != 255 ||
                (contrast > 16 && (x == 0 || y == 0 || x == area.Width - 1 || y == area.Height - 1))) return null;
            peak = Math.Max(peak, contrast);
        }
        if (peak < 48) return null;
        bool Ink(int x, int y) => Contrast(x, y) * 100 >= peak * 35;

        // A clear blank column must separate every individual glyph.
        var glyphs = new List<Rectangle>();
        int left = -1, top = area.Height, bottom = -1;
        for (int x = 0; x < area.Width; x++)
        {
            bool any = false;
            for (int y = 0; y < area.Height; y++)
            {
                if (!Ink(x, y)) continue;
                if (left < 0) left = x;
                top = Math.Min(top, y);
                bottom = Math.Max(bottom, y);
                any = true;
            }
            if (any || left < 0) continue;
            glyphs.Add(Rectangle.FromLTRB(left, top, x, bottom + 1));
            left = -1;
            top = area.Height;
            bottom = -1;
        }
        if (clock)
        {
            if (glyphs.Count != 2) return null;
            var p = glyphs[0];
            var m = glyphs[1];
            if (p.Width < 4 || p.Height < 8 || m.Width < p.Width ||
                Math.Abs(p.Height - m.Height) > 1 || Math.Abs(p.Top - m.Top) > 1) return null;
            // A P has a full left stem and a closed upper bowl but no lower
            // stroke to the right. The descending stroke of a 9 fails this.
            int cross = -1;
            for (int y = p.Top; y < p.Bottom; y++)
            {
                if (!Ink(p.Left, y)) return null;
                if (y >= p.Bottom - p.Height / 4)
                    for (int x = p.Left + p.Width / 2; x < p.Right; x++)
                        if (Ink(x, y)) return null;
                if (y >= p.Top + p.Height / 2 && Ink(p.Left + p.Width / 2, y)) cross = y;
            }
            int middle = p.Left + p.Width / 2, inside = p.Top + p.Height / 3;
            return cross > inside && Ink(middle, p.Top) && !Ink(middle, inside) &&
                Ink(p.Right - 1, inside) ? "PM" : null;
        }
        // Both separators must look like the same small baseline mark,
        // with a full-height digit on either side. Keep all digits verbatim.
        if (glyphs.Count != value.Length + 1) return null;
        int height = glyphs.Max(g => g.Height), baseline = glyphs.Max(g => g.Bottom);
        var dots = new List<int>();
        for (int i = 0; i < glyphs.Count; i++)
        {
            var g = glyphs[i];
            if (baseline - g.Bottom > 1) return null;
            if (g.Height * 4 >= height * 3) continue;
            if (i == 0 || i == glyphs.Count - 1 || g.Width * 4 > height ||
                g.Height < 2 || g.Height * 4 > height || Math.Abs(g.Width - g.Height) > 1) return null;
            dots.Add(i);
        }
        if (dots.Count != 2 || dots[1] - dots[0] < 2 ||
            Math.Abs(glyphs[dots[0]].Width - glyphs[dots[1]].Width) > 1 ||
            glyphs[dots[0]].Height != glyphs[dots[1]].Height) return null;
        int known = value.IndexOf('.');
        if (known == dots[0]) return value.Insert(dots[1], ".");
        if (known == dots[1] - 1) return value.Insert(dots[0], ".");
        return null;
    }
}
