#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Net.Mail;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // Two independently ordered runs can be a header timestamp read last,
    // or a clock column read before the descriptions of its events. Require
    // a single upward jump and evidence of the association in the image.
    internal static void OrderMessageAndAgenda(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        var lines = result.Lines;
        if (!result.Available || result.IsCodeLayout || result.IsCaptionedDialog || result.DetectedGrid != null ||
            result.HasUncertainClippedText || !(Math.Abs(result.TextAngle ?? 0) <= 1) ||
            lines.Count is < 4 or > 160 || (long)source.Width * source.Height > 4_000_000) return;
        int split = -1;
        for (int i = 1; i < lines.Count; i++)
        {
            if (lines[i].Bounds.Bottom >= lines[i - 1].Bounds.Top) continue;
            if (split >= 0) return;
            split = i;
        }
        if (split < 0) return;
        token.ThrowIfCancellationRequested();
        var frame = new RectangleF(0, 0, source.Width, source.Height);
        if (lines.Any(l => !frame.Contains(l.Bounds) || l.Bounds.Height is < 6 or > 56 ||
            l.Bounds.Width < 1 || string.IsNullOrWhiteSpace(l.Text) || l.Words.Count == 0 ||
            l.Words.Any(w => w.Footprint != null))) return;

        var ordered = split == lines.Count - 1 ? Message() : Agenda();
        if (ordered == null || ordered.Count != lines.Count) return;
        token.ThrowIfCancellationRequested();
        // Preserve the original regions, including duplicate labels, word
        // boundaries, graphics and any limits on unrelated controls.
        for (int i = 0; i < lines.Count; i++) lines[i] = ordered[i];
        result.Text = string.Join(Environment.NewLine, lines.Select(l => l.Text));

        List<TextLineRegion>? Message()
        {
            var stamp = lines[^1];
            var b = stamp.Bounds;
            if (stamp.Text.Length > 64 || !stamp.Text.Contains(':') || !stamp.RecognitionClipBounds.IsEmpty ||
                !DateTime.TryParse(stamp.Text, CultureInfo.InvariantCulture, DateTimeStyles.NoCurrentDateDefault,
                    out var date) || date.Year == 1) return null;
            int i = lines.FindIndex(l => l.Bounds.Bottom > b.Top);
            if (i < 0 || i + 2 >= split) return null;
            var sender = lines[i];
            var field = lines[i + 1];
            var a = sender.Bounds;
            float h = Math.Min(a.Height, b.Height);
            int colon = field.Text.IndexOf(':');
            if (!sender.RecognitionClipBounds.IsEmpty || !field.RecognitionClipBounds.IsEmpty ||
                sender.Text.Length > 320 || !sender.Text.Contains('@') || !sender.Text.EndsWith('>') ||
                !MailAddress.TryCreate(sender.Text, out _) || colon is < 1 or > 20 ||
                !field.Text[..colon].All(char.IsLetter) || field.Text.Length <= colon + 2 || field.Text[colon+1] != ' ' ||
                Math.Abs(field.Bounds.Left - a.Left) > h / 2 || field.Bounds.Top < Math.Max(a.Bottom, b.Bottom) ||
                field.Bounds.Top - a.Bottom > h * 2 || RectangleF.Union(a, b).Height > h * 1.5f ||
                b.Left - a.Right < 2 * h || source.Width - b.Right > 4 * h) return null;
            // An already ordered body must return to the left and extend
            // into the gap. Reject a second independent text column.
            bool crosses = false;
            for (int k = i + 2; k < split; k++)
            {
                var body = lines[k].Bounds;
                if (body.Top < lines[k - 1].Bounds.Bottom || body.Left >= b.Left) return null;
                if (body.Left < a.Left - h && body.Right > a.Right + h) crosses = true;
            }
            var gap = Rectangle.FromLTRB((int)Math.Ceiling(a.Right) + 1, (int)Math.Min(a.Top, b.Top),
                (int)b.Left - 1, (int)Math.Ceiling(Math.Max(a.Bottom, b.Bottom)));
            if (!crosses || result.ProtectedGraphics.Any(g => g.IntersectsWith(gap))) return null;
            var pixels = TextRecognition.ReadPixels(source, gap);
            int paper = BitConverter.ToInt32(pixels, 0);
            if (paper >>> 24 != 255) return null;
            for (int p = 4; p < pixels.Length; p += 4)
                if (BitConverter.ToInt32(pixels, p) != paper) return null;
            var order = lines.GetRange(0, split);
            order.Insert(i + 1, stamp);
            return order;
        }

        List<TextLineRegion>? Agenda()
        {
            int start = split;
            while (start > 0 && lines[start - 1].Text.Length <= 10 &&
                TimeOnly.TryParseExact(lines[start - 1].Text, ["h:mm tt", "H:mm"], CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out _)) start--;
            if (split - start < 2 || lines.Count - split < (split - start) * 2) return null;
            float first = Math.Min(lines[start].Bounds.Top, lines[split].Bounds.Top);
            if (lines.Take(start).Any(l => l.Bounds.Bottom > first) ||
                lines.Skip(start).Any(l => !l.RecognitionClipBounds.IsEmpty)) return null;
            var clocks = lines.GetRange(start, split - start);
            float h = clocks[0].Bounds.Height;
            float label = lines[split].Bounds.Left;
            if (clocks.Any(l => Math.Abs(l.Bounds.Left - clocks[0].Bounds.Left) > h / 2) ||
                lines.Skip(split).Any(l => Math.Abs(l.Bounds.Left - label) > h / 2)) return null;
            int left = (int)Math.Ceiling(clocks.Max(l => l.Bounds.Right)) + 1;
            int right = (int)lines.Skip(split).Min(l => l.Bounds.Left) - 1;
            if (right - left < h) return null;
            var order = lines.GetRange(0, start);
            int next = split;
            Rectangle previous = Rectangle.Empty;
            for (int i = start; i < split; i++)
            {
                token.ThrowIfCancellationRequested();
                var clock = lines[i].Bounds;
                if (next >= lines.Count || Math.Abs(lines[next].Bounds.Top - clock.Top) > h / 2 ||
                    !lines[next].Text.Any(char.IsLetter)) return null;
                int title = next++;
                float stop = i + 1 < split ? lines[i + 1].Bounds.Top - h / 2 : source.Height;
                while (next < lines.Count && lines[next].Bounds.Top < stop)
                {
                    if (lines[next].Bounds.Top <= lines[next - 1].Bounds.Bottom) return null;
                    next++;
                }
                if (next == title + 1 || lines[next - 1].Bounds.Bottom > stop) return null;
                int top = (int)Math.Min(clock.Top, lines[title].Bounds.Top);
                int bottom = (int)Math.Ceiling(lines[next - 1].Bounds.Bottom);
                var bar = AccentBar(Rectangle.FromLTRB(left, top, right, bottom), (int)Math.Ceiling(h));
                if (bar.IsEmpty || !previous.IsEmpty && (bar.X != previous.X || bar.Width != previous.Width ||
                    bar.Top <= previous.Bottom)) return null;
                previous = bar;
                order.Add(lines[i]);
                order.AddRange(lines.GetRange(title, next - title));
            }
            return order;
        }

        // A solid accent spanning the title and its details must end in
        // blank space on both sides of this event. A continuous column rule
        // or an icon in the gutter does not establish separate cards.
        Rectangle AccentBar(Rectangle gap, int margin)
        {
            var area = Rectangle.Intersect(new Rectangle(Point.Empty, source.Size), Rectangle.Inflate(gap, 0, margin));
            var pixels = TextRecognition.ReadPixels(source, area);
            int At(int x, int y) => BitConverter.ToInt32(pixels, 4 * ((y - area.Top) * area.Width + x - area.Left));
            int paper = At(gap.Left, gap.Top);
            int x = gap.Left + 1;
            while (x < gap.Right && At(x, gap.Top) == paper) x++;
            if (x == gap.Right || paper >>> 24 != 255) return Rectangle.Empty;
            int ink = At(x, gap.Top), end = x + 1;
            while (end < gap.Right && At(end, gap.Top) == ink) end++;
            if (ink >>> 24 != 255 || end == gap.Right || end - x < 2 || end - x > margin) return Rectangle.Empty;
            int top = gap.Top, bottom = gap.Bottom;
            while (top > area.Top && At(x, top - 1) == ink) top--;
            while (bottom < area.Bottom && At(x, bottom) == ink) bottom++;
            if (top == area.Top || bottom == area.Bottom) return Rectangle.Empty;
            for (int y = top - 1; y <= bottom; y++)
            for (int col = gap.Left; col < gap.Right; col++)
                if (At(col, y) != (y >= top && y < bottom && col >= x && col < end ? ink : paper))
                    return Rectangle.Empty;
            return Rectangle.FromLTRB(x, top, end, bottom);
        }
    }
}
