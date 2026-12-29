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
    // A monospaced column can be aligned to an integral right edge even
    // though the first glyph starts between pixels. Its phase changes with
    // the number of characters, including leading signs and interior spaces.
    private static bool TryReadTerminalTable(TextRecognitionResult result, Bitmap source, byte[] pixels,
        OcrGridRecovery.Grid grid, List<Strip> cells, CancellationToken token)
    {
        int width = source.Width, height = source.Height, columns = grid.X.Length - 1;
        if (result.DetectedGrid != null || result.ProtectedGraphics.Count != 0 ||
            result.Lines.Any(l => !l.ExcludedGraphicBounds.IsEmpty) ||
            grid.X[0] != -1 || grid.X[^1] != width || grid.Y[0] != -1 ||
            cells.Count > 120 || cells.Any(s => s.Paper < 128 || s.Pen >= s.Paper || s.W > 360)) return false;
        static bool RightAligned(Strip s) =>
            s.Area.Left - s.Row.RecognitionClipBounds.Left > s.Row.RecognitionClipBounds.Right - s.Area.Right;
        if (!cells.Skip(columns).Where(RightAligned).GroupBy(s => grid.Locate(s.Area).Column)
            .Any(group => group.Count() >= 3 && group.Max(s => s.Area.Right) - group.Min(s => s.Area.Right) <= 3))
            return false;

        // Constrain this proof to fully ruled cells. Check the margins and
        // blanks in color, including marks invisible on the green plane.
        int Pixel(int x, int y) => BitConverter.ToInt32(pixels, 4 * (y * width + x));
        int rule = Pixel(grid.X[1], 0);
        if (rule >> 24 != -1) return false;
        grid = new OcrGridRecovery.Grid(grid.X, [..grid.Y[..^1], height - 1]);
        foreach (int x in grid.X[1..^1])
            for (int y = 0; y < height; y++)
                if (Pixel(x, y) != rule) return false;
        int index = 0;
        for (int row = 0; row < grid.Y.Length - 1; row++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < width; x++)
                if (Pixel(x, grid.Y[row + 1]) != rule) return false;
            for (int col = 0; col < columns; col++)
            {
                var box = grid.Cell(col, row);
                var ink = index < cells.Count && box.Contains(cells[index].Area)
                    ? cells[index++].Area : Rectangle.Empty;
                if (row == 0 && ink.IsEmpty) return false;
                int background = Pixel(box.Left, box.Top);
                if (background >> 24 != -1 || background == rule) return false;
                for (int y = box.Top; y < box.Bottom; y++)
                for (int x = box.Left; x < box.Right; x++)
                    if (!ink.Contains(x, y) && Pixel(x, y) != background) return false;
            }
        }
        if (index != cells.Count) return false;

        var seeds = cells.Take(columns).Where(s => s.Row.Text.Length is >= 3 and <= 24 &&
            s.Row.Text.All(c => c is >= ' ' and <= '~')).Take(4).ToArray();
        if (seeds.Length == 0) return false;
        using var canvas = new Bitmap(cells.Max(s => s.W) + 96, Cell);
        using var g = Graphics.FromImage(canvas);
        using var format = CreateProofFormat(StringFormatFlags.MeasureTrailingSpaces);
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        var raster = new MonoRaster(canvas.Width);
        static float Phase(Strip s, float advance) => RightAligned(s) ? MathF.Ceiling(advance) - advance : 0;
        bool Matches(Strip s, string value, Font font, float dy)
        {
            float advance = g.MeasureString(value, font, 4096, format).Width;
            int w = s.W + 2 * Pad + 16;
            if (Math.Abs(advance - s.W) > 6 || !raster.Reserve(w)) return false;
            int i = Array.IndexOf(s.Ink, s.Pen);
            using var pen = new SolidBrush(Color.FromArgb(Pixel(s.Area.Left + i % s.W, s.Area.Top + i / s.W)));
            g.Clear(Color.FromArgb(Pixel(s.Area.Left - 1, s.Area.Top)));
            g.DrawString(value, font, pen, Pad + Phase(s, advance), Pad + dy, format);
            g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
            var proof = TextRecognition.ReadPixels(canvas, new Rectangle(0, 0, w, Cell));
            var area = Bounds(proof, w, 0, w, s.Paper);
            if (area.Size != s.Area.Size || area.Right >= w || area.Bottom >= Cell) return false;
            for (int y = 0; y < s.H; y++)
                if (!proof.AsSpan(4 * ((y + area.Top) * w + area.Left), 4 * s.W)
                    .SequenceEqual(pixels.AsSpan(4 * ((y + s.Area.Top) * width + s.Area.Left), 4 * s.W))) return false;
            return true;
        }

        double estimate = seeds.Average(s => s.H) * 1.2;
        foreach (int size in Enumerable.Range(11, 14).OrderBy(n => Math.Abs(n - estimate)))
        foreach (string family in new[] { "Consolas", "Cascadia Mono", "Lucida Console" })
        foreach (var style in new[] { FontStyle.Bold, FontStyle.Regular })
        {
            token.ThrowIfCancellationRequested();
            using var heading = new Font(family, size, style, GraphicsUnit.Pixel);
            if (heading.Name != family) continue;
            for (int phase = 0; phase < 4; phase++)
            {
                if (raster.Exhausted) return false;
                float dy = phase / 4f;
                if (!seeds.Any(s => Matches(s, s.Row.Text, heading, dy))) continue;
                using var body = new Font(family, size, GraphicsUnit.Pixel);
                var lines = new List<TextLineRegion>();
                foreach (var s in cells)
                {
                    token.ThrowIfCancellationRequested();
                    var font = lines.Count < columns ? heading : body;
                    float pitch = g.MeasureString("M", font, 4096, format).Width;
                    int count = (int)Math.Round((s.W + 1) / pitch);
                    if (pitch < 6 || count is < 1 or > 64) break;
                    float dx = Phase(s, count * pitch);
                    using var brush = new SolidBrush(Gray(s.Pen));
                    string? value = null;
                    // Probe only a small left bearing. FractionalRow requires
                    // a unique glyph in each slot and checks the whole word.
                    for (int bearing = 0; bearing <= 4 && value == null; bearing++)
                    {
                        if ((int)Math.Ceiling((s.W + bearing - dx - 1) / pitch) != count) continue;
                        value = FractionalRow(s, new Atlas([], pitch), font, format, canvas, g, brush,
                            [], raster, token, -bearing, dy, dx);
                        if (raster.Exhausted) return false;
                    }
                    if (value == null || value.Length != count || value[0] == ' ' || !Matches(s, value, font, dy) ||
                        Words(s, value, font, g, format) is not { Count: > 0 } words) break;
                    var line = new TextLineRegion { Text = value, Bounds = s.Area,
                        RecognitionClipBounds = s.Row.RecognitionClipBounds };
                    line.Words.AddRange(words);
                    lines.Add(line);
                }
                if (lines.Count != cells.Count || !CoversOriginal(result, lines)) continue;
                token.ThrowIfCancellationRequested();
                result.Lines.Clear();
                result.Lines.AddRange(lines);
                result.DetectedGrid = grid;
                result.Text = string.Join(Environment.NewLine, lines.Select(l => l.Text));
                return true;
            }
        }
        return false;
    }
}
