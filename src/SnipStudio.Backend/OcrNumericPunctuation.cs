#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Line = global::SnipStudio.TextLineRegion;
using Result = global::SnipStudio.TextRecognitionResult;
using Word = global::SnipStudio.TextWordRegion;

namespace SnipStudio.WinUI.Backend;

/// <summary>Verify numeric token boundaries against visible spaces. No character
/// other than a space can be inserted, removed or substituted.</summary>
internal static class OcrNumericPunctuation
{
    private static readonly Regex Counts = new(@"(?:^| )(?<pair>\+[0-9]{1,6}(?<minus>[-−])[0-9]{1,6})\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Money = new(@"(?:^| )(?<amount>[$£€] ?[0-9]{1,3}(?: ?, ?[0-9]{3}){1,3}\.[0-9]{2})\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Surcharge = new(@"(?:^| )[0-9]+[.,][0-9]{2} [A-Z]{3} (?<term>\+[a-zA-Z]{2,24})(?: |\z)",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static int Recover(Result primary, Bitmap snapshot, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!primary.Available || primary.Lines.Count > 512 || Math.Abs(primary.TextAngle ?? 0) > 2) return 0;
        var planned = new List<(Line Line, string Text, Word? Word, string Replacement)>();
        int budget = 48;
        foreach (var line in primary.Lines)
        {
            token.ThrowIfCancellationRequested();
            if (line.Text is not { Length: >= 4 and <= 512 } text || line.Words.Count is < 1 or > 128 ||
                !line.ExcludedGraphicBounds.IsEmpty || !line.RecognitionClipBounds.IsEmpty) continue;
            bool counts = text.Contains('+');
            if (counts && Surcharge.Match(text) is { Success: true } fee)
            {
                Group term = fee.Groups["term"];
                if (--budget < 0) break;
                var hits = line.Words.Where(w => w.Text == term.Value).Take(2).ToArray();
                if (hits.Length != 1 || text.IndexOf(term.Value, StringComparison.Ordinal) != term.Index ||
                    text.LastIndexOf(term.Value, StringComparison.Ordinal) != term.Index) continue;
                var word = hits[0];
                if (CheckBox(word.Bounds, 0, term.Length))
                    planned.Add((line, text.Insert(term.Index + 1, " "), word, word.Text.Insert(1, " ")));
                continue;
            }
            if (!char.IsAsciiDigit(text[^1])) continue;
            if (!counts && text.IndexOfAny(['$', '£', '€']) < 0) continue;
            Match match = (counts ? Counts : Money).Match(text);
            if (!match.Success) continue;
            Group value = match.Groups[counts ? "pair" : "amount"];
            if (!counts && !value.Value.Contains(' ')) continue;
            if (--budget < 0) break;
            var words = new List<Word>();
            int cursor = text.Length;
            for (int i = line.Words.Count - 1; i >= 0 && cursor > value.Index; i--)
            {
                var word = line.Words[i];
                if (string.IsNullOrWhiteSpace(word.Text) || !text.AsSpan(0, cursor).EndsWith(word.Text, StringComparison.Ordinal)) break;
                cursor -= word.Text.Length;
                words.Add(word);
                while (cursor > value.Index && text[cursor - 1] == ' ') cursor--;
            }
            if (cursor != value.Index || words.Count == 0) continue;
            RectangleF bounds = words.Select(w => w.Bounds).Aggregate(RectangleF.Union);
            int minus = counts ? match.Groups["minus"].Index : -1;
            if (!CheckBox(bounds, minus - value.Index, value.Length)) continue;

            // Word boxes are also used for editing and hit testing. Preserve
            // them, changing internal whitespace only when a box spans the gap.
            if (counts)
            {
                cursor = text.Length;
                Word? merged = null;
                string replacement = "";
                foreach (var word in words)
                {
                    cursor -= word.Text.Length;
                    if (cursor < minus && cursor + word.Text.Length > minus)
                    {
                        merged = word;
                        replacement = word.Text.Insert(minus - cursor, " ");
                        break;
                    }
                }
                planned.Add((line, text.Insert(minus, " "), merged, replacement));
            }
            else
            {
                if (words.Count(w => w.Text.Contains(' ')) > 1) continue;
                var merged = words.FirstOrDefault(w => w.Text.Contains(' '));
                planned.Add((line, text[..value.Index] + value.Value.Replace(" ", ""), merged,
                    merged?.Text.Replace(" ", "") ?? ""));
            }
        }
        token.ThrowIfCancellationRequested();
        if (planned.Count > 0)
        {
            foreach (var change in planned)
            {
                change.Line.Text = change.Text;
                if (change.Word != null) change.Word.Text = change.Replacement;
            }
            primary.Text = string.Join(Environment.NewLine, primary.Lines.Select(l => l.Text));
            primary.RecoveryPasses++;
        }
        return planned.Count;

        bool CheckBox(RectangleF bounds, int minus, int length) =>
            bounds.Width is >= 12 and <= 360 && bounds.Height is >= 6 and <= 48 &&
            bounds.Left >= 1 && bounds.Top >= 1 && bounds.Right < snapshot.Width && bounds.Bottom < snapshot.Height &&
            !primary.ProtectedGraphics.Any(g => g.IntersectsWith(bounds)) &&
            SupportsSpacing(snapshot, Rectangle.FromLTRB((int)Math.Floor(bounds.Left), (int)Math.Floor(bounds.Top),
                (int)Math.Ceiling(bounds.Right), (int)Math.Ceiling(bounds.Bottom)), minus, length);
    }

    private static bool SupportsSpacing(Bitmap source, Rectangle box, int minus, int length)
    {
        // Sample both sides of the token. Reject nonuniform paper, clipped
        // backgrounds, and low-contrast evidence instead of guessing a gap.
        int paper = source.GetPixel(box.Left, box.Top - 1).G;
        int top = box.Height, bottom = -1;
        int[] low = new int[box.Width], high = new int[box.Width];
        Array.Fill(low, box.Height);
        Array.Fill(high, -1);
        for (int x = 0; x < box.Width; x++)
        {
            int column = x + box.Left;
            if (Math.Abs(source.GetPixel(column, box.Bottom).G - paper) > 36) return false;
            for (int y = 0; y < box.Height; y++)
            {
                var color = source.GetPixel(column, y + box.Top);
                if (color.A < 220) return false;
                if (Math.Abs(color.G - paper) < 42) continue;
                low[x] = Math.Min(low[x], y);
                high[x] = y;
                top = Math.Min(top, y);
                bottom = Math.Max(bottom, y);
            }
        }
        int height = bottom - top + 1;
        if (height < 6) return false;
        int left = Array.FindIndex(high, y => y >= 0), right = Array.FindLastIndex(high, y => y >= 0);
        int occupied = 0, previous = left, longest = 0;
        for (int x = left; x <= right; x++)
        {
            if (high[x] < 0) continue;
            occupied++;
            int gap = x - previous - 1;
            previous = x;
            longest = Math.Max(longest, gap);
            if (minus == 0 && gap > 0)
            {
                // A surcharge label requires a separate plus: a compact
                // horizontal stroke with a taller center and clear whitespace.
                int width = x - gap - left;
                if (width < 4 || width > height * 1.2 || gap < Math.Max(3, height * .25) ||
                    gap > height || right - x < height * .5) return false;
                int mid = left + width / 2;
                int outer = Math.Max(high[left] - low[left], high[left + width - 1] - low[left + width - 1]);
                return outer <= height * .28 && Enumerable.Range(mid - 1, 3).Any(c => high[c] - low[c] >= height * .37);
            }
            if (minus < 0 || gap < Math.Max(3, height * .28) || gap > height ||
                Math.Abs((x - gap * .5 - left) / (right - left + 1) - (double)minus / length) > .12) continue;
            // A compact horizontal dash must immediately follow the space.
            int end = x;
            while (end <= right && high[end] >= 0 && low[end] >= top + height * .2 &&
                high[end] <= top + height * .8 && high[end] - low[end] <= height * .24) end++;
            if (end - x >= Math.Max(2, height * .24) && end - x < height && right - end >= height * .22) return true;
        }
        return minus < 0 && occupied >= length * 2 && longest <= height * .26;
    }
}
