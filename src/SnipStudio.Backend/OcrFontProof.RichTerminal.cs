#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // Rich edit controls can use a different weight and ink for commands.
    // A uniform margin and a common grid must account for the entire pane.
    // A separately styled command can start the pane on its own grid.
    internal static bool TryRichTerminal(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        int w = source.Width, h = source.Height;
        if (w is < 220 or > 2000 || h is < 96 or > 1200 || result.Lines.Count is < 4 or > 100 ||
            result.HasUncertainClippedText || result.ProtectedGraphics.Count > 0 ||
            result.Lines.Any(l => !l.ExcludedGraphicBounds.IsEmpty)) return false;
        int edge = source.GetPixel(0, 0).ToArgb(), bg = source.GetPixel(2, 2).ToArgb();
        if (edge == bg || source.GetPixel(1, 1).ToArgb() != edge ||
            source.GetPixel(w - 2, h - 2).ToArgb() != edge) return false;
        token.ThrowIfCancellationRequested();
        var pixels = TextRecognition.ReadPixels(source);
        int At(int x, int y) => BitConverter.ToInt32(pixels, 4 * (y*w + x));
        var rows = new List<Rectangle>();
        int first = -1, last = -1, left = w, right = 0;
        for (int y = 0; y < h; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < w; x++)
            {
                int pixel = At(x, y);
                if ((uint)pixel >> 24 != 255) return false;
                if (x < 2 || y < 2 || x >= w-2 || y >= h-2)
                {
                    if (pixel != edge) return false;
                    continue;
                }
                if (pixel == bg) continue;
                if (first < 0) first = y;
                last = y;
                left = Math.Min(left, x);
                right = Math.Max(right, x+1);
            }
            if (first < 0 || y - last < 3) continue;
            if (left < 5 || right > w-5 || last-first is < 4 or > 25 || rows.Count >= 48) return false;
            rows.Add(Rectangle.FromLTRB(left, first, right, last+1));
            first = -1; left = w; right = 0;
        }
        if (first >= 0 || rows.Count < 4 || rows.Count(r => r.Width > 60) < 3) return false;

        var paper = Color.FromArgb(bg);
        // Estimate the brush only to generate hypotheses. The full-color
        // comparison below includes bearings, separators and trailing ink.
        Color ForegroundOf(Rectangle row)
        {
            int r = paper.R, g = paper.G, b = paper.B;
            for (int y = row.Top; y < row.Bottom; y++)
            for (int x = row.Left; x < row.Right; x++)
            {
                var c = Color.FromArgb(At(x,y));
                if (Math.Abs(paper.R-c.R) > Math.Abs(paper.R-r)) r = c.R;
                if (Math.Abs(paper.G-c.G) > Math.Abs(paper.G-g)) g = c.G;
                if (Math.Abs(paper.B-c.B) > Math.Abs(paper.B-b)) b = c.B;
            }
            return Color.FromArgb(r, g, b);
        }
        Color[] inks = rows.Select(ForegroundOf).ToArray();
        if (inks.Distinct().Count() != 2) return false;
        using var canvas = new Bitmap(95 * Cell, Cell);
        using var draw = Graphics.FromImage(canvas);
        string[] families = ["Consolas", "Cascadia Mono", "Courier New", "Lucida Console"];
        var full = ReadTerminalGrid(rows, inks, families);
        if (full != null && Commit(full.Lines)) return true;
        // For different point sizes, fit the first output group and its
        // preceding prompt. Require all later groups to use exactly those
        // same two grids. Blank rows belong to the output, never a prompt.
        var cuts = Enumerable.Range(1, rows.Count-1).Where(i => inks[i] != inks[i-1])
            .Append(rows.Count).ToArray();
        if (cuts.Length is < 2 or > 16 || cuts.Length % 2 != 0 || cuts[0] != 1) return false;
        var body = ReadTerminalGrid(rows.GetRange(1, cuts[1]-1), inks[1..cuts[1]], families);
        if (body == null) return false;
        var heading = ReadTerminalGrid([rows[0]], [inks[0]], [body.Family], body);
        if (heading == null) return false;
        var combined = new List<TextLineRegion>(heading.Lines);
        combined.AddRange(body.Lines);
        int nextTop = body.End;
        for (int group = 2; group < cuts.Length; group++)
        {
            int start = cuts[group-1], end = cuts[group];
            bool isPrompt = group % 2 == 0;
            if (isPrompt && end-start != 1) return false;
            var grid = isPrompt ? heading : body;
            var read = ReadTerminalGrid(rows.GetRange(start, end-start), inks[start..end],
                [grid.Family], repeat: grid);
            if (read == null || read.Top < nextTop ||
                (isPrompt ? (read.Top-nextTop) % body.Step != 0 : read.Top != nextTop)) return false;
            combined.AddRange(read.Lines);
            nextTop = read.End;
        }
        return Commit(combined);

        bool Commit(List<TextLineRegion> lines)
        {
            if (!CoversOriginal(result, lines)) return false;
            token.ThrowIfCancellationRequested();
            result.Lines.Clear();
            result.Lines.AddRange(lines);
            result.Text = string.Join(Environment.NewLine, lines.Select(l => l.Text));
            result.IsCodeLayout = false;
            return true;
        }

        TerminalGrid? ReadTerminalGrid(List<Rectangle> rows, Color[] inks, string[] families,
            TerminalGrid? outputGrid = null, TerminalGrid? repeat = null)
        {
            int margin = rows.Min(r => r.Left);
            int attempts = 0;
            foreach (var name in families)
            foreach (int size in Enumerable.Range(12, 13))
            {
                token.ThrowIfCancellationRequested();
                if (repeat != null && size != repeat.Size) continue;
                using var normal = new Font(name, size, GraphicsUnit.Pixel);
                if (normal.Name != name) continue;
                var measure = TextRenderer.MeasureText(draw, "M", normal, Size.Empty, CellFlags);
                int pitch = measure.Width, step = measure.Height;
                if (pitch < 7 || step > Cell-2*Pad || CellWidth(draw, "Wi ", normal) != pitch*3 ||
                    rows.Any(r => r.Height > step) || outputGrid is not null && size == outputGrid.Size) continue;
                using var bold = new Font(normal, FontStyle.Bold);
                var maps = new Dictionary<(Font, Color), Dictionary<string,char>>();
                var key = new int[(pitch-2)*step];
                string GlyphKey(byte[] data, int stride, int x, int y)
                {
                    for (int j = 0; j < step; j++)
                        Buffer.BlockCopy(data, 4*((y+j)*stride+x+1), key, 4*j*(pitch-2), 4*(pitch-2));
                    return new string(MemoryMarshal.Cast<int,char>(key.AsSpan()));
                }
                for (int top = rows[0].Top; top >= Math.Max(2, rows[0].Bottom-step); top--)
                {
                    int[] starts = rows.Select(r => top + (r.Top-top)/step*step).ToArray();
                    if (outputGrid is not null && top + step != outputGrid.Top) continue;
                    if (starts.Distinct().Count() != rows.Count || starts[^1]+step > h-2 ||
                        rows.Where((r,i) => r.Bottom > starts[i]+step).Any()) continue;
                    for (int x0 = margin+1; x0 >= Math.Max(5, margin-pitch+1); x0--)
                    {
                        if ((repeat ?? outputGrid) is { } aligned && x0 != aligned.Left) continue;
                        if (++attempts > 200) return null;
                        var lines = new List<TextLineRegion>();
                        var weights = new Dictionary<Color,Font>();
                        for (int i = 0; i < rows.Count; i++)
                        {
                            token.ThrowIfCancellationRequested();
                            Rectangle row = rows[i];
                            int y0 = starts[i], count = (row.Right-x0+pitch-2)/pitch;
                            if (count is < 1 or > 180 || x0+pitch*count+2 > w-2) break;
                            Color ink = inks[i];
                            foreach (Font face in new[] { normal, bold })
                            {
                                if (outputGrid != null && face.Style == outputGrid.Style ||
                                    repeat != null && face.Style != repeat.Style) continue;
                                if (weights.TryGetValue(ink, out var prior) && prior != face ||
                                    !weights.ContainsKey(ink) && weights.ContainsValue(face)) continue;
                                if (!maps.TryGetValue((face, ink), out var map))
                                {
                                    maps[(face, ink)] = map = new(StringComparer.Ordinal);
                                    draw.Clear(paper);
                                    for (int k = 0; k < 95; k++)
                                        DrawCell(draw, ((char)(k+32)).ToString(), face, Pad+k*Cell, ink, paper);
                                    draw.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
                                    byte[] glyphs = TextRecognition.ReadPixels(canvas);
                                    for (int k = 0; k < 95; k++)
                                        map.TryAdd(GlyphKey(glyphs, canvas.Width, Pad+k*Cell, Pad), (char)(k+32));
                                }
                                if (map.Count != 95) continue;
                                char[] letters = new char[count];
                                int j = 0;
                                for (; j < count; j++)
                                    if (!map.TryGetValue(GlyphKey(pixels, w, x0+j*pitch, y0), out letters[j])) break;
                                if (j < count || letters[0] == ' ' || letters[^1] == ' ') continue;
                                string text = new(letters);
                                if (text.Contains("  ", StringComparison.Ordinal)) continue;
                                draw.Clear(paper);
                                DrawCell(draw, text, face, Pad, ink, paper);
                                draw.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
                                var box = new Rectangle(Pad-2, Pad, count*pitch+4, step);
                                var proof = TextRecognition.ReadPixels(canvas, box);
                                if (row.Left < x0-2 || row.Right > x0+count*pitch+2 ||
                                    !Enumerable.Range(0,step).All(y => pixels.AsSpan(4*((y0+y)*w+x0-2), box.Width*4)
                                        .SequenceEqual(proof.AsSpan(4*y*box.Width, box.Width*4)))) continue;
                                var line = new TextLineRegion { Bounds = row, Text = text };
                                int column = 0;
                                foreach (string word in text.Split(' '))
                                {
                                    int begin = x0+column*pitch, end = begin+word.Length*pitch;
                                    Rectangle bounds = Rectangle.Empty;
                                    for (int y = row.Top; y < row.Bottom; y++)
                                    for (int x = begin-1; x <= end; x++)
                                        if (At(x,y) != bg)
                                        {
                                            var p = new Rectangle(x,y,1,1);
                                            bounds = bounds.IsEmpty ? p : Rectangle.Union(bounds,p);
                                        }
                                    if (bounds.IsEmpty) return null;
                                    line.Words.Add(new TextWordRegion { Text = word, Bounds = bounds });
                                    column += word.Length+1;
                                }
                                lines.Add(line);
                                weights[ink] = face;
                                break;
                            }
                            if (lines.Count != i+1) break;
                        }
                        if (lines.Count == rows.Count)
                            return new(lines, name, size, x0, top, weights[inks[0]].Style, step, starts[^1]+step);
                    }
                }
            }
            return null;
        }
    }

    private sealed record TerminalGrid(List<TextLineRegion> Lines, string Family, int Size,
        int Left, int Top, FontStyle Style, int Step, int End);
}
