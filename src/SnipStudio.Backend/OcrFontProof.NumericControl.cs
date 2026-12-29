#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // A native spin edit can lose the entire number between a label and a
    // unit. Prove its frame and both arrowheads, then match the complete edit
    // area, including the space where a sign or decimal point might appear.
    internal static void RecoverNumericControls(TextRecognitionResult result, Bitmap image, CancellationToken token)
    {
        var lines = result.Lines;
        var frame = new RectangleF(0, 0, image.Width, image.Height);
        if (!result.Available || result.IsCodeLayout || result.DetectedGrid != null ||
            !(Math.Abs(result.TextAngle ?? 0) <= 1) || lines.Count is < 2 or > 80 ||
            (long)image.Width * image.Height > 4_000_000 ||
            lines.Any(l => !frame.Contains(l.Bounds) || l.Bounds.Width < 1 || l.Bounds.Height < 1)) return;
        static float Center(TextLineRegion line) => line.Bounds.Top + line.Bounds.Height / 2;
        byte[]? pixels = null;
        var additions = new List<(TextLineRegion Value, TextLineRegion After)>();
        int probes = 0;
        foreach (var left in lines)
        {
            token.ThrowIfCancellationRequested();
            if (left.Bounds.Height is < 6 or > 26 || !left.Text.Any(char.IsLetter)) continue;
            var right = lines.Where(l => l.Bounds.Left > left.Bounds.Right &&
                Math.Abs(Center(left) - Center(l)) <= .45 * Math.Min(left.Bounds.Height, l.Bounds.Height))
                .MinBy(l => l.Bounds.Left);
            if (right == null || !right.Text.Any(char.IsLetter) ||
                right.Bounds.Left - left.Bounds.Right is < 40 or > 480) continue;
            pixels ??= TextRecognition.ReadPixels(image);
            int cy = (int)((Center(left) + Center(right)) / 2);
            for (int x = (int)Math.Ceiling(left.Bounds.Right) + 1; x < right.Bounds.Left - 36; x++)
            {
                int border = Pixel(x, cy);
                if (border == Pixel(x - 1, cy) || border == Pixel(x + 1, cy)) continue;
                int t = cy, b = cy;
                while (t > 0 && cy - t <= 28 && Pixel(x, t - 1) == border) t--;
                while (b + 1 < image.Height && b - cy <= 28 && Pixel(x, b + 1) == border) b++;
                int h = b - t;
                if (h is < 16 or > 48 || Math.Abs(t + b - 2 * cy) > h / 3) continue;
                int r = x;
                while (r + 1 < right.Bounds.Left && Pixel(r + 1, t) == border && Pixel(r + 1, b) == border) r++;
                if (r - x < 2 * h || r - x > 10 * h ||
                    Enumerable.Range(t, h + 1).Any(y => Pixel(r, y) != border)) continue;
                var outer = Rectangle.FromLTRB(x, t, r + 1, b + 1);
                if (lines.Any(l => l.Bounds.IntersectsWith(outer) || l.ExcludedGraphicBounds.IntersectsWith(outer)) ||
                    result.ProtectedGraphics.Any(g => g.IntersectsWith(outer))) continue;
                int paper = Pixel(x + 1, t + 1);
                int split = r - 1;
                while (split > x && Pixel(split, t + 1) != paper) split--;
                split++;
                if (r - split < h / 2 || r - split > h || !Arrows(split, r, t, b)) continue;
                var field = Rectangle.FromLTRB(x + 1, t + 1, split, b);
                if (Crop(image, new TextLineRegion(), field) is not { } s ||
                    s.H is < 6 or > 20 || s.W > 8 * s.H || Math.Abs(s.Area.Top + s.H / 2 - cy) > h / 5 ||
                    additions.Any(pair => pair.Value.Bounds.IntersectsWith(field))) continue;
                if (++probes > 8) return;
                if (ProveSpinValue(image, field, s, token) is not { } value) continue;
                var line = new TextLineRegion { Text = value, Bounds = s.Area, RecognitionClipBounds = field };
                line.Words.Add(new TextWordRegion { Text = value, Bounds = s.Area });
                additions.Add((line, right));
            }
        }
        token.ThrowIfCancellationRequested();
        if (additions.Count == 0) return;
        foreach (var (value, after) in additions) lines.Insert(lines.IndexOf(after), value);
        result.Text = string.Join(Environment.NewLine, lines.Select(l => l.Text));

        int Pixel(int x, int y) => BitConverter.ToInt32(pixels!, 4 * (y * image.Width + x));

        bool Arrows(int start, int end, int top, int bottom)
        {
            int mid = (top + bottom) / 2;
            return Triangle(top + 1, mid, 1) && Triangle(bottom - 1, mid, -1);

            bool Triangle(int y, int stop, int step)
            {
                int width = 0, rows = 0, tip = 0;
                bool done = false;
                for (; y != stop; y += step)
                {
                    int a = start, b = end;
                    bool Dark(int x) => ((Pixel(x, y) >> 8) & 255) < 128;
                    while (a < b && !Dark(a)) a++;
                    while (b > a && !Dark(b - 1)) b--;
                    if (a == b) { done |= rows > 0; continue; }
                    if (done || Math.Abs(a + b - start - end) > 3 || b - a < width ||
                        b - a > (end - start) * .7 || !Enumerable.Range(a, b - a).All(Dark)) return false;
                    width = b - a;
                    if (rows == 0) tip = width;
                    rows++;
                }
                return rows >= 2 && width >= 3 && width > tip;
            }
        }
    }

    private static string? ProveSpinValue(Bitmap image, Rectangle area, Strip s, CancellationToken token)
    {
        using var canvas = new Bitmap(s.W + 40, Cell);
        using var g = Graphics.FromImage(canvas);
        using var format = CreateProofFormat();
        using var ink = new SolidBrush(Color.Black);
        var budget = new WorkBudget();
        string? found = null;
        foreach (string family in new[] { "Segoe UI", "Tahoma", "Arial" })
        foreach (int size in Enumerable.Range(9, 18).Where(n => Math.Abs(.7 * n - s.H) <= 1.5))
        {
            token.ThrowIfCancellationRequested();
            using var font = new Font(family, size, GraphicsUnit.Pixel);
            // Like headers, edit controls can clip the ClearType fringe at
            // the left text inset. Use the rectangular GDI draw there only.
            // Both renderings must account for every pixel of the edit.
            bool Matches(string text) => text.Length is >= 1 and <= 8 && text.All(char.IsAsciiDigit) &&
                VerifyNativeInk(image, s, text, font, canvas, g, area, Color.Black,
                    header: s.Area.Left - area.Left <= 2);
            var atlas = MakeAtlas(font, TextRenderingHint.SystemDefault, s.Paper, ink, format, true);
            var digits = new Atlas(atlas.Glyphs.Where(c => char.IsAsciiDigit(c.Letter)).ToArray(), atlas.Space);
            string? value = Decode(s, digits, Matches, budget, token);
            if (budget.Exhausted) return null;
            if (value == null) continue;
            if (found != null && found != value) return null;
            found = value;
        }
        return found;
    }
}
