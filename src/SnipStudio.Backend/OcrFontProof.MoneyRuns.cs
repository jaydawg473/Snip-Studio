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
    // A second pass can see a decimal point as an underscore where the first
    // pass missed it entirely. Neither reading tells us what an amount should
    // be. Use them only as proposals, then require exact RGB for the whole row.
    private static void RecoverMoneyRuns(TextRecognitionResult result, Bitmap image, CancellationToken token)
    {
        if (result.IsCodeLayout || result.Lines.Count > 160 ||
            result.RecoveryRawText is not { Length: > 0 and <= 16384 } raw ||
            !result.Lines.Any(l => MoneyMarker.IsMatch(l.Text))) return;
        string[] recovered = MoneyGlyphs.Replace(raw, match =>
        {
            var word = match.Value;
            if (!word.Any(char.IsAsciiDigit)) return word;
            return word.Replace('S', '$').Replace('_', '.').Replace('O', '0').Replace('o', '0')
                .Replace('I', '1').Replace('l', '1');
        }).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        int examined = 0;
        foreach (var line in result.Lines)
        {
            token.ThrowIfCancellationRequested();
            if (line.Text.Length is < 6 or > 128 || line.Words.Count is < 2 or > 24 ||
                line.Bounds.Width is < 20 or > 1024 || line.Bounds.Height is < 7 or > 26 ||
                !line.ExcludedGraphicBounds.IsEmpty || !line.RecognitionClipBounds.IsEmpty ||
                line.Words.Any(w => w.Footprint != null) || !MoneyMarker.IsMatch(line.Text) ||
                line.Text != string.Join(" ", line.Words.Select(w => w.Text))) continue;
            var choices = MoneyProposals(line, recovered).Distinct(StringComparer.Ordinal).Take(5).ToArray();
            if (choices.Length is 0 or > 4) continue;
            var probe = Rectangle.Inflate(Rectangle.Ceiling(line.Bounds), 3, 3);
            if (!new Rectangle(Point.Empty, image.Size).Contains(probe) ||
                result.ProtectedGraphics.Any(b => b.IntersectsWith(probe)) ||
                result.Lines.Any(other => other != line && (other.Bounds.IntersectsWith(probe) ||
                    other.ExcludedGraphicBounds.IntersectsWith(probe))) ||
                Crop(image, line, probe) is not { } strip || strip.Area.Left < 2) continue;
            if (++examined > 4) break;
            if (VerifyMoneyRun(image, strip, choices, token) is not { } match) continue;
            line.Text = match.Value;
            line.Bounds = strip.Area;
            line.Words.Clear();
            line.Words.AddRange(match.Words);
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
        }
    }

    private static readonly Regex MoneyMarker = new(@"(?:^|[^A-Za-z0-9])[$£€S] ?[0-9]",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex MoneyGlyphs = new(@"(?<![A-Za-z0-9])[$£€S]?[0-9OoIl]{1,12}(?:[.,_][0-9OoIl]{1,6}){0,3}(?![A-Za-z0-9])",
        RegexOptions.CultureInvariant);

    private static IEnumerable<string> MoneyProposals(TextLineRegion line, string[] recovered)
    {
        var first = line.Words[0].Text;
        if (first.Length < 3 || !first.Any(char.IsAsciiLetter)) yield break;
        for (int i = 0; i < recovered.Length; i++)
        {
            if (recovered[i] != first) continue;
            // Allow one OCR word split or merge. Do not move text from the
            // neighboring row into a recognized line with correct punctuation.
            int count = line.Words.Count;
            if (i + count <= recovered.Length && string.Join(" ", recovered, i, count) == line.Text) continue;
            for (int n = Math.Max(2, count - 1); n <= count + 1 && i + n <= recovered.Length; n++)
            {
                string candidate = string.Join(" ", recovered, i, n);
                if (Math.Abs(candidate.Length - line.Text.Length) <= 5 &&
                    candidate.IndexOfAny(['$', '£', '€']) >= 0 && candidate.Length <= 132)
                    yield return candidate;
            }
        }
    }

    private static (string Value, List<TextWordRegion> Words)? VerifyMoneyRun(
        Bitmap image, Strip strip, string[] choices, CancellationToken token)
    {
        // GDI+ shares the native generic format, including alignment set by
        // other callers. Keep the proof at a fixed top-left origin.
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.Alignment = format.LineAlignment = StringAlignment.Near;
        format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
        using var canvas = new Bitmap(strip.W + 96, Cell);
        using var draw = Graphics.FromImage(canvas);
        draw.TextRenderingHint = strip.Ink.All(v => v == strip.Paper || v == strip.Pen)
            ? TextRenderingHint.SingleBitPerPixelGridFit : TextRenderingHint.ClearTypeGridFit;
        (string Value, List<TextWordRegion> Words)? winner = null;
        foreach (int px in Enumerable.Range(9, 18).OrderBy(n => Math.Abs(n - strip.H)).Take(7))
        foreach (string family in new[] { "Segoe UI", "Arial", "Tahoma", "Calibri", "Verdana" })
        {
            token.ThrowIfCancellationRequested();
            using var font = new Font(family, px, GraphicsUnit.Pixel);
            foreach (string value in choices.Prepend(strip.Row.Text))
            {
                // Per-glyph rounding can accumulate across a long amount.
                if (Math.Abs(draw.MeasureString(value, font, 4096, format).Width - strip.W) > strip.W * .12 + 6) continue;
                if (!Tones(strip, draw.TextRenderingHint).Any(s =>
                        VerifyCellColors(image, s, value, font, canvas, draw, format))) continue;
                if (value == strip.Row.Text || winner is { } prior && prior.Value != value) return null;
                // Measure the same raster to place word boundaries. A text
                // advance in fractional pixels can miss the actual word gaps.
                int EndOfWord(string prefix)
                {
                    draw.Clear(Gray(strip.Paper));
                    using var brush = new SolidBrush(Gray(strip.Pen));
                    draw.DrawString(prefix, font, brush, Pad, Pad, format);
                    draw.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
                    var box = Bounds(TextRecognition.ReadPixels(canvas), canvas.Width, 0, canvas.Width, strip.Paper);
                    return box.Width + 1;
                }
                if (Words(strip, value, font, draw, format, inkWidth: EndOfWord) is { Count: > 0 } words)
                    winner = (value, words);
            }
        }
        return winner;
    }
}
