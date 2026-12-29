#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // Native controls can use their own system font.
    // An intact label identifies candidate
    // faces. Never use its spelling or its capitalization on another row.
    private static HashSet<TextLineRegion> ProveNativeLabels(TextRecognitionResult result, Bitmap image,
        List<Strip> runs, List<(Strip run, TextLineRegion[] old, TextLineRegion next)> changes,
        StringFormat format, CancellationToken token)
    {
        var conflicts = new HashSet<TextLineRegion>();
        var labels = new List<Strip>();
        foreach (var run in runs)
        {
            if (run.W is < 8 or > 420 || run.H is < 7 or > 21 || run.Area.Left < 2 ||
                !run.Row.ExcludedGraphicBounds.IsEmpty || result.ProtectedGraphics.Any(r => r.IntersectsWith(run.Area)))
                continue;
            var rows = result.Lines.Where(l => l.Bounds.IntersectsWith(run.Area)).Take(2).ToArray();
            if (rows.Length != 1) continue;
            var row = rows[0];
            if (row.Text.Length is < 1 or > 48 || row.Text.Any(c => c is < ' ' or > '~') ||
                !row.ExcludedGraphicBounds.IsEmpty || !row.RecognitionClipBounds.IsEmpty ||
                row.Words.Count is < 1 or > 6 || row.Words.Any(w => w.Footprint != null) ||
                !RectangleF.Inflate(run.Area, 3, 3).Contains(row.Bounds) ||
                !RectangleF.Inflate(row.Bounds, 3, 3).Contains(run.Area) ||
                labels.Any(l => l.Row == row || l.Area.IntersectsWith(run.Area))) continue;
            labels.Add(run with { Row = row });
            if (labels.Count == 24) break;
        }
        if (labels.Count < 2) return conflicts;
        var seeds = labels.Where(s => s.W >= 24 && s.Row.Text.Length is >= 4 and <= 28 &&
            s.Row.Text.Count(char.IsAsciiLetter) >= 4).OrderByDescending(s => s.W).Take(2).ToArray();
        if (seeds.Length == 0) return conflicts;

        using var canvas = new Bitmap(labels.Max(s => s.W) + 48, Cell);
        using var g = Graphics.FromImage(canvas);
        using var message = SystemFonts.MessageBoxFont;
        string[] names = [message?.Name ?? Control.DefaultFont.Name, Control.DefaultFont.Name,
            SystemFonts.DefaultFont.Name, "Microsoft Sans Serif", "Segoe UI", "Tahoma", "Calibri"];
        var families = names.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var faces = new HashSet<DesktopFace>();
        foreach (var seed in seeds)
        foreach (int size in Enumerable.Range(9, 16).OrderBy(px => Math.Abs(px - seed.H * 1.16)).Take(6))
        foreach (string family in families)
        {
            token.ThrowIfCancellationRequested();
            using var font = new Font(family, size, GraphicsUnit.Pixel);
            if (!string.Equals(font.Name, family, StringComparison.OrdinalIgnoreCase) ||
                Math.Abs(CellWidth(g, seed.Row.Text, font) - seed.W) > 5) continue;
            foreach (bool overlay in new[] { false, true })
            {
                var face = new DesktopFace(family, size, FontStyle.Regular, true, overlay);
                if (faces.Contains(face) || !Matches(Tone(seed, overlay), seed.Row.Text, font, overlay)) continue;
                faces.Add(face);
                if (faces.Count > 4) return conflicts;
            }
        }
        if (faces.Count == 0) return conflicts;

        var atlases = new Dictionary<(DesktopFace, byte, byte), Atlas>();
        var budget = new WorkBudget { Nodes = 4800, Renders = 64 };
        foreach (var label in labels)
        {
            token.ThrowIfCancellationRequested();
            TextLineRegion? winner = null;
            foreach (var face in faces)
            {
                var run = Tone(label, face.Transparent);
                using var font = new Font(face.Name, face.Height, GraphicsUnit.Pixel);
                bool Proof(string text) => Matches(run, text, font, face.Transparent);
                if (Proof(run.Row.Text))
                {
                    if (winner != null) conflicts.Add(run.Row);
                    winner = null;
                    break;
                }
                var key = (face, run.Paper, run.Pen);
                if (!atlases.TryGetValue(key, out var atlas))
                {
                    if (atlases.Count >= 8) return conflicts;
                    using var brush = new SolidBrush(Gray(run.Pen));
                    atlas = MakeAtlas(font, TextRenderingHint.SystemDefault, run.Paper, brush, format, true, face.Transparent);
                    atlases.Add(key, atlas);
                }
                int Pair(char a, char b) => CellWidth(g, string.Concat(a, b), font) -
                    CellWidth(g, a.ToString(), font) - CellWidth(g, b.ToString(), font);
                bool matched = false;
                string? decoded = Decode(run, atlas, value =>
                {
                    if (!Proof(value) || atlas.IdenticalStems && !KeepsIdenticalLetters(value, run.Row.Text)) return false;
                    matched = true;
                    return true;
                }, budget, token, Pair);
                if (budget.Exhausted) return conflicts;
                if (!matched) continue;
                if (decoded == null || winner != null && decoded != winner.Text ||
                    Words(run, decoded, font, g, format, true) is not { Count: > 0 } words)
                {
                    conflicts.Add(run.Row);
                    winner = null;
                    break;
                }
                winner = new TextLineRegion { Bounds = run.Area, Text = decoded };
                winner.Words.AddRange(words);
            }
            if (winner != null) changes.Add((label, [label.Row], winner));
        }
        return conflicts;

        static Strip Tone(Strip s, bool overlay) => overlay && s.Paper > s.Pen ? s with { Pen = Foreground(s) } : s;

        bool Matches(Strip s, string text, Font font, bool overlay)
        {
            if (!CellMatches(s, text, font, canvas, g, overlay)) return false;
            // Check all three channels and one pixel of ClearType fringe.
            // An unrelated colored mark can have exactly the paper's green.
            int width = s.W + 2 * Pad + 8;
            var rendered = TextRecognition.ReadPixels(canvas, new Rectangle(0, 0, width, Cell));
            var box = Bounds(rendered, width, 0, width, s.Paper);
            var area = Rectangle.Inflate(s.Area, 1, 1);
            if (box.Left < 1 || box.Top < 1 || box.Bottom >= Cell || !new Rectangle(Point.Empty, image.Size).Contains(area))
                return false;
            var original = TextRecognition.ReadPixels(image, area);
            for (int y = 0; y < area.Height; y++)
            for (int x = 0; x < area.Width; x++)
            for (int c = 0; c < 3; c++)
                if (original[4 * (y * area.Width + x) + c] !=
                    rendered[4 * ((box.Top - 1 + y) * width + box.Left - 1 + x) + c]) return false;
            return true;
        }
    }
}
