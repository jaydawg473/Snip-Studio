#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace SnipStudio;

internal static class OcrShortWordRecovery
{
    // These narrow words are easy to lose in small type. Neither the words
    // around a gap nor the gap width alone are evidence of the missing text.
    private static readonly string[] Candidates =
        ["it", "is", "if", "in", "at", "as", "of", "to", "or", "on", "an", "by", "be", "so", "do", "up"];

    private sealed record Ink(Rectangle Bounds, float[] Pixels);

    internal static int Recover(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!result.Available || result.DetectedGrid != null || result.IsCodeLayout ||
            result.Lines.Count > 256 || Math.Abs(result.TextAngle ?? 0) > .25 ||
            result.Language?.StartsWith("en", StringComparison.OrdinalIgnoreCase) != true) return 0;

        var models = new Dictionary<int, List<(string Text, Ink Ink)>>();
        int gaps = 0, added = 0;
        var frame = new Rectangle(Point.Empty, source.Size);
        foreach (var line in result.Lines)
        {
            token.ThrowIfCancellationRequested();
            if (gaps >= 48) break;
            if (line.Words.Count is < 3 or > 64 || line.Bounds.Height is < 7 or > 25 ||
                !line.RecognitionClipBounds.IsEmpty || !line.Text.Contains(' ') ||
                line.Text != string.Join(" ", line.Words.Select(w => w.Text))) continue;
            for (int i = line.Words.Count - 1; i > 0 && gaps < 48; i--)
            {
                var left = line.Words[i - 1];
                var right = line.Words[i];
                float width = right.Bounds.Left - left.Bounds.Right;
                if (width is < 12 or > 36 || width > 3 * line.Bounds.Height ||
                    left.Text.Length < 2 || right.Text.Length < 2 ||
                    !char.IsAsciiLetter(left.Text[^1]) || !char.IsAsciiLetter(right.Text[0])) continue;

                var gap = Rectangle.FromLTRB((int)Math.Ceiling(left.Bounds.Right) + 1,
                    (int)Math.Floor(line.Bounds.Top) - 2, (int)Math.Floor(right.Bounds.Left) - 1,
                    (int)Math.Ceiling(line.Bounds.Bottom) + 2);
                if (!frame.Contains(gap) || line.ExcludedGraphicBounds.IntersectsWith(gap) ||
                    result.ProtectedGraphics.Exists(b => b.IntersectsWith(gap))) continue;
                gaps++;
                token.ThrowIfCancellationRequested();
                try
                {
                    var actual = ReadInk(source, gap);
                    if (actual == null || !line.Bounds.Contains(actual.Bounds) ||
                        actual.Bounds.Left - gap.Left < 2 || gap.Right - actual.Bounds.Right < 2 ||
                        actual.Bounds.Height < line.Bounds.Height * .5) continue;
                    string? text = Match(actual, models, token);
                    if (text == null) continue;
                    line.Words.Insert(i, new TextWordRegion { Text = text, Bounds = actual.Bounds });
                    line.Text = string.Join(" ", line.Words.Select(w => w.Text));
                    result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
                    added++;
                }
                catch (Exception ex) when (ex is ArgumentException or ExternalException)
                {
                    // Failure to render optional proof must not discard native OCR.
                    return added;
                }
            }
        }
        return added;
    }

    private static string? Match(Ink observed, Dictionary<int, List<(string Text, Ink Ink)>> cache,
        CancellationToken token)
    {
        string? winner = null;
        int estimate = (int)Math.Round(observed.Bounds.Height * 1.4);
        for (int size = Math.Max(10, estimate - 1); size <= Math.Min(24, estimate + 1); size++)
        {
            token.ThrowIfCancellationRequested();
            if (!cache.TryGetValue(size, out var templates))
            {
                if (cache.Count >= 9) return null;
                templates = [];
                using var font = new Font("Segoe UI", size, GraphicsUnit.Pixel);
                using var strip = new Bitmap(48 * Candidates.Length, 40);
                using (var graphics = Graphics.FromImage(strip))
                {
                    graphics.Clear(Color.White);
                    graphics.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                    using var format = StringFormat.GenericTypographic;
                    for (int i = 0; i < Candidates.Length; i++)
                        graphics.DrawString(Candidates[i], font, Brushes.Black, 48 * i + 4, 2, format);
                }
                for (int i = 0; i < Candidates.Length; i++)
                    if (ReadInk(strip, new Rectangle(48 * i, 0, 48, 40)) is { } ink)
                        templates.Add((Candidates[i], ink));
                cache.Add(size, templates);
            }
            foreach (var template in templates)
            {
                if (template.Ink.Bounds.Size != observed.Bounds.Size) continue;
                double residual = 0, energy = 0;
                for (int i = 0; i < observed.Pixels.Length; i++)
                {
                    float value = observed.Pixels[i], diff = value - template.Ink.Pixels[i];
                    residual += diff * diff;
                    energy += value * value;
                }
                if (residual > .003 * energy) continue;
                if (winner != null && template.Text != winner) return null;
                winner = template.Text;
            }
        }
        return winner;
    }

    // Normalize foreground contrast without resizing the original character shapes.
    private static Ink? ReadInk(Bitmap bitmap, Rectangle area)
    {
        var data = TextRecognition.ReadPixels(bitmap, area);
        int background = data[1], peak = 0;
        int left = area.Width, right = -1, top = area.Height, bottom = -1;
        for (int y = 0; y < area.Height; y++)
        for (int x = 0; x < area.Width; x++)
        {
            int offset = 4 * (y * area.Width + x);
            if (data[offset + 3] != 255) return null;
            int value = Math.Abs(data[offset + 1] - background);
            if (value < 20) continue;
            left = Math.Min(x, left);
            right = Math.Max(x, right);
            top = Math.Min(y, top);
            bottom = Math.Max(y, bottom);
            peak = Math.Max(peak, value);
        }
        if (peak < 80 || top < 1 || bottom >= area.Height - 1 ||
            bottom - top < 6 || right - left < 4) return null;
        var box = Rectangle.FromLTRB(area.Left + left, area.Top + top, area.Left + right + 1, area.Top + bottom + 1);
        var ink = new float[box.Width * box.Height];
        for (int y = top; y <= bottom; y++)
        for (int x = left; x <= right; x++)
            ink[(y - top) * box.Width + x - left] =
                Math.Abs(data[4 * (y * area.Width + x) + 1] - background) / (float)peak;
        return new Ink(box, ink);
    }
}
