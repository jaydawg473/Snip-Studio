#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // A task indicator can appear as an independent O between its title
    // and detail. Require repeated, identical drawn rings in a gutter.
    // A ring on a text baseline or in a word is not sufficient evidence.
    internal static void ProtectStatusIndicators(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        var lines = result.Lines;
        if (!result.Available || result.IsCodeLayout || result.DetectedGrid != null ||
            lines.Count is < 6 or > 256 || result.ProtectedGraphics.Count >= 512 ||
            Math.Abs(result.TextAngle ?? 0) > 1) return;
        static bool Plain(TextLineRegion line) => line.RecognitionClipBounds.IsEmpty &&
            line.ExcludedGraphicBounds.IsEmpty && line.Words.Count is > 0 and <= 80 &&
            line.Words.All(w => w.Footprint == null);
        var probes = lines.Where(l => l.Text is "o" or "O" && l.Words.Count == 1 &&
            l.Words[0].Text == l.Text && l.Words[0].Bounds == l.Bounds && Plain(l) &&
            l.Bounds.Width is >= 10 and <= 32 && Math.Abs(l.Bounds.Height - l.Bounds.Width) <= 2)
            .Take(33).ToArray();
        if (probes.Length is < 2 or > 32) return;
        var rings = new List<(TextLineRegion Line, float Label, StatusRing Ring)>();
        foreach (var line in probes)
        {
            token.ThrowIfCancellationRequested();
            var b = line.Bounds;
            var area = Rectangle.Inflate(Rectangle.Round(b), 3, 3);
            if (!new Rectangle(Point.Empty, source.Size).Contains(area) ||
                result.ProtectedGraphics.Any(g => g.IntersectsWith(area)) ||
                lines.Any(l => l != line && l.Bounds.IntersectsWith(area))) continue;
            var pair = lines.Where(l => l != line && l.Bounds.Bottom > b.Top && l.Bounds.Top < b.Bottom)
                .OrderBy(l => l.Bounds.Top).ToArray();
            if (pair.Length != 2 || pair.Any(l => !Plain(l) || l.Text.Length < 2 ||
                l.Bounds.Width < b.Width || l.Bounds.Left - b.Right < 4 ||
                l.Bounds.Left - b.Right > 2 * b.Width)) continue;
            var title = pair[0].Bounds;
            var detail = pair[1].Bounds;
            float middle = b.Top + b.Height / 2;
            if (title.Bottom > middle || detail.Top < middle || title.Top >= b.Top ||
                detail.Bottom <= b.Bottom || Math.Abs(title.Left - detail.Left) > 2) continue;
            if (ReadStatusRing(source, area) is { } ring) rings.Add((line, title.Left, ring));
        }
        var proven = rings.Where(a => rings.Any(b =>
            Math.Abs(a.Label - b.Label) <= 2 && a.Ring.IsPeer(b.Ring))).ToArray();
        if (proven.Length == 0 || result.ProtectedGraphics.Count + proven.Length > 512) return;
        token.ThrowIfCancellationRequested();
        foreach (var item in proven)
        {
            result.ProtectedGraphics.Add(RectangleF.Union(item.Line.Bounds, item.Ring.Bounds));
            lines.Remove(item.Line);
        }
        result.Text = string.Join(Environment.NewLine, lines.Select(l => l.Text));
    }

    private readonly record struct StatusRing(Rectangle Bounds, int Stroke, int Ink, int Paper)
    {
        internal bool IsPeer(StatusRing other) => Ink == other.Ink && Paper == other.Paper &&
            Stroke == other.Stroke && Bounds.Size == other.Bounds.Size && Bounds.Left == other.Bounds.Left &&
            Math.Abs(Bounds.Top - other.Bounds.Top) >= 2 * Bounds.Height;
    }

    private static StatusRing? ReadStatusRing(Bitmap source, Rectangle area)
    {
        var pixels = TextRecognition.ReadPixels(source, area);
        int At(int x, int y) => BitConverter.ToInt32(pixels, 4 * (y * area.Width + x));
        int paper = At(0, 0), cx = area.Width / 2, cy = area.Height / 2;
        int left = 0, top = 0, bottom = area.Height - 1;
        while (left < cx && At(left, cy) == paper) left++;
        while (top < cy && At(cx, top) == paper) top++;
        while (bottom > cy && At(cx, bottom) == paper) bottom--;
        int ink = At(cx, top);
        var accent = Color.FromArgb(ink);
        var background = Color.FromArgb(paper);
        if (accent.A != 255 || background.A != 255 || accent.GetSaturation() < .35f ||
            Math.Abs(accent.R - background.R) + Math.Abs(accent.G - background.G) +
            Math.Abs(accent.B - background.B) < 120) return null;

        // GDI+ leaves the first scanline empty for integer filled ellipses,
        // and the first column empty for odd diameters. Measure the stroke
        // on the centreline, then verify every channel including the margin.
        int diameter = bottom - top + 2;
        int x = left - diameter % 2, y = top - 1;
        if (diameter is < 10 or > 32 || x is < 1 or > 5 || y is < 1 or > 5 ||
            area.Width - x - diameter is < 1 or > 5 || area.Height - y - diameter is < 1 or > 5) return null;
        int stroke = 0;
        while (top + stroke < cy && At(cx, top + stroke) == ink) stroke++;
        if (stroke < 1 || stroke > diameter / 5) return null;
        using var canvas = new Bitmap(area.Width, area.Height);
        using var g = Graphics.FromImage(canvas);
        using var rim = new SolidBrush(accent);
        using var fill = new SolidBrush(background);
        g.Clear(background);
        var circle = new Rectangle(x, y, diameter, diameter);
        g.FillEllipse(rim, circle);
        g.FillEllipse(fill, Rectangle.Inflate(circle, -stroke, -stroke));
        g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
        return pixels.AsSpan().SequenceEqual(TextRecognition.ReadPixels(canvas))
            ? new StatusRing(new Rectangle(area.X + x, area.Y + y, diameter, diameter), stroke, ink, paper) : null;
    }
}
