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
    // A short numbered tag may vanish entirely from native OCR. Read the
    // full strip, retaining only a separately selectable, pixel-proven tag.
    private static void RecoverTaggedLabels(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        if (result.IsCodeLayout || result.DetectedGrid != null || result.Lines.Count > 128) return;
        var edits = new List<(TextLineRegion Row, Rectangle Bounds, string Text, List<TextWordRegion> Words)>();
        var frame = new Rectangle(Point.Empty, source.Size);
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
        int remaining = 4;
        foreach (var line in result.Lines)
        {
            var b = line.Bounds;
            if (line.Words.Count != 1 || line.Words[0].Text != line.Text || line.Words[0].Footprint != null ||
                line.Text.Length is < 3 or > 24 || !line.Text.All(char.IsAsciiLetter) ||
                b.Height is < 7 or > 24 || b.Width is < 18 or > 240 ||
                !line.ExcludedGraphicBounds.IsEmpty || !line.RecognitionClipBounds.IsEmpty) continue;
            token.ThrowIfCancellationRequested();
            var area = Rectangle.Intersect(frame, Rectangle.Ceiling(RectangleF.FromLTRB(
                b.Left - 4, b.Top - 3, b.Right + 6*b.Height, b.Bottom + 3)));
            if (area.Width < b.Width + b.Height || area.Height < 9 ||
                result.Lines.Any(l => (l != line && l.Bounds.IntersectsWith(area)) ||
                    l.ExcludedGraphicBounds.IntersectsWith(area)) ||
                result.ProtectedGraphics.Any(r => r.IntersectsWith(area)) ||
                Crop(source, line, area) is not { } strip || strip.Area.Left < 2 ||
                Math.Abs(strip.Area.Left - b.Left) > 2 || strip.Area.Right - b.Right < b.Height ||
                Math.Abs(strip.Area.Top - b.Top) > 2 || Math.Abs(strip.Area.Bottom - b.Bottom) > 2) continue;
            if (remaining-- == 0) break;
            if (ReadNumberedLabel(source, strip, format, token) is { } match)
                edits.Add((line, strip.Area, match.Text, match.Words));
        }
        token.ThrowIfCancellationRequested();
        bool reordered = OrderTimedEntries(result.Lines);
        foreach (var edit in edits)
        {
            edit.Row.Words.Clear();
            edit.Row.Words.AddRange(edit.Words);
            edit.Row.Bounds = edit.Bounds;
            edit.Row.Text = edit.Text;
        }
        if (reordered || edits.Count != 0)
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
    }

    // The space and the number sign can both land on a fractional advance.
    // Render the entire prefix at each step so the original kerning survives.
    // Only the outermost bearing may change when a new digit is appended.
    private static (string Text, List<TextWordRegion> Words)? ReadNumberedLabel(
        Bitmap source, Strip strip, StringFormat format, CancellationToken token)
    {
        using var canvas = new Bitmap(strip.W + 64, Cell);
        using var g = Graphics.FromImage(canvas);
        Color paper = source.GetPixel(strip.Area.Left - 2, strip.Area.Top);
        var original = TextRecognition.ReadPixels(source, strip.Area);
        int red = paper.R, blue = paper.B;
        for (int i = 0; i < original.Length; i += 4)
        {
            if (Math.Abs(original[i] - paper.B) > Math.Abs(blue - paper.B)) blue = original[i];
            if (Math.Abs(original[i+2] - paper.R) > Math.Abs(red - paper.R)) red = original[i+2];
        }
        using var brush = new SolidBrush(Color.FromArgb(red, strip.Pen, blue));
        byte[] background = [paper.B, paper.G, paper.R], foreground = [(byte)blue, strip.Pen, (byte)red];
        var prefix = strip.Row.Text + " #";
        int remaining = 240;
        (string Text, List<TextWordRegion> Words)? found = null;
        bool ambiguous = false;
        foreach (int px in Enumerable.Range(10, 17).OrderBy(n => Math.Abs(n - strip.H * 1.25)).Take(6))
        foreach (string family in new[] { "Segoe UI", "Arial", "Calibri", "Tahoma" })
        foreach (var hint in new[] { TextRenderingHint.ClearTypeGridFit, TextRenderingHint.AntiAliasGridFit })
        {
            using var font = new Font(family, px, GraphicsUnit.Pixel);
            g.TextRenderingHint = hint;
            int markerEnd = 0;
            Search(prefix);
            if (remaining <= 0 || ambiguous) return null;

            void Search(string text)
            {
                token.ThrowIfCancellationRequested();
                if (--remaining < 0) return;
                g.Clear(paper);
                g.DrawString(text, font, brush, Pad, Pad, format);
                g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
                var bytes = TextRecognition.ReadPixels(canvas);
                var box = Bounds(bytes, canvas.Width, 0, canvas.Width, strip.Paper);
                if (box.Width < 8 || box.Width > strip.W || box.Height > strip.H) return;
                if (text == prefix) markerEnd = box.Width;
                bool Matches(int top, int width)
                {
                    int edges = 0;
                    for (int y = 0; y < box.Height; y++)
                    for (int x = 0; x < width; x++)
                    {
                        bool changed = false;
                        for (int channel = 0; channel < 3; channel++)
                        {
                            int a = bytes[4*((box.Top+y)*canvas.Width+box.Left+x)+channel];
                            int b = original[4*((top+y)*strip.W+x)+channel];
                            if (a == b) continue;
                            // A ClearType hash crossbar can round to adjacent
                            // shades. Neither the label nor any digit may vary.
                            int bg = background[channel], fg = foreground[channel];
                            if (hint != TextRenderingHint.ClearTypeGridFit || x >= markerEnd ||
                                x + strip.Area.Left <= strip.Row.Bounds.Right ||
                                a == bg || b == bg || a == fg || b == fg ||
                                Math.Abs(a-b)*4 > Math.Abs(bg-fg)) return false;
                            changed = true;
                        }
                        if (changed && ++edges > 2) return false;
                    }
                    return true;
                }
                if (box.Width == strip.W)
                {
                    if (text == prefix || box.Height != strip.H || !Matches(0, strip.W)) return;
                    if (found != null && found.Value.Text != text) { ambiguous = true; return; }
                    if (Words(strip, text, font, g, format) is { Count: 2 } words &&
                        Math.Abs(words[0].Bounds.Right - strip.Row.Bounds.Right) <= 2 &&
                        words[1].Bounds.Left > strip.Row.Bounds.Right)
                        found = (text, words);
                    return;
                }
                if (text.Length >= prefix.Length + 6) return;
                for (int top = 0; top <= strip.H - box.Height; top++)
                {
                    if (!Matches(top, box.Width - 1)) continue;
                    for (char digit = '0'; digit <= '9' && remaining > 0 && !ambiguous; digit++)
                        Search(text + digit);
                    return;
                }
            }
        }
        return found;
    }

    // Native column order separates a time rail from its entries. Require
    // one aligned heading and a distinct detail row per time, with no other
    // content interleaved. Preserve header controls and the original regions.
    private static bool OrderTimedEntries(List<TextLineRegion> lines)
    {
        var times = lines.Where(l => l.Text.Length <= 8 &&
            Regex.IsMatch(l.Text, @"\A(?:0?[1-9]|1[0-2]):[0-5][0-9] (?:AM|PM)\z"))
            .OrderBy(l => l.Bounds.Top).ToArray();
        if (times.Length < 3 || times.Length * 3 > lines.Count ||
            times.Max(t => t.Bounds.Right) - times.Min(t => t.Bounds.Right) > 3) return false;
        int start = lines.Count - 3*times.Length;
        var entries = lines.Skip(start).ToArray();
        if (entries.Any(l => l.Bounds.Height < 5 || !l.RecognitionClipBounds.IsEmpty ||
                l.Words.Any(w => w.Footprint != null)) ||
            lines.Take(start).Any(l => l.Bounds.Bottom >= entries.Min(e => e.Bounds.Top))) return false;
        var body = entries.Except(times).OrderBy(l => l.Bounds.Top).ToArray();
        if (body.Length != 2*times.Length || body.Max(l => l.Bounds.Left) - body.Min(l => l.Bounds.Left) > 3)
            return false;
        var ordered = new List<TextLineRegion>(entries.Length);
        for (int i = 0; i < times.Length; i++)
        {
            var time = times[i].Bounds;
            var title = body[2*i].Bounds;
            var detail = body[2*i+1].Bounds;
            if (title.Left - time.Right < time.Height || Math.Abs(title.Top - time.Top) > time.Height * .5 ||
                detail.Top <= Math.Max(time.Bottom, title.Bottom) || detail.Top - title.Bottom > 3*title.Height ||
                i > 0 && Math.Min(time.Top, title.Top) <= body[2*i-1].Bounds.Bottom) return false;
            ordered.Add(times[i]);
            ordered.Add(body[2*i]);
            ordered.Add(body[2*i+1]);
        }
        if (entries.SequenceEqual(ordered)) return false;
        for (int i = 0; i < ordered.Count; i++) lines[start+i] = ordered[i];
        return true;
    }
}
