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
        string raw = result.RecoveryRawText is { Length: > 0 and <= 16384 } recovered ? recovered : "";
        static bool Alphabetic(string s) => s.Length is >= 4 and <= 24 && s.All(char.IsAsciiLetter);
        var reads = raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Where(Alphabetic).Distinct(StringComparer.Ordinal).Take(32).ToArray();
        var panel = reads.Length == 0 ? reads : raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Where(Alphabetic).Distinct(StringComparer.Ordinal).Take(256).ToArray();
        var repeated = result.Lines.Where(l => l.Words.Count == 1 && Alphabetic(l.Text) &&
                char.IsAsciiLetterUpper(l.Text[0]) && char.IsAsciiLetterLower(l.Text[^1]))
            .GroupBy(l => l.Text, StringComparer.Ordinal).Where(group => group.Count() >= 2)
            .SelectMany(group => group).ToHashSet();
        var labels = new List<(Strip Source, string? Verified)>();
        int attempts = 0, monoProbes = 0;
        foreach (var line in result.Lines)
        {
            token.ThrowIfCancellationRequested();
            if (line.Text.Length is < 4 or > 128 || line.Bounds.Width > 1100 || line.Bounds.Height is < 7 or > 27 ||
                !line.ExcludedGraphicBounds.IsEmpty || !line.RecognitionClipBounds.IsEmpty ||
                line.Words.Any(w => w.Footprint != null) || line.Text != string.Join(" ", line.Words.Select(w => w.Text)))
                continue;
            var choices = NativeVariants(line, reads, panel, raw).Distinct(StringComparer.Ordinal).Take(5).ToArray();
            bool mono = monoProbes < 3 && MayUseFixedPitch(line);
            if (choices.Length > 4 || choices.Length == 0 && !repeated.Contains(line) && !mono) continue;
            var box = Rectangle.Inflate(Rectangle.Ceiling(line.Bounds), 4, 4);
            if (!new Rectangle(Point.Empty, image.Size).Contains(box) ||
                result.ProtectedGraphics.Any(b => b.IntersectsWith(box)) ||
                result.Lines.Any(other => other != line && other.Bounds.IntersectsWith(box)) ||
                Crop(image, line, box) is not { } strip) continue;
            if (mono && strip.Ink.Distinct().Take(18).Count() is >= 9 and <= 17)
            {
                monoProbes++;
                if (ReadInlineFixedPitch(strip, token) is { } decoded)
                {
                    if (decoded.Text != line.Text)
                    {
                        line.Text = decoded.Text;
                        line.Bounds = decoded.Bounds;
                        line.Words.Clear();
                        line.Words.AddRange(decoded.Words);
                        result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
                    }
                    continue;
                }
            }
            if (choices.Length == 0)
            {
                if (!repeated.Contains(line)) continue;
                var prior = labels.FirstOrDefault(p => p.Source.Area.Size == strip.Area.Size &&
                    p.Source.Paper == strip.Paper && p.Source.Ink.AsSpan().SequenceEqual(strip.Ink));
                string? value = prior.Verified;
                if (prior.Source == null)
                {
                    if (labels.Count >= 4) continue;
                    value = ReadMergedEnding(strip, token);
                    labels.Add((strip, value));
                }
                if (value != null && value.StartsWith(line.Text[..^1], StringComparison.Ordinal))
                {
                    line.Text = line.Words[0].Text = value;
                    result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
                }
                continue;
            }
            if (++attempts > 6) continue;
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

    private static IEnumerable<string> NativeVariants(TextLineRegion line, string[] reads, string[] panel, string raw)
    {
        int start = 0;
        for (int i = 0; i < line.Words.Count; i++)
        {
            var word = line.Words[i];
            if (word.Text is "0" or "O" or "o")
            {
                // A standalone glyph has no neighboring digits to establish
                // a number. Let all three spellings compete on the image.
                foreach (char glyph in "0Oo")
                    if (glyph != word.Text[0])
                        yield return line.Text[..start] + glyph + line.Text[(start + 1)..];
            }
            else if (word.Text == "_" && i > 0 && i + 1 < line.Words.Count &&
                word.Bounds.Left - line.Words[i-1].Bounds.Right <= 2 &&
                line.Words[i+1].Bounds.Left - word.Bounds.Right <= 2)
            {
                yield return line.Text.Remove(start - 1, 1);
                yield return line.Text.Remove(start + 1, 1);
                yield return line.Text[..(start - 1)] + "_" + line.Text[(start + 2)..];
            }
            else if (word.Text.Length > 1 && word.Text.EndsWith('_'))
            {
                // The provider sometimes includes an underline in the word.
                // Require the complete alternate reading and full raster proof.
                string unmarked = line.Text.Remove(start + word.Text.Length - 1, 1);
                if (raw.Contains(unmarked, StringComparison.Ordinal)) yield return unmarked;
            }
            else if (word.Text.Length is >= 4 and <= 24 && word.Text.All(char.IsAsciiLetter))
            {
                // A full-panel read sometimes preserves a letter which was
                // lost in every isolated reread of that particular word.
                foreach (string alt in reads.Contains(word.Text, StringComparer.Ordinal) ? panel : reads)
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

    // Bold labels can fuse two small letters into one OCR token. Probe only
    // repeated single-word labels, require the unchanged stem to match, and
    // prune by its next letter before rendering the complete two-letter tail.
    private static string? ReadMergedEnding(Strip strip, CancellationToken token)
    {
        if (strip.W is < 24 or > 240 || strip.H is < 8 or > 24) return null;
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        using var canvas = new Bitmap(strip.W + 48, Cell);
        using var g = Graphics.FromImage(canvas);
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        string native = strip.Row.Text, stem = native[..^1];
        int remaining = 360;
        string? winner = null;
        foreach (int size in Enumerable.Range(10, 17).OrderBy(s => Math.Abs(s - strip.H * 1.1)).Take(6))
        foreach (string family in new[] { "Segoe UI", "Arial", "Calibri", "Tahoma" })
        {
            using var font = new Font(family, size, FontStyle.Bold, GraphicsUnit.Pixel);
            if (Math.Abs(g.MeasureString(native, font, 4096, format).Width - strip.W) > size) continue;
            foreach (var tone in Tones(strip, g.TextRenderingHint))
            {
                using var brush = new SolidBrush(Gray(tone.Pen));
                if (!Matches(stem, false)) continue;
                if (Matches(native, true)) return null;
                for (char first = 'a'; first <= 'z'; first++)
                {
                    string prefix = stem + first;
                    if (!Matches(prefix, false)) continue;
                    for (char last = 'a'; last <= 'z'; last++)
                    {
                        string text = prefix + last;
                        if (!Matches(text, true)) continue;
                        if (winner != null && text != winner) return null;
                        winner = text;
                    }
                }

                bool Matches(string text, bool complete)
                {
                    token.ThrowIfCancellationRequested();
                    if (--remaining < 0) return false;
                    g.Clear(Gray(strip.Paper));
                    g.DrawString(text, font, brush, Pad, Pad, format);
                    g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
                    var pixels = TextRecognition.ReadPixels(canvas);
                    var box = Bounds(pixels, canvas.Width, 0, canvas.Width, strip.Paper);
                    if (box.Height > strip.H || box.Width < 8 || box.Width > strip.W ||
                        complete && box.Size != strip.Area.Size) return false;
                    // Only the prefix can have an overlapping right bearing.
                    int width = complete ? strip.W : box.Width - 2;
                    for (int top = 0; top <= strip.H - box.Height; top++)
                    {
                        bool same = true;
                        for (int y = 0; y < box.Height && same; y++)
                        for (int x = 0; x < width; x++)
                            if (pixels[4 * ((box.Y + y) * canvas.Width + box.X + x) + 1] != strip.Ink[(top + y) * strip.W + x])
                            { same = false; break; }
                        if (same) return true;
                    }
                    return false;
                }
            }
        }
        return remaining < 0 ? null : winner;
    }

    private static (string Value, List<TextWordRegion>? Words)? VerifyNativeVariant(
        Strip strip, string[] choices, CancellationToken token)
    {
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
        using var standard = StringFormat.GenericDefault;
        using var canvas = new Bitmap(strip.W + 64, Cell);
        using var draw = Graphics.FromImage(canvas);
        bool binary = strip.Ink.All(v => v == strip.Pen || v == strip.Paper);
        draw.TextRenderingHint = binary ? TextRenderingHint.SingleBitPerPixelGridFit :
            strip.Ink.Distinct().Take(9).Count() > 8 ? TextRenderingHint.AntiAliasGridFit : TextRenderingHint.ClearTypeGridFit;
        (string Value, List<TextWordRegion>? Words)? winner = null;
        bool underline = Enumerable.Range(strip.H * 2 / 3, strip.H - strip.H * 2 / 3)
            .Any(y => !strip.Ink.AsSpan(y * strip.W, strip.W).Contains(strip.Paper));
        var style = underline ? FontStyle.Underline : FontStyle.Regular;
        var sizes = underline ? Enumerable.Range(20, 33).Select(s => s / 2f) : Enumerable.Range(10, 17).Select(s => (float)s);
        foreach (float size in sizes.OrderBy(s => Math.Abs(s - strip.H * (underline ? 1.05 : 1.14))).Take(underline ? 12 : 8))
        foreach (string family in new[] { "Segoe UI", "Arial", "Calibri", "Tahoma", "Verdana" })
        {
            token.ThrowIfCancellationRequested();
            using var font = new Font(family, size, style, GraphicsUnit.Pixel);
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
                        draw.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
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
