#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace SnipStudio.WinUI.Backend;

/// <summary>UTF-16 offset in one output line, plus an estimated region in the source image.</summary>
public sealed record OcrUncertainCharacter(int LineIndex, int Start, int Length, OcrBounds Bounds,
    string Reason, string? SuggestedWord = null, int WordStart = -1);

internal static class OcrUncertainty
{
    // Windows OCR supplies word rectangles, not calibrated character probabilities.
    // Compare only reads of the same ink. The output text is never mutated here.
    internal static IReadOnlyList<OcrUncertainCharacter> Find(IReadOnlyList<TextLineRegion> lines,
        TextRecognitionResult source)
    {
        if (!source.Available || !(Math.Abs(source.TextAngle ?? 0) <= 2))
            return Array.Empty<OcrUncertainCharacter>();
        var marks = new List<OcrUncertainCharacter>();
        var reads = source.ReviewReads.Where(r => Valid(r.Bounds) && r.Text.Length is > 0 and <= 128)
            .ToLookup(r => Band(r.Bounds));
        var hints = source.WeakReadings.Where(r => Valid(r.Bounds)).ToLookup(r => r.Text, StringComparer.Ordinal);
        int comparisons = 0;
        for (int index = 0; index < lines.Count; index++)
        {
            var line = lines[index];
            int offset = 0;
            foreach (var word in line.Words)
            {
                if (marks.Count >= 512) return marks.AsReadOnly();
                string text = word.Text;
                if (text.Length == 0) continue;
                offset = line.Text.IndexOf(text, offset, StringComparison.Ordinal);
                if (offset < 0) break; // stale word segmentation
                if (Valid(word.Bounds) && text.Length <= 128)
                {
                    var choices = new HashSet<string>(StringComparer.Ordinal);
                    HashSet<int>? weak = null;
                    foreach (var hint in hints[text])
                    {
                        if (++comparisons > 150000) break;
                        if (!SameInk(word.Bounds, hint.Bounds)) continue;
                        foreach (int pos in hint.Weak)
                            if ((uint)pos < text.Length) (weak ??= new()).Add(pos);
                    }
                    int band = Band(word.Bounds);
                    for (int b = band - 1; b <= band + 1 && comparisons < 150000; b++)
                    foreach (var read in reads[b])
                    {
                        if (++comparisons > 150000) break;
                        if (!SameInk(word.Bounds, read.Bounds)) continue;
                        if (read.Text != text) choices.Add(read.Text);
                        else if (read.Weak is { Length: > 0 and <= 128 })
                            foreach (int pos in read.Weak)
                                if ((uint)pos < text.Length) (weak ??= new()).Add(pos);
                    }
                    if (source.VerifiedWords.Contains((text, word.Bounds)))
                    {
                        choices.Clear();
                        weak = null;
                    }
                    source.BoundaryWarnings.TryGetValue((text, word.Bounds), out var boundaries);
                    Inspect(marks, index, offset, line, word, choices, weak, boundaries, source.IsCodeLayout,
                        source.DetectedGrid == null && !source.IsCodeLayout);
                }
                offset += text.Length;
            }
        }
        return marks.AsReadOnly();
    }

    private static int Band(RectangleF box) => (int)((box.Top + box.Height / 2) / 16);

    private static bool Valid(RectangleF box) => box.X >= 0 && box.Y >= 0 &&
        box.Width > 0 && box.Height > 0 && box.Right < 1000000 && box.Bottom < 1000000;

    internal static bool SameInk(RectangleF a, RectangleF b)
    {
        var common = RectangleF.Intersect(a, b);
        return common.Width >= .72f * Math.Max(a.Width, b.Width) &&
            common.Height >= .58f * Math.Max(a.Height, b.Height);
    }

    private static void Inspect(List<OcrUncertainCharacter> output, int index, int offset,
        TextLineRegion line, TextWordRegion word, HashSet<string> choices, HashSet<int>? weak, HashSet<int>? boundaries, bool fixedPitch, bool prose)
    {
        string value = word.Text;
        string? filename = line.AlternativeSpelling;
        bool hasAlternate = filename?.Length == line.Text.Length;
        if (!hasAlternate && choices.Count == 0 && weak == null && boundaries == null && !value.Contains('\uFFFD') &&
            !value.Contains('\u00F8') && !value.Contains('\u00D8')) return;
        // Prefix and suffix must isolate the same single letter. Offer it only
        // for ordinary prose and only when there is one unambiguous other read.
        string? suggestion = null;
        if (prose && !hasAlternate && choices.Count == 1 && value.Length >= 4 &&
            (offset == 0 || char.IsWhiteSpace(line.Text[offset - 1])) &&
            (offset + value.Length == line.Text.Length || char.IsWhiteSpace(line.Text[offset + value.Length])))
        {
            string other = choices.First();
            int at = value.AsSpan().CommonPrefixLength(other);
            if (other.Length == value.Length && at > 0 && at < value.Length - 1 &&
                other.AsSpan(at + 1).SequenceEqual(value.AsSpan(at + 1)) &&
                char.IsAsciiLetter(other[0]) && other.Skip(1).All(char.IsAsciiLetterLower) &&
                (char.IsAsciiLetterLower(value[at]) || value[at] == '\uFFFD'))
                suggestion = other;
        }
        // A word's measured width is authoritative. Approximate the interior
        // advances only for the display tint, never for selection or deletion.
        double total = value.Sum(Width), x = word.Bounds.Left;
        for (int i = 0; i < value.Length && output.Count < 512; i++)
        {
            char c = value[i];
            double width = word.Bounds.Width * Width(c) / total;
            string? reason = c == '\uFFFD' ? "Unrecognized character" :
                hasAlternate && filename![offset + i] != c ? "Ambiguous filename" :
                boundaries?.Contains(i) == true ? "Source image differs near this character" :
                weak?.Contains(i) == true ? "Weak character reading" :
                (c is '\u00F8' or '\u00D8') && value.Any(char.IsAsciiDigit) ? "Possible slashed zero" :
                choices.Any(other => Disagrees(value, other, i)) ? "OCR readings differ" : null;
            if (reason != null && !char.IsSurrogate(c) && !char.IsWhiteSpace(c))
                output.Add(new(index, offset + i, 1, new(x, word.Bounds.Top, width, word.Bounds.Height),
                    reason, suggestion != null && suggestion[i] != c ? suggestion : null, offset));
            x += width;
        }

        double Width(char c) => fixedPitch ? 1 : c switch
        {
            'i' or 'j' or 'l' or 'I' or '.' or ',' or ':' or ';' or '!' or '|' => .48,
            'm' or 'w' or 'M' or 'W' or '@' => 1.55,
            _ => 1
        };
    }

    internal static bool Disagrees(string value, string other, int i)
    {
        if (value.Length == other.Length)
        {
            if (value[i] == other[i]) return false;
            int differences = 0;
            for (int j = 0; j < value.Length; j++)
                if (value[j] != other[j] && ++differences > (value.Length >= 6 ? 2 : 1)) return false;
            return true;
        }
        if (Math.Abs(value.Length - other.Length) != 1) return false;
        int start = value.AsSpan().CommonPrefixLength(other);
        int suffix = Math.Min(value.Length, other.Length) - start;
        // If a character is missing there is no glyph to color. Mark its
        // neighbor as a review cue without inserting a placeholder into Copy.
        return i == Math.Min(start, value.Length - 1) &&
            value.AsSpan(value.Length - suffix).SequenceEqual(other.AsSpan(other.Length - suffix));
    }
}
