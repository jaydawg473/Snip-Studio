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
    // Repeated sender/time pairs followed by a full-width message indicate a
    // thread, not newspaper columns. Require clear, disjoint visual rows and
    // matching sender and clock margins before changing the provider's order.
    internal static void RecoverChatThread(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        var lines = result.Lines;
        if (result.IsCodeLayout || result.DetectedGrid != null || lines.Count is < 9 or > 160 ||
            lines.Count(l => l.Words.Count == 2 && l.Words[1].Text is "AM" or "PM") < 3) return;
        var rows = new List<List<TextLineRegion>>();
        foreach (var line in lines.OrderBy(l => l.Bounds.Top))
        {
            var b = line.Bounds;
            if (b.Height is < 5 or > 42 || b.Width < 1 || line.Words.Any(w => w.Footprint != null)) return;
            if (rows.Count == 0 || rows[^1].Max(l => l.Bounds.Bottom) <= b.Top) rows.Add(new());
            var row = rows[^1];
            if (row.Count >= 6 || row.Any(l => Math.Abs(l.Bounds.Top - b.Top) > .45 * b.Height ||
                l.Bounds.IntersectsWith(b))) return;
            row.Add(line);
        }
        foreach (var row in rows) row.Sort((a, b) => a.Bounds.Left.CompareTo(b.Bounds.Left));

        var labels = new List<List<TextLineRegion>>();
        for (int i = 0; i < rows.Count - 1; i++)
        {
            var row = rows[i];
            if (row.Count is < 2 or > 5 || rows[i + 1].Count != 1) continue;
            var time = row[^1];
            if (!Regex.IsMatch(time.Text, @"\A(?:0?[1-9]|1[0-2]):[0-5][0-9] (?:AM|PM)\z")) continue;
            var message = rows[i + 1][0].Bounds;
            var clock = time.Bounds;
            if (clock.Left - row[^2].Bounds.Right < clock.Height ||
                Math.Abs(row[0].Bounds.Left - message.Left) > 3 ||
                message.Right < clock.Right || message.Top - clock.Bottom > 3 * clock.Height ||
                row.Take(row.Count - 1).Any(l => l.Words.Count is 0 or > 4 ||
                    !l.ExcludedGraphicBounds.IsEmpty ||
                    !l.RecognitionClipBounds.IsEmpty && !l.RecognitionClipBounds.Contains(l.Bounds) ||
                    l.Text != string.Join(" ", l.Words.Select(w => w.Text)) ||
                    l.Text.Any(c => !char.IsLetter(c) && c is not (' ' or '-' or '\'' or '.')))) continue;
            if (row.Skip(1).Take(row.Count - 2).Select((l, j) =>
                    l.Bounds.Left - row[j].Bounds.Right).Any(gap => gap < 1 || gap > clock.Height)) continue;
            labels.Add(row);
        }
        if (labels.Count < 3 ||
            labels.Max(r => r[0].Bounds.Left) - labels.Min(r => r[0].Bounds.Left) > 3 ||
            labels.Max(r => r[^1].Bounds.Left) - labels.Min(r => r[^1].Bounds.Left) > 3) return;
        token.ThrowIfCancellationRequested();
        foreach (var row in labels.Where(r => r.Count > 2))
        {
            var sender = new TextLineRegion();
            sender.Words.AddRange(row.Take(row.Count - 1).SelectMany(l => l.Words));
            sender.Text = string.Join(" ", sender.Words.Select(w => w.Text));
            sender.Bounds = sender.Words.Select(w => w.Bounds).Aggregate(RectangleF.Union);
            if (result.ProtectedGraphics.Any(g => g.IntersectsWith(sender.Bounds)) ||
                !SenderGapsAreClear(source, row, sender.Bounds)) continue;
            // The combined selection cannot erase beyond the proven text
            // extent of a fragment recovered in an independent crop.
            if (row.Take(row.Count - 1).Any(l => !l.RecognitionClipBounds.IsEmpty))
                sender.RecognitionClipBounds = sender.Bounds;
            row.RemoveRange(0, row.Count - 1);
            row.Insert(0, sender);
        }
        lines.Clear();
        lines.AddRange(rows.SelectMany(row => row));
        result.Text = string.Join(Environment.NewLine, lines.Select(l => l.Text));
        RecoverChatMetadata(result, source, token);
    }

    private static bool SenderGapsAreClear(Bitmap source, List<TextLineRegion> row, RectangleF bounds)
    {
        if (!new RectangleF(Point.Empty, source.Size).Contains(bounds) || bounds.Height > 56) return false;
        for (int i = 1; i < row.Count - 1; i++)
        {
            int left = (int)Math.Ceiling(row[i - 1].Bounds.Right);
            int right = (int)Math.Floor(row[i].Bounds.Left);
            // A one-pixel subpixel fringe may remain outside the glyphs.
            if (right - left < 3) return false;
            int top = (int)bounds.Top;
            int paper = source.GetPixel(left + 1, top).ToArgb();
            for (int x = left + 1; x < right - 1; x++)
            for (int y = top; y < bounds.Bottom; y++)
                if (source.GetPixel(x, y).ToArgb() != paper) return false;
        }
        return true;
    }

    // Day numbers and compact attachment units often use a smaller font than
    // messages. Check the isolated token at its own size. Keep any original
    // spelling if it renders correctly or more than one replacement fits.
    private static void RecoverChatMetadata(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        int budget = 8;
        using var canvas = new Bitmap(128, Cell);
        using var g = Graphics.FromImage(canvas);
        using var fmt = StringFormat.GenericTypographic;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        foreach (var line in result.Lines)
        {
            if (line.Words.Count is < 2 or > 4 || !line.ExcludedGraphicBounds.IsEmpty ||
                !line.RecognitionClipBounds.IsEmpty && !line.RecognitionClipBounds.Contains(line.Bounds) ||
                line.Text != string.Join(" ", line.Words.Select(w => w.Text)))
                continue;
            var last = line.Words[^1];
            if (last.Text.Length is < 1 or > 2 || last.Bounds.Width is < 3 or > 60 ||
                last.Bounds.Height is < 5 or > 22 || last.Bounds.Left - line.Words[^2].Bounds.Right < 3) continue;
            string[] variants;
            if (line.Words.Count == 2 && Regex.IsMatch(line.Words[0].Text, @"\A\d[\d.,]*\z") &&
                last.Text.All(char.IsAsciiLetter) && !StorageSize.IsMatch(line.Text))
                variants = new[] { "KB", "MB", "GB", "TB", "PB", "EB" };
            else if (line.Words[^2].Text.All(char.IsLetter) && line.Words[^2].Text.Length >= 3 &&
                Regex.IsMatch(last.Text, @"\A[0-9IlOo]{1,2}\z") && !last.Text.All(char.IsDigit))
                variants = new[] { last.Text.Replace('I', '1').Replace('l', '1').Replace('O', '0').Replace('o', '0') };
            else continue;
            if (--budget < 0) break;
            var box = Rectangle.Inflate(Rectangle.Round(last.Bounds), 2, 2);
            if (!new Rectangle(Point.Empty, source.Size).Contains(box) ||
                result.ProtectedGraphics.Any(b => b.IntersectsWith(box)) ||
                result.Lines.Any(l => l != line && l.Bounds.IntersectsWith(box)) ||
                Crop(source, line, box) is not { } strip || strip.Area != Rectangle.Round(last.Bounds)) continue;
            using var brush = new SolidBrush(Gray(strip.Pen));
            var matches = new HashSet<string>();
            foreach (int px in Enumerable.Range(10, 14).OrderBy(n => Math.Abs(n * .75 - strip.H)).Take(6))
            foreach (var family in new[] { "Segoe UI", "Arial", "Calibri" })
            {
                token.ThrowIfCancellationRequested();
                using var font = new Font(family, px, GraphicsUnit.Pixel);
                foreach (var value in variants.Prepend(last.Text))
                {
                    g.Clear(Gray(strip.Paper));
                    g.DrawString(value, font, brush, Pad, Pad, fmt);
                    g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
                    var pixels = TextRecognition.ReadPixels(canvas);
                    var area = Bounds(pixels, canvas.Width, 0, canvas.Width, strip.Paper);
                    if (area.Size != strip.Area.Size) continue;
                    int i = 0;
                    for (; i < strip.Ink.Length; i++)
                        if (strip.Ink[i] != pixels[4 * ((area.Top + i / strip.W) * canvas.Width + area.Left + i % strip.W) + 1])
                            break;
                    if (i == strip.Ink.Length) matches.Add(value);
                }
            }
            if (matches.Count != 1 || matches.Contains(last.Text)) continue;
            last.Text = matches.Single();
            line.Text = string.Join(" ", line.Words.Select(w => w.Text));
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
        }
    }
}
