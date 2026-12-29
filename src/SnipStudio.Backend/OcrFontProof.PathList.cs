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
    // A single column of folder paths may lose an entire row or the last
    // word after a space. Neighbours establish geometry and font only.
    // Require the complete new path to reproduce the original RGB pixels.
    internal static void RecoverPathList(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        var lines = result.Lines;
        if (!result.Available || result.IsCodeLayout || result.DetectedGrid != null ||
            Math.Abs(result.TextAngle ?? 0) > 1 || lines.Count is < 4 or > 80 ||
            source.Width is < 128 or > 4096) return;
        static bool PathRoot(string text) => DrivePath(text) ||
            text.StartsWith(@"\\", StringComparison.Ordinal) && text.IndexOf('\\', 2) > 2;
        var paths = lines.Where(l => PathRoot(l.Text)).ToArray();
        if (paths.Length < 4 || paths.Length < lines.Count - 1 ||
            paths.Count(l => l.Text.EndsWith('\\')) < 3 ||
            paths.Any(l => l.Bounds.Height is < 7 or > 28 || l.Bounds.Width is < 8 or > 1000 ||
                l.Text.Length > 120 || !l.RecognitionClipBounds.IsEmpty || !l.ExcludedGraphicBounds.IsEmpty ||
                l.Words.Any(w => w.Footprint != null)) ||
            lines.Zip(lines.Skip(1)).Any(pair => pair.First.Bounds.Bottom >= pair.Second.Bounds.Top)) return;

        static float Center(TextLineRegion l) => l.Bounds.Top + l.Bounds.Height / 2;
        int left = (int)paths.Min(l => l.Bounds.Left);
        int right = Math.Min(source.Width, (int)Math.Ceiling(paths.Max(l => l.Bounds.Right)) + 128);
        var steps = paths.Zip(paths.Skip(1), (a,b) => Center(b) - Center(a)).Order().ToArray();
        float pitch = steps[steps.Length / 2];
        if (left < 5 || right - left is < 32 or > 1152 || pitch is < 16 or > 72 ||
            paths.Any(l => l.Bounds.Left - left > 4 || l.Bounds.Height > pitch * .7f) ||
            steps.Any(step => Math.Abs(step - pitch) > 2 && Math.Abs(step - 2 * pitch) > 2)) return;

        var seeds = new List<Strip>();
        var pending = new List<(Strip Run, TextLineRegion? Prior, int Index)>();
        for (int i = 0; i < paths.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var line = paths[i];
            int index = lines.IndexOf(line);
            if (i > 0 && Center(line) - Center(paths[i-1]) > 1.5f * pitch &&
                Locate((Center(line) + Center(paths[i-1])) / 2, null) is { } gap)
                pending.Add((gap, null, index));
            if (line.Text.EndsWith('\\') && seeds.Count >= 4) continue;
            if (Locate(Center(line), line) is not { } run) continue;
            if (line.Text.EndsWith('\\') && Math.Abs(run.Area.Right - line.Bounds.Right) <= 3)
                seeds.Add(run);
            else if (!line.Text.EndsWith('\\') && run.Area.Right - line.Bounds.Right > run.H * .5f)
                pending.Add((run, line, index));
        }
        if (pending.Count is 0 or > 6 || seeds.Count < 2) return;
        using var canvas = new Bitmap(right - left + 64, Cell);
        using var g = Graphics.FromImage(canvas);
        using var typographic = (StringFormat)StringFormat.GenericTypographic.Clone();
        typographic.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
        using var label = (StringFormat)StringFormat.GenericDefault.Clone();
        label.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
        var budget = new WorkBudget();
        double estimate = seeds.Average(s => s.H) * 1.12;
        foreach (int size in Enumerable.Range(10, 17).OrderBy(n => Math.Abs(n - estimate)).Take(7))
        foreach (string family in new[] { "Segoe UI", "Tahoma", "Arial", "Calibri" })
        foreach (var mode in new[] { TextRenderingHint.AntiAliasGridFit, TextRenderingHint.ClearTypeGridFit })
        foreach (var format in new[] { typographic, label })
        {
            token.ThrowIfCancellationRequested();
            using var font = new Font(family, size, GraphicsUnit.Pixel);
            g.TextRenderingHint = mode;
            bool Matches(Strip s, string value) => VerifyCellColors(source, s, value, font, canvas, g, format);
            if (seeds.Where(s => Matches(s, s.Row.Text)).Take(2).Count() < 2) continue;
            // Apply bottom-up so each insertion keeps its original position
            // even if the following row also has an incomplete ending.
            foreach (var (run, prior, index) in pending.AsEnumerable().Reverse())
            {
                token.ThrowIfCancellationRequested();
                using var brush = new SolidBrush(Gray(run.Pen));
                var atlas = MakeAtlas(font, mode, run.Paper, brush, typographic);
                bool Accept(string text) => PathRoot(text) && text.EndsWith('\\') &&
                    (prior == null || text.StartsWith(prior.Text, StringComparison.Ordinal)) && Matches(run, text);
                string? value = Decode(run, atlas, Accept, budget, token);
                if (budget.Exhausted) return;
                if (value == null && prior != null)
                {
                    // An isolated reread may have mistaken a closing bracket
                    // for a stem. Use it only as a spelling proposal and
                    // check the entire joined line, including the space.
                    var matches = PathEndings(result.RecoveryRawText).Select(end => prior.Text + " " + end)
                        .Where(Accept).Distinct(StringComparer.Ordinal).Take(2).ToArray();
                    if (matches.Length == 1) value = matches[0];
                }
                if (value == null || Words(run, value, font, g, typographic) is not { Count: > 0 } words) continue;
                token.ThrowIfCancellationRequested();
                var row = prior ?? run.Row;
                row.Text = value;
                row.Bounds = run.Area;
                row.Words.Clear();
                row.Words.AddRange(words);
                if (prior == null) lines.Insert(index, row);
                result.Text = string.Join(Environment.NewLine, lines.Select(l => l.Text));
            }
            return;
        }

        Strip? Locate(float center, TextLineRegion? line)
        {
            int y = (int)Math.Round(center), half = (int)(pitch * .42f);
            var box = Rectangle.FromLTRB(left - 4, y - half, right, y + half);
            if (box.Top < 0 || box.Bottom > source.Height ||
                result.ProtectedGraphics.Any(p => p.IntersectsWith(box)) ||
                lines.Any(l => l != line && l.Bounds.IntersectsWith(box) || l.ExcludedGraphicBounds.IntersectsWith(box)) ||
                Crop(source, line ?? new TextLineRegion { Text = "" }, box) is not { } run ||
                run.Area.Left < 2 || Math.Abs(run.Area.Left - left) > 4 ||
                Math.Abs(run.Area.Top + run.H / 2f - center) > 3) return null;
            return run;
        }
    }

    private static IEnumerable<string> PathEndings(string? raw)
    {
        if (raw is not { Length: > 0 and <= 16384 }) yield break;
        foreach (string word in raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length is >= 3 and <= 48 && w.EndsWith('\\')).Distinct(StringComparer.Ordinal).Take(12))
        {
            yield return word;
            if (word[0] == '[' && word[^2] is 'l' or 'I' or '1' or '|')
                yield return word[..^2] + @"]\";
        }
    }
}
