#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // Native OCR often emits a dashboard as two paragraphs, dropping a small
    // reading from one. Only pair columns with repeated aligned measurements.
    // Do not reorder free text, or use a number just because a peer contains it.
    internal static void RecoverPairedReadouts(TextRecognitionResult result, Bitmap image, CancellationToken token)
    {
        if (result.IsCodeLayout || result.DetectedGrid != null || result.Lines.Count is < 6 or > 32 ||
            result.Lines.Count % 2 != 0 || !result.Lines.Any(l => l.Text.Contains('%')) ||
            result.RecoveryRawText.Length is 0 or > 16384) return;
        var rows = result.Lines.OrderBy(l => l.Bounds.Top + l.Bounds.Height / 2)
            .Chunk(2).Select(pair => pair.OrderBy(l => l.Bounds.Left).ToArray()).ToArray();
        int measured = 0;
        for (int i = 0; i < rows.Length; i++)
        {
            var left = rows[i][0];
            var right = rows[i][1];
            var a = left.Bounds;
            var b = right.Bounds;
            if (b.Left - a.Right < 2 * Math.Max(a.Height, b.Height) ||
                Math.Abs(a.Top + a.Height / 2 - b.Top - b.Height / 2) > Math.Max(a.Height, b.Height) * .45 ||
                i > 0 && (Math.Abs(a.X - rows[1][0].Bounds.X) > 4 || Math.Abs(b.X - rows[1][1].Bounds.X) > 4 ||
                    rows[i - 1].Max(l => l.Bounds.Bottom) >= Math.Min(a.Top, b.Top))) return;
            if (left.Text.Any(char.IsAsciiDigit) && right.Text.Any(char.IsAsciiDigit)) measured++;
        }
        if (measured < 2) return;

        var revisions = new List<(TextLineRegion Row, Rectangle Bounds, string Text, List<TextWordRegion> Words)>();
        var frame = new Rectangle(Point.Empty, image.Size);
        foreach (var row in rows.Skip(1))
        {
            if (!row.Any(l => l.Text.Contains('%') || l.Text.Contains('/'))) continue;
            foreach (var line in row)
            {
                token.ThrowIfCancellationRequested();
                if (line.Text.Length is < 4 or > 96 || !line.ExcludedGraphicBounds.IsEmpty ||
                    !line.RecognitionClipBounds.IsEmpty || line.Words.Any(w => w.Footprint != null)) continue;
                var box = Rectangle.Inflate(Rectangle.Ceiling(line.Bounds), 4, 4);
                if (!frame.Contains(box) || result.ProtectedGraphics.Any(r => r.IntersectsWith(box)) ||
                    result.Lines.Any(other => other != line && other.Bounds.IntersectsWith(box)) ||
                    Crop(image, line, box) is not { } strip || strip.H is < 7 or > 24 || strip.W > 900) continue;
                var options = Candidates(line.Text, result.RecoveryRawText)
                    .Where(s => s != line.Text).Distinct(StringComparer.Ordinal).Take(4).ToArray();
                if (options.Length == 0) continue;
                using var canvas = new Bitmap(strip.W + 64, Cell);
                using var draw = Graphics.FromImage(canvas);
                using var format = StringFormat.GenericTypographic;
                draw.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                foreach (int size in Enumerable.Range(10, 15).OrderBy(p => Math.Abs(strip.H * 1.2 - p)).Take(7))
                {
                    using var face = new Font("Segoe UI", size, GraphicsUnit.Pixel);
                    if (CellMatches(strip, line.Text, face, canvas, draw, true)) break;
                    var correct = options.Where(s => CellMatches(strip, s, face, canvas, draw, true)).ToArray();
                    if (correct.Length != 1) continue;
                    if (Words(strip, correct[0], face, draw, format, true) is { Count: > 0 } words)
                        revisions.Add((line, strip.Area, correct[0], words));
                    break;
                }
            }
        }
        if (revisions.Count == 0) return;
        token.ThrowIfCancellationRequested();
        foreach (var update in revisions)
        {
            update.Row.Text = update.Text;
            update.Row.Bounds = update.Bounds;
            update.Row.Words.Clear();
            update.Row.Words.AddRange(update.Words);
        }
        result.Lines.Clear();
        result.Lines.AddRange(rows.SelectMany(row => row));
        result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));

        static IEnumerable<string> Candidates(string text, string raw)
        {
            if (text.Contains('/')) yield return Regex.Replace(text, " */ *", " / ");
            if (text.Contains('%')) yield return Separate(text);
            // Locate a missing value between identical, sufficiently long
            // anchors in another read. Verify the *entire* proposed line.
            int split = text.LastIndexOf(' ');
            if (split < 5 || split == text.Length - 1) yield break;
            string prefix = text[..split], suffix = text[split..];
            int match = raw.IndexOf(prefix, StringComparison.Ordinal);
            for (int i = 0; i < 8 && match >= 0; i++, match = raw.IndexOf(prefix, match + 1, StringComparison.Ordinal))
            {
                int start = match + prefix.Length;
                int end = raw.IndexOf(suffix, start, Math.Min(18, raw.Length - start), StringComparison.Ordinal);
                if (end <= start) continue;
                string extra = raw[start..end].Trim();
                if (Regex.IsMatch(extra, @"\A[+-]?[0-9]{1,6}(?:[.,][0-9]{1,4})?%\z"))
                    yield return prefix + " " + extra + suffix;
            }
            static string Separate(string value) =>
                Regex.Replace(value, @"(?<=[A-Za-z])(?=[+-]?[0-9]+(?:[.,][0-9]+)?%)", " ");
        }
    }
}
