#nullable enable
using System;
using System.Drawing;
using System.Drawing.Text;
using System.Globalization;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // RichEdit may distribute rounding across a line. Verify the complete
    // word including margins, where this does not shift later words.
    internal static void RecoverNativeStops(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        if (!result.Available || result.IsCodeLayout || result.DetectedGrid != null ||
            result.Lines.Count > 160 || !(Math.Abs(result.TextAngle ?? 0) <= .25)) return;
        int budget = 12, clockBudget = 12, splitBudget = 8;
        var readings = result.RecoveryRawText is { Length: > 0 and <= 32768 } raw
            ? raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal)
            : null;
        foreach (var line in result.Lines)
        {
            token.ThrowIfCancellationRequested();
            if (line.Words.Count is < 2 or > 64 || !line.ExcludedGraphicBounds.IsEmpty ||
                !line.RecognitionClipBounds.IsEmpty || !string.IsNullOrEmpty(line.AlternativeSpelling) ||
                line.Words.Any(w => w.Footprint != null || string.IsNullOrEmpty(w.Text)) ||
                line.Text != string.Join(" ", line.Words.Select(w => w.Text))) continue;
            if (clockBudget > 0 && TryRestoreClockSeparator(source, line, result, token, ref clockBudget))
            {
                result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
                continue;
            }
            for (int i = 0; i < line.Words.Count; i++)
            {
                if (readings != null && splitBudget > 0 &&
                    TryJoinedRead(source, result, line, i, readings, ref splitBudget, token))
                {
                    line.Text = string.Join(" ", line.Words.Select(w => w.Text));
                    result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
                    continue;
                }
                var word = line.Words[i];
                var text = word.Text;
                if (text.Length is < 3 or > 32 || word.Bounds.Width is < 9 or > 360 ||
                    word.Bounds.Height is < 6 or > 26 || !line.Bounds.Contains(word.Bounds)) continue;
                int dash = text.IndexOf('-');
                string candidate;
                if (dash > 0 && dash + 1 < text.Length && char.IsAsciiDigit(text[dash-1]) &&
                    char.IsAsciiDigit(text[dash+1]) && text.LastIndexOf('-') == dash)
                    candidate = text[..dash] + "." + text[(dash+1)..];
                else if (i + 1 < line.Words.Count && char.IsAsciiLetterUpper(line.Words[i+1].Text[0]) &&
                    text.All(char.IsAsciiLetterLower))
                    candidate = text + ".";
                else continue;

                var box = Rectangle.FromLTRB((int)Math.Floor(word.Bounds.Left) - 2,
                    (int)Math.Floor(word.Bounds.Top) - 2, (int)Math.Ceiling(word.Bounds.Right) + 2,
                    (int)Math.Ceiling(word.Bounds.Bottom) + 2);
                if (!new Rectangle(Point.Empty, source.Size).Contains(box) ||
                    line.Words.Any(w => w != word && w.Bounds.IntersectsWith(box)) ||
                    result.ProtectedGraphics.Any(r => r.IntersectsWith(box)) ||
                    result.Lines.Any(l => l != line && l.Bounds.IntersectsWith(box)) ||
                    Crop(source, line, box) is not { } strip) continue;
                if (--budget < 0) return;
                if (!MatchesStop(source, strip, box, text, candidate, token)) continue;
                word.Text = candidate;
                line.Text = string.Join(" ", line.Words.Select(w => w.Text));
                result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            }
        }
    }

    // A second read can recover time digits or join a split alphanumeric
    // identifier. It supplies proposals only. Verify the entire token, never
    // fill the gap solely because a clock occurs elsewhere in the image.
    private static bool TryJoinedRead(Bitmap source, TextRecognitionResult result, TextLineRegion line, int i,
        System.Collections.Generic.HashSet<string> reads, ref int budget, CancellationToken token)
    {
        var words = line.Words;
        if (i + 1 >= words.Count) return false;
        var first = words[i];
        var second = words[i + 1];
        int count = 2;
        string[] candidates;
        int right;
        bool time = first.Text.Length <= 2 && first.Text.All(char.IsAsciiDigit);
        if (time)
        {
            count = first.Text.Length == 1 && second.Text.Length == 1 && char.IsAsciiDigit(second.Text[0]) ? 2 : 1;
            if (i + count >= words.Count || words[i + count].Text.TrimEnd('.', ',') is not ("AM" or "PM")) return false;
            string hour = count == 1 ? first.Text : first.Text + second.Text;
            var end = words[i + count - 1].Bounds;
            right = (int)Math.Floor(words[i + count].Bounds.Left) - 1;
            if (right - end.Right < end.Height || right - end.Right > 4 * end.Height) return false;
            candidates = reads.Where(s => s.StartsWith(hour + ":", StringComparison.Ordinal) &&
                TimeOnly.TryParseExact(s, ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                .Take(5).ToArray();
        }
        else
        {
            if (first.Text.Length is < 2 or > 8 || first.Text[^1] is not ('l' or 'I') ||
                !first.Text[..^1].All(char.IsAsciiLetterUpper) || !char.IsAsciiDigit(second.Text[0]) ||
                second.Bounds.Left - first.Bounds.Right > first.Bounds.Height * .5f) return false;
            string id = first.Text[..^1] + "1" + second.Text;
            if (!reads.Contains(id) && !(id.EndsWith('.') && reads.Contains(id[..^1] + "_"))) return false;
            right = (int)Math.Ceiling(second.Bounds.Right) + 2;
            candidates = [id];
        }
        if (candidates.Length is < 1 or > 4) return false;
        var box = Rectangle.FromLTRB((int)Math.Floor(first.Bounds.Left) - 2, (int)Math.Floor(first.Bounds.Top) - 2,
            right, (int)Math.Ceiling(first.Bounds.Bottom) + 2);
        if (box.Width is < 10 or > 240 || box.Height is < 9 or > 34 ||
            !new Rectangle(Point.Empty, source.Size).Contains(box) ||
            words.Any(w => w != first && (count == 1 || w != second) && w.Bounds.IntersectsWith(box)) ||
            result.ProtectedGraphics.Any(r => r.IntersectsWith(box)) ||
            result.Lines.Any(l => l != line && l.Bounds.IntersectsWith(box)) ||
            Crop(source, line, box) is not { } strip || !line.Bounds.Contains(strip.Area)) return false;
        budget--;
        using var canvas = new Bitmap(strip.W + 64, Cell);
        using var graphics = Graphics.FromImage(canvas);
        string? match = null;
        foreach (var family in new[] { "Segoe UI", "Arial", "Tahoma", "Calibri", "Georgia", "Verdana" })
        foreach (int pt in Enumerable.Range(8, 10))
        {
            token.ThrowIfCancellationRequested();
            using var font = new Font(family, pt, GraphicsUnit.Point);
            if (font.Name != family) continue;
            foreach (var value in candidates)
            {
                if (!VerifyNativeInk(source, strip, value, font, canvas, graphics, box))
                {
                    // RichEdit sometimes adds one rounding pixel between
                    // the hour digits. Require both halves in the same face.
                    if (!time || count != 2 || Math.Abs(CellWidth(graphics, value, font) - strip.W) > 3) continue;
                    int cut = (int)Math.Round((first.Bounds.Right + second.Bounds.Left) / 2);
                    var left = Rectangle.FromLTRB(box.Left, box.Top, cut, box.Bottom);
                    var rest = Rectangle.FromLTRB(cut, box.Top, box.Right, box.Bottom);
                    if (left.Width < 4 || rest.Width < 4 ||
                        Crop(source, line, left) is not { } head || Crop(source, line, rest) is not { } tail ||
                        !VerifyNativeInk(source, head, value[..1], font, canvas, graphics, left) ||
                        !VerifyNativeInk(source, tail, value[1..], font, canvas, graphics, rest)) continue;
                }
                if (match != null && match != value) return false;
                match = value;
            }
        }
        if (match == null) return false;
        first.Text = match;
        first.Bounds = strip.Area;
        if (count == 2) words.RemoveAt(i + 1);
        return true;
    }

    // A compact timestamp can follow a name with no punctuation, a period
    // or a comma. Time syntax only selects a probe. Require an exact match
    // across all glyphs, both margins and all color channels before editing.
    private static bool TryRestoreClockSeparator(Bitmap source, TextLineRegion line, TextRecognitionResult result,
        CancellationToken token, ref int budget)
    {
        if (line.Words.Count > 6 || line.Bounds.Width > 520 || line.Bounds.Height is < 7 or > 26) return false;
        int clock = line.Words.FindIndex(w => w.Text.Contains(':'));
        if (clock < 1 || !TimeOnly.TryParseExact(string.Join(" ", line.Words.Skip(clock).Select(w => w.Text)),
            ["h:mm tt", "hh:mm tt", "H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            return false;
        var name = line.Words[clock - 1];
        string stem = name.Text.EndsWith('.') ? name.Text[..^1] : name.Text;
        if (stem.Length < 2 || !stem.All(char.IsLetter)) return false;
        var box = Rectangle.Inflate(Rectangle.Round(line.Bounds), 3, 3);
        if (!new Rectangle(Point.Empty, source.Size).Contains(box) ||
            result.ProtectedGraphics.Any(r => r.IntersectsWith(box)) ||
            result.Lines.Any(l => l != line && l.Bounds.IntersectsWith(box)) ||
            Crop(source, line, box) is not { } strip) return false;
        budget--;
        string candidate = string.Join(" ", line.Words.Select(w => w == name ? stem + "," : w.Text));
        var bytes = TextRecognition.ReadPixels(source, strip.Area);
        // ClearType can push edges beyond the pen's true channel value.
        var colors = Enumerable.Range(0, strip.Ink.Length).Where(i => Math.Abs(strip.Ink[i] - strip.Pen) <= 2)
            .GroupBy(i => BitConverter.ToInt32(bytes, 4*i)).OrderByDescending(g => g.Count())
            .Take(2).Select(group => Color.FromArgb(group.Key)).ToArray();
        using var canvas = new Bitmap(strip.W + 64, Cell);
        using var graphics = Graphics.FromImage(canvas);
        graphics.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        using var format = StringFormat.GenericDefault;
        foreach (var family in new[] { "Segoe UI", "Tahoma", "Arial", "Calibri" })
        foreach (var style in new[] { FontStyle.Bold, FontStyle.Regular })
        foreach (int pt in Enumerable.Range(8, 9))
        {
            token.ThrowIfCancellationRequested();
            using var font = new Font(family, pt, style, GraphicsUnit.Point);
            if (font.Name != family || Math.Abs(graphics.MeasureString(candidate, font).Width - strip.W) > 12) continue;
            foreach (var color in colors)
            {
                if (VerifyNativeInk(source, strip, line.Text, font, canvas, graphics, box, color, format: format)) return false;
                if (!VerifyNativeInk(source, strip, candidate, font, canvas, graphics, box, color, format: format)) continue;
                name.Text = stem + ",";
                line.Text = candidate;
                return true;
            }
        }
        return false;
    }

    private static bool MatchesStop(Bitmap image, Strip strip, Rectangle box, string original, string candidate,
        CancellationToken token)
    {
        using var canvas = new Bitmap(strip.W + 64, Cell);
        using var graphics = Graphics.FromImage(canvas);
        bool verified = false;
        foreach (var family in new[] { "Segoe UI", "Arial", "Tahoma", "Calibri", "Georgia", "Verdana" })
        foreach (int pt in Enumerable.Range(8, 10))
        {
            token.ThrowIfCancellationRequested();
            using var font = new Font(family, pt, GraphicsUnit.Point);
            if (font.Name != family) continue;
            if (VerifyNativeInk(image, strip, original, font, canvas, graphics, box)) return false;
            if (VerifyNativeInk(image, strip, candidate, font, canvas, graphics, box)) verified = true;
        }
        return verified;
    }
}
