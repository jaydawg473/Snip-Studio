#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using NativeLine = SnipStudio.TextLineRegion;
using NativeResult = SnipStudio.TextRecognitionResult;
using NativeWord = SnipStudio.TextWordRegion;

namespace SnipStudio.WinUI.Backend;

internal static partial class OfflineOcrEngine
{
    private readonly record struct Disagreement(NativeLine Line, NativeWord Word, int Offset, string Alternative);

    internal static RectangleF[] FindDisagreements(NativeResult primary, IReadOnlyList<Row> independent,
        CancellationToken token) =>
        CompareWords(primary, independent, token).Select(change => change.Word.Bounds).Distinct().ToArray();

    // An independent model identifies a possible error. Require two new
    // Windows reads of the same ink to confirm the entire proposed word.
    // Never assemble a word from independently voted letters.
    internal static int ReconcileWords(NativeResult primary, IReadOnlyList<Row> independent,
        IReadOnlyList<Row> retries, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (retries.Count < 2) return 0;
        var witnesses = ConsensusReads(retries, token);
        if (witnesses.Count < 2) return 0;
        var edits = new List<Disagreement>();
        foreach (var change in CompareWords(primary, independent, token))
        {
            string? match = UnanimousRead(change.Word.Bounds, witnesses, out int votes);
            if (votes >= 2 && match == change.Alternative) edits.Add(change);
        }

        token.ThrowIfCancellationRequested();
        // Edits are collected in source order. Work backwards so an inserted
        // or dropped character cannot shift another word's original offset.
        for (int i = edits.Count - 1; i >= 0; i--)
        {
            var (line, word, offset, replacement) = edits[i];
            line.Text = line.Text.Remove(offset, word.Text.Length).Insert(offset, replacement);
            word.Text = replacement;
        }
        if (edits.Count != 0)
            primary.Text = string.Join(Environment.NewLine, primary.Lines.Select(line => line.Text));
        return edits.Count;
    }

    private static IEnumerable<Disagreement> CompareWords(NativeResult primary, IReadOnlyList<Row> independent,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!primary.Available || primary.DetectedGrid != null || primary.Lines.Count > 1024 ||
            !(Math.Abs(primary.TextAngle ?? 0) <= 2)) yield break;
        var reads = ConsensusReads(independent, token);
        if (reads.Count == 0) yield break;
        foreach (var line in primary.Lines)
        {
            token.ThrowIfCancellationRequested();
            if (line.Words.Count is < 1 or > 128 || line.Text.Length > 1024 ||
                !line.RecognitionClipBounds.IsEmpty || !line.ExcludedGraphicBounds.IsEmpty ||
                primary.ProtectedGraphics.Any(line.Bounds.IntersectsWith)) continue;

            // Map by ordinal position, including repeated words and uneven
            // spaces. A stale mapping must not change the wrong occurrence.
            int offset = 0;
            var changes = new List<Disagreement>();
            foreach (var word in line.Words)
            {
                while (offset < line.Text.Length && char.IsWhiteSpace(line.Text[offset])) offset++;
                if (string.IsNullOrWhiteSpace(word.Text) || !Valid(word.Bounds, line.Bounds) ||
                    !line.Text.AsSpan(offset).StartsWith(word.Text, StringComparison.Ordinal))
                {
                    changes.Clear();
                    break;
                }
                if (word.Text.Length is >= 4 and <= 64 &&
                    UnanimousRead(word.Bounds, reads, out _) is string alternative &&
                    IsSupportedWordEdit(word.Text, alternative))
                    changes.Add(new(line, word, offset, alternative));
                offset += word.Text.Length;
            }
            if (OnlySpaces(line.Text.AsSpan(offset)))
                foreach (var change in changes) yield return change;
        }
    }

    private static List<Row> ConsensusReads(IReadOnlyList<Row> rows, CancellationToken token)
    {
        var result = new List<Row>();
        if (rows.Count > 1024) return result;
        var seen = new HashSet<Row>(ReferenceEqualityComparer.Instance);
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            if (row?.Bounds is null || !seen.Add(row) || row.Words is not { Length: > 0 and <= 128 } ||
                row.Confidence is not (>= .95 and <= 1) || row.Agreement < 1 ||
                string.IsNullOrWhiteSpace(row.Text) || row.Text.Length > 512 || row.Text.Any(char.IsControl) ||
                row.Bounds.X < 0 || row.Bounds.Y < 0 || CreateLine(row, row.Bounds.ToRectangle()) == null) continue;
            result.Add(row);
        }
        return result;
    }

    private static string? UnanimousRead(RectangleF target, List<Row> rows, out int votes)
    {
        string? match = null;
        votes = 0;
        foreach (Row row in rows)
        {
            if (!target.IntersectsWith(row.Bounds.ToRectangle())) continue;
            bool counted = false;
            foreach (Word candidate in row.Words)
            {
                RectangleF box = candidate.Bounds.ToRectangle();
                RectangleF overlap = RectangleF.Intersect(target, box);
                if (overlap.Width < Math.Max(box.Width, target.Width) * .70f ||
                    overlap.Height < Math.Max(box.Height, target.Height) * .60f) continue;
                if (counted || (match != null && candidate.Text != match)) return null;
                match = candidate.Text;
                counted = true;
                votes++;
            }
        }
        return match;
    }

    // Restrict edits to one letter in a plain word. Keep mixed-case IDs,
    // quantities, paths, leading zeros and punctuation for their own checks.
    private static bool IsSupportedWordEdit(string original, string replacement)
    {
        if (original == replacement || replacement.Length < 4 ||
            Math.Abs(original.Length - replacement.Length) > 1) return false;
        static bool Prose(string text) =>
            char.IsAsciiLetter(text[0]) && text.Skip(1).All(char.IsAsciiLetterLower);
        if (!Prose(original) || !Prose(replacement)) return false;
        int first = original.AsSpan().CommonPrefixLength(replacement);
        int suffix = Math.Max(original.Length, replacement.Length) - first - 1;
        return original.AsSpan(original.Length - suffix).SequenceEqual(replacement.AsSpan(replacement.Length - suffix));
    }
}
