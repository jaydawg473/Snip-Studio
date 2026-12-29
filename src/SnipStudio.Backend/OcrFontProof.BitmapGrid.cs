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
    // A framed sheet can have an antialiased heading above a two-color
    // bitmap strike. Derive boundaries from continuous rules, never from
    // the values or the OCR column sequence. Ignore only solid margins.
    private static bool TryReadBitmapGrid(TextRecognitionResult result, Bitmap source, byte[] pixels,
        CancellationToken token)
    {
        int width = source.Width, height = source.Height;
        int Pixel(int x, int y) => BitConverter.ToInt32(pixels, 4 * (y * width + x));
        int margin = Pixel(0, 0);
        if (margin >> 24 != -1 || Pixel(width - 1, 0) != margin || Pixel(0, height - 1) != margin ||
            Pixel(width - 1, height - 1) != margin) return false;
        int top = 0, left = 0;
        while (top < Math.Min(64, height / 4))
        {
            token.ThrowIfCancellationRequested();
            left = 0;
            while (left < width && Pixel(left, top) == margin) left++;
            if (left < width) break;
            top++;
        }
        if (top == 0 || left < 1 || left > Math.Min(64, width / 4)) return false;
        int rule = Pixel(left, top);
        if (rule >> 24 != -1 || Math.Abs(((rule >> 8) & 255) - ((margin >> 8) & 255)) < 60) return false;
        int right = left, bottom = top;
        while (right + 1 < width && Pixel(right + 1, top) == rule) right++;
        while (bottom + 1 < height && Pixel(left, bottom + 1) == rule) bottom++;
        if (width - right is < 2 or > 65 || height - bottom is < 2 or > 65 ||
            right - left < width * .7 || bottom - top < height * .7) return false;
        for (int y = top; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < width; x++)
            {
                if (x == left && y <= bottom) { x = right; continue; }
                if (Pixel(x, y) != margin) return false;
            }
        }
        int[] Rules(bool vertical)
        {
            int start = vertical ? left : top, end = vertical ? right : bottom;
            int low = vertical ? top : left, high = vertical ? bottom : right;
            var edges = new List<int>();
            for (int i = start; i <= end; i++)
            {
                if ((i & 31) == 0) token.ThrowIfCancellationRequested();
                int j = low;
                while (j <= high && (vertical ? Pixel(i, j) : Pixel(j, i)) == rule) j++;
                if (j > high) edges.Add(i);
            }
            if (edges.Count < 4 || edges[0] != start || edges[^1] != end) return [];
            // Thick outer borders have only one interior face.
            while (edges.Count > 1 && edges[1] == edges[0] + 1) edges.RemoveAt(0);
            while (edges.Count > 1 && edges[^1] == edges[^2] + 1) edges.RemoveAt(edges.Count - 1);
            return edges.ToArray();
        }
        var xs = Rules(true);
        var ys = Rules(false);
        if (xs.Length is < 4 or > 17 || ys.Length is < 5 or > 41 || (xs.Length - 1) * (ys.Length - 1) > 160 ||
            xs.Zip(xs.Skip(1)).Any(p => p.Second - p.First is < 24 or > 512) ||
            ys.Zip(ys.Skip(1)).Any(p => p.Second - p.First is < 15 or > 56)) return false;
        if (result.DetectedGrid is { } old &&
            (old.X.Any(x => x > xs[0] && x < xs[^1] && !xs.Contains(x)) ||
             old.Y.Any(y => y > ys[0] && y < ys[^1] && !ys.Contains(y)))) return false;
        var grid = new OcrGridRecovery.Grid(xs, ys);
        var headings = new List<TextLineRegion>();
        var body = new List<Strip>();
        int? ink = null;
        int claimed = 0;
        for (int row = 0; row < ys.Length - 1; row++)
        for (int col = 0; col < xs.Length - 1; col++)
        {
            token.ThrowIfCancellationRequested();
            var box = grid.Cell(col, row);
            var matches = result.Lines.Where(l => l.Bounds.IntersectsWith(box)).Take(2).ToArray();
            if (matches.Length > 1) return false;
            var prior = matches.FirstOrDefault();
            if (prior != null)
            {
                if (!((RectangleF)box).Contains(prior.Bounds) || prior.Text.Length is < 1 or > 80 ||
                    prior.Words.Count == 0 || prior.Words.Any(w => !((RectangleF)box).Contains(w.Bounds))) return false;
                claimed++;
            }
            var line = new TextLineRegion { Text = prior?.Text ?? "", RecognitionClipBounds = box };
            var strip = Crop(source, line, box);
            if (row == 0)
            {
                if (prior == null || strip == null || !RectangleF.Inflate(prior.Bounds, 2, 2).Contains(strip.Area)) return false;
                line.Bounds = prior.Bounds;
                line.Words.AddRange(prior.Words);
                headings.Add(line);
                continue;
            }
            // Each body cell has its own solid paper, including conditional
            // fills. Every remaining pixel must be the common foreground.
            int paper = Pixel(box.Left, box.Top);
            if (paper >> 24 != -1 || paper == rule) return false;
            for (int y = box.Top; y < box.Bottom; y++)
            for (int x = box.Left; x < box.Right; x++)
            {
                int color = Pixel(x, y);
                if (color == paper) continue;
                if (strip == null || !strip.Area.Contains(x, y) || color >> 24 != -1 ||
                    color == rule || color != (ink ??= color)) return false;
            }
            if (strip == null)
            {
                if (prior != null) return false;
                continue;
            }
            if (strip.W > 460 || strip.H > 26) return false;
            body.Add(strip with { Paper = 255, Pen = 0,
                Ink = strip.Ink.Select(c => c == strip.Paper ? (byte)255 : (byte)0).ToArray() });
        }
        if (claimed != result.Lines.Count || body.Count < 2 * (ys.Length - 2)) return false;
        return DecodeBitmapGrid(result, grid, headings, body, token);
    }

    private static bool DecodeBitmapGrid(TextRecognitionResult result, OcrGridRecovery.Grid grid,
        List<TextLineRegion> headings, List<Strip> body, CancellationToken token)
    {
        var seeds = body.Where(s => s.Row.Text.Length >= 3).Take(6).ToArray();
        if (seeds.Length < 2) return false;
        using var canvas = new Bitmap(512, Cell);
        using var g = Graphics.FromImage(canvas);
        using var format = CreateProofFormat(StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoWrap);
        using var brush = new SolidBrush(Color.Black);
        var budget = new WorkBudget();
        int probes = 480;
        double estimate = seeds.Average(s => s.H) * 1.28;
        foreach (int size in Enumerable.Range(10, 16).OrderBy(n => Math.Abs(n - estimate)))
        foreach (string family in new[] { "Arial", "Segoe UI", "Tahoma", "Calibri", "Consolas" })
        foreach (var mode in new[] { TextRenderingHint.AntiAliasGridFit, TextRenderingHint.SingleBitPerPixelGridFit })
        {
            token.ThrowIfCancellationRequested();
            if (probes <= 0 || budget.Exhausted) return false;
            using var font = new Font(family, size, GraphicsUnit.Pixel);
            g.TextRenderingHint = mode;
            bool Matches(Strip s, string text)
            {
                if (text.Length == 0 || Math.Abs(g.MeasureString(text, font, 4096, format).Width - s.W) > 8 ||
                    --probes < 0) return false;
                g.Clear(Color.White);
                g.DrawString(text, font, brush, Pad, Pad, format);
                g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
                int width = s.W + 36;
                var bytes = TextRecognition.ReadPixels(canvas, new Rectangle(0, 0, width, Cell));
                var area = Bounds(bytes, width, 0, width, s.Paper);
                if (area.Size != s.Area.Size || area.Right >= width - 1 || area.Bottom >= Cell - 1) return false;
                for (int y = 0; y < s.H; y++)
                for (int x = 0; x < s.W; x++)
                    if (bytes[4 * ((area.Top + y) * width + area.Left + x) + 1] != s.Ink[y * s.W + x]) return false;
                return true;
            }
            if (seeds.Count(s => Matches(s, s.Row.Text)) < 2) continue;
            var atlas = MakeAtlas(font, mode, 255, brush, format);
            var lines = new List<TextLineRegion>(headings);
            foreach (var s in body)
            {
                token.ThrowIfCancellationRequested();
                string? value = s.Row.Text;
                if (!Matches(s, value))
                {
                    value = Decode(s, atlas, t => Matches(s, t) &&
                        (!atlas.IdenticalStems || KeepsIdenticalLetters(t, s.Row.Text)), budget, token);
                    // A diagonal of a one-bit letter can round differently on
                    // separate rows. Preserve an existing alphabetic reading
                    // only if another instance verifies and one pixel differs.
                    if (value == null && s.Row.Text.Length >= 3 && s.Row.Text.All(char.IsAsciiLetter) &&
                        body.Any(peer => peer != s && peer.Row.Text == s.Row.Text && peer.Area.Size == s.Area.Size &&
                            peer.Ink.Zip(s.Ink).Count(pair => pair.First != pair.Second) == 1 &&
                            Matches(peer, peer.Row.Text))) value = s.Row.Text;
                }
                if (value == null || budget.Exhausted || probes < 0 ||
                    Words(s, value, font, g, format) is not { Count: > 0 } words) break;
                var line = new TextLineRegion { Text = value, Bounds = s.Area, RecognitionClipBounds = s.Row.RecognitionClipBounds };
                line.Words.AddRange(words);
                lines.Add(line);
            }
            if (lines.Count != headings.Count + body.Count || !CoversOriginal(result, lines)) continue;
            token.ThrowIfCancellationRequested();
            result.Lines.Clear();
            result.Lines.AddRange(lines);
            result.DetectedGrid = grid;
            result.Text = string.Join(Environment.NewLine, lines.Select(l => l.Text));
            return true;
        }
        return false;
    }
}
