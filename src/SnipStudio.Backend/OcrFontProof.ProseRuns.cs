#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // A native editor may use proportional text, including on a dark
    // background. Establish its typeface on an intact sentence, then
    // rebuild inconsistent rows from the original pixels, including spaces.
    internal static void ReviewProseRuns(TextRecognitionResult result, Bitmap source, CancellationToken token, bool warnOnly = false)
    {
        if (!result.Available || result.IsCodeLayout || result.DetectedGrid != null ||
            result.Lines.Count is < 2 or > 160 || !(Math.Abs(result.TextAngle ?? 0) <= 1)) return;
        var frame = new Rectangle(Point.Empty, source.Size);
        var rows = new List<(Strip Run, Rectangle Box)>();
        try
        {
            foreach (var line in result.Lines)
            {
                token.ThrowIfCancellationRequested();
                var area = line.Bounds;
                if (line.Words.Count is < 4 or > 24 || line.Text.Length is < 16 or > 96 ||
                    area.Width is < 64 or > 980 || area.Height is < 7 or > 26 ||
                    !line.ExcludedGraphicBounds.IsEmpty || line.Words.Any(w => w.Footprint != null) ||
                    line.Text != string.Join(" ", line.Words.Select(w => w.Text)) ||
                    line.Text.Count(char.IsAsciiLetter) < 12 || !frame.Contains(Rectangle.Ceiling(area))) continue;
                var box = Rectangle.FromLTRB((int)Math.Floor(area.Left) - 2, (int)Math.Ceiling(area.Top) - 1,
                    (int)Math.Ceiling(area.Right) + 2, (int)Math.Floor(area.Bottom) + 1);
                if (!frame.Contains(box) || result.ProtectedGraphics.Any(p => p.IntersectsWith(box)) ||
                    result.Lines.Any(other => other != line && other.Bounds.IntersectsWith(area)) ||
                    Crop(source, line, box) is not { } run ||
                    !line.RecognitionClipBounds.IsEmpty && !line.RecognitionClipBounds.Contains(run.Area)) continue;
                rows.Add((run, box));
                if (rows.Count == 24) break;
            }
            if (rows.Count < 2 || warnOnly && rows.All(r =>
                result.ProvenProseRows.Contains((r.Run.Row.Text, r.Run.Row.Bounds)))) return;
            using var canvas = new Bitmap(rows.Max(r => r.Run.W) + 64, Cell);
            using var g = Graphics.FromImage(canvas);
            using var format = CreateProofFormat(StringFormatFlags.MeasureTrailingSpaces);
            var budget = new WorkBudget { Nodes = 6400, Renders = 96 };
            int spacingTrials = 192;
            foreach (var group in rows.GroupBy(r => (r.Run.Paper, r.Run.Pen)).OrderByDescending(r => r.Count()).Take(2))
            {
                if (group.Count() < 2) continue;
                var samples = group.Take(4).ToArray();
                int height = samples.Max(r => r.Run.H);
                foreach (int size in Enumerable.Range(9, 18).OrderBy(n => Math.Abs(n - height)).Take(7))
                foreach (string family in new[] { "Segoe UI", "Tahoma", "Arial", "Calibri", "Georgia", "Cambria", "Times New Roman" })
                {
                    token.ThrowIfCancellationRequested();
                    using var font = new Font(family, size, GraphicsUnit.Pixel);
                    if (!samples.Any(s => Math.Abs(CellWidth(g, s.Run.Row.Text, font) - s.Run.W) <= 5 &&
                        VerifyNativeInk(source, s.Run, s.Run.Row.Text, font, canvas, g, s.Box))) continue;
                    using var brush = new SolidBrush(Gray(group.Key.Pen));
                    Atlas? atlas = null;
                    int Pair(char a, char b) => CellWidth(g, string.Concat(a, b), font) -
                        CellWidth(g, a.ToString(), font) - CellWidth(g, b.ToString(), font);
                    foreach (var (run, box) in group)
                    {
                        token.ThrowIfCancellationRequested();
                        var line = run.Row;
                        if (warnOnly && result.ProvenProseRows.Contains((line.Text, line.Bounds))) continue;
                        if (PrepareNativeInk(source, run, canvas, box) is not { } prepared) continue;
                        bool Matches(string t) => VerifyPreparedInk(prepared, t, font, g);
                        if (Matches(line.Text))
                        {
                            result.ProvenProseRows.Add((line.Text, line.Bounds));
                            continue;
                        }
                        // Joined words can contain overlapping stems (e.g. fl)
                        // that cannot be decoded as isolated glyphs. Preserve
                        // all letters and prove a single missing space first.
                        string? value = null;
                        if (spacingTrials >= line.Text.Length &&
                            Math.Abs(run.W - CellWidth(g, line.Text, font) - CellWidth(g, " ", font)) <= 4)
                        {
                            for (int i = 1; i < line.Text.Length; i++)
                            {
                                if (!char.IsLetterOrDigit(line.Text[i-1]) || !char.IsLetterOrDigit(line.Text[i])) continue;
                                token.ThrowIfCancellationRequested();
                                spacingTrials--;
                                string candidate = line.Text.Insert(i, " ");
                                if (!Matches(candidate)) continue;
                                if (value != null) { value = null; break; }
                                value = candidate;
                            }
                        }
                        if (warnOnly && value == null && spacingTrials >= line.Words.Count)
                        {
                            // A false space can look plausible in either read.
                            // Only accept a deletion with a complete raster match.
                            for (int i = 1; i < line.Text.Length - 1; i++)
                            {
                                if (line.Text[i] != ' ') continue;
                                token.ThrowIfCancellationRequested();
                                spacingTrials--;
                                string candidate = line.Text.Remove(i, 1);
                                if (!Matches(candidate)) continue;
                                value = candidate;
                                break;
                            }
                        }
                        if (value == null)
                        {
                            atlas ??= MakeAtlas(font, TextRenderingHint.SystemDefault, run.Paper, brush, format, gdi: true);
                            value = Decode(run, atlas, t => Matches(t) &&
                                (!atlas.IdenticalStems || KeepsIdenticalLetters(t, line.Text)), budget, token, Pair);
                            if (budget.Exhausted) return;
                        }
                        if (warnOnly)
                        {
                            if (value != null) FlagDifference(result, line, value);
                            continue;
                        }
                        if (value == null || Words(run, value, font, g, format, gdi: true, verifiedProse: true)
                            is not { Count: > 0 } words)
                            continue;
                        line.Text = value;
                        line.Bounds = run.Area;
                        line.Words.Clear();
                        line.Words.AddRange(words);
                        result.ProvenProseRows.Add((line.Text, line.Bounds));
                        result.Text = string.Join(Environment.NewLine, result.Lines.Select(r => r.Text));
                    }
                    return;
                }
            }
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or ExternalException)
        {
            // A missing font or unsupported native render cannot certify a change.
        }
    }
}
