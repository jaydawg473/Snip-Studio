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
    // A hyphenated identifier can be mistaken for an ordinary word in
    // prose. Require an exact line prefix before trying alternate glyphs.
    // Accept one spelling only if every pixel in the full line matches.
    private static void ReviewInlineCodes(TextRecognitionResult result, Bitmap image, CancellationToken token)
    {
        if (result.IsCodeLayout || result.Lines.Count > 128) return;
        int attempts = 0;
        foreach (var line in result.Lines)
        {
            if (line.Text.Length is < 12 or > 110 || line.Words.Count < 3 ||
                !line.ExcludedGraphicBounds.IsEmpty || !line.RecognitionClipBounds.IsEmpty ||
                line.Words.Any(w => w.Footprint != null) || line.Bounds.Width > 960 ||
                line.Bounds.Height is < 9 or > 29 || !line.Text.Contains('-')) continue;
            var options = new List<(int Position, char Alternate)>();
            for (int start = 0; start < line.Text.Length;)
            {
                int end = line.Text.IndexOf(' ', start);
                if (end < 0) end = line.Text.Length;
                string value = line.Text[start..end].TrimEnd('.', ',', ')', ';', ':');
                if (start >= 6 && value.Length is >= 3 and <= 22 && value.Contains('-') &&
                    value.Any(char.IsAsciiLetterUpper) && value.All(c => c == '-' || char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c)))
                {
                    options.Clear();
                    for (int i = 0; i < value.Length; i++)
                    {
                        char alt = value[i] switch
                        {
                            'O' => '0', '0' => 'O', 'I' => '1', '1' => 'I', 'E' => 'F',
                            'F' => 'E', 'B' => '8', '8' => 'B', 'S' => '5', '5' => 'S', _ => '\0'
                        };
                        if (alt != '\0') options.Add((start + i, alt));
                    }
                    if (options.Count is >= 1 and <= 5)
                    {
                        token.ThrowIfCancellationRequested();
                        if (++attempts > 6) return;
                        var box = Rectangle.Inflate(Rectangle.Ceiling(line.Bounds), 5, 4);
                        if (!new Rectangle(Point.Empty, image.Size).Contains(box) ||
                            result.ProtectedGraphics.Any(b => b.IntersectsWith(box)) ||
                            result.Lines.Any(other => other != line && other.Bounds.IntersectsWith(box)) ||
                            Crop(image, line, box) is not { } strip) break;
                        if (ProveInlineCode(image, strip, options, token))
                        {
                            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
                            break;
                        }
                    }
                }
                start = end + 1;
            }
        }
    }

    private static bool ProveInlineCode(Bitmap image, Strip strip, List<(int Position, char Alternate)> changes,
        CancellationToken token)
    {
        var source = TextRecognition.ReadPixels(image, strip.Area);
        int index = Array.IndexOf(strip.Ink, strip.Pen) * 4;
        if (index < 0) return false;
        Color paper = image.GetPixel(strip.Area.Left - 1, strip.Area.Top);
        if (paper.G != strip.Paper || paper.A != 255) return false;
        using var brush = new SolidBrush(Color.FromArgb(source[index+2], source[index+1], source[index]));
        using var format = StringFormat.GenericTypographic;
        using var canvas = new Bitmap(strip.W + 64, Cell);
        using var g = Graphics.FromImage(canvas);
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        string original = strip.Row.Text;
        // Font hinting can change if a word is truncated. Render the complete
        // line even for the cheap leading-edge check.
        foreach (string family in new[] { "Segoe UI", "Calibri", "Arial", "Tahoma" })
        {
            using var basis = new Font(family, 16, GraphicsUnit.Pixel);
            float estimate = 16f * strip.W / g.MeasureString(original, basis, 4096, format).Width;
            if (!float.IsFinite(estimate) || estimate is < 9 or > 32) continue;
            int center = (int)Math.Round(estimate * 4);
            foreach (int delta in new[] { 0, 1, -1, 2, -2, 3, -3, 4, -4 })
            {
                using var font = new Font(family, (center + delta) / 4f, GraphicsUnit.Pixel);
                for (int phase = 0; phase < 4; phase++)
                {
                    bool Matches(string value, bool partial)
                    {
                        token.ThrowIfCancellationRequested();
                        g.Clear(paper);
                        g.DrawString(value, font, brush, Pad, Pad + phase / 4f, format);
                        g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
                        int width = partial ? Math.Min(56, canvas.Width) : canvas.Width;
                        var buffer = TextRecognition.ReadPixels(canvas, new Rectangle(0, 0, width, Cell));
                        var rect = Bounds(buffer, width, 0, width, strip.Paper);
                        if (rect.Width < 10 || rect.Bottom >= Cell - 1 || rect.Height > strip.H ||
                            !partial && rect.Size != strip.Area.Size) return false;
                        int length = partial ? Math.Min(20, Math.Min(rect.Width, strip.W)) : strip.W;
                        for (int offset = 0; offset <= strip.H - rect.Height; offset++)
                        {
                            int y = 0;
                            while (y < rect.Height && source.AsSpan(4 * ((y + offset) * strip.W), length * 4)
                                .SequenceEqual(buffer.AsSpan(4 * ((rect.Top + y) * width + rect.Left), length * 4))) y++;
                            if (y == rect.Height) return true;
                        }
                        return false;
                    }
                    if (!Matches(original, true)) continue;
                    if (Matches(original, false)) return false;
                    string? winner = null;
                    for (int mask = 1; mask < (1 << changes.Count); mask++)
                    {
                        var chars = original.ToCharArray();
                        for (int i = 0; i < changes.Count; i++)
                            if ((mask & (1 << i)) != 0) chars[changes[i].Position] = changes[i].Alternate;
                        var candidate = new string(chars);
                        if (!Matches(candidate, false)) continue;
                        if (winner != null) return false;
                        winner = candidate;
                    }
                    if (winner == null || Words(strip, winner, font, g, format) is not { Count: > 0 } words) continue;
                    strip.Row.Words.Clear();
                    strip.Row.Words.AddRange(words);
                    strip.Row.Bounds = strip.Area;
                    strip.Row.Text = winner;
                    return true;
                }
            }
        }
        return false;
    }
}
