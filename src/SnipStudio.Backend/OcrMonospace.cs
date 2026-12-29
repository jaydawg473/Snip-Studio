#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using Line = global::SnipStudio.TextLineRegion;
using Recognition = global::SnipStudio.TextRecognitionResult;

namespace SnipStudio.WinUI.Backend;

// A fixed-width editor places punctuation on the same column grid as letters.
// Verify the actual glyphs on that grid. Reject a non-match rather than predict
// language syntax, close a delimiter, or silently change a digit.
internal static class OcrMonospace
{
    private static readonly string[] Fonts = ["Consolas", "Cascadia Mono", "Courier New", "Lucida Console", "Cascadia Code"];
    private sealed record Band(int Top, int Bottom, int Left, int Right, uint[] Columns);
    private sealed record Glyph(char Value, uint[] Columns);
    private sealed record Alphabet(double Advance, Glyph[] Glyphs, int Width);

    // The recognition snapshot stays immutable across sequential probes.
    // The OCR evidence can change, so reuse only this channel, never a
    // recognition result or a trial raster, even one with the same size.
    internal sealed class GreenPlane(Bitmap snapshot)
    {
        private byte[]? pixels;
        internal bool IsValueCreated => pixels != null;
        internal byte[] Read(Bitmap image) =>
            ReferenceEquals(image, snapshot) ? (pixels ??= Green(image)) : Green(image);
    }

    internal static List<Line>? TryRead(Recognition primary, Bitmap image, CancellationToken token,
        GreenPlane? plane = null)
    {
        token.ThrowIfCancellationRequested();
        try { return MatchImage(primary, image, token, plane); }
        catch (Exception e) when (e is ArgumentException or ExternalException or InvalidOperationException)
        {
            // Missing font resources or an unsupported bitmap must not discard the native read.
            return null;
        }
    }

    private static List<Line>? MatchImage(Recognition primary, Bitmap image, CancellationToken token, GreenPlane? plane)
    {
        if (!primary.Available || primary.DetectedGrid != null || primary.ProtectedGraphics.Count != 0 ||
            primary.Lines.Count is < 2 or > 256 || image.Width > 2560 || image.Height > 1440 ||
            primary.Lines.Any(l => !l.ExcludedGraphicBounds.IsEmpty || !l.RecognitionClipBounds.IsEmpty) ||
            !primary.Lines.Any(l => l.Text.IndexOfAny([';', '(', '{', '=', '[', '$', '"', ')', '_']) >= 0)) return null;

        byte[] pixels = plane?.Read(image) ?? Green(image);
        int bg = pixels[0];
        int fg = bg > 127 ? pixels.Min() : pixels.Max();
        if (Math.Abs(fg - bg) < 80) return null;
        var bands = FindBands(pixels, image.Width, image.Height, bg, fg);
        if (bands == null || bands.Count < 2 || bands.Count > 64) return null;
        int left = bands.Min(b => b.Left);
        int span = bands.Max(b => b.Right) - left;
        int height = bands.Max(b => b.Bottom - b.Top);
        if (height is < 7 or > 28) return null;
        var widths = primary.Lines.SelectMany(l => l.Words).Where(w => w.Text.Length >= 2)
            .Select(w => w.Bounds.Width / w.Text.Length).Order().ToArray();
        if (widths.Length < 2) return null;
        double pitch = widths[(widths.Length * 2) / 3];
        var ordered = bands.OrderByDescending(b => b.Right - b.Left).ToArray();
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
        // The alphabet is generated locally, never from the benchmark text.
        foreach (string name in Fonts)
        {
            using var family = new Font(name, 16, GraphicsUnit.Pixel);
            if (!string.Equals(family.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            // Some fonts draw braces, descenders and underscores outside the em square.
            for (int size = Math.Max(height - 3, 10); size <= Math.Min(30, height * 1.5 + 1); size++)
            {
                token.ThrowIfCancellationRequested();
                using var font = new Font(family.FontFamily, size, GraphicsUnit.Pixel);
                using var canvas = new Bitmap(96, 40);
                using var g = Graphics.FromImage(canvas);
                double advance = g.MeasureString(new string('M', 32), font, 2048, format).Width / 32d;
                if (advance < 5 || advance > 21 || Math.Abs(advance - pitch) > advance * .42) continue;
                foreach (var mode in new[] { TextRenderingHint.AntiAliasGridFit, TextRenderingHint.ClearTypeGridFit })
                {
                    g.TextRenderingHint = mode;
                    using var brush = new SolidBrush(Color.FromArgb(fg, fg, fg));
                    var offsets = Align(primary, ordered, left, advance, canvas, g, font, format, bg, fg, brush);
                    if (offsets.Count == 0) continue;
                    var alphabet = RenderAlphabet(font, format, mode, advance, bg, fg, span);
                    foreach (int x in offsets)
                    {
                        if (Read(ordered[0], alphabet, x, font, format, mode, bg, fg) is not { } first) continue;
                        var lines = new List<Line> { first };
                        foreach (var band in ordered.Skip(1))
                        {
                            token.ThrowIfCancellationRequested();
                            if (Read(band, alphabet, x, font, format, mode, bg, fg) is not { } next) break;
                            lines.Add(next);
                        }
                        if (lines.Count != bands.Count) continue;
                        lines.Sort((a, b) => a.Bounds.Top.CompareTo(b.Bounds.Top));
                        if (lines.Sum(l => l.Text.Count(char.IsLetterOrDigit)) < 12 ||
                            lines.Count(l => l.Text.IndexOfAny([';', '(', '{', '=', ':', '[', '$', '"', '_', ')']) >= 0) < 2)
                            return null;
                        return lines;
                    }
                }
            }
        }
        return null;
    }

    internal static byte[] Green(Bitmap bitmap)
    {
        int width = bitmap.Width;
        var green = new byte[width * bitmap.Height];
        var row = new byte[width * 4];
        var bits = bitmap.LockBits(new Rectangle(Point.Empty, bitmap.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (int y = 0; y < bitmap.Height; y++)
            {
                Marshal.Copy(bits.Scan0 + y * bits.Stride, row, 0, row.Length);
                for (int x = 0; x < width; x++)
                {
                    if (row[4 * x + 3] != 255) return new byte[green.Length];
                    green[y * width + x] = row[4 * x + 1];
                }
            }
        }
        finally { bitmap.UnlockBits(bits); }
        return green;
    }

    private static List<Band>? FindBands(byte[] pixels, int width, int height, int bg, int fg)
    {
        var result = new List<Band>();
        int threshold = Math.Abs(bg - fg) * 4 / 10;
        int top = -1, last = -1, left = width, right = 0;
        for (int y = 0; y < height + 4; y++)
        {
            if (y < height)
                for (int x = 0; x < width; x++)
                {
                    if (Math.Abs(pixels[y * width + x] - bg) < threshold) continue;
                    if (top < 0) top = y;
                    last = y;
                    left = Math.Min(left, x);
                    right = Math.Max(right, x + 1);
                }
            if (top < 0 || y - last < 4) continue;
            if (last - top >= 31 || left == 0 || right == width || result.Count >= 64) return null;
            uint[] columns = new uint[width];
            for (int yy = top; yy <= last; yy++)
                for (int xx = left; xx < right; xx++)
                    if (Math.Abs(pixels[yy * width + xx] - bg) >= threshold)
                        columns[xx] |= 1u << (yy - top);
            result.Add(new(top, last + 1, left, right, columns));
            top = -1;
            left = width;
            right = 0;
        }
        return result;
    }

    // Require a real word at the left margin to agree with the candidate
    // face, size, rendering mode and baseline before considering its glyphs.
    private static HashSet<int> Align(Recognition primary, Band[] bands, int left, double advance,
        Bitmap canvas, Graphics g, Font font, StringFormat format, int bg, int fg, Brush brush)
    {
        var offsets = new HashSet<int>();
        // Prefixes and delimiters often recur on several rows. Keep the
        // rendered sample only for this face, size, hint and color pair.
        // Every row must still independently pass the alignment test.
        var samples = new Dictionary<string, (uint[] Columns, int Ink)>(StringComparer.Ordinal);
        foreach (var first in primary.Lines.SelectMany(line => line.Words)
            .Where(w => w.Text.Length >= 2 && w.Bounds.Left < left + advance * .8).Take(6))
        {
            var band = bands.FirstOrDefault(b => first.Bounds.Top < b.Bottom && first.Bounds.Bottom > b.Top);
            if (band == null) continue;
            Match(band, first.Text[..Math.Min(4, first.Text.Length)]);
            if (offsets.Count == 0 && first.Text.Length > 2)
                Match(band, first.Text[..2]);
        }
        // Indented structured data may have only a delimiter at column
        // zero. Require its shape and the following complete grid to agree.
        if (offsets.Count == 0)
            foreach (var band in bands.Where(b => b.Right - left <= advance * 1.2).Take(2))
                foreach (char c in "{}[]") Match(band, c.ToString());
        if (offsets.Count == 0)
            foreach (var band in bands.Where(b => b.Left - left < advance * .75).Take(3))
                foreach (char c in "$#@") Match(band, c.ToString());
        return offsets;

        (uint[] Columns, int Ink) Render(string sample)
        {
            int width = (int)Math.Floor(sample.Length * advance) - 1;
            g.Clear(Color.FromArgb(bg, bg, bg));
            g.DrawString(sample, font, brush, 4, 0, format);
            g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
            var pixels = Green(canvas);
            int ink = 0;
            var columns = new uint[width];
            for (int y = 0; y < 32; y++)
                for (int x = 1; x < width; x++)
                    if (Math.Abs(pixels[y * canvas.Width + 4 + x] - bg) >= Math.Abs(bg - fg) * 4 / 10)
                    {
                        columns[x] |= 1u << y;
                        ink++;
                    }
            return (columns, ink);
        }

        void Match(Band band, string sample)
        {
            if (!samples.TryGetValue(sample, out var raster))
                samples.Add(sample, raster = Render(sample));
            var (columns, ink) = raster;
            if (ink < 4) return;
            int width = columns.Length;
            for (int origin = left; origin >= Math.Max(0, left - (int)(advance * .75)); origin--)
            {
                if (origin + width > band.Columns.Length) continue;
                for (int dy = 0; dy <= 32 - (band.Bottom - band.Top); dy++)
                {
                    int diff = 0;
                    for (int k = 1; k < width && diff <= ink / 10; k++)
                        diff += BitOperations.PopCount(columns[k] ^ (band.Columns[origin + k] << dy));
                    if (diff <= ink / 10) offsets.Add(origin);
                }
            }
        }
    }

    private static Alphabet RenderAlphabet(Font font, StringFormat format, TextRenderingHint hint,
        double advance, int bg, int fg, int span)
    {
        // Fractional advances give the same glyph different pixel bearings in
        // successive columns. Rasterize a complete ruler for each character.
        int count = (int)Math.Ceiling(span / advance) + 2;
        int width = (int)Math.Ceiling(count * advance) + 8;
        using var bitmap = new Bitmap(width, 40);
        using var g = Graphics.FromImage(bitmap);
        g.TextRenderingHint = hint;
        using var brush = new SolidBrush(Color.FromArgb(fg, fg, fg));
        var glyphs = new List<Glyph>();
        int threshold = Math.Abs(bg - fg) * 4 / 10;
        for (int i = 0; i < 95; i++)
        {
            var columns = new uint[width];
            var symbol = (char)(32 + i);
            g.Clear(Color.FromArgb(bg, bg, bg));
            g.DrawString(new string(symbol, count), font, brush, 4, 0, format);
            g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
            var pixels = Green(bitmap);
            for (int y = 0; y < 32; y++)
                for (int x = 0; x < width - 4; x++)
                    if (Math.Abs(pixels[y * width + 4 + x] - bg) >= threshold)
                        columns[x] |= 1u << y;
            glyphs.Add(new(symbol, columns));
        }
        return new(advance, glyphs.ToArray(), width - 4);
    }

    private static Line? Read(Band band, Alphabet font, int origin, Font face,
        StringFormat format, TextRenderingHint hint, int bg, int fg)
    {
        int count = (int)Math.Ceiling((band.Right - origin - .5) / font.Advance);
        if (count is < 1 or > 220) return null;
        int X(int index) => origin + (int)Math.Round(index * font.Advance);
        if (X(count) > band.Columns.Length || X(count) - origin > font.Width) return null;
        var chars = new char[count];
        bool needFullMatch = false;
        var scratch = new uint[24];
        int bestError = int.MaxValue;
        string? bestText = null;
        for (int dy = 0; dy <= 32 - (band.Bottom - band.Top); dy++)
        {
            int total = 0, bad = 0;
            for (int col = 0; col < count; col++)
            {
                int start = X(col), width = X(col + 1) - start;
                int dots = 0;
                for (int k = 0; k < width; k++)
                {
                    uint bits = band.Columns[start + k] << dy;
                    scratch[k] = bits;
                    dots += BitOperations.PopCount(bits);
                }
                if (dots == 0) { chars[col] = ' '; continue; }
                int error = int.MaxValue, runnerUp = int.MaxValue;
                char choice = default;
                foreach (var glyph in font.Glyphs)
                {
                    int delta = 0;
                    for (int k = 0; k < width; k++)
                    {
                        delta += BitOperations.PopCount(scratch[k] ^ glyph.Columns[start - origin + k]);
                        if (delta > runnerUp) break;
                    }
                    if (delta < error)
                    {
                        runnerUp = error;
                        error = delta;
                        choice = glyph.Value;
                    }
                    else if (delta < runnerUp) runnerUp = delta;
                }
                if (choice == ' ' && dots <= 2 && (scratch[0] != 0 || scratch[width - 1] != 0))
                {
                    // One stroke may extend into the neighboring blank column.
                    // Require the re-rendered line to account for every pixel.
                    needFullMatch = true;
                    chars[col] = ' ';
                    continue;
                }
                if (error == runnerUp || choice == ' ' || error > dots * .27 && error > 2) { bad++; break; }
                if (error > dots * .27) needFullMatch = true;
                total += error;
                chars[col] = choice;
            }
            if (bad == 0 && total < bestError)
            {
                bestText = new string(chars);
                bestError = total;
            }
        }
        if (bestText == null) return null;
        if (needFullMatch)
        {
            using var canvas = new Bitmap(X(count) - origin + 8, 40);
            using var g = Graphics.FromImage(canvas);
            using var ink = new SolidBrush(Color.FromArgb(fg, fg, fg));
            g.TextRenderingHint = hint;
            g.Clear(Color.FromArgb(bg, bg, bg));
            g.DrawString(bestText, face, ink, 4, 0, format);
            g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
            var pixels = Green(canvas);
            int threshold = Math.Abs(bg - fg) * 4 / 10;
            int y0 = Array.FindIndex(pixels, p => Math.Abs(p - bg) >= threshold);
            if (y0 < 0) return null;
            for (int y = 0; y < canvas.Height; y++)
            {
                int row = y - y0 / canvas.Width;
                for (int x = 0; x < canvas.Width; x++)
                {
                    int sourceX = origin + x - 4;
                    bool actual = (uint)sourceX < band.Columns.Length && (uint)row < 32 &&
                        (band.Columns[sourceX] & (1u << row)) != 0;
                    if (actual != (Math.Abs(pixels[y * canvas.Width + x] - bg) >= threshold)) return null;
                }
            }
        }
        var line = new Line { Text = bestText.Trim(), Bounds = Rectangle.FromLTRB(band.Left, band.Top, band.Right, band.Bottom) };
        for (int i = 0; i < count;)
        {
            if (bestText[i] == ' ') { i++; continue; }
            int start = i;
            while (i < count && bestText[i] != ' ') i++;
            int left = X(start), right = X(i);
            while (left < right && band.Columns[left] == 0) left++;
            while (right > left && band.Columns[right - 1] == 0) right--;
            line.Words.Add(new() { Text = bestText[start..i], Bounds = Rectangle.FromLTRB(left, band.Top, right, band.Bottom) });
        }
        return line;
    }
}
