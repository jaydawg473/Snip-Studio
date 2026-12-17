#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using NativeLine = SnipStudio.TextLineRegion;
using NativeResult = SnipStudio.TextRecognitionResult;

namespace SnipStudio.WinUI.Backend;

internal static partial class OfflineOcrEngine
{
    private sealed record Recheck(NativeLine Original, Row Other, Rectangle Area);

    // The two readers can split a label into different numbers of tokens.
    // Compare the whole aligned span and keep the stronger evidence rule
    // for identifiers. No replacement based on a dictionary or regex.
    private static IEnumerable<Recheck> FindSpanDifferences(NativeResult primary,
        List<Row> independent, Size size, CancellationToken token)
    {
        var frame = new Rectangle(Point.Empty, size);
        foreach (var line in primary.Lines)
        {
            token.ThrowIfCancellationRequested();
            if (line.Words.Count is 0 or > 60 || line.Text.Length is < 3 or > 180 ||
                !line.RecognitionClipBounds.IsEmpty || !line.ExcludedGraphicBounds.IsEmpty ||
                primary.ProtectedGraphics.Any(g => g.IntersectsWith(line.Bounds))) continue;
            foreach (var row in independent)
            {
                var box = row.Bounds.ToRectangle();
                if (row.Text == line.Text || row.Agreement < 2 || row.Confidence < .97 ||
                    Math.Abs(box.Left - line.Bounds.Left) > 4 || Math.Abs(box.Right - line.Bounds.Right) > 4 ||
                    Math.Abs(box.Top - line.Bounds.Top) > 4 || Math.Abs(box.Bottom - line.Bounds.Bottom) > 4 ||
                    !CanRecheckSpan(line.Text, row.Text)) continue;
                var area = Rectangle.Round(box);
                if (frame.Contains(area)) yield return new(line, row, area);
                break;
            }
        }
    }

    internal static bool CanRecheckSpan(string original, string proposed)
    {
        if (original == proposed || proposed.Length is < 3 or > 180 ||
            !proposed.Any(char.IsLetter) || proposed.Any(char.IsControl)) return false;
        string a = original.Replace(" ", ""), b = proposed.Replace(" ", "");
        if (a.Length != b.Length || a.Length == 0) return false;
        // Several readers can all lose a small space between prose and a
        // reference number. Do not fuse whole alphanumeric tokens into an
        // identifier. Still allow corrections adjacent to filename dots,
        // hyphens, and other separators or within a fragmented lowercase word.
        int source = 0;
        foreach (string word in proposed.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            bool containsDigits = word.Any(char.IsDigit);
            for (int i = 0; i < word.Length; i++)
            {
                if (i > 0 && original[source] == ' ' &&
                    char.IsLetterOrDigit(word[i - 1]) && char.IsLetterOrDigit(word[i]) &&
                    (containsDigits || char.IsUpper(word[i]))) return false;
                // a and b have equal non-space lengths, so a character remains.
                while (original[source] == ' ') source++;
                source++;
            }
        }
        if (a == b) return true;
        int changed = 0;
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] == b[i]) continue;
            if (++changed > 2 || char.IsDigit(a[i])) return false;
            // Preserve every existing digit. A letter in an otherwise numeric
            // run may be retried, but must be corroborated at two more scales.
            if (char.IsAsciiDigit(b[i]) &&
                ((i > 0 && char.IsAsciiDigit(a[i - 1])) || (i + 1 < a.Length && char.IsAsciiDigit(a[i + 1]))) &&
                (a[i], b[i]) is ('S', '5') or ('B', '8') or ('I' or 'l', '1') or ('O' or 'o', '0')) continue;
            if (a[i] is 'I' or 'l' && b[i] is 'I' or 'l') continue;
            return false;
        }
        return true;
    }

    private static int ReconcileSpans(List<Recheck> disagreements, List<Row> retries)
    {
        int changed = 0;
        foreach (var (line, other, region) in disagreements)
        {
            if (!CanRecheckSpan(line.Text, other.Text)) continue;
            var views = retries.Where(r => Covers(r.Bounds.ToRectangle(), region) &&
                Covers(region, r.Bounds.ToRectangle())).ToArray();
            if (views.Length < 2 || views.Any(v => v.Text != other.Text)) continue;
            var candidate = CreateLine(other, region);
            if (candidate == null || !candidate.Words.All(w => views.All(v => v.Words.Any(read =>
                read.Text == w.Text && Covers(read.Bounds.ToRectangle(), w.Bounds))))) continue;
            line.Text = candidate.Text;
            line.Bounds = candidate.Bounds;
            line.Words.Clear();
            line.Words.AddRange(candidate.Words);
            changed++;
        }
        return changed;
    }
}
