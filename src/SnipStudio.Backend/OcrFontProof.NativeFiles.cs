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
    private static bool PlainFileCell(TextLineRegion line) => line.RecognitionClipBounds.IsEmpty &&
        line.ExcludedGraphicBounds.IsEmpty && line.Bounds.Height is >= 6 and <= 26 &&
        line.Words.Count is > 0 and <= 12 && line.Words.All(w => w.Footprint == null) &&
        line.Text == string.Join(" ", line.Words.Select(w => w.Text));

    private static bool PlainFileName(TextLineRegion line) => PlainFileCell(line) &&
        line.Bounds.Width <= 480 && line.Text.Length is > 0 and <= 72 &&
        line.Text.All(c => c is >= ' ' and <= '~');

    // Native details lists can place file icons within a few pixels of
    // the first letter. Learn the GDI font from intact right-aligned amounts,
    // then prove each filename or malformed amount against its own pixels.
    internal static void ReviewNativeFiles(TextRecognitionResult result, Bitmap source,
        TextLineRegion[] files, TextLineRegion[] sizes, CancellationToken token)
    {
        static float Mid(TextLineRegion line) => line.Bounds.Top + line.Bounds.Height / 2;
        if (result.IsCodeLayout || result.DetectedGrid != null || Math.Abs(result.TextAngle ?? 0) > 1 ||
            result.Lines.Count > 160 || files.Length < 3 || sizes.Length < 3) return;
        var samples = sizes.Where(l => PlainFileCell(l) && l.Bounds.Width is >= 12 and <= 160 &&
            l.Text.Length <= 24 && !result.ProtectedGraphics.Any(p => p.IntersectsWith(l.Bounds))).ToList();
        if (samples.Count < 3 || samples.Max(l => l.Bounds.Right) - samples.Min(l => l.Bounds.Right) > 4) return;
        float right = samples.Max(l => l.Bounds.Right);
        float start = files.Select(l => l.Bounds.Left).Order().ElementAt(files.Length / 2);
        var names = files.Where(l => PlainFileName(l) && Math.Abs(l.Bounds.Left - start) <= 3).ToArray();
        bool SameRow(TextLineRegion name, TextLineRegion size) =>
            name.Bounds.Right + 8 < size.Bounds.Left && Math.Abs(Mid(name) - Mid(size)) <= 4;
        if (names.Count(n => samples.Any(s => SameRow(n, s))) < 3) return;
        var amounts = result.Lines.Where(l => PlainFileCell(l) && l.Words.Count == 2 &&
            Math.Abs(l.Bounds.Right - right) <= 4 && l.Text.Length <= 24 &&
            !StorageSize.IsMatch(l.Text) && StorageSize.IsMatch("1 " + l.Words[1].Text) &&
            names.Any(n => SameRow(n, l))).Take(8).ToArray();

        using var canvas = new Bitmap(544, Cell);
        using var g = Graphics.FromImage(canvas);
        using var font = FindColumnFont(source, samples, canvas, g, token, out bool transparent);
        if (font == null || transparent) return;
        ReviewNativeFileRuns(result, source, names, amounts, font, canvas, g, token);
    }

    private static void ReviewNativeFileRuns(TextRecognitionResult result, Bitmap source,
        IEnumerable<TextLineRegion> names, TextLineRegion[] amounts, Font font, Bitmap canvas,
        Graphics g, CancellationToken token)
    {
        using var format = CreateProofFormat(StringFormatFlags.MeasureTrailingSpaces);
        var frame = new Rectangle(Point.Empty, source.Size);
        var maps = new Dictionary<(byte, byte), Atlas>();
        var budget = new WorkBudget { Nodes = 5400, Renders = 256 };
        int Pair(char a, char b) => CellWidth(g, string.Concat(a, b), font) -
            CellWidth(g, a.ToString(), font) - CellWidth(g, b.ToString(), font);
        foreach (var line in amounts.Concat(names.Take(32)))
        {
            token.ThrowIfCancellationRequested();
            if (budget.Exhausted) break;
            bool amount = amounts.Contains(line);
            var box = Rectangle.Ceiling(RectangleF.Inflate(line.Bounds, 2, 2));
            if (amount)
            {
                // A collapsed leading cluster can start before the word box.
                // Never search through the previous field or a protected icon.
                int extra = (int)font.Size * 3;
                box = Rectangle.FromLTRB(Math.Max(0, box.Left - extra), box.Top, box.Right, box.Bottom);
            }
            if (box.Width is < 8 or > 512 || !frame.Contains(box) ||
                result.ProtectedGraphics.Any(p => p.IntersectsWith(box)) ||
                result.Lines.Any(l => l != line && (l.Bounds.IntersectsWith(box) ||
                    l.ExcludedGraphicBounds.IntersectsWith(box))) ||
                Crop(source, line, box) is not { } run || run.Area.Left < 2 ||
                Math.Abs(run.Area.Right - line.Bounds.Right) > 3 ||
                CellMatches(run, line.Text, font, canvas, g)) continue;
            bool Proof(string value) => CellMatches(run, value, font, canvas, g) &&
                VerifyNativeInk(source, run, value, font, canvas, g, box, amount ? Gray(run.Pen) : null);
            string? value = null;
            if (amount)
            {
                var key = (run.Paper, run.Pen);
                if (!maps.TryGetValue(key, out var atlas))
                {
                    if (maps.Count >= 3) continue;
                    using var brush = new SolidBrush(Gray(run.Pen));
                    atlas = MakeAtlas(font, TextRenderingHint.SystemDefault, run.Paper, brush, format, gdi: true);
                    maps.Add(key, atlas);
                }
                string unit = " " + line.Words[1].Text;
                value = Decode(run, atlas, s => s.EndsWith(unit, StringComparison.Ordinal) &&
                    StorageSize.IsMatch(s) && Proof(s), budget, token, Pair);
            }
            else
            {
                foreach (string candidate in FileNameVariants(line.Text))
                {
                    token.ThrowIfCancellationRequested();
                    if (--budget.Renders <= 0) break;
                    if (!Proof(candidate)) continue;
                    if (value != null) { value = null; break; }
                    value = candidate;
                }
            }
            if (value == null || budget.Exhausted ||
                Words(run, value, font, g, format, gdi: true) is not { } words ||
                words.Count != line.Words.Count && (amount || words.Count != line.Words.Count - 1 ||
                    value.Replace('.', ' ') != line.Text.Replace('.', ' '))) continue;
            line.Text = value;
            line.Bounds = run.Area;
            line.Words.Clear();
            line.Words.AddRange(words);
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
        }
    }

    private static IEnumerable<string> FileNameVariants(string text)
    {
        // No extension dictionary. A dot may have disappeared or been
        // returned as a word break. The whole name must render uniquely.
        for (int i = text.Length - 1; i > 0 && text.Length - i <= 10; i--)
        {
            if (!char.IsAsciiLetterOrDigit(text[i])) break;
            if (text[i - 1] == '.') break;
            if (text[i - 1] == ' ')
            {
                if (i > 1) yield return text[..(i - 1)] + "." + text[i..];
                break;
            }
            yield return text.Insert(i, ".");
        }
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c is 'l' or 'I') yield return text[..i] + "1" + text[(i + 1)..];
            if (c == '1')
            {
                yield return text[..i] + "I" + text[(i + 1)..];
                yield return text[..i] + "l" + text[(i + 1)..];
            }
            if (!char.IsAsciiLetter(c)) continue;
            char other = char.IsAsciiLetterUpper(c) ? char.ToLowerInvariant(c) : char.ToUpperInvariant(c);
            yield return text[..i] + other + text[(i + 1)..];
            if (c is 'I' or 'l') yield return text[..i] + (c == 'I' ? 'l' : 'I') + text[(i + 1)..];
        }
    }
}
