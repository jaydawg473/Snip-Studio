#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using SnipStudio;

namespace SnipStudio.WinUI.Backend;

internal static class OcrCodeGlyphs
{
    // A lone closing brace is often skipped altogether. The code block
    // predicts where to look, but only a complete glyph can supply text.
    internal static int Recover(TextRecognitionResult result, Bitmap image, CancellationToken token)
    {
        if (!result.Available || result.DetectedGrid != null || result.Lines.Count is < 2 or > 1024 ||
            !result.Lines.Any(l => l.Text.EndsWith('{'))) return 0;

        var rows = new List<(RectangleF Box, string Text)>();
        foreach (var line in result.Lines.OrderBy(l => l.Bounds.Top + l.Bounds.Height / 2))
        {
            if (!line.ExcludedGraphicBounds.IsEmpty || !line.RecognitionClipBounds.IsEmpty) return 0;
            if (rows.Count == 0 || rows[^1].Box.Bottom <= line.Bounds.Top + line.Bounds.Height / 2)
                rows.Add((line.Bounds, line.Text));
            else
            {
                var last = rows[^1];
                rows[^1] = (RectangleF.Union(last.Box, line.Bounds), last.Box.Left < line.Bounds.Left
                    ? last.Text + " " + line.Text : line.Text + " " + last.Text);
            }
        }

        int restored = 0, probes = 0;
        for (int i = 0; i + 1 < rows.Count && probes < 16; i++)
        {
            token.ThrowIfCancellationRequested();
            var (head, text) = rows[i];
            if (!text.EndsWith('{') || head.Height is < 7 or > 48 ||
                (!text.Contains(')') && !rows[i + 1].Text.EndsWith(';'))) continue;
            float pitch = Center(rows[i + 1].Box) - Center(head);
            if (pitch < head.Height * 1.1f || pitch > head.Height * 3.8f) continue;
            for (int j = i + 1; j < Math.Min(rows.Count, i + 65); j++)
            {
                var body = rows[j].Box;
                if (body.Left < head.Left + head.Height * .4f ||
                    Math.Abs(Center(body) - Center(rows[j - 1].Box) - pitch) > pitch * .25f) break;
                if (j + 1 < rows.Count && Center(rows[j + 1].Box) - Center(body) < pitch * 1.6f) continue;
                probes++;
                var glyph = FindBrace(image, head, Center(body) + pitch, pitch);
                if (glyph.IsEmpty || result.ProtectedGraphics.Any(g => g.IntersectsWith(glyph)) ||
                    result.Lines.Any(l => l.Bounds.IntersectsWith(glyph))) break;
                var brace = new TextLineRegion { Text = "}", Bounds = glyph };
                brace.Words.Add(new TextWordRegion { Text = brace.Text, Bounds = glyph });
                int at = result.Lines.FindLastIndex(l => Center(l.Bounds) < Center(glyph));
                result.Lines.Insert(at + 1, brace);
                restored++;
                break;
            }
        }
        if (restored > 0)
        {
            result.RecoveryPasses++;
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
        }
        return restored;
    }

    private static float Center(RectangleF box) => box.Top + box.Height / 2;

    private static Rectangle FindBrace(Bitmap image, RectangleF head, float center, float pitch)
    {
        int left = Math.Max(0, (int)(head.Left - head.Height * .55f));
        int right = Math.Min(image.Width, (int)(head.Left + head.Height * 1.7f));
        int top = Math.Max(0, (int)(center - pitch * .51f));
        int bottom = Math.Min(image.Height, (int)(center + pitch * .51f));
        if (right - left < 6 || bottom - top < 10) return Rectangle.Empty;

        // Read a bounded strip in either polarity. Require connected ink,
        // left-facing terminals, two narrow vertical stems and a distinct
        // central spur. Parentheses and vertical rules lack the spur.
        int paper = Shade(image.GetPixel(left, top));
        var scan = new List<(int Min, int Max)>();
        int first = -1, minX = right, maxX = left;
        for (int y = top; y < bottom; y++)
        {
            int lo = right, hi = left;
            for (int x = left; x < right; x++)
            {
                var pixel = image.GetPixel(x, y);
                if (pixel.A != 255) return Rectangle.Empty;
                if (Math.Abs(Shade(pixel) - paper) < 68) continue;
                lo = Math.Min(lo, x);
                hi = x;
            }
            if (lo > hi) continue;
            if (first < 0) first = y;
            if (y != first + scan.Count || lo <= left || hi >= right - 1) return Rectangle.Empty;
            if (scan.Count > 0 && (hi < scan[^1].Min - 1 || lo > scan[^1].Max + 1)) return Rectangle.Empty;
            scan.Add((lo, hi));
            minX = Math.Min(minX, lo);
            maxX = Math.Max(maxX, hi);
        }
        int h = scan.Count, w = maxX - minX + 1;
        if (h < 9 || h < head.Height * .65f || h > head.Height * 1.55f ||
            w < 4 || w < h * .22f || w > h * .62f || first <= top || first + h >= bottom ||
            Math.Abs(minX - head.Left) > head.Height * .45f || Math.Abs(first + h / 2f - center) > pitch * .24f)
            return Rectangle.Empty;
        var upper = scan[h / 4];
        var lower = scan[h - 1 - h / 4];
        if (scan[0].Min > minX + 1 || scan[^1].Min > minX + 1 ||
            Math.Abs(upper.Min - lower.Min) > 1 || Math.Abs(upper.Max - lower.Max) > 1 ||
            upper.Min <= minX || lower.Min <= minX || upper.Max >= maxX || lower.Max >= maxX ||
            upper.Max - upper.Min >= w / 2 || lower.Max - lower.Min >= w / 2) return Rectangle.Empty;
        for (int y = 0; y < h; y++)
            if (scan[y].Max == maxX && Math.Abs(y - (h - 1) / 2f) > .16f * h) return Rectangle.Empty;
        return new Rectangle(minX, first, w, h);
    }

    private static int Shade(Color c) => (c.R + c.G * 2 + c.B) / 4;
}
