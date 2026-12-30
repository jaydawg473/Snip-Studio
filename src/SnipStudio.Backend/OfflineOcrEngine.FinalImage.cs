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
    internal static async Task CheckFinalImageAsync(TextRecognitionResult result, Bitmap image, CancellationToken token,
        byte[]? gray = null, Rectangle[]? detected = null)
    {
        token.ThrowIfCancellationRequested();
        if (!result.Available || result.Lines.Count > 2048 || !(Math.Abs(result.TextAngle ?? 0) <= 2) ||
            image.Width < 8 || image.Height < 6 || (long)image.Width * image.Height > 16_777_216) return;

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            gray ??= Luminance(image, budget.Token);
            FindMissingText(result, image, budget.Token, gray, detected);
            var read = await TextRecognition.ReadForReviewAsync(image, budget.Token).ConfigureAwait(false);
            if (read != null && Math.Abs(read.TextAngle ?? 0) <= 2)
                CompareFinalWords(result, image, read, budget.Token);
            // A second check uses source geometry even if both OCR reads agree
            // or neither sees the omitted text. No additional OCR invocation.
            ReviewFieldGaps(result, image, gray, budget.Token);
            OcrFontProof.CheckFinalBoundaries(result, image, budget.Token);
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

    internal static void FindMissingText(TextRecognitionResult result, Bitmap image, CancellationToken token,
        byte[]? gray = null, Rectangle[]? detected = null)
    {
        gray ??= Luminance(image, token);
        Rectangle[] runs = detected ?? DetectTextRegions(image.Size, gray, token);
        var known = result.Lines.SelectMany(line => line.Words.Select(w => w.Bounds)
            .DefaultIfEmpty(line.Bounds)).ToArray();
        if (known.Length > 8192) return;
        var excluded = result.ProtectedGraphics.Concat(result.Lines.Select(l => l.ExcludedGraphicBounds))
            .Where(b => !b.IsEmpty).ToList();
        var quantities = result.Lines.SelectMany(l => l.Words)
            .Where(w => w.Text.Length is > 0 and < 12 && w.Text.All(char.IsAsciiDigit))
            .Select(w => w.Bounds).ToArray();
        foreach (var gap in UncoveredInk(runs, known, excluded, image.Size, gray, token))
        {
            // Require a multi-glyph run. Isolated punctuation and toolbar
            // graphics are frequently detected next to valid text.
            if (gap.Height > 60) continue;
            if (gap.Width < Math.Max(9, gap.Height * 1.35))
            {
                // Single glyphs also matter in a numeric column. Require
                // multiple aligned quantities and an occupied sibling cell.
                if (gap.Width >= 4 && gap.Width < gap.Height &&
                    quantities.Count(q => Math.Abs(q.Left - gap.Left) <= 3 &&
                        Math.Abs(q.Height - gap.Height) <= 3 && Math.Abs(q.Top - gap.Top) > gap.Height) >= 3 &&
                    known.Any(q => Math.Abs(q.Bottom - gap.Bottom) <= 3 && q.Right < gap.Left - gap.Height))
                    result.PossibleMissingText.Add(gap);
                continue;
            }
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
        var reads = reread.Lines.SelectMany(WordCandidates).Where(w => w.Text.Length is > 0 and <= 128)
            .Take(8192).ToLookup(w => Band(w.Bounds));
        var earlier = result.ReviewReads.ToLookup(r => Band(r.Bounds));
        var hints = result.WeakReadings.ToLookup(w => w.Text, StringComparer.Ordinal);
        int budget = 150000, proofs = 24, weakProofs = 3;
        foreach (var line in result.Lines)
        foreach (var word in line.Words)
        {
            token.ThrowIfCancellationRequested();
            if (word.Text.Length is 0 or > 128) continue;
            int band = Band(word.Bounds);
            var conflicts = new HashSet<string>(StringComparer.Ordinal);
            string? alternate = null;
            int weak = -1;
            void Remember(int[]? offsets)
            {
                if (offsets == null || offsets.Length > 128) return;
                foreach (int offset in offsets)
                    if ((uint)offset < word.Text.Length)
                        weak = weak == -1 || weak == offset ? offset : -2;
            }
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
                    if (!OcrUncertainty.SameInk(candidate.Bounds, word.Bounds)) continue;
                    if (candidate.Text == word.Text) Remember(candidate.Weak);
                    else if (IsLocalChange(word.Text, candidate.Text)) conflicts.Add(candidate.Text);
                }
            }
            if (conflicts.Count == 0)
            {
                // Give actual conflicts priority. Spend a separate small budget
                // on single weak glyphs only when the entire token is available.
                if (weakProofs == 0 || word.Text.Length is < 2 or > 32) continue;
                foreach (var hint in hints[word.Text])
                {
                    if (--budget < 0) return;
                    if (OcrUncertainty.SameInk(hint.Bounds, word.Bounds)) Remember(hint.Weak);
                }
                if (weak < 0 || !char.IsAsciiLetterOrDigit(word.Text[weak]) ||
                    word.Text.Any(c => c < '!' || c > '~')) continue;
                weakProofs--;
                if (OcrFontProof.VerifyReviewWord(image, line, word, conflicts, token, weak) == word.Text)
                    result.VerifiedWords.Add((word.Text, word.Bounds));
                continue;
            }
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

        // A merged OCR token can conceal a dropped space. Compare the pair
        // with its union of source rectangles, including the space itself.
        static IEnumerable<TextWordRegion> WordCandidates(TextLineRegion row)
        {
            for (int i = 0; i < row.Words.Count; i++)
            {
                var word = row.Words[i];
                yield return word;
                if (i == 0) continue;
                var previous = row.Words[i - 1];
                float gap = word.Bounds.Left - previous.Bounds.Right;
                if (gap <= 0 || gap > word.Bounds.Height ||
                    Math.Abs(previous.Bounds.Bottom - word.Bounds.Bottom) > 4 ||
                    previous.Text.Length + word.Text.Length > 127) continue;
                yield return new TextWordRegion { Text = previous.Text + " " + word.Text,
                    Bounds = RectangleF.Union(previous.Bounds, word.Bounds) };
            }
        }

        static bool IsLocalChange(string text, string other)
        {
            if (other.Contains(' ') && (!text.AsSpan().SequenceEqual(other.Replace(" ", "")))) return false;
            int first = text.AsSpan().CommonPrefixLength(other);
            return OcrUncertainty.Disagrees(text, other, Math.Min(first, text.Length - 1));
        }
    }
}
