#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // Underlines obscure descenders and the tail of a semicolon. Require an
    // aligned group of address fields followed by a separate labeled field.
    // Preserve all word boxes and the provider's raw readings.
    private static bool RecoverAddressFields(TextRecognitionResult result, Bitmap image,
        List<List<TextLineRegion>> rows, CancellationToken token)
    {
        int count = rows.TakeWhile(r => r.Count is 2 or 3 && r[^1].Text.Contains('@')).Count();
        if (count is < 2 or > 5 || count >= rows.Count || rows[count].Count != 2 ||
            rows[count][1].Text.Contains('@') || rows.Take(count).Count(r => r.Count == 3) > 1) return false;
        var header = rows.Take(count + 1).SelectMany(r => r).ToArray();
        if (result.Lines.Take(header.Length).Except(header).Any() ||
            header.Any(l => !l.ExcludedGraphicBounds.IsEmpty || !l.RecognitionClipBounds.IsEmpty ||
                l.Text.Length is < 1 or > 140 || l.Bounds.Width > 1000 ||
                l.Text != string.Join(" ", l.Words.Select(w => w.Text)))) return false;
        var anchor = rows[0][^1].Bounds;
        if (rows.Take(count + 1).Any(r => Math.Abs(r[^1].Bounds.Left - anchor.Left) > 3 ||
            r[^2].Bounds.Right > anchor.Left - 5 || anchor.Left - r[^2].Bounds.Left > 180 ||
            r[^2].Words.Count != 1 || r[^2].Text.Length > 16)) return false;

        var samples = new List<(Strip Run, bool Link, string[] Choices)>();
        foreach (var row in rows.Take(count))
        {
            var label = row[^2];
            var link = row[^1];
            if (label.Text.Length > 8 || !label.Text.All(char.IsAsciiLetter) ||
                link.Words.Any(w => w.Text.Count(c => c == '@') != 1 || !w.Text.Contains('.'))) return false;
            foreach (var line in new[] { label, link })
            {
                var rect = Rectangle.Inflate(Rectangle.Ceiling(line.Bounds), 5, 4);
                if (!new Rectangle(Point.Empty, image.Size).Contains(rect) ||
                    result.ProtectedGraphics.Any(g => g.IntersectsWith(rect)) ||
                    result.Lines.Any(l => l != line && l.Bounds.IntersectsWith(rect)) ||
                    Crop(image, line, rect) is not { } strip) return false;
                bool address = line == link;
                if (address && !Enumerable.Range(strip.H * 2 / 3, strip.H - strip.H * 2 / 3)
                    .Any(y => !strip.Ink.AsSpan(y * strip.W, strip.W).Contains(strip.Paper))) return false;
                var candidates = AddressVariants(line.Text, address);
                if (candidates.Length == 0) return false;
                samples.Add((strip, address, candidates));
            }
        }

        // Typographic centering can move glyphs by a fraction of a pixel.
        // Test the center of an even or odd width button independently.
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.FormatFlags |= StringFormatFlags.NoWrap;
        format.LineAlignment = StringAlignment.Center;
        using var canvas = new Bitmap(samples.Max(s => s.Run.W) + 64, Cell);
        using var draw = Graphics.FromImage(canvas);
        draw.TextRenderingHint = TextRenderingHint.AntiAlias;
        int remaining = 240;
        foreach (int px in Enumerable.Range(10, 16).OrderBy(n => Math.Abs(n - anchor.Height)).Take(6))
        foreach (string family in new[] { "Segoe UI", "Arial", "Calibri", "Tahoma" })
        {
            using var normal = new Font(family, px, GraphicsUnit.Pixel);
            using var underline = new Font(family, px, FontStyle.Underline, GraphicsUnit.Pixel);
            var confirmed = new List<(TextLineRegion Line, string Text)>();
            foreach (var (strip, address, variants) in samples)
            {
                token.ThrowIfCancellationRequested();
                format.Alignment = address ? StringAlignment.Near : StringAlignment.Center;
                var font = address ? underline : normal;
                var bg = image.GetPixel(strip.Area.Left - 2, strip.Area.Top);
                int dark = Array.IndexOf(strip.Ink, strip.Pen);
                using var brush = new SolidBrush(image.GetPixel(strip.Area.Left + dark % strip.W,
                    strip.Area.Top + dark / strip.W));
                var original = TextRecognition.ReadPixels(image, strip.Area);
                string? match = null;
                foreach (string value in variants)
                {
                    if (--remaining < 0) return false;
                    if (!Matches(value, 0) && (address || !Matches(value, 1))) continue;
                    if (match != null) return false;
                    match = value;
                }
                if (match == null) break;
                confirmed.Add((strip.Row, match));

                bool Matches(string text, int parity)
                {
                    int width = strip.W + 48 + parity;
                    draw.Clear(bg);
                    draw.DrawString(text, font, brush, new RectangleF(Pad, 0, width - 2 * Pad, Cell), format);
                    draw.Flush();
                    var pixels = TextRecognition.ReadPixels(canvas, new Rectangle(0, 0, width, Cell));
                    var ink = Bounds(pixels, width, 0, width, strip.Paper);
                    if (ink.Size != strip.Area.Size || ink.Left <= 0 || ink.Right >= width || ink.Bottom >= Cell) return false;
                    for (int y = 0; y < strip.H; y++)
                        if (!pixels.AsSpan(4 * ((ink.Y + y) * width + ink.X), 4 * strip.W)
                            .SequenceEqual(original.AsSpan(4 * y * strip.W, 4 * strip.W))) return false;
                    return true;
                }
            }
            if (confirmed.Count != samples.Count) continue;
            token.ThrowIfCancellationRequested();
            foreach (var (line, value) in confirmed)
            {
                line.Text = value;
                var words = value.Split(' ');
                for (int i = 0; i < words.Length; i++) line.Words[i].Text = words[i];
            }
            for (int i = 0; i < header.Length; i++) result.Lines[i] = header[i];
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            return true;
        }
        return false;
    }

    private static string[] AddressVariants(string text, bool link)
    {
        var variants = new List<string> { text };
        for (int i = 0; i < text.Length; i++)
        {
            char other = link ? text[i] switch
            {
                'q' => 'g', 'g' => 'q', ':' => ';', ';' => ':', _ => text[i]
            } : i == 0 ? (char.IsAsciiLetterUpper(text[i]) ? char.ToLowerInvariant(text[i]) :
                char.ToUpperInvariant(text[i])) : text[i];
            if (other == text[i]) continue;
            int n = variants.Count;
            if (n >= 32) return [];
            for (int j = 0; j < n; j++)
                variants.Add(variants[j][..i] + other + variants[j][(i + 1)..]);
        }
        return variants.ToArray();
    }
}
