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
    // A small word can have two different native readings. A repeated
    // reading alone is not a vote: require a unique full-line raster match.
    // The other common ambiguity is a low underscore read as its own word.
    private static void RecoverNativeAlternates(TextRecognitionResult result, Bitmap image, CancellationToken token)
    {
        if (result.IsCodeLayout || result.Lines.Count > 128) return;
        var reads = result.RecoveryRawText is { Length: > 0 and <= 16384 } raw
            ? raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Where(s => s.Length is >= 4 and <= 24 && s.All(char.IsAsciiLetter))
                .Distinct(StringComparer.Ordinal).Take(32).ToArray()
            : Array.Empty<string>();
        int attempts = 0;
        foreach (var line in result.Lines)
        {
            token.ThrowIfCancellationRequested();
            if (line.Text.Length is < 4 or > 128 || line.Bounds.Width > 1100 || line.Bounds.Height is < 7 or > 27 ||
                !line.ExcludedGraphicBounds.IsEmpty || !line.RecognitionClipBounds.IsEmpty ||
                line.Words.Any(w => w.Footprint != null) || line.Text != string.Join(" ", line.Words.Select(w => w.Text)))
                continue;
            var choices = NativeVariants(line, reads).Distinct(StringComparer.Ordinal).Take(5).ToArray();
            if (choices.Length is 0 or > 4) continue;
            var box = Rectangle.Inflate(Rectangle.Ceiling(line.Bounds), 4, 4);
            if (!new Rectangle(Point.Empty, image.Size).Contains(box) ||
                result.ProtectedGraphics.Any(b => b.IntersectsWith(box)) ||
                result.Lines.Any(other => other != line && other.Bounds.IntersectsWith(box)) ||
                Crop(image, line, box) is not { } strip) continue;
            if (++attempts > 6) break;
            if (VerifyNativeVariant(strip, choices.Prepend(line.Text).ToArray(), token) is not { } match) continue;
            line.Text = match.Value;
            if (match.Words == null)
            {
                // A letter substitution preserves all native selection bounds.
                string[] corrected = match.Value.Split(' ');
                for (int i = 0; i < line.Words.Count; i++) line.Words[i].Text = corrected[i];
            }
            else
            {
                line.Bounds = strip.Area;
                line.Words.Clear();
                line.Words.AddRange(match.Words);
            }
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
        }
    }

    private static IEnumerable<string> NativeVariants(TextLineRegion line, string[] reads)
    {
        int start = 0;
        for (int i = 0; i < line.Words.Count; i++)
        {
            var word = line.Words[i];
            if (word.Text == "_" && i > 0 && i + 1 < line.Words.Count &&
                word.Bounds.Left - line.Words[i-1].Bounds.Right <= 2 &&
                line.Words[i+1].Bounds.Left - word.Bounds.Right <= 2)
            {
                yield return line.Text.Remove(start - 1, 1);
                yield return line.Text.Remove(start + 1, 1);
                yield return line.Text[..(start - 1)] + "_" + line.Text[(start + 2)..];
            }
            else if (word.Text.Length is >= 4 and <= 24 && word.Text.All(char.IsAsciiLetter))
            {
                foreach (string alt in reads)
                {
                    if (alt.Length != word.Text.Length || alt == word.Text) continue;
                    int index = 0;
                    while (word.Text[index] == alt[index]) index++;
                    if (!word.Text.AsSpan(index + 1).SequenceEqual(alt.AsSpan(index + 1))) continue;
                    yield return line.Text[..start] + alt + line.Text[(start + alt.Length)..];
                }
            }
            start += word.Text.Length + 1;
        }
    }

    private static (string Value, List<TextWordRegion>? Words)? VerifyNativeVariant(
        Strip strip, string[] choices, CancellationToken token)
    {
        using var format = StringFormat.GenericTypographic;
        format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
        using var standard = StringFormat.GenericDefault;
        using var canvas = new Bitmap(strip.W + 64, Cell);
        using var draw = Graphics.FromImage(canvas);
        bool binary = strip.Ink.All(v => v == strip.Pen || v == strip.Paper);
        draw.TextRenderingHint = binary ? TextRenderingHint.SingleBitPerPixelGridFit : TextRenderingHint.ClearTypeGridFit;
        (string Value, List<TextWordRegion>? Words)? winner = null;
        foreach (int size in Enumerable.Range(10, 17).OrderBy(s => Math.Abs(s - strip.H * 1.14)).Take(8))
        foreach (string family in new[] { "Segoe UI", "Arial", "Calibri", "Tahoma", "Verdana" })
        {
            token.ThrowIfCancellationRequested();
            using var font = new Font(family, size, GraphicsUnit.Pixel);
            foreach (var tone in Tones(strip, draw.TextRenderingHint))
            {
                using var pen = new SolidBrush(Gray(tone.Pen));
                foreach (string text in choices)
                {
                    bool gdi = Math.Abs(CellWidth(draw, text, font) - strip.W) <= 6 &&
                        CellMatches(tone, text, font, canvas, draw);
                    if (!gdi)
                    {
                        // Single-bit grid fitting rounds each glyph's advance. Over
                        // a full line the actual width can drift by several letters
                        // from the typographic MeasureString result.
                        if (!binary && Math.Abs(draw.MeasureString(text, font, 4096, format).Width - strip.W) > 6) continue;
                        if (!Matches(format) && !Matches(standard)) continue;
                    }
                    if (text == strip.Row.Text || winner is { } prior && prior.Value != text) return null;
                    if (text.Count(c => c == ' ') == strip.Row.Words.Count - 1)
                        winner = (text, null);
                    else if (Words(strip, text, font, draw, format, gdi) is { Count: > 0 } words)
                        winner = (text, words);
                    else return null;

                    bool Matches(StringFormat layout)
                    {
                        draw.Clear(Gray(strip.Paper));
                        draw.DrawString(text, font, pen, Pad, Pad, layout);
                        draw.Flush();
                        var pixels = TextRecognition.ReadPixels(canvas);
                        var box = Bounds(pixels, canvas.Width, 0, canvas.Width, strip.Paper);
                        if (box.Size != strip.Area.Size || box.Bottom >= Cell - 1 || box.Right >= canvas.Width - 1) return false;
                        for (int y = 0; y < strip.H; y++)
                        for (int x = 0; x < strip.W; x++)
                            if (pixels[4 * ((box.Y + y) * canvas.Width + box.X + x) + 1] != strip.Ink[y * strip.W + x])
                                return false;
                        return true;
                    }
                }
            }
        }
        return winner;
    }
}
