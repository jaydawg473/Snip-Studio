#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // A scaled window may have a flush or inset title band and no system
    // icon. Require both a drawn cross and aligned, framed footer buttons.
    // An isolated X or square elsewhere is not enough.
    private static bool TryFramedDialog(TextRecognitionResult result, Bitmap source, byte[] header,
        CancellationToken token)
    {
        var lines = result.Lines;
        if (result.IsCodeLayout || lines.Count is < 6 or > 24 || result.ProtectedGraphics.Count > 508) return false;
        int w = source.Width;
        int Pixel(int x, int y) => BitConverter.ToInt32(header, 4 * (y * w + x));
        int paper = Pixel(2, 2);
        bool inset = paper != Pixel(2, 0);
        if ((paper >>> 24) != 255) return false;
        int h = 2;
        while (h < 76 && Pixel(2, h) == paper) h++;
        if (h is < 24 or >= 76 || w < 6 * h || source.Height < 4 * h || Pixel(2, h + 2) == paper)
            return false;
        int edge = inset ? 2 : 0;
        for (int x = edge; x < w - edge; x++)
            if (Pixel(x, edge) != paper || Pixel(x, h - 1) != paper || Pixel(x, h) != Pixel(2, h)) return false;
        var titles = lines.Where(l => l.Bounds.Top < h).OrderBy(l => l.Bounds.Left).ToArray();
        if (titles.Length is < 1 or > 2 || titles[0].Bounds.Left > h * 1.5 ||
            titles[0].Bounds.Right > w - h * 2 || titles[0].Bounds.Top < h * .1 ||
            titles[0].Bounds.Bottom > h * .9) return false;

        // Ignore only the faint halo. Every stronger pixel must lie on
        // one of the diagonals, with both strokes present in every row.
        int Ink(int x, int y) => Math.Abs(((paper >> 8) & 255) - ((Pixel(x, y) >> 8) & 255)) >= 40 ? 1 : 0;
        int left = w, right = 0, top = h, bottom = 0;
        for (int y = 2; y < h; y++)
        for (int x = w - h * 5 / 4; x < w; x++)
        {
            if (Ink(x, y) == 0) continue;
            left = Math.Min(left, x);
            right = Math.Max(right, x + 1);
            top = Math.Min(top, y);
            bottom = Math.Max(bottom, y + 1);
        }
        var cross = Rectangle.FromLTRB(left, top, right, bottom);
        if (cross.Width < h * .22 || cross.Width > h * .42 || Math.Abs(cross.Width - cross.Height) > 1 ||
            Math.Abs(left + right - 2 * w + 1.2 * h) > h * .25 || Math.Abs(top + bottom - h) > h * .15 ||
            !DrawnCross(cross, Ink, 0, 1)) return false;
        var symbol = titles.ElementAtOrDefault(1);
        // Without the outer frame, require the OCR mark itself and a
        // separate title. Don't reinterpret a heading or cut-off row.
        if (!inset && (symbol == null || titles[0].Words.Count == 0 ||
            titles[0].Bounds.Left < h * .15 || titles[0].Bounds.Left > h)) return false;
        if (symbol != null && (symbol.Text is not ("x" or "X" or "×" or "><") || symbol.Words.Count != 1 ||
            !RectangleF.Inflate(cross, 2, 2).Contains(symbol.Bounds) ||
            !RectangleF.Inflate(symbol.Bounds, 2, 2).Contains(cross))) return false;
        if (!HasFlatButtonRow(lines, source, token)) return false;

        // Only a four-sided, empty inset with a separate adjacent label
        // can be an unchecked box. Preserve standalone letters and marks.
        var boxes = new List<(TextLineRegion Mark, TextLineRegion Label, Rectangle Box)>();
        foreach (var mark in lines)
        {
            token.ThrowIfCancellationRequested();
            var r = mark.Bounds;
            if (mark.Words.Count != 1 || mark.Text.Length != 1 || r.Top <= h ||
                r.Width is < 10 or > 36 || Math.Abs(r.Width - r.Height) > 1) continue;
            var labels = lines.Where(l => l.Text.Length >= 3 && l.ExcludedGraphicBounds.IsEmpty &&
                l.Bounds.Left - r.Right >= 3 && l.Bounds.Left - r.Right <= r.Width &&
                Math.Abs(l.Bounds.Top + l.Bounds.Height / 2 - r.Top - r.Height / 2) < r.Height * .25).ToArray();
            if (labels.Length != 1 || !lines.Any(l => l != labels[0] && Math.Abs(l.Bounds.Left - labels[0].Bounds.Left) <= 2 &&
                Math.Abs(l.Bounds.Top - labels[0].Bounds.Top) < 3 * r.Height)) continue;
            var box = Rectangle.Round(r);
            if (lines.Any(l => l != mark && l.Bounds.IntersectsWith(box)) || !EmptyDialogBox(source, box)) continue;
            boxes.Add((mark, labels[0], box));
        }
        if (result.ProtectedGraphics.Count + boxes.Count + 1 > 512) return false;
        token.ThrowIfCancellationRequested();
        if (symbol != null) lines.Remove(symbol);
        result.ProtectedGraphics.Add(Rectangle.Inflate(cross, 1, 1));
        foreach (var (mark, label, box) in boxes)
        {
            lines.Remove(mark);
            label.ExcludedGraphicBounds = box;
            result.ProtectedGraphics.Add(box);
        }
        OrderCaptionedDialog(result, source);
        result.Text = string.Join(Environment.NewLine, lines.Select(l => l.Text));
        return true;
    }

    private static bool EmptyDialogBox(Bitmap source, Rectangle box)
    {
        var area = Rectangle.Inflate(box, 1, 1);
        if (!new Rectangle(Point.Empty, source.Size).Contains(area)) return false;
        var pixels = TextRecognition.ReadPixels(source, area);
        int At(int x, int y) => BitConverter.ToInt32(pixels, 4 * (y * area.Width + x));
        int paper = At(0, 0);
        for (int y = 0; y < area.Height; y++)
        for (int x = 0; x < area.Width; x++)
        {
            int d = Math.Min(Math.Min(x, area.Width - 1 - x), Math.Min(y, area.Height - 1 - y));
            int p = At(x, y);
            if ((d == 0 || d >= 4) && p != paper) return false;
            if (d == 1 && Math.Abs(((p >> 8) & 255) - ((paper >> 8) & 255)) < 20) return false;
        }
        return true;
    }

    private static bool HasFlatButtonRow(List<TextLineRegion> lines, Bitmap source, CancellationToken token)
    {
        int w = source.Width, end = source.Height, offset = Math.Max(0, end - 160);
        var last = lines.MaxBy(l => l.Bounds.Bottom)!.Bounds;
        if (last.Height is < 7 or > 32 || end - last.Bottom > last.Height * 4) return false;
        var footer = lines.Where(l => Math.Abs(l.Bounds.Top - last.Top) <= last.Height * .4)
            .OrderBy(l => l.Bounds.Left).ToArray();
        if (footer.Length is < 2 or > 3 || lines.Except(footer).Max(l => l.Bounds.Bottom) + last.Height > last.Top)
            return false;
        var pixels = TextRecognition.ReadPixels(source, Rectangle.FromLTRB(0, offset, w, end));
        int At(int x, int y) => BitConverter.ToInt32(pixels, 4 * ((y - offset) * w + x));
        int previous = 0, rowTop = -1, rowBottom = -1;
        foreach (var button in footer)
        {
            token.ThrowIfCancellationRequested();
            var r = button.Bounds;
            if (r.Left < 10 || r.Right > w - 10 || r.Top <= offset || r.Bottom >= end ||
                button.Words.Count > 4 || button.Text.Length > 24) return false;
            int cx = (int)r.Left - 6, cy = (int)(r.Top + r.Height / 2);
            int l = cx, b = cy, t = cy, a = (int)r.Right + 6;
            int fill = At(cx, cy);
            if (At(a, cy) != fill) return false;
            while (l > 0 && At(l - 1, cy) == fill) l--;
            while (a + 1 < w && At(a + 1, cy) == fill) a++;
            while (t > offset && At(cx, t - 1) == fill) t--;
            while (b + 1 < end && At(cx, b + 1) == fill) b++;
            if (l <= previous || a == w - 1 || t == offset || b == end - 1 || b - t is < 16 or > 96 ||
                t >= r.Top - 2 || b <= r.Bottom + 2 || a - l < 1.4 * (b - t) ||
                Math.Abs(l + a - r.Left - r.Right) > 8 ||
                // Ink with descenders can sit below the center of a scaled
                // button. Bound the offset by the measured face height.
                Math.Abs(t + b - r.Top - r.Bottom) > Math.Max(8, r.Height / 2) ||
                rowTop >= 0 && (Math.Abs(t - rowTop) > 1 || Math.Abs(b - rowBottom) > 1)) return false;
            for (int x = l + 2; x <= a - 2; x++)
                if (At(x, t) != fill || At(x, b) != fill || At(x, t - 1) == fill || At(x, b + 1) == fill) return false;
            for (int y = t + 2; y <= b - 2; y++)
                if (At(l, y) != fill || At(a, y) != fill || At(l - 1, y) == fill || At(a + 1, y) == fill) return false;
            previous = a;
            rowTop = t;
            rowBottom = b;
        }
        return true;
    }
}
