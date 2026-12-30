#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    private static readonly Regex IntervalRun = new(
        @"\A(?:[01]?[0-9]|2[0-3]):[0-5][0-9][-–](?:[01]?[0-9]|2[0-3]):[0-5][0-9]\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // An independent region may contain the missing times but no coordinates.
    // Treat that text only as a proposal. The whole line, including both spaces
    // and the surrounding words, must reproduce the original pixels.
    internal static void RecoverInlineIntervals(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        if (result.IsCodeLayout || result.DetectedGrid != null || result.Lines.Count > 80 ||
            result.RecoveryRawText is not { Length: > 0 and <= 16384 } raw) return;
        var alternatives = raw.Split(['\n', '\r'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var times = alternatives.Where(text => IntervalRun.IsMatch(text)).Distinct(StringComparer.Ordinal).Take(5).ToArray();
        if (times.Length == 0 && !raw.Contains(" / ", StringComparison.Ordinal)) return;
        static bool Plain(TextLineRegion line) => line.Bounds.Height is >= 7 and <= 27 &&
            line.Text.Length is > 0 and <= 150 && line.RecognitionClipBounds.IsEmpty &&
            line.ExcludedGraphicBounds.IsEmpty && line.Words.All(word => word.Footprint == null);
        int remaining = 6;
        foreach (var line in result.Lines.OrderBy(line => line.Bounds.Left).ToArray())
        {
            token.ThrowIfCancellationRequested();
            if (!Plain(line) || !result.Lines.Contains(line)) continue;
            string slash = line.Text.Replace(" I ", " / ").Replace(" l ", " / ").Replace(" | ", " / ");
            TextLineRegion? suffix = null;
            var bounds = line.Bounds;
            string[] proposals;
            if (slash != line.Text && alternatives.Contains(slash))
                proposals = [line.Text, slash];
            else
            {
                if (times.Length is 0 or > 4) continue;
                suffix = result.Lines.Where(other => other.Bounds.Left > bounds.Right &&
                    Math.Abs(other.Bounds.Top - bounds.Top) <= bounds.Height * .35f)
                    .MinBy(other => other.Bounds.Left);
                if (suffix == null || !Plain(suffix)) continue;
                float gap = suffix.Bounds.Left - bounds.Right;
                if (gap < bounds.Height * 2 || gap > bounds.Height * 15) continue;
                bounds = RectangleF.Union(bounds, suffix.Bounds);
                proposals = times.Select(time => line.Text + " " + time + " " + suffix.Text).ToArray();
            }
            var box = Rectangle.Ceiling(RectangleF.Inflate(bounds, 4, 4));
            if (box.Width is < 12 or > 1024 || !new Rectangle(Point.Empty, source.Size).Contains(box) ||
                result.ProtectedGraphics.Any(item => item.IntersectsWith(box)) ||
                result.Lines.Any(other => other != line && other != suffix &&
                    (other.Bounds.IntersectsWith(box) || other.ExcludedGraphicBounds.IntersectsWith(box))) ||
                Crop(source, line, box) is not { } strip || strip.Area.Left < 2) continue;
            if (--remaining < 0) break;
            if (MatchIntervalLine(source, strip, proposals, token) is not { } match || match.Text == line.Text) continue;
            line.Text = match.Text;
            line.Bounds = strip.Area;
            line.Words.Clear();
            line.Words.AddRange(match.Words);
            if (suffix != null) result.Lines.Remove(suffix);
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
        }
    }

    private static (string Text, List<TextWordRegion> Words)? MatchIntervalLine(
        Bitmap source, Strip strip, string[] choices, CancellationToken token)
    {
        var pixels = TextRecognition.ReadPixels(source, strip.Area);
        int pen = Array.IndexOf(strip.Ink, strip.Pen) * 4;
        Color paper = source.GetPixel(strip.Area.Left - 1, strip.Area.Top);
        if (pen < 0 || paper.A != 255 || paper.G != strip.Paper) return null;
        using var brush = new SolidBrush(Color.FromArgb(pixels[pen + 2], pixels[pen + 1], pixels[pen]));
        using var canvas = new Bitmap(strip.W + 64, Cell);
        using var g = Graphics.FromImage(canvas);
        g.TextRenderingHint = TextRenderingHint.AntiAlias;
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
        format.LineAlignment = StringAlignment.Center;
        (string Text, List<TextWordRegion> Words)? winner = null;
        foreach (string family in new[] { "Segoe UI", "Arial", "Calibri", "Tahoma" })
        foreach (var weight in new[] { FontStyle.Regular, FontStyle.Bold })
        {
            using var sample = new Font(family, 16, weight, GraphicsUnit.Pixel);
            foreach (string text in choices)
            {
                token.ThrowIfCancellationRequested();
                double size = 16 * strip.W / g.MeasureString(text, sample, 4096, format).Width;
                if (!double.IsFinite(size) || size is < 8 or > 33) continue;
                int estimate = (int)Math.Round(size);
                foreach (int px in new[] { estimate, estimate + 1, estimate - 1 })
                {
                    using var font = new Font(family, px, weight, GraphicsUnit.Pixel);
                    if (Math.Abs(g.MeasureString(text, font, 4096, format).Width - strip.W) > 6) continue;
                    // Integer and half-pixel baselines occur with even and odd height control rows.
                    foreach (int height in new[] { Cell, Cell - 1 })
                    {
                        g.Clear(paper);
                        g.DrawString(text, font, brush, new RectangleF(Pad, 0, canvas.Width - Pad, height), format);
                        g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
                        byte[] rendered = TextRecognition.ReadPixels(canvas);
                        var ink = Bounds(rendered, canvas.Width, 0, canvas.Width, strip.Paper);
                        if (ink.Size != strip.Area.Size) continue;
                        int y = 0;
                        while (y < strip.H && pixels.AsSpan(y * strip.W * 4, strip.W * 4).SequenceEqual(
                            rendered.AsSpan(((y + ink.Top) * canvas.Width + ink.Left) * 4, strip.W * 4))) y++;
                        if (y != strip.H && !text.Contains(" / ", StringComparison.Ordinal)) continue;
                        var words = Words(strip, text, font, g, format);
                        if (y != strip.H && !MatchesSlashEdges(strip, text, pixels, rendered, canvas.Width, ink, words)) continue;
                        if (text == strip.Row.Text || winner is { } prior && prior.Text != text) return null;
                        if (words is { Count: > 0 }) winner = (text, words);
                    }
                }
            }
        }
        return winner;
    }

    // GDI+ can quantize a diagonal edge to an adjacent antialiasing level
    // between processes. This exception only applies to one independently
    // read slash, never to the digits, surrounding words or spaces.
    private static bool MatchesSlashEdges(Strip strip, string text, byte[] source, byte[] rendered,
        int stride, Rectangle ink, List<TextWordRegion>? projected)
    {
        var line = strip.Row;
        int slash = text.IndexOf(" / ", StringComparison.Ordinal);
        if (slash < 0 || text.Length != line.Text.Length || line.Text[slash + 1] is not ('I' or 'l' or '|') ||
            line.Text.Remove(slash + 1, 1).Insert(slash + 1, "/") != text) return false;
        // Some providers supply line geometry only. In that case Words
        // measures the candidate and requires blank columns on both sides
        // of the slash in the source. Never replace conflicting word hints.
        bool inferred = line.Words.Count == 0;
        var words = inferred ? projected : line.Words;
        if (words == null || string.Join(" ", words.Select(w => w.Text)) != (inferred ? text : line.Text)) return false;
        int index = text[..(slash + 1)].Count(c => c == ' ');
        if (index >= words.Count || words[index].Text.Length != 1 || inferred && words[index].Text != "/") return false;
        var word = words[index].Bounds;
        if (word.Width <= 0 || word.Width > word.Height) return false;
        word.Inflate(1, 1);
        word.Offset(-strip.Area.Left, -strip.Area.Top);
        int differences = 0, top = 0, bottom = 0;
        double upper = 0, lower = 0;
        for (int row = 0; row < strip.H; row++)
        for (int x = 0; x < strip.W; x++)
        {
            int a = 4 * (row * strip.W + x);
            int b = 4 * ((ink.Top + row) * stride + ink.Left + x);
            bool inside = word.Contains(x, row);
            if (!source.AsSpan(a, 4).SequenceEqual(rendered.AsSpan(b, 4)))
            {
                if (!inside || ++differences > 6 || source[a + 3] != rendered[b + 3]) return false;
                for (int channel = 0; channel < 3; channel++)
                    if (Math.Abs(source[a + channel] - rendered[b + channel]) > 16) return false;
            }
            if (!inside || Math.Abs(source[a + 1] - strip.Paper) < Math.Abs(strip.Pen - strip.Paper) / 2) continue;
            if (row < word.Top + word.Height / 3) { upper += x; top++; }
            if (row >= word.Bottom - word.Height / 3) { lower += x; bottom++; }
        }
        return top >= 2 && bottom >= 2 && upper / top - lower / bottom >= 1.5;
    }
}
