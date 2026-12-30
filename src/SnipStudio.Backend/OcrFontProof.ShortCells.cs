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
    // A Windows details view can have header dividers, a single selected row
    // and a blank tail. The tail is not part of the row pitch. Keep the native
    // cells, and require a unique full-color proof for every new short label.
    internal static void RecoverShortCells(TextRecognitionResult result, Bitmap source, CancellationToken token,
        bool warnOnly = false)
    {
        token.ThrowIfCancellationRequested();
        int w = source.Width, h = source.Height;
        var lines = result.Lines;
        if (result.DetectedGrid != null || result.IsCodeLayout || result.ProtectedGraphics.Count != 0 ||
            w is < 240 or > 2800 || h is < 90 or > 1800 || lines.Count is < 11 or > 160 ||
            lines.Any(l => !l.ExcludedGraphicBounds.IsEmpty || !l.RecognitionClipBounds.IsEmpty ||
                l.Bounds.Height is < 5 or > 32 || l.Words.Any(v => v.Footprint != null))) return;
        var header = TextRecognition.ReadPixels(source, new Rectangle(0, 0, w, Math.Min(h, 65)));
        int Pixel(int x, int y) => BitConverter.ToInt32(header, 4 * (y * w + x));
        int paper = Pixel(1, 2);
        var edges = new List<int> { 5 };
        int top = 0;
        for (int x = 2; x < w - 1; x++)
        {
            int rule = Pixel(x, 2);
            if (rule == paper) continue;
            if (edges.Count >= 17 || x - edges[^1] is < 30 or > 640 || Pixel(x, 1) != paper) return;
            int y = 3;
            while (y < 65 && Pixel(x, y) == rule) y++;
            if (y is < 16 or > 64 || top != 0 && top != y) return;
            top = y;
            edges.Add(x);
        }
        if (edges.Count < 4 || w - edges[^1] > 24) return;
        var rows = new List<List<TextLineRegion>>();
        foreach (var line in lines.OrderBy(l => l.Bounds.Top))
        {
            if (rows.Count == 0 || rows[^1].Max(l => l.Bounds.Bottom) <= line.Bounds.Top) rows.Add([]);
            rows[^1].Add(line);
        }
        if (rows.Count is < 5 or > 48 || rows[0].Count != edges.Count - 1 ||
            rows.Count * (edges.Count - 1) > 200) return;
        double end = rows[^1].Average(l => l.Bounds.Top + .5 * l.Bounds.Height);
        int pitch = (int)Math.Round((end - top) / (rows.Count - 1.5));
        if (pitch is < 15 or > 56 || top + pitch * (rows.Count - 1) > h) return;
        var grid = new OcrGridRecovery.Grid(edges.ToArray(), Enumerable.Range(0, rows.Count)
            .Select(i => top - 1 + i * pitch).Prepend(1).ToArray());
        var ordered = new List<TextLineRegion>();
        var absent = new List<Strip>();
        var joins = new List<Strip>();
        int merged = 0;
        var anchors = new List<Strip>();
        var peers = new List<(int Column, Rectangle Box, TextLineRegion Line)>();
        for (int r = 0; r < rows.Count; r++)
        {
            token.ThrowIfCancellationRequested();
            int rowStart = ordered.Count;
            for (int c = 0; c < edges.Count - 1; c++)
            {
                var box = grid.Cell(c, r);
                var hits = rows[r].Where(l => l.Bounds.IntersectsWith(box)).OrderBy(l => l.Bounds.Left).ToArray();
                if (hits.Length > 1)
                {
                    // Separate native segments can share one header cell. Only
                    // reunite them when a single space between each reproduces
                    // the whole cell, including all margins and punctuation.
                    if (r == 0 || hits.Length > 4 || joins.Count >= 24 ||
                        hits.Any(l => !((RectangleF)box).Contains(l.Bounds) ||
                            l.Text.Length is < 1 or > 48 || l.AlternativeSpelling != null) ||
                        hits.Zip(hits.Skip(1)).Any(pair => pair.First.Bounds.Right > pair.Second.Bounds.Left ||
                            Math.Abs(pair.First.Bounds.Top - pair.Second.Bounds.Top) > 4)) return;
                    var combined = new TextLineRegion { Text = string.Join(" ", hits.Select(l => l.Text)),
                        RecognitionClipBounds = box };
                    if (Crop(source, combined, box) is not { } joined || joined.W > 480) return;
                    joins.Add(joined);
                    merged += hits.Length - 1;
                    ordered.Add(combined);
                    continue;
                }
                if (hits.Length == 1)
                {
                    var existing = hits[0];
                    if (!((RectangleF)box).Contains(existing.Bounds)) return;
                    ordered.Add(existing);
                    if (r > 0 && existing.Text.Length is 1 or 2 && existing.Text.All(char.IsAsciiLetterOrDigit))
                        peers.Add((c, box, existing));
                    if (r > 0 && anchors.Count < 5 && existing.Text.Length is >= 3 and <= 32 &&
                        Crop(source, existing, box) is { } witness) anchors.Add(witness);
                    continue;
                }
                if (r == 0) return;
                var missing = new TextLineRegion { RecognitionClipBounds = box };
                if (Crop(source, missing, box) is not { } strip)
                {
                    var bytes = TextRecognition.ReadPixels(source, box);
                    if (System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(bytes.AsSpan())
                        .IndexOfAnyExcept(BitConverter.ToInt32(bytes)) >= 0) return;
                    continue;
                }
                if (strip.W > 80 || absent.Count >= 12) return;
                absent.Add(strip);
                ordered.Add(missing);
            }
            // The OCR may have found only a row label when the count
            // dropped out and every other cell is intentionally empty.
            // Require two occupied columns, including any candidates that
            // must still pass the full raster comparison before commit.
            if (ordered.Count - rowStart < 2) return;
        }
        if (ordered.Count + merged != lines.Count + absent.Count || anchors.Count < 2) return;
        if (warnOnly)
        {
            // Use only the native header rules, the observed rows and the
            // occupied ink in a gap. A replay need not have a saved grid.
            foreach (var run in absent)
            {
                int column = grid.Locate(run.Area).Column;
                if (run.W >= 2 && run.W <= 2.5 * run.H &&
                    peers.Count(p => p.Column == column && Math.Abs(p.Line.Bounds.Left - run.Area.Left) <= 4 &&
                        Math.Abs(p.Line.Bounds.Height - run.H) <= 4) >= 2 &&
                    !result.PossibleMissingText.Any(b => b.IntersectsWith(run.Area)))
                    result.PossibleMissingText.Add(run.Area);
            }
            return;
        }
        if (absent.Count > 0 || joins.Count > 0)
        {
            using var canvas = new Bitmap(672, Cell);
            using var g = Graphics.FromImage(canvas);
            using var format = CreateProofFormat(StringFormatFlags.MeasureTrailingSpaces);
            using var font = IdentifyBandedFont(anchors.ToArray(), canvas, g, token);
            if (font == null) return;
            foreach (var joined in joins)
            {
                token.ThrowIfCancellationRequested();
                var line = joined.Row;
                if (!VerifyNativeInk(source, joined, line.Text, font, canvas, g, line.RecognitionClipBounds, header: true) ||
                    Words(joined, line.Text, font, g, format, true) is not { Count: > 0 } words) return;
                line.Bounds = joined.Area;
                line.Words.AddRange(words);
            }
            int Pair(char a, char b) => CellWidth(g, string.Concat(a, b), font) -
                CellWidth(g, a.ToString(), font) - CellWidth(g, b.ToString(), font);
            var maps = new Dictionary<(byte, byte), Atlas>();
            var budget = new WorkBudget();
            foreach (var s in absent)
            {
                token.ThrowIfCancellationRequested();
                if (!maps.TryGetValue((s.Paper, s.Pen), out var atlas))
                {
                    if (maps.Count >= 4) return;
                    using var brush = new SolidBrush(Gray(s.Pen));
                    atlas = MakeAtlas(font, TextRenderingHint.SystemDefault, s.Paper, brush, format, true);
                    maps.Add((s.Paper, s.Pen), atlas);
                }
                // A rectangular ListView draw can clip the first subpixel.
                // Offer this shape only for search. The full cell, including
                // every margin, must still reproduce in all color channels.
                var shapes = IncludeInsetGlyphs(atlas, s);
                var text = Decode(s, shapes, t => t.Length is >= 1 and <= 10 &&
                    (t.All(char.IsAsciiLetterOrDigit) || t.Length > 1 && t[^1] == '%' && t[..^1].All(char.IsAsciiDigit) ||
                     t.Contains(':') && t.Split(':') is { Length: 2 or 3 } fields &&
                     fields.All(field => field.Length is 1 or 2 && field.All(char.IsAsciiDigit))) &&
                    (!atlas.IdenticalStems || t.IndexOfAny(['I', 'l']) < 0) &&
                    // ListView clips the first ClearType fringe at each subitem's left edge,
                    // just as its header does. Compare both full rasterizations exactly.
                    VerifyNativeInk(source, s, t, font, canvas, g, s.Row.RecognitionClipBounds, header: true),
                    budget, token, Pair);
                if (text == null || budget.Exhausted) return;
                // Keep letters and digits in the same uniqueness search. A
                // lone letter additionally needs an independently read and
                // pixel-verified uppercase sibling in this same column.
                if (text.Length == 1 && !char.IsAsciiDigit(text[0]))
                {
                    int column = grid.Locate(s.Area).Column;
                    if (!char.IsAsciiLetterUpper(text[0]) || !peers.Any(p => p.Column == column &&
                        p.Line.Text.Length == 1 && char.IsAsciiLetterUpper(p.Line.Text[0]) &&
                        Math.Abs(p.Line.Bounds.Left - s.Area.Left) <= 4 &&
                        Crop(source, p.Line, p.Box) is { } sibling && sibling.H == s.H &&
                        VerifyNativeInk(source, sibling, p.Line.Text, font, canvas, g, p.Box, header: true))) return;
                }
                s.Row.Text = text;
                s.Row.Bounds = s.Area;
                s.Row.Words.Add(new TextWordRegion { Text = text, Bounds = s.Area });
            }
        }
        if (lines.SequenceEqual(ordered)) return;
        token.ThrowIfCancellationRequested();
        lines.Clear();
        lines.AddRange(ordered);
        result.DetectedGrid = grid;
        result.Text = string.Join(Environment.NewLine, ordered.Select(l => l.Text));
    }
}
