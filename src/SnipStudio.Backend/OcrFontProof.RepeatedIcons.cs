#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // A list control can return a single pictogram as an isolated letter
    // far from the label in reading order. Use its source coordinates and
    // require two other complete matching icons beside aligned labels.
    internal static void SeparateRepeatedRowIcons(TextRecognitionResult result, Bitmap image, CancellationToken token)
    {
        if (result.IsCodeLayout || result.DetectedGrid != null || result.Lines.Count is < 4 or > 256 ||
            Math.Abs(result.TextAngle ?? 0) > 1) return;
        var frame = new Rectangle(Point.Empty, image.Size);
        static float Mid(RectangleF b) => b.Top + b.Height / 2;
        var labels = result.Lines.Where(l => l.Text.Length >= 3 && l.Text.Any(char.IsLetter) &&
            l.Words.Count > 0 && l.RecognitionClipBounds.IsEmpty &&
            l.Words.All(w => w.Footprint == null)).ToArray();
        if (labels.Length < 3) return;
        var matches = new List<(TextLineRegion Mark, TextLineRegion Label, Rectangle Area)>();
        foreach (var line in result.Lines.Where(l => l.Text.Length == 1 && char.IsLetter(l.Text[0]) &&
            l.Words.Count == 1 && l.Words[0].Text == l.Text && l.Words[0].Footprint == null &&
            l.Bounds.Width is >= 9 and <= 36 && l.Bounds.Height is >= 10 and <= 40 &&
            l.ExcludedGraphicBounds.IsEmpty && l.RecognitionClipBounds.IsEmpty).Take(32))
        {
            token.ThrowIfCancellationRequested();
            if (result.ProtectedGraphics.Count + matches.Count >= 512) break;
            var b = line.Bounds;
            var label = labels.Where(l => l.Bounds.Left - b.Right is >= 3 and <= 32 &&
                Math.Abs(Mid(l.Bounds) - Mid(b)) <= b.Height * .35f).MinBy(l => l.Bounds.Left);
            if (label == null || !label.ExcludedGraphicBounds.IsEmpty || matches.Any(m => m.Label == label)) continue;
            var probe = Rectangle.Inflate(Rectangle.Ceiling(b), 2, 2);
            if (!frame.Contains(probe) || result.ProtectedGraphics.Any(p => p.IntersectsWith(probe)) ||
                result.Lines.Any(l => l != line && l.Bounds.IntersectsWith(probe)) ||
                Crop(image, line, probe) is not { } mark || Math.Abs(mark.W - b.Width) > 2 ||
                Math.Abs(mark.H - b.Height) > 2 || RowIconPattern(image, mark.Area) is not { } pattern) continue;

            var copies = new List<Rectangle> { mark.Area };
            foreach (var peer in labels.Where(l => l != label && Math.Abs(l.Bounds.Left - label.Bounds.Left) <= 2).Take(20))
            {
                token.ThrowIfCancellationRequested();
                int top = (int)Math.Round(Mid(peer.Bounds) - mark.H / 2f);
                var box = new Rectangle(mark.Area.Left - 1, top - 4, mark.W + 2, mark.H + 8);
                if (!frame.Contains(box) || Crop(image, peer, box) is not { } other ||
                    other.Area.Size != mark.Area.Size || other.Area.Left != mark.Area.Left ||
                    copies.Any(c => c.IntersectsWith(other.Area)) ||
                    RowIconPattern(image, other.Area) is not { } candidate ||
                    !pattern.AsSpan().SequenceEqual(candidate)) continue;
                copies.Add(other.Area);
                if (copies.Count == 3) break;
            }
            if (copies.Count == 3) matches.Add((line, label, mark.Area));
        }
        if (matches.Count == 0) return;
        token.ThrowIfCancellationRequested();
        foreach (var (line, label, area) in matches)
        {
            result.Lines.Remove(line);
            result.ProtectedGraphics.Add(area);
            label.ExcludedGraphicBounds = area;
        }
        result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
    }

    // Require a broad solid body with flat top and bottom edges and a
    // narrower projection at each end. ClearType letters, rings and plain
    // colored squares do not have these features. Compare all pixels except
    // the two flat fills that vary with selection and file type.
    private static int[]? RowIconPattern(Bitmap image, Rectangle area)
    {
        int w = area.Width, h = area.Height;
        if (w < 10 || h < 10 || w * 2 < h || h * 2 < w) return null;
        var data = TextRecognition.ReadPixels(image, Rectangle.Inflate(area, 1, 1));
        int At(int x, int y) => BitConverter.ToInt32(data, 4 * ((y + 1) * (w + 2) + x + 1));
        int paper = At(-1, -1);
        for (int x = -1; x <= w; x++)
            if (At(x, -1) != paper || At(x, h) != paper) return null;
        for (int y = 0; y < h; y++)
            if (At(-1, y) != paper || At(w, y) != paper) return null;
        int top = 0, end = h;
        while (top < h && At(0, top) == paper) top++;
        while (end > top && At(0, end - 1) == paper) end--;
        if (top < 2 || end >= h || end - top < h / 3) return null;
        int accent = At(0, top);
        for (int x = 0; x < w * 2 / 3; x++)
            if (At(x, top) != accent) return null;
        var colors = new HashSet<int>();
        var pattern = new int[w * h];
        for (int y = 0; y < h; y++)
        {
            bool body = y >= top && y < end;
            if (At(0, y) != (body ? accent : paper)) return null;
            int first = w, last = -1, count = 0;
            for (int x = 0; x < w; x++)
            {
                int pixel = At(x, y);
                if ((uint)pixel >> 24 != 255) return null;
                if (pixel != paper)
                {
                    if (colors.Add(pixel) && colors.Count > 7) return null;
                    first = Math.Min(first, x);
                    last = x;
                    count++;
                }
                pattern[y*w+x] = pixel == paper ? 0 : pixel == accent ? 1 : pixel;
            }
            if (body && count != w) return null;
            if ((y == 0 || y == h - 1) && (count * 2 < w || count != last - first + 1)) return null;
        }
        return colors.Count >= 3 ? pattern : null;
    }
}
