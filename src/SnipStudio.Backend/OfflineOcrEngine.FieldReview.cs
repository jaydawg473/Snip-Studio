#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;

namespace SnipStudio.WinUI.Backend;

internal static partial class OfflineOcrEngine
{
    // A tile straddling a frame can pick the outside panel as its paper,
    // merging the field fill and digits into one component. Sample paper
    // inside matching edit frames and look for strokes without decoding them.
    internal static void ReviewFieldGaps(TextRecognitionResult result, Bitmap image, byte[] gray, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int w = image.Width, h = image.Height;
        var lines = result.Lines;
        if (!result.Available || result.IsCodeLayout || result.DetectedGrid != null ||
            lines.Count is < 5 or > 80 || gray.Length != (long)w * h ||
            result.ProtectedGraphics.Count > 512 || result.PossibleMissingText.Count > 512) return;

        int Pixel(int x, int y) => gray[y * w + x];
        var fields = new List<(Rectangle Frame, float LabelX, bool Read)>();
        int probes = 128;
        foreach (var label in lines)
        {
            token.ThrowIfCancellationRequested();
            var b = label.Bounds;
            if (b.Height is < 6 or > 28 || !new RectangleF(0, 0, w, h).Contains(b) ||
                label.Text is not { Length: > 0 and <= 96 } || !label.Text.Any(char.IsLetter)) continue;
            int cy = (int)(b.Top + b.Height / 2);
            int limit = Math.Min(w - 4, (int)b.Right + 512);
            for (int x = (int)Math.Ceiling(b.Right) + 1; x < limit; x++)
            {
                int edge = Pixel(x, cy);
                if (Math.Abs(edge - Pixel(x - 1, cy)) < 20 || edge == Pixel(x + 1, cy)) continue;
                int top = cy, bottom = cy;
                while (top > 0 && cy - top < 28 && Pixel(x, top - 1) == edge) top--;
                while (bottom + 1 < h && bottom - cy < 28 && Pixel(x, bottom + 1) == edge) bottom++;
                if (bottom - top is < 14 or > 48 || Math.Abs(top + bottom - 2 * cy) > 6) continue;
                if (--probes < 0) return;
                int right = x;
                while (right + 1 < w && right - x < 1200 &&
                    Pixel(right + 1, top) == edge && Pixel(right + 1, bottom) == edge) right++;
                if (right - x < 3 * (bottom - top) || right - x >= 1200 ||
                    Enumerable.Range(top, bottom - top + 1).Any(y => Pixel(right, y) != edge)) continue;
                var frame = Rectangle.FromLTRB(x, top, right + 1, bottom + 1);
                if (fields.Any(f => f.Frame.IntersectsWith(frame)) ||
                    result.ProtectedGraphics.Any(p => p.IntersectsWith(frame)) ||
                    lines.Any(l => l.ExcludedGraphicBounds.IntersectsWith(frame))) break;
                var value = lines.FirstOrDefault(l => l.Bounds.IntersectsWith(frame));
                if (value == null || ((RectangleF)frame).Contains(value.Bounds) &&
                    value.Bounds.Left - x <= b.Height && !string.IsNullOrWhiteSpace(value.Text))
                    fields.Add((frame, b.Left, value != null));
                break;
            }
        }

        foreach (var (frame, labelX, read) in fields)
        {
            token.ThrowIfCancellationRequested();
            if (read || result.PossibleMissingText.Any(p => p.IntersectsWith(frame))) continue;
            int peers = fields.Count(f => f.Read && Math.Abs(f.LabelX - labelX) <= 4 &&
                f.Frame.Left == frame.Left && f.Frame.Size == frame.Size);
            if (peers < 2) continue;

            // Skip both layers of a double border. Count separated strokes
            // across several scanlines so a blank, caret or rule cannot pass.
            var inner = Rectangle.Inflate(frame, -2, -2);
            int paper = Pixel(inner.Left, inner.Top);
            int left = inner.Right, right = inner.Left, top = inner.Bottom, bottom = inner.Top;
            int ink = 0, rows = 0, widest = 0;
            for (int y = inner.Top; y < inner.Bottom; y++)
            {
                int strokes = 0, count = 0;
                bool previous = false;
                for (int x = inner.Left; x < inner.Right; x++)
                {
                    bool on = Math.Abs(Pixel(x, y) - paper) >= 48;
                    if (on && !previous) strokes++;
                    previous = on;
                    if (!on) continue;
                    count++;
                    left = Math.Min(left, x);
                    right = Math.Max(right, x + 1);
                    top = Math.Min(top, y);
                    bottom = y + 1;
                }
                if (strokes >= 3) rows++;
                widest = Math.Max(widest, count);
                ink += count;
            }
            var gap = Rectangle.FromLTRB(left, top, right, bottom);
            // A narrow two-digit value needs stronger evidence than a long
            // label. Require a third peer and repeated independent strokes.
            bool narrowPair = peers >= 3 && rows >= 4 && gap.Width >= gap.Height * 1.2;
            if (rows >= 3 && gap.Height >= 6 && gap.Height <= inner.Height * .8 &&
                (gap.Width >= gap.Height * 1.5 || narrowPair) && gap.Left - inner.Left <= gap.Height &&
                Math.Abs(gap.Top + gap.Bottom - inner.Top - inner.Bottom) <= 6 &&
                widest < gap.Width * .85 && ink >= gap.Width * gap.Height * .1)
                result.PossibleMissingText.Add(gap);
        }
    }
}
