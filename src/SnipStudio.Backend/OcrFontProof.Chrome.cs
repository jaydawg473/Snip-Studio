#nullable enable
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // Dialogs and notifications can use an inset or gradient background.
    // Require an isolated close mark, a separate title, a body and a row
    // of actual framed buttons before dropping a single OCR token.
    private static void ProtectDrawnClose(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        var lines = result.Lines;
        if (lines.Count is < 6 or > 24 || source.Width is < 180 or > 3200 || source.Height < 100 ||
            lines.Any(l => l.Bounds.Height is < 5 or > 60 || l.Words.Any(w => w.Footprint != null))) return;
        var targets = lines.Where(l => l.Text is "x" or "X" or "×" && l.Words.Count == 1 &&
            l.Words[0].Text == l.Text && l.RecognitionClipBounds.IsEmpty && l.ExcludedGraphicBounds.IsEmpty &&
            l.Bounds.Top < 60 && l.Bounds.Right >= source.Width - 64 && l.Bounds.Width is >= 8 and <= 26 &&
            Math.Abs(l.Bounds.Height - l.Bounds.Width) <= 1).ToArray();
        if (targets.Length != 1) return;
        var close = targets[0];
        var box = close.Bounds;
        static float Center(TextLineRegion line) => line.Bounds.Top + line.Bounds.Height / 2;
        var sorted = lines.Where(l => l != close).OrderBy(Center).ToArray();
        for (int first = 0; first < sorted.Length;)
        {
            int end = first + 1;
            var anchor = sorted[first];
            while (end < sorted.Length && Center(sorted[end]) - Center(anchor) <=
                Math.Min(anchor.Bounds.Height, sorted[end].Bounds.Height) * .45f) end++;
            var row = sorted[first..end].OrderBy(l => l.Bounds.Left).ToArray();
            if (row.Length > 4 || row.Zip(row.Skip(1)).Any(p =>
                    p.Second.Bounds.Left - p.First.Bounds.Right < p.First.Bounds.Height) ||
                end < sorted.Length && row.Max(l => l.Bounds.Bottom) > sorted[end].Bounds.Top) return;
            if (first == 0 && (row.Length > 2 || row[0].Bounds.Width < box.Width * 3 ||
                row[0].Bounds.Left > source.Width / 3 || row[^1].Bounds.Right + 2 * box.Width > box.Left ||
                row.Any(l => Math.Abs(Center(l) - Center(close)) > box.Height * .55f))) return;
            row.CopyTo(sorted, first);
            first = end;
        }
        if (!HasFlatButtonRow(lines, source, token) || DrawnCloseBounds(source, box) is not { } mark ||
            sorted.Any(l => l.Bounds.IntersectsWith(mark) || l.ExcludedGraphicBounds.IntersectsWith(mark)) ||
            result.ProtectedGraphics.Any(g => g.IntersectsWith(mark))) return;
        token.ThrowIfCancellationRequested();
        lines.Clear();
        lines.AddRange(sorted);
        result.ProtectedGraphics.Add(mark);
        result.IsCaptionedDialog = true;
        result.Text = string.Join(Environment.NewLine, lines.Select(l => l.Text));
    }

    private static Rectangle? DrawnCloseBounds(Bitmap source, RectangleF observed)
    {
        var area = Rectangle.Inflate(Rectangle.Ceiling(observed), 4, 4);
        if (!new Rectangle(Point.Empty, source.Size).Contains(area)) return null;
        var data = TextRecognition.ReadPixels(source, area);
        int paper = BitConverter.ToInt32(data, 0);
        int pen = paper, contrast = 0;
        for (int i = 0; i < data.Length; i += 4)
        {
            if (data[i+3] != 255) return null;
            int delta = Math.Abs(data[i+1] - data[1]);
            if (delta <= contrast) continue;
            contrast = delta;
            pen = BitConverter.ToInt32(data, i);
        }
        if (contrast < 65) return null;
        int left = area.Width, top = area.Height, right = 0, bottom = 0;
        for (int y = 0; y < area.Height; y++)
        for (int x = 0; x < area.Width; x++)
        {
            if (Math.Abs(data[4 * (y * area.Width + x) + 1] - data[1]) * 4 < contrast) continue;
            left = Math.Min(left, x); right = Math.Max(right, x);
            top = Math.Min(top, y); bottom = Math.Max(bottom, y);
        }
        if (right - left != bottom - top || right - left < 7 || left < 2 || top < 2 ||
            right >= area.Width - 2 || bottom >= area.Height - 2) return null;
        // Check every channel of the crossed strokes and their clear margin.
        // A shallow background gradient may span a few colour levels.
        using var canvas = new Bitmap(area.Width, area.Height);
        using var g = Graphics.FromImage(canvas);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var brush = new Pen(Color.FromArgb(pen), 2);
        g.Clear(Color.FromArgb(paper));
        g.DrawLine(brush, left, top, right, bottom);
        g.DrawLine(brush, right, top, left, bottom);
        g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
        var expected = TextRecognition.ReadPixels(canvas);
        for (int i = 0; i < data.Length; i++)
            if (Math.Abs(expected[i] - data[i]) > 3) return null;
        return Rectangle.FromLTRB(area.X + left - 2, area.Y + top - 2, area.X + right + 3, area.Y + bottom + 3);
    }
}
