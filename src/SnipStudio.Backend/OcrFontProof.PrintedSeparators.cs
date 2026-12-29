#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // A single printed tag can be read down the two columns instead of
    // across each field. Require a wide striped band immediately above its
    // serial, regular pairs above the band, and a rule below the heading.
    internal static void RecoverPrintedSeparators(TextRecognitionResult result, Bitmap image, CancellationToken token)
    {
        if (!result.Available || result.IsCodeLayout || result.DetectedGrid != null ||
            result.Lines.Count is < 8 or > 64 || !(Math.Abs(result.TextAngle ?? 0) <= .25)) return;
        token.ThrowIfCancellationRequested();
        var frame = new RectangleF(Point.Empty, image.Size);
        var serial = result.Lines.MaxBy(l => l.Bounds.Bottom)!;
        float h = serial.Bounds.Height;
        if (serial.Words.Count != 1 || !PrintedCode(serial.Text) || serial.Text.Length is < 8 or > 32 ||
            !(h >= 8 && h <= 24) || !(serial.Bounds.Width >= h * 5 && serial.Bounds.Width <= 360) ||
            !frame.Contains(serial.Bounds)) return;
        var stripes = Rectangle.Round(new RectangleF(serial.Bounds.X - serial.Bounds.Width / 2,
            serial.Bounds.Top - 3.8f * h, serial.Bounds.Width * 2, 2.2f * h));
        if (!frame.Contains(stripes) || !HasPrintedStripes(image, stripes)) return;

        var above = result.Lines.Where(l => l != serial).OrderByDescending(l => l.Bounds.Bottom).ToList();
        var fields = new List<TextLineRegion>();
        TextLineRegion? heading = null;
        while (above.Count > 0)
        {
            var bottom = above[0].Bounds.Bottom;
            var row = above.TakeWhile(l => bottom - l.Bounds.Bottom <= h * .5f)
                .OrderBy(l => l.Bounds.Left).ToArray();
            if (row.Length is < 1 or > 2 || row.Any(l => !frame.Contains(l.Bounds) ||
                l.Bounds.Height < .7 * h || l.Bounds.Height > 1.8 * h ||
                !l.RecognitionClipBounds.IsEmpty || !l.ExcludedGraphicBounds.IsEmpty ||
                l.Words.Any(w => w.Footprint != null))) return;
            var left = row[0].Bounds;
            if (fields.Count == 0)
            {
                if (bottom >= stripes.Top || stripes.Top - bottom > 4 * h) return;
            }
            else
            {
                float gap = Math.Min(fields[^1].Bounds.Top, fields[^2].Bounds.Top) - bottom;
                if (gap < .5 * h || gap > 5 * h || Math.Abs(left.Left - fields[0].Bounds.Left) > .5 * h) return;
                if (fields.Count >= 6 && left.Right > fields[1].Bounds.Left + h)
                {
                    if (row.Length == 2 && row[1].Bounds.Left - left.Right < 2 * h) return;
                    var rule = Rectangle.FromLTRB((int)left.Left, (int)Math.Ceiling(bottom) + 1,
                        (int)left.Right, (int)Math.Floor(bottom + gap) - 1);
                    if (rule.Height < 2 || rule.Width > 1024 || !HasPrintedRule(image, rule)) return;
                    heading = row[0];
                    break;
                }
            }
            if (row.Length != 2 || row[1].Bounds.Left - left.Right < 2 * h ||
                left.Width > 12 * h || row[1].Bounds.Width > 30 * h ||
                !row[0].Text.Any(char.IsLetter) ||
                fields.Count > 0 && Math.Abs(row[1].Bounds.Left - fields[1].Bounds.Left) > .5 * h) return;
            fields.Add(row[0]);
            fields.Add(row[1]);
            above.RemoveRange(0, 2);
        }
        if (heading == null) return;
        var positions = fields.Select(l => result.Lines.IndexOf(l)).Order().ToArray();
        if (positions[^1] - positions[0] + 1 != positions.Length ||
            positions[0] <= result.Lines.IndexOf(heading) || positions[^1] >= result.Lines.IndexOf(serial)) return;
        token.ThrowIfCancellationRequested();
        for (int i = 0; i < positions.Length; i += 2)
        {
            result.Lines[positions[i]] = fields[fields.Count - 2 - i];
            result.Lines[positions[i + 1]] = fields[fields.Count - 1 - i];
        }
        var alternatives = (result.RecoveryRawText ?? "").Split(['\r','\n'],
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        foreach (var line in fields.Append(heading))
        {
            if (line.Bounds.Width > 720 || result.ProtectedGraphics.Any(g => g.IntersectsWith(line.Bounds)) ||
                line.Text != string.Join(" ",line.Words.Select(w => w.Text))) continue;
            if (line == heading)
            {
                for (int i = 1; i < line.Words.Count - 1; i++)
                {
                    var word = line.Words[i];
                    if (word.Text is not ("1" or "I" or "l" or "|") ||
                        !TryPrintedSlash(image, line.Bounds, word.Bounds, out _)) continue;
                    word.Text = "/";
                    line.Text = string.Join(" ", line.Words.Select(w => w.Text));
                }
            }
            else if (line.Words.Count == 1 && PrintedCode(line.Text) && line.Text.Count(c => c == '/') == 1)
            {
                string spaced = line.Text.Replace("/", " / ");
                if (!alternatives.Contains(spaced) ||
                    !TryPrintedSlash(image, line.Bounds, line.Bounds, out var parts)) continue;
                string[] words = spaced.Split(' ');
                line.Words.Clear();
                for (int i = 0; i < words.Length; i++)
                    line.Words.Add(new TextWordRegion { Text = words[i], Bounds = parts[i] });
                line.Text = spaced;
            }
        }
        result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
    }

    private static bool HasPrintedStripes(Bitmap image, Rectangle box)
    {
        var pixels = TextRecognition.ReadPixels(image, box);
        int dark = 0, transitions = 0, unstable = 0;
        bool previous = false;
        for (int x = 0; x < box.Width; x++)
        {
            bool mark = pixels[4*x+1] < 140;
            if (mark) dark++;
            if (x > 0 && mark != previous) transitions++;
            previous = mark;
            for (int y = 1; y < box.Height; y++)
                if ((pixels[4*(y*box.Width+x)+1] < 140) != mark) { unstable++; break; }
        }
        return transitions >= 16 && dark >= box.Width / 5 && dark <= 4 * box.Width / 5 &&
            unstable <= box.Width / 8;
    }

    private static bool HasPrintedRule(Bitmap image, Rectangle box)
    {
        var pixels = TextRecognition.ReadPixels(image, box);
        for (int y = 0; y < box.Height; y++)
        {
            int dark = 0;
            for (int x = 0; x < box.Width; x++)
                if (pixels[4*(y*box.Width+x)+1] < 165) dark++;
            if (dark >= .95 * box.Width) return true;
        }
        return false;
    }

    // Isolate a stroke between two word spaces. Require a continuous narrow
    // diagonal across the line height. A numeral's stem, cap or foot must
    // fail the direction, per-row width or straightness check.
    private static bool TryPrintedSlash(Bitmap image, RectangleF line, RectangleF target, out RectangleF[] parts)
    {
        parts = [];
        var box = Rectangle.FromLTRB((int)line.Left, (int)line.Top,
            (int)Math.Ceiling(line.Right), (int)Math.Ceiling(line.Bottom));
        var pixels = TextRecognition.ReadPixels(image, box);
        int w = box.Width, h = box.Height, gap = Math.Max(3, (int)Math.Ceiling(h / 4d));
        int Tone(int x, int y) => pixels[4 * (y * w + x) + 1];
        var columns = new List<int>();
        for (int x = 0; x < w; x++)
            for (int y = 0; y < h; y++)
                if (Tone(x,y) < 185) { columns.Add(x); break; }
        for (int i = 1; i < columns.Count - 1; i++)
        {
            int left = columns[i];
            if (left - columns[i-1] <= gap) continue;
            int last = i;
            while (last + 1 < columns.Count && columns[last+1] == columns[last]+1) last++;
            if (last + 1 >= columns.Count || columns[last+1] - columns[last] <= gap) continue;
            int right = columns[last] + 1;
            if (right - left > .6 * h || box.X + left < target.Left - 1 || box.X + right > target.Right + 1) continue;
            var centers = new List<double>();
            int top = -1;
            for (int y = 0; y < h; y++)
            {
                int mass = 0, sum = 0, width = 0;
                for (int x = left; x < right; x++)
                {
                    int shade = Tone(x, y);
                    if (shade >= 185) continue;
                    mass += 225 - shade;
                    sum += x * (225 - shade);
                    width++;
                }
                if (width == 0) continue;
                if (top == -1) top = y;
                if (y != top + centers.Count || width > Math.Ceiling(.23*h)) { centers.Clear(); break; }
                centers.Add((double)sum/mass);
            }
            if (centers.Count < Math.Max(7, .7 * h)) continue;
            double drift = centers[0] - centers[^1], slope = drift / (centers.Count - 1);
            if (drift < 1.8 || slope is < .18 or > .52 ||
                centers.Where((x,y) => Math.Abs(x - (centers[0] - y*slope)) > .85).Any()) continue;
            if (parts.Length != 0) return false;
            parts = [RectangleF.FromLTRB(line.Left, line.Top, box.X + columns[i-1] + 1, line.Bottom),
                new RectangleF(box.X + left, box.Y + top, right - left, centers.Count),
                RectangleF.FromLTRB(box.X + columns[last+1], line.Top, line.Right, line.Bottom)];
        }
        return parts.Length == 3;
    }
}
