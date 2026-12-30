#nullable enable
using System;
using System.Drawing;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // This pass may explain the source pixels differently, but must not
    // change the recognized text, selection geometry or clipboard offsets.
    internal static void CheckFinalBoundaries(TextRecognitionResult result, Bitmap image, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ReviewSplitCaption(result, image, token, warnOnly: true);
        ReviewProseRuns(result, image, token, warnOnly: true);
        ReviewInlineTimes(result, image, token, warnOnly: true);
        RecoverShortCells(result, image, token, warnOnly: true);
    }

    private static void Flag(TextWordRegion word, TextRecognitionResult result, int position)
    {
        if ((uint)position >= word.Text.Length || result.BoundaryWarnings.Count >= 512) return;
        var key = (word.Text, word.Bounds);
        if (!result.BoundaryWarnings.TryGetValue(key, out var positions))
            result.BoundaryWarnings.Add(key, positions = new());
        positions.Add(position);
    }

    // Match the unchanged ends so a missing separator doesn't make every
    // subsequent character yellow. Only flag a localized discrepancy.
    private static void FlagDifference(TextRecognitionResult result, TextLineRegion line, string verified)
    {
        string text = line.Text;
        int start = text.AsSpan().CommonPrefixLength(verified);
        int end = text.Length, otherEnd = verified.Length;
        while (end > start && otherEnd > start && text[end - 1] == verified[otherEnd - 1])
        {
            end--;
            otherEnd--;
        }
        if (end - start > 3 || otherEnd - start > 3) return;
        if (start == end)
        {
            // No original glyph for a missing character. Use the next visible
            // one, or the preceding character for an omission at line end.
            if (start == text.Length || text[start] == ' ') start--;
            end = start + 1;
        }
        else if (end == start + 1 && text[start] == ' ')
        {
            start--;
            end++;
        }
        int offset = 0;
        foreach (var word in line.Words)
        {
            for (int i = Math.Max(start, offset); i < Math.Min(end, offset + word.Text.Length); i++)
                Flag(word, result, i - offset);
            offset += word.Text.Length + 1;
        }
    }
}
