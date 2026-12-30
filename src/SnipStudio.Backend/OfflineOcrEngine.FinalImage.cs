#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace SnipStudio.WinUI.Backend;

internal static partial class OfflineOcrEngine
{
    // Always compare the *finished* word layout. Retrying recognition earlier
    // cannot detect a region removed by a later layout or spelling pass.
    internal static async Task CheckFinalImageAsync(TextRecognitionResult result, Bitmap image, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!result.Available || result.Lines.Count > 2048 || !(Math.Abs(result.TextAngle ?? 0) <= 2) ||
            image.Width < 8 || image.Height < 6 || (long)image.Width * image.Height > 16_777_216) return;

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            FindMissingText(result, image, budget.Token);
            var read = await TextRecognition.ReadForReviewAsync(image, budget.Token).ConfigureAwait(false);
            if (read != null && Math.Abs(read.TextAngle ?? 0) <= 2)
                CompareFinalWords(result, image, read, budget.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            result.Message += " Image comparison reached its time limit.";
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or ExternalException)
        {
            result.Message += " Image comparison was incomplete.";
        }
        token.ThrowIfCancellationRequested();
    }

    internal static void FindMissingText(TextRecognitionResult result, Bitmap image, CancellationToken token)
    {
        byte[] gray = Luminance(image, token);
        Rectangle[] runs = DetectTextRegions(image.Size, gray, token);
        var known = result.Lines.SelectMany(line => line.Words.Select(w => w.Bounds)
            .DefaultIfEmpty(line.Bounds)).ToArray();
        if (known.Length > 8192) return;
        var excluded = result.ProtectedGraphics.Concat(result.Lines.Select(l => l.ExcludedGraphicBounds))
            .Where(b => !b.IsEmpty).ToList();
        foreach (var gap in UncoveredInk(runs, known, excluded, image.Size, gray, token))
        {
            // Require a multi-glyph run. Isolated punctuation and toolbar
            // graphics are frequently detected next to valid text.
            if (gap.Width < Math.Max(9, gap.Height * 1.35) || gap.Height > 60) continue;
            var mask = NormalizeRegion(image.Size, gray, gap);
            int strokes = 0, ink = 0;
            bool previous = false;
            for (int x = 0; x < gap.Width; x++)
            {
                int column = 0;
                for (int y = 0; y < gap.Height; y++)
                    if (mask[y * gap.Width + x] <= 160) column++;
                bool stroke = column >= Math.Max(2, gap.Height / 4);
                if (stroke && !previous) strokes++;
                previous = stroke;
                ink += column;
            }
            if (strokes < 2 || ink < mask.Length * .055 || ink > mask.Length * .66) continue;
            // Two outlined buttons can form a pair of apparent strokes.
            // A rule across the crop is not evidence of an omitted label.
            bool rule = false;
            for (int y = 0; y < gap.Height && !rule; y++)
            {
                int occupied = 0;
                for (int x = 0; x < gap.Width; x++)
                    if (mask[y * gap.Width + x] <= 160) occupied++;
                rule = occupied >= gap.Width * .78;
            }
            if (rule || known.Any(w => Math.Abs(w.Top + w.Height / 2 - gap.Top - gap.Height / 2) <= 3 &&
                gap.Height > 2 * w.Height && w.Left < gap.Right + 4 && w.Right > gap.Left - 4)) continue;
            result.PossibleMissingText.Add(gap);
        }
    }

    internal static void CompareFinalWords(TextRecognitionResult result, Bitmap image, TextRecognitionResult reread,
        CancellationToken token)
    {
        // Index by geometry, since the reader can return columns in different
        // orders. Never patch the text from a single disagreement.
        static int Band(RectangleF b) => (int)((b.Top + b.Height / 2) / 16);
        var reads = reread.Lines.SelectMany(l => l.Words).Where(w => w.Text.Length is > 0 and <= 128)
            .Take(8192).ToLookup(w => Band(w.Bounds));
        var earlier = result.ReviewReads.ToLookup(r => Band(r.Bounds));
        int budget = 150000, proofs = 24;
        foreach (var line in result.Lines)
        foreach (var word in line.Words)
        {
            token.ThrowIfCancellationRequested();
            if (word.Text.Length is 0 or > 128) continue;
            int band = Band(word.Bounds);
            var conflicts = new HashSet<string>(StringComparer.Ordinal);
            string? alternate = null;
            for (int b = band - 1; b <= band + 1; b++)
            {
                foreach (var candidate in reads[b])
                {
                    if (--budget < 0) return;
                    if (candidate.Text != word.Text && OcrUncertainty.SameInk(candidate.Bounds, word.Bounds) &&
                        IsLocalChange(word.Text, candidate.Text))
                    {
                        alternate = candidate.Text;
                        conflicts.Add(alternate);
                    }
                }
                foreach (var candidate in earlier[b])
                {
                    if (--budget < 0) return;
                    if (candidate.Text != word.Text && OcrUncertainty.SameInk(candidate.Bounds, word.Bounds) &&
                        IsLocalChange(word.Text, candidate.Text)) conflicts.Add(candidate.Text);
                }
            }
            if (conflicts.Count == 0) continue;
            bool confirmed = false;
            if (proofs > 0 && conflicts.Count <= 4)
            {
                proofs--;
                string? match = OcrFontProof.VerifyReviewWord(image, line, word, conflicts, token);
                if (match == word.Text)
                {
                    result.VerifiedWords.Add((word.Text, word.Bounds));
                    continue;
                }
                confirmed = match != null && match == alternate;
            }
            // A scaled reread often loses punctuation. Do not turn its
            // unsupported guesses into dozens of warnings on a correct table.
            if (alternate != null && result.ReviewReads.Count < 4096)
            {
                // A letter among digits can change a quantity even when the
                // font cannot be identified. Warn, but never alter the copy.
                bool numericConflict = alternate.Length == word.Text.Length && alternate.All(char.IsAsciiDigit) &&
                    word.Text.Any(char.IsAsciiDigit) && word.Text.Count(char.IsAsciiLetter) == 1 &&
                    word.Text.All(c => char.IsAsciiDigit(c) || c is 'O' or 'o' or 'I' or 'l' or 'S' or 'B');
                if (confirmed || numericConflict) result.ReviewReads.Add((alternate, word.Bounds, null));
            }
        }

        static bool IsLocalChange(string text, string other)
        {
            int first = text.AsSpan().CommonPrefixLength(other);
            return OcrUncertainty.Disagrees(text, other, Math.Min(first, text.Length - 1));
        }
    }
}
