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
    // A tabbed terminal shares its active tab's paper with its output.
    // Locate the control strip independently of the proportional caption.
    private static bool TryConsoleWindow(TextRecognitionResult result, Bitmap image, byte[] pixels,
        CancellationToken token)
    {
        int w = image.Width, h = image.Height;
        if (w < 220 || h < 100 || result.Lines.Count < 5) return false;
        byte At(int x, int y) => pixels[y * w + x];
        int top = 0;
        byte bar = At(0, 0);
        while (top < Math.Min(100, h / 3) && At(0, top) == bar && At(w - 1, top) == bar) top++;
        if (top < 18 || top >= Math.Min(100, h / 3) || At(0, top) == At(0, 0)) return false;
        byte paper = At(0, top);
        int tab = 0;
        while (tab < top && pixels.AsSpan(tab * w, w).IndexOfAnyExcept(bar) < 0) tab++;
        if (top - tab < 16) return false;
        var lip = pixels.AsSpan(tab * w, w);
        int left = lip.IndexOfAnyExcept(bar), right = lip.LastIndexOfAnyExcept(bar) + 1;
        if (left <= 0 || right - left < 60 || right > w - 16 ||
            lip[left..right].IndexOfAnyExcept(paper) >= 0) return false;

        var headers = result.Lines.Where(l => l.Bounds.Bottom <= top).OrderBy(l => l.Bounds.Left).ToArray();
        if (headers.Length is < 1 or > 3 || headers[0].Text.Length < 2 ||
            result.Lines.Any(l => l.Bounds.Top < top && l.Bounds.Bottom > top)) return false;
        var title = headers[0];
        var box = Rectangle.Inflate(Rectangle.Ceiling(title.Bounds), 3, 3);
        if (!Rectangle.FromLTRB(left, tab, right, top).Contains(box) ||
            Crop(image, title, box) is not { } label) return false;
        Rectangle Ink(int x0, int x1, byte bg)
        {
            int a = x1, b = 0, c = top, d = 0;
            for (int y = tab; y < top; y++)
            for (int x = x0; x < x1; x++)
                if (At(x, y) != bg)
                {
                    a = Math.Min(x, a); b = Math.Max(x + 1, b);
                    c = Math.Min(y, c); d = Math.Max(y + 1, d);
                }
            return a >= b ? Rectangle.Empty : Rectangle.FromLTRB(a, c, b, d);
        }
        var icon = Ink(left, box.Left, paper);
        var close = Ink(box.Right, right, paper);
        var add = Ink(right, w, bar);
        if (!Ink(0, left, bar).IsEmpty || icon.Width > top || icon.Height > top ||
            close.Width is < 7 or > 26 || close.Height != close.Width ||
            add.Width is < 8 or > 32 || add.Height != add.Width ||
            Math.Abs(close.Top + close.Bottom - add.Top - add.Bottom) > 6 ||
            headers.Skip(1).Any(l => !IsTabSymbol(l, close) && !IsTabSymbol(l, add, plus: true))) return false;
        // Only discard a literal x/+ reading after verifying two complete
        // diagonals and the neighbouring solid plus on the surrounding bar.
        for (int y = 0; y < close.Height; y++)
        for (int x = 0; x < close.Width; x++)
            if ((At(close.Left + x, close.Top + y) != paper) != (x == y || x + y == close.Width - 1))
                return false;
        int arm = 0;
        while (arm < add.Width && At(add.Left + arm, add.Top) == bar) arm++;
        if (arm < 2 || add.Width - 2 * arm is < 1 or > 4) return false;
        for (int y = 0; y < add.Height; y++)
        for (int x = 0; x < add.Width; x++)
            if ((At(add.Left + x, add.Top + y) != bar) !=
                (x >= arm && x < add.Width - arm || y >= arm && y < add.Height - arm)) return false;

        var runs = new List<Strip>();
        int start = -1, end = -1;
        for (int y = top; y <= h + 2; y++)
        {
            token.ThrowIfCancellationRequested();
            if (y < h && pixels.AsSpan(y * w, w).IndexOfAnyExcept(paper) >= 0)
            {
                if (start < 0) start = y;
                end = y;
            }
            if (start < 0 || y - end < 3) continue;
            if (start <= top || end >= h - 1 || end - start is < 5 or > 28 || runs.Count >= 64 ||
                Crop(image, new TextLineRegion(), Rectangle.FromLTRB(0, start - 1, w, end + 2))
                    is not { } run || run.Paper != paper || run.Area.Top != start || run.Area.Bottom != end + 1)
                return false;
            runs.Add(run);
            start = -1;
        }
        if (runs.Count < 4 || runs.Max(s => s.W) < 100 || runs.Max(s => s.Area.Left) - runs.Min(s => s.Area.Left) > 6 ||
            !ClearPaneBackground(image, top, runs, null, token))
            return false;
        using var format = CreateProofFormat(StringFormatFlags.MeasureTrailingSpaces);
        using var canvas = new Bitmap(w + 64, Cell);
        using var g = Graphics.FromImage(canvas);
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        bool titleMatch = false;
        foreach (int size in Enumerable.Range(10, 17).OrderBy(n => Math.Abs(n - label.H * 1.25)))
        {
            token.ThrowIfCancellationRequested();
            using var font = new Font("Segoe UI", size, GraphicsUnit.Pixel);
            if (!VerifyCellColors(image, label, title.Text, font, canvas, g, format)) continue;
            titleMatch = true;
            break;
        }
        if (!titleMatch) return false;
        var native = new TextRecognitionResult();
        native.Lines.AddRange(result.Lines.Where(l => l.Bounds.Top >= top));
        native.ProtectedGraphics.AddRange(result.ProtectedGraphics);
        var raster = new MonoRaster(canvas.Width);
        var seed = runs.MinBy(s => s.Area.Left)!;
        var sample = native.Lines.FirstOrDefault(l => l.Bounds.IntersectsWith(seed.Area) &&
            Math.Abs(l.Bounds.Left - seed.Area.Left) <= 3 && l.Text.Length >= 3);
        var center = runs.Select(s => s.H).Order().ElementAt(runs.Count / 2);
        foreach (int size in Enumerable.Range(12, 16).OrderBy(n => Math.Abs(n - center)))
        foreach (string family in new[] { "Consolas", "Cascadia Mono", "Lucida Console" })
        {
            token.ThrowIfCancellationRequested();
            using var font = new Font(family, size, GraphicsUnit.Pixel);
            if (font.Name != family || sample != null && !HasAnchor(seed, sample.Text, font,
                new DesktopFace(family, size, FontStyle.Regular, false, false), canvas, g, format)) continue;
            using var pen = new SolidBrush(Gray(seed.Pen));
            if (!raster.Reserve(106 * Cell)) return false;
            var atlas = MakeAtlas(font, g.TextRenderingHint, paper, pen, format);
            if (atlas.Space < 7 || atlas.IdenticalStems ||
                FractionalRow(seed, atlas, font, format, canvas, g, pen, [], raster, token)
                    is not { Length: > 0 } first) continue;
            int margin = seed.Area.Left - atlas.Glyphs.First(a => a.Letter == first[0]).Box.Left;
            var lines = new List<TextLineRegion>();
            var cells = new Atlas([], atlas.Space);
            foreach (var run in runs)
            {
                using var brush = new SolidBrush(Gray(run.Pen));
                string? value = run == seed ? first : FractionalRow(run, cells, font, format,
                    canvas, g, brush, [], raster, token, margin - run.Area.Left);
                if (value == null || value[0] == ' ' || value.Contains("  ", StringComparison.Ordinal) ||
                    !VerifyCellColors(image, run, value, font, canvas, g, format) ||
                    Words(run, value, font, g, format) is not { Count: > 0 } words) break;
                var line = new TextLineRegion { Bounds = run.Area, Text = value };
                line.Words.AddRange(words);
                lines.Add(line);
            }
            if (lines.Count != runs.Count || !CoversOriginal(native, lines)) continue;
            token.ThrowIfCancellationRequested();
            result.Lines.Clear();
            result.Lines.Add(title);
            result.Lines.AddRange(lines);
            foreach (Rectangle mark in new[] { icon, close, add })
                if (!mark.IsEmpty && !result.ProtectedGraphics.Contains(mark)) result.ProtectedGraphics.Add(mark);
            result.IsCodeLayout = false;
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            return true;
        }
        return false;
    }
}
