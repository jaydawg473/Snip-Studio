#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // A bullet may be a drawn status light. Require a column of matching
    // capsules and reproduce both rounded ends and every pixel of the light.
    // Ordinary list bullets outside those capsules remain editable.
    internal static void ProtectStatusPills(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        var lines = result.Lines;
        if (!result.Available || result.IsCodeLayout || result.DetectedGrid != null ||
            lines.Count is < 2 or > 256 || result.ProtectedGraphics.Count >= 512 ||
            Math.Abs(result.TextAngle ?? 0) > 1) return;
        var probes = lines.Where(l => l.Words.Count is >= 2 and <= 6 && l.Words[0].Text is "•" or "●" &&
            l.Text.Length is >= 3 and <= 64 && l.Text == string.Join(" ", l.Words.Select(w => w.Text)) &&
            l.ExcludedGraphicBounds.IsEmpty && l.RecognitionClipBounds.IsEmpty &&
            l.Words.All(w => w.Footprint == null)).Take(33).ToArray();
        if (probes.Length is < 2 or > 32) return;
        var pills = new List<(TextLineRegion Line, RectangleF Label, Rectangle Dot, Rectangle Pill)>();
        foreach (var line in probes)
        {
            token.ThrowIfCancellationRequested();
            var bullet = line.Words[0].Bounds;
            var label = line.Words.Skip(1).Select(w => w.Bounds).Aggregate(RectangleF.Union);
            if (bullet.Width is < 8 or > 22 || Math.Abs(bullet.Width - bullet.Height) > 2 ||
                label.Width is < 8 or > 288 || label.Height is < 7 or > 38 ||
                label.Left - bullet.Right is < 5 or > 36 ||
                ChoiceInk(source, Rectangle.Inflate(Rectangle.Round(bullet), 2, 2)) is not { } dot ||
                label.Left - dot.Right < 4 || VerifyStatusPill(source, dot, label) is not { } pill ||
                result.ProtectedGraphics.Any(g => g.IntersectsWith(pill)) ||
                lines.Any(l => l != line && l.Bounds.IntersectsWith(pill))) continue;
            pills.Add((line, label, dot, pill));
        }
        var proven = pills.Where(a => pills.Any(b => a.Pill.Size == b.Pill.Size && a.Pill.X == b.Pill.X &&
            !a.Pill.IntersectsWith(b.Pill) && a.Dot.Size == b.Dot.Size && a.Dot.X == b.Dot.X &&
            Math.Abs(a.Label.Left - b.Label.Left) <= 2)).ToArray();
        if (proven.Length == 0 || result.ProtectedGraphics.Count + proven.Length > 512) return;
        token.ThrowIfCancellationRequested();
        foreach (var (line, label, dot, _) in proven)
        {
            line.ExcludedGraphicBounds = dot;
            result.ProtectedGraphics.Add(dot);
            line.Words.RemoveAt(0);
            line.Bounds = label;
            line.Text = line.Text[2..];
        }
        result.Text = string.Join(Environment.NewLine, lines.Select(l => l.Text));
    }

    private static Rectangle? VerifyStatusPill(Bitmap source, Rectangle dot, RectangleF label)
    {
        var crop = Rectangle.Intersect(new Rectangle(Point.Empty, source.Size),
            Rectangle.Inflate(Rectangle.Ceiling(RectangleF.Union(dot, label)), 96, 40));
        if (!crop.Contains(dot) || !((RectangleF)crop).Contains(label)) return null;
        var pixels = TextRecognition.ReadPixels(source, crop);
        int At(int x, int y) => BitConverter.ToInt32(pixels, 4 * (y * crop.Width + x));
        dot.Offset(-crop.Left, -crop.Top);
        label.Offset(-crop.Left, -crop.Top);
        int cx = dot.Left + dot.Width / 2, cy = dot.Top + dot.Height / 2;
        int gap = (dot.Right + (int)label.Left) / 2;
        int ink = At(cx, cy), fill = At(gap, cy);
        if (ink == fill || Color.FromArgb(ink).GetSaturation() < .1f) return null;

        // Measure the flat central strip through the gap before the label.
        // The antialiased end caps extend one pixel past its lower/right edges.
        int top = cy, bottom = cy;
        while (top > 0 && At(gap, top - 1) == fill) top--;
        while (bottom < crop.Height && At(gap, bottom) == fill) bottom++;
        int h = bottom - top;
        if (top == 0 || bottom + 1 >= crop.Height || h < 2 * dot.Height || h > 64 ||
            Math.Abs(top + bottom - dot.Top - dot.Bottom) > 2) return null;
        int paper = At(gap, top - 1);
        if (Color.FromArgb(paper).A != 255 || Color.FromArgb(fill).A != 255) return null;
        int left = cx, right = cx;
        while (left > 0 && At(left - 1, cy) != paper) left--;
        while (right < crop.Width && At(right, cy) != paper) right++;
        int w = right - left - 1;
        var mask = Rectangle.Inflate(Rectangle.Ceiling(label), 1, 1);
        if (left == 0 || right == crop.Width || w < 2 * h || dot.Left <= left ||
            !Rectangle.FromLTRB(left + h / 2, top + 1, right - h / 2, bottom - 1).Contains(mask))
            return null;

        using var canvas = new Bitmap(w + 3, h + 3);
        using var g = Graphics.FromImage(canvas);
        using var background = new SolidBrush(Color.FromArgb(fill));
        using var accent = new SolidBrush(Color.FromArgb(ink));
        g.Clear(Color.FromArgb(paper));
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.FillEllipse(background, 1, 1, h, h);
        g.FillEllipse(background, 1 + w - h, 1, h, h);
        g.SmoothingMode = SmoothingMode.Default;
        g.FillRectangle(background, 1 + h / 2, 1, w - h, h);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.FillEllipse(accent, dot.X - left + 1, dot.Y - top + 1, dot.Width - 1, dot.Height - 1);
        g.Flush(FlushIntention.Sync);
        var expected = TextRecognition.ReadPixels(canvas);
        int labelInk = 0;
        for (int y = 0; y < h + 3; y++)
        for (int x = 0; x < w + 3; x++)
        {
            int px = left - 1 + x, py = top - 1 + y;
            int actual = At(px, py);
            if (mask.Contains(px, py))
            {
                if (actual == ink) labelInk++;
                continue;
            }
            if (actual != BitConverter.ToInt32(expected, 4 * (y * (w + 3) + x))) return null;
        }
        return labelInk >= dot.Width ? new Rectangle(crop.X + left, crop.Y + top, w + 1, h + 1) : null;
    }
}
