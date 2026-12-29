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
    // A proportional list can contain fixed-pitch identifiers. Establish the
    // column's actual origin and font from two different, complete cells.
    // A short label or a split word cannot establish its own spelling.
    internal static void RecoverMonoColumns(TextRecognitionResult result, Bitmap image, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!result.Available || result.IsCodeLayout || result.DetectedGrid != null ||
            result.Lines.Count is < 6 or > 160 || image.Width > 2800 || image.Height > 1800 ||
            Math.Abs(result.TextAngle ?? 0) > 1) return;
        var candidates = result.Lines.Where(l => l.Text.Length is >= 2 and <= 48 &&
            l.Bounds.Width is >= 14 and <= 512 && l.Bounds.Height is >= 7 and <= 28 &&
            l.ExcludedGraphicBounds.IsEmpty && l.RecognitionClipBounds.IsEmpty &&
            l.Text.All(c => c is >= ' ' and <= '~') && l.Text.Any(char.IsAsciiLetter) &&
            l.Words.All(w => w.Footprint == null) && result.Lines.Any(other => other != l &&
                (other.Bounds.Left > l.Bounds.Right + 12 || other.Bounds.Right < l.Bounds.Left - 12) &&
                Math.Abs(other.Bounds.Top + other.Bounds.Height / 2 - l.Bounds.Top - l.Bounds.Height / 2) <= 4))
            .OrderBy(l => l.Bounds.Left).ToArray();
        if (candidates.Length < 3) return;
        var changes = new List<(TextLineRegion Original, TextLineRegion Replacement)>();
        var raster = new MonoRaster(608);
        int probes = 0;
        for (int start = 0, end; start < candidates.Length; start = end)
        {
            token.ThrowIfCancellationRequested();
            end = start + 1;
            while (end < candidates.Length && candidates[end].Bounds.Left - candidates[start].Bounds.Left <= 3)
                end++;
            if (end - start < 3) continue;
            var cells = new List<Strip>();
            for (int i = start; i < end; i++)
            {
                var line = candidates[i];
                var box = Rectangle.Inflate(Rectangle.Ceiling(line.Bounds), 5, 7);
                if (!new Rectangle(Point.Empty, image.Size).Contains(box) ||
                    result.ProtectedGraphics.Any(p => p.IntersectsWith(box)) ||
                    result.Lines.Any(l => l != line && l.Bounds.IntersectsWith(box)) ||
                    Crop(image, line, box) is not { } cell || cell.Ink.Distinct().Take(18).Count() is < 9 or > 17)
                    continue;
                cells.Add(cell);
            }
            foreach (var group in cells.GroupBy(c => (c.Paper, c.Pen)).Where(g => g.Count() >= 3))
            {
                var column = group.OrderByDescending(c => c.W).ToArray();
                if (column[1].W < 36 || column.Select(s => s.Row.Text).Distinct().Count() < 2) continue;
                if (raster.Exhausted || ++probes > 6) break;
                ReadMonoColumn(column, image, changes, raster, token);
            }
        }
        if (changes.Count == 0) return;
        token.ThrowIfCancellationRequested();
        foreach (var (original, replacement) in changes)
            result.Lines[result.Lines.IndexOf(original)] = replacement;
        result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
    }

    private static void ReadMonoColumn(Strip[] column, Bitmap image,
        List<(TextLineRegion Original, TextLineRegion Replacement)> changes, MonoRaster raster, CancellationToken token)
    {
        using var format = CreateProofFormat(StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoWrap);
        using var canvas = new Bitmap(column[0].W + 80, Cell);
        using var g = Graphics.FromImage(canvas);
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var gray = new SolidBrush(Gray(column[0].Pen));
        var anchors = column.Where(c => c.Row.Text.Length >= 4 && c.W >= 36)
            .DistinctBy(c => c.Row.Text).Take(5).ToArray();
        if (anchors.Length < 2) return;
        float estimate = anchors.Select(c => (c.W + 2f) / c.Row.Text.Length).Order().ElementAt(anchors.Length / 2);
        foreach (string family in new[] { "Consolas", "Cascadia Mono", "Lucida Console" })
        {
            using var basis = new Font(family, 16, GraphicsUnit.Pixel);
            if (basis.Name != family) continue;
            float em = 16 * estimate / g.MeasureString("M", basis, 4096, format).Width;
            foreach (int size in Enumerable.Range(10, 18).OrderBy(n => Math.Abs(n - em)).Take(4))
            {
                token.ThrowIfCancellationRequested();
                using var font = new Font(family, size, GraphicsUnit.Pixel);
                float pitch = g.MeasureString("M", font, 4096, format).Width;
                if (pitch < 6 || raster.Exhausted) continue;
                int? Origin(Strip cell, string value)
                {
                    if (Math.Abs(value.Length * pitch - cell.W) > 6 || !raster.Reserve(canvas.Width)) return null;
                    int index = Array.IndexOf(cell.Ink, cell.Pen);
                    using var pen = new SolidBrush(image.GetPixel(cell.Area.Left + index % cell.W,
                        cell.Area.Top + index / cell.W));
                    g.Clear(image.GetPixel(cell.Area.Left - 1, cell.Area.Top));
                    g.DrawString(value, font, pen, Pad, Pad, format);
                    g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
                    var proof = TextRecognition.ReadPixels(canvas);
                    var area = Bounds(proof, canvas.Width, 0, canvas.Width, cell.Paper);
                    if (area.Size != cell.Area.Size || area.Bottom >= Cell || area.Right >= canvas.Width) return null;
                    var source = TextRecognition.ReadPixels(image, cell.Area);
                    for (int y = 0; y < cell.H; y++)
                        if (!proof.AsSpan(4 * ((area.Top + y) * canvas.Width + area.Left), 4 * cell.W)
                            .SequenceEqual(source.AsSpan(4 * y * cell.W, 4 * cell.W))) return null;
                    return cell.Area.Left + Pad - area.Left;
                }
                var origins = anchors.Select(c => Origin(c, c.Row.Text)).Where(x => x.HasValue).ToArray();
                if (origins.Length < 2 || origins.Distinct().Count() != 1) continue;
                int origin = origins[0]!.Value;
                var atlas = new Atlas([], pitch);
                foreach (var cell in column)
                {
                    token.ThrowIfCancellationRequested();
                    if (raster.Exhausted) return;
                    if (cell.Area.Left < origin - 1 || cell.Area.Left > origin + 5 ||
                        Origin(cell, cell.Row.Text) == origin) continue;
                    string? value = FractionalRow(cell, atlas, font, format, canvas, g, gray, [], raster,
                        token, origin - cell.Area.Left);
                    if (value == null || value == cell.Row.Text || value.StartsWith(' ') ||
                        value.Contains("  ", StringComparison.Ordinal) || Origin(cell, value) != origin ||
                        Words(cell, value, font, g, format) is not { Count: > 0 } words) continue;
                    var replacement = new TextLineRegion { Text = value, Bounds = cell.Area };
                    replacement.Words.AddRange(words);
                    var original = new TextRecognitionResult();
                    original.Lines.Add(cell.Row);
                    if (CoversOriginal(original, [replacement])) changes.Add((cell.Row, replacement));
                }
                return;
            }
        }
    }
}
