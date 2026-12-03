#nullable enable
using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NativeLine = SnipStudio.TextLineRegion;
using NativeResult = SnipStudio.TextRecognitionResult;

namespace SnipStudio.WinUI.Backend;

internal static partial class OfflineOcrEngine
{
    private static async Task ReviewFilenameLettersAsync(NativeResult primary, Size size, byte[] gray,
        string root, string host, CancellationToken token)
    {
        if (primary.TextAngle is double angle && (!double.IsFinite(angle) || Math.Abs(angle) > .25) ||
            !File.Exists(Path.Combine(root, TranslationRuntimeTrust.InterruptedLineModel))) return;

        int attempts = 0;
        var frame = new Rectangle(Point.Empty, size);
        foreach (NativeLine line in primary.Lines)
        {
            token.ThrowIfCancellationRequested();
            if (line.Words.Count == 0) continue;
            var word = line.Words[^1];
            if (!HasAmbiguousFilenameLetter(word.Text) || !line.Text.EndsWith(word.Text, StringComparison.Ordinal) ||
                !Valid(word.Bounds, frame)) continue;

            var crop = Rectangle.FromLTRB((int)Math.Floor(word.Bounds.Left) - 3, (int)Math.Floor(word.Bounds.Top) - 4,
                (int)Math.Ceiling(word.Bounds.Right) + 3, (int)Math.Ceiling(word.Bounds.Bottom) + 3);
            if (!frame.Contains(crop) || crop.Width is < 25 or > 270 || crop.Height is < 14 or > 29 ||
                primary.ProtectedGraphics.Any(((RectangleF)crop).IntersectsWith) ||
                line.ExcludedGraphicBounds.IntersectsWith(crop) ||
                primary.Lines.Any(other => other.Words.Any(candidate =>
                    !ReferenceEquals(word, candidate) && candidate.Bounds.IntersectsWith(crop)))) continue;
            if (++attempts > 3) break;

            byte[] pixels = CopyFragmentedCrop(crop, size, gray, token);
            var padded = new Rectangle(crop.Location, new Size(IndependentFocusedRowWidth, crop.Height));
            Task<Response?> first = ReadLocalAsync(crop.Size, pixels, root, host, null, null, token, ReadMode.LineAnchor);
            Task<Response?> second = ReadLocalAsync(padded.Size, PadFocusedRow(pixels, crop.Size), root, host, null, null,
                token, ReadMode.InterruptedLine);
            await Task.WhenAll(first, second).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            string? correction = CorroborateFilenameLetters(word.Text, word.Bounds, crop,
                await first.ConfigureAwait(false), await second.ConfigureAwait(false));
            if (correction is null) continue;

            line.Text = line.Text[..^word.Text.Length] + correction;
            word.Text = correction;
            primary.Text = string.Join(Environment.NewLine, primary.Lines.Select(item => item.Text));
            primary.RecoveryPasses++;
        }
    }

    internal static string? CorroborateFilenameLetters(string original, RectangleF wordBounds, Rectangle crop,
        Response? first, Response? second)
    {
        if (!HasAmbiguousFilenameLetter(original)) return null;
        var padded = new Rectangle(crop.Location, new Size(IndependentFocusedRowWidth, crop.Height));
        string? projected = ReadAgreement(first, crop, "gap-anchor", 6, 10);
        return projected is not null && projected != original &&
            projected == ReadAgreement(second, padded, "gap-row", 4, 6) ? projected : null;

        string? ReadAgreement(Response? response, Rectangle source, string kind, int minVotes, int maxVotes)
        {
            if (response is null || response.Kind != kind || response.Panel?.ToRectangle() != new RectangleF(0, 0, source.Width, source.Height) ||
                response.Rows is not { Length: >= 1 and <= 4 } || (kind == "gap-row" && response.Rows.Length != 1)) return null;
            int votes = 0;
            string? agreement = null;
            foreach (Row candidate in response.Rows)
            {
                if (candidate is null || candidate.Confidence < .96 ||
                    ReadInterruptedRow(candidate, source, 2, maxVotes) is not { Words.Count: 1 } line ||
                    !Valid(line.Words[0].Bounds, crop) || !CorrespondingInterruptedWord(wordBounds, line.Words[0].Bounds) ||
                    ProjectFilenameLetter(original, line.Text) is not string corrected ||
                    (agreement is not null && agreement != corrected)) return null;
                agreement = corrected;
                votes += candidate.Agreement;
            }
            return votes >= minVotes && votes <= maxVotes ? agreement : null;
        }
    }

    private static string? ProjectFilenameLetter(string original, string read)
    {
        char[] corrected = original.ToCharArray();
        ReadOnlySpan<char> expected = original;
        ReadOnlySpan<char> observed = read;
        if (original.EndsWith("...", StringComparison.Ordinal))
        {
            expected = expected.TrimEnd('.');
            observed = observed.TrimEnd(".…");
        }
        if (expected.Length != observed.Length) return null;
        for (int index = 0; index < expected.Length; index++)
        {
            char from = expected[index], to = observed[index];
            if (from == to || ((from is 'I' or 'l') && (to is 'I' or 'l'))) continue;
            if (from != '8' || to != 'B' || !CouldBeFilenameLetter(expected, index)) return null;
            corrected[index] = to;
        }
        return new string(corrected);
    }

    private static bool HasAmbiguousFilenameLetter(string text)
    {
        if (text.Length is < 8 or > 128 ||
            !(text.EndsWith(".dll", StringComparison.Ordinal) || text.EndsWith(".dII", StringComparison.Ordinal) ||
              text.EndsWith("...", StringComparison.Ordinal))) return false;
        for (int index = 1; index < text.Length - 1; index++)
            if (text[index] == '8' && CouldBeFilenameLetter(text, index)) return true;
        return false;
    }

    private static bool CouldBeFilenameLetter(ReadOnlySpan<char> text, int index) =>
        index > 0 && index < text.Length - 1 && (text[index - 1] == '.' || char.IsLetter(text[index - 1])) &&
        char.IsLower(text[index + 1]);
}
