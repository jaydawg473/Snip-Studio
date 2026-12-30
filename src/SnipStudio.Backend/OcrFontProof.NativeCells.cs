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
    // Some Windows tables have a beveled heading and light body rules.
    // Others draw separators only above a uniformly spaced list. In both
    // cases the native read can omit a short cell or collapse interior gaps.
    internal static bool TryReadNativeCells(TextRecognitionResult result, Bitmap source, byte[] pixels,
        CancellationToken token, bool early = false)
    {
        int w = source.Width, h = source.Height;
        if (result.DetectedGrid != null || result.ProtectedGraphics.Count > 32 ||
            result.Lines.Count is < 12 or > 160 || w < 240 || h < 90 ||
            result.Lines.Any(l => l.Words.Count == 0 ||
                !l.ExcludedGraphicBounds.IsEmpty && !result.ProtectedGraphics.Contains(l.ExcludedGraphicBounds) ||
                !l.RecognitionClipBounds.IsEmpty ||
                l.Text.Length is 0 or > 80 || l.Bounds.Height is < 5 or > 32)) return false;
        int Pixel(int x, int y) => BitConverter.ToInt32(pixels, 4 * (y * w + x));
        int frame = Pixel(0, 0);
        if ((frame >>> 24) != 255 || Enumerable.Range(0, w).Any(x =>
                Pixel(x, 0) != frame || Pixel(x, h - 1) != frame)) return false;
        if (early)
        {
            if (FramedLattice(w, h, Pixel) is not { } framed) return false;
            // Cell proofs exclude the perimeter. Verify both vertical
            // edges, including alpha, before skipping the second reader.
            for (int y=1;y<h-1;y++)
                if (Pixel(0,y)!=frame || Pixel(w-1,y)!=frame) return false;
            return ReadNativeGrid(result, source, pixels, framed, true, true, token);
        }
        if (NativeLattice(w, h, Pixel) is { } lattice)
            return ReadNativeGrid(result, source, pixels, lattice, true, true, token);
        if (result.ProtectedGraphics.Count != 0) return false;
        var rows = new List<List<TextLineRegion>>();
        foreach (var line in result.Lines.OrderBy(l => l.Bounds.Top))
        {
            if (rows.Count == 0 || line.Bounds.Top > rows[^1].Max(l => l.Bounds.Bottom)) rows.Add([]);
            if (rows[^1].Any(l => l.Bounds.Bottom <= line.Bounds.Top || l.Bounds.IntersectsWith(line.Bounds)))
                return false;
            rows[^1].Add(line);
        }
        if (rows.Count is < 5 or > 40 || rows.Any(row => row.Count is < 2 or > 16)) return false;
        double Center(int i) => rows[i].Average(l => l.Bounds.Top + l.Bounds.Height * .5);
        int pitch = (int)Math.Round((Center(rows.Count - 1) - Center(1)) / (rows.Count - 2));
        if (pitch is < 15 or > 56 || Enumerable.Range(1, rows.Count - 1)
            .Any(i => Math.Abs(Center(i) - Center(1) - pitch * (i - 1)) > 3)) return false;

        var xs = new List<int>();
        int first = 0, last = 0;
        // A body rule must span all but the outer border and an optional
        // narrow blank margin. Confirm the same rule at every row boundary.
        for (int y = Math.Max(2, (int)rows[1].Max(l => l.Bounds.Bottom));
            y < Math.Min(h - 1, (int)rows[2].Min(l => l.Bounds.Top)); y++)
        {
            int rule = Pixel(1, y);
            if (Pixel(5, y - 1) == rule || Pixel(5, y + 1) == rule) continue;
            int x = 2;
            while (x < w - 1 && Pixel(x, y) == rule) x++;
            if (x < w - 15) continue;
            first = y - pitch;
            last = x - 1;
            break;
        }
        bool ruled = last > 0;
        if (ruled)
        {
            if (first < 16 || first > 64 || first + pitch * (rows.Count - 1) >= h - 1) return false;
            int rule = Pixel(1, first + pitch);
            int end = first + pitch * (rows.Count - 1);
            for (int y = first + pitch; y <= end; y += pitch)
            for (int x = 1; x <= last; x++)
                if (Pixel(x, y) != rule) return false;
            for (int x = 1; x <= last; x++)
            {
                if (Pixel(x, first + 1) != rule) continue;
                int y = first + 2;
                while (y < end && Pixel(x, y) == rule) y++;
                if (y == end) xs.Add(x);
            }
            if (xs.Count == 0 || xs[0] != 1 || xs[^1] != last) return false;
        }
        else
        {
            int paper = Pixel(1, 1);
            xs.Add(0);
            for (int x = 2; x < w - 1; x++)
            {
                int border = Pixel(x, 1);
                if (border == paper) continue;
                int y = 2;
                while (y < h && Pixel(x, y) == border) y++;
                if (y is < 16 or > 64 || first != 0 && first != y - 1) return false;
                first = y - 1;
                xs.Add(x);
            }
            last = xs[^1];
            if (w - last is < 2 or > 16 || first + pitch * (rows.Count - 1) >= h - 1) return false;
            // No body rules to mask text crossing a column or row edge.
            for (int y = first + 1; y < h - 1; y++)
                foreach (int x in xs.Skip(1)) if (Pixel(x, y) != paper) return false;
            for (int y = first + pitch; y < h - 1; y += pitch)
            for (int x = 1; x <= last; x++) if (Pixel(x, y) != paper) return false;
        }
        if (xs.Count is < 4 or > 17 || (xs.Count - 1) * rows.Count > 180 ||
            xs.Zip(xs.Skip(1)).Any(p => p.Second - p.First is < 30 or > 640)) return false;
        var ys = Enumerable.Range(0, rows.Count).Select(i => first + pitch * i).Prepend(0).ToArray();
        var grid = new OcrGridRecovery.Grid(xs.ToArray(), ys);
        int bottom = ys[^1];
        if (h - bottom > pitch + 4) return false;
        return ReadNativeGrid(result, source, pixels, grid, ruled, false, token);
    }

    private static bool ReadNativeGrid(TextRecognitionResult result, Bitmap source, byte[] pixels,
        OcrGridRecovery.Grid grid, bool ruled, bool lattice, CancellationToken token)
    {
        int w = source.Width, h = source.Height;
        int first = grid.Y[1], bottom = grid.Y[^1], last = grid.X[^1];
        int Pixel(int x, int y) => BitConverter.ToInt32(pixels, 4 * (y * w + x));
        bool framed = last == w - 1 && bottom == h - 2;
        var crossings = framed ? result.Lines.Where(l => AtRuleCrossing(l, grid)).ToArray() : [];
        var original = result;
        if (crossings.Length > 0)
        {
            if (crossings.Length > 12 || crossings.Any(l => !l.ExcludedGraphicBounds.IsEmpty)) return false;
            original = new TextRecognitionResult();
            original.Lines.AddRange(result.Lines.Except(crossings));
            original.ProtectedGraphics.AddRange(result.ProtectedGraphics);
        }
        int margin = Pixel(w - 2, h - 2);
        // A final divider can consume a scanline of the last row. Treat
        // that row as a separate font group only after proving both rules.
        int rule = Pixel(1, bottom);
        bool footer = lattice && Pixel(5, bottom) == rule && Pixel(5, bottom - 1) == rule;
        if (footer && Enumerable.Range(1, last).Any(x =>
                Pixel(x, bottom - 1) != rule || Pixel(x, bottom) != rule)) return false;
        for (int y = 1; y < h - 1; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = y > bottom ? 1 : last + 1; x < w - 1; x++)
                if (Pixel(x, y) != margin) return false;
        }

        var strips = new List<Strip>();
        int matched = 0, missing = 0;
        for (int row = 0; row + 1 < grid.Y.Length; row++)
        for (int col = 0; col + 1 < grid.X.Length; col++)
        {
            var box = grid.Cell(col, row);
            if (ruled && row == 0 && !framed) box.Inflate(-1, -2);
            if (framed && row == 0 && Pixel(5, 2) != Pixel(5, 3))
            {
                // The themed header adds an inset top and left highlight.
                int rim = Pixel(5, 2);
                if ((rim >>> 24) != 255) return false;
                for (int x = box.Left; x < box.Right; x++) if (Pixel(x, 2) != rim) return false;
                if (col == 0)
                    for (int y = 3; y < first; y++) if (Pixel(2, y) != rim) return false;
                box = Rectangle.FromLTRB(box.Left + (col == 0 ? 1 : 0), 3, box.Right, box.Bottom);
            }
            if (footer && box.Bottom == bottom) box.Height--;
            var native = original.Lines.Where(l => l.Bounds.IntersectsWith(box)).OrderBy(l => l.Bounds.Left).ToArray();
            if (native.Length > (lattice ? 6 : 1) || native.Any(l => !((RectangleF)box).Contains(l.Bounds))) return false;
            matched += native.Length;
            var line = new TextLineRegion { Text = string.Join(" ", native.Select(l => l.Text)), RecognitionClipBounds = box };
            var strip = Crop(source, line, box);
            int bg = Pixel(box.Left, box.Top);
            if ((bg >>> 24) != 255) return false;
            // GDI ClearType may leave a red or blue fringe one pixel
            // outside the green mask. Reject any other unaccounted mark.
            var allowed = strip == null ? Rectangle.Empty : Rectangle.Inflate(strip.Area, 1, 0);
            if (crossings.Any(l => l.Bounds.IntersectsWith(allowed))) return false;
            for (int y = box.Top; y < box.Bottom; y++)
            for (int x = box.Left; x < box.Right; x++)
                if (!allowed.Contains(x, y) && Pixel(x, y) != bg) return false;
            if (strip == null)
            {
                if (row == 0 || native.Length != 0) return false;
                continue;
            }
            if (native.Length == 0) missing++;
            if (strip.Area.Left < 2 || strip.W > 600 || !lattice && native.Length != 0 &&
                !RectangleF.Inflate(native[0].Bounds, 3, 3).Contains(strip.Area)) return false;
            strips.Add(strip);
        }
        if (matched != original.Lines.Count || missing > (lattice ? Math.Min(24, strips.Count / 3) : 5)) return false;
        using var canvas = new Bitmap(672, Cell);
        using var g = Graphics.FromImage(canvas);
        using var format = CreateProofFormat(StringFormatFlags.MeasureTrailingSpaces);
        var budget = new WorkBudget();
        int changes = crossings.Length;
        var groups = strips.GroupBy(s => (s.Area.Top < first, footer && s.Area.Top > grid.Y[^2],
            lattice ? s.Pen : 0)).ToArray();
        if (groups.Length > 8) return false;
        foreach (var group in groups)
        {
            var seeds = group.Where(s => s.Row.Text.Length >= 3).Take(5).ToArray();
            // A conditional colour may apply only to one or two digits.
            // Borrow the body font, never the colour or the candidate text.
            if (seeds.Length == 0 && lattice && group.First().Area.Top > first)
                seeds = strips.Where(s => s.Area.Top > first && s.Row.Text.Length >= 3).Take(5).ToArray();
            if (seeds.Length < (lattice ? 1 : 2)) return false;
            using var font = IdentifyBandedFont(seeds, canvas, g, token);
            if (font == null) return false;
            var maps = new Dictionary<(byte, byte), Atlas>();
            int Pair(char a, char b) => CellWidth(g, string.Concat(a, b), font) -
                CellWidth(g, a.ToString(), font) - CellWidth(g, b.ToString(), font);
            foreach (var s in group)
            {
                token.ThrowIfCancellationRequested();
                bool Matches(string t) => CellMatches(s, t, font, canvas, g) &&
                    VerifyNativeInk(source, s, t, font, canvas, g, s.Row.RecognitionClipBounds,
                        header: (!ruled || framed) && s.Area.Top < first);
                string? text = s.Row.Text;
                if (text.Length == 0 || !Matches(text))
                {
                    if (++changes > (lattice ? 32 : 12)) return false;
                    if (!maps.TryGetValue((s.Paper, s.Pen), out var atlas))
                    {
                        if (maps.Count >= 8) return false;
                        using var pen = new SolidBrush(Gray(s.Pen));
                        atlas = MakeAtlas(font, TextRenderingHint.SystemDefault, s.Paper, pen, format, true);
                        maps.Add((s.Paper, s.Pen), atlas);
                    }
                    text = Decode(s, atlas, t => Matches(t) &&
                        (!atlas.IdenticalStems || KeepsIdenticalLetters(t, s.Row.Text)), budget, token, Pair);
                }
                if (text == null || budget.Exhausted || Words(s, text, font, g, format, true) is not { Count: > 0 } words)
                    return false;
                s.Row.Text = text;
                s.Row.Bounds = s.Area;
                s.Row.Words.AddRange(words);
            }
        }
        var lines = strips.Select(s => s.Row).ToArray();
        var numbers = result.ProtectedGraphics.ToHashSet();
        if (changes == 0 && numbers.Count == 0 ||
            numbers.Any(mark => !VerifiedNumericSuffix(result, lines, mark)) ||
            !CoversOriginal(original, lines, numericCells: numbers)) return false;
        token.ThrowIfCancellationRequested();
        result.ProtectedGraphics.RemoveAll(numbers.Contains);
        result.Lines.Clear();
        result.Lines.AddRange(lines);
        result.DetectedGrid = grid;
        result.Text = string.Join(Environment.NewLine, lines.Select(l => l.Text));
        return true;
    }

    // The icon detector can claim the tail of a right-aligned amount for
    // the next cell. Only release it after every cell passed VerifyNativeInk,
    // and only if the native number independently agrees on all digits.
    private static bool VerifiedNumericSuffix(TextRecognitionResult result, TextLineRegion[] cells, RectangleF mark)
    {
        static bool Decimal(string text) => System.Text.RegularExpressions.Regex.IsMatch(
            text, @"\A(?:-?[0-9]+[.,][0-9]+|\([0-9]+[.,][0-9]+\))\z");
        var cell = cells.FirstOrDefault(c => c.Bounds.Contains(mark));
        if (cell == null || mark.Width <= 0 || mark.Width > .65 * cell.Bounds.Width ||
            mark.Top != cell.Bounds.Top || mark.Bottom != cell.Bounds.Bottom || mark.Right != cell.Bounds.Right)
            return false;
        // A repeated unit can be mistaken for a small graphic to the left
        // of the next column. Require the same unit and full native value.
        bool unit = cell.Words.Count == 2 && Decimal(cell.Words[0].Text) &&
            cell.Words[1].Text.All(char.IsAsciiLetter);
        if (!unit && !Decimal(cell.Text)) return false;
        if (!result.Lines.Any(n => n.Bounds.IntersectsWith(mark) && cell.RecognitionClipBounds.Contains(n.Bounds) &&
                (n.Text == cell.Text || !unit && n.Text == cell.Text.Replace(".", "").Replace(",", "")))) return false;
        if (result.Lines.Any(n => n.ExcludedGraphicBounds == mark &&
                (n.Bounds.Left < cell.RecognitionClipBounds.Right || n.Bounds.Top >= mark.Bottom ||
                 n.Bounds.Bottom <= mark.Top))) return false;
        return cells.Count(c => c.RecognitionClipBounds.Right == cell.RecognitionClipBounds.Right &&
            Math.Abs(c.Bounds.Right - cell.Bounds.Right) <= 2 && (unit ?
                c.Words.Count == 2 && c.Words[1].Text == cell.Words[1].Text && Decimal(c.Words[0].Text) :
                Decimal(c.Text))) >= 3;
    }
}
