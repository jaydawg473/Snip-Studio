#nullable enable
using System;
using System.Collections.Generic;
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
    internal sealed record FileSizeAmountReview(NativeLine Cell, string Original, int Position, char Digit,
        Rectangle Crop, Rectangle Ink, byte[] Pixels);
    private sealed record FileSizeAmountCell(NativeLine Line, Rectangle Amount, int UnitStart)
    {
        internal string Number => Line.Words[0].Text;
    }

    private static async Task TryCorrectFileSizeAmountsAsync(NativeResult primary, Size size, byte[] gray,
        string root, string host, CancellationToken token)
    {
        if (!File.Exists(Path.Combine(root, TranslationRuntimeTrust.InterruptedLineModel))) return;
        foreach (FileSizeAmountReview review in FindFileSizeAmountReviews(primary, size, gray, token))
        {
            var padded = new Size(IndependentFocusedRowWidth, review.Crop.Height);
            Task<Response?> first = ReadLocalAsync(review.Crop.Size, review.Pixels, root, host, null, null,
                token, ReadMode.LineAnchor);
            Task<Response?> second = ReadLocalAsync(padded, PadFocusedRow(review.Pixels, review.Crop.Size),
                root, host, null, null, token, ReadMode.InterruptedLine);
            await Task.WhenAll(first, second).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            CorrectFileSizeAmount(primary, review, await first.ConfigureAwait(false), await second.ConfigureAwait(false));
        }
    }

    internal static List<FileSizeAmountReview> FindFileSizeAmountReviews(NativeResult primary, Size size, byte[] gray,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var result = new List<FileSizeAmountReview>();
        if (!primary.Available || primary.Lines.Count is < 12 or > 256 || !ValidEdgeRaster(size, gray) ||
            (primary.TextAngle is double angle && (!double.IsFinite(angle) || Math.Abs(angle) > 1))) return result;

        List<FileSizeRow> rows = FindFileSizeRows(primary, size);
        var frame = new Rectangle(Point.Empty, size);
        FileSizeRow[] column = rows.Select(row => FileSizeColumn(rows, row)).OrderByDescending(group => group.Length)
            .FirstOrDefault() ?? [];
        FileSizeAmountCell[] cells = column.Select(row => ReadFileSizeAmountCell(primary, row.Size, frame))
            .OfType<FileSizeAmountCell>().ToArray();
        var gutterGroup = cells.GroupBy(cell => cell.UnitStart - cell.Amount.Right)
            .OrderByDescending(group => group.Count()).FirstOrDefault();
        if (gutterGroup is null || gutterGroup.Count() < 4 || gutterGroup.Key is < 2 or > 12) return result;
        int gutter = gutterGroup.Key;

        // Calibrate spacing from the right-aligned original numbers. A
        // one-pixel variation is common where the glyph is narrower (e.g. 1).
        var pitchGroup = cells.GroupBy(cell => (int)Math.Round(
                (cell.UnitStart - gutter - cell.Amount.Left) / (double)cell.Number.Length))
            .OrderByDescending(group => group.Count()).FirstOrDefault();
        if (pitchGroup is null || pitchGroup.Count() < 4 || pitchGroup.Key is < 4 or > 14) return result;
        int pitch = pitchGroup.Key;
        var rasterVotes = new Dictionary<(int Height, string Pixels), List<(FileSizeAmountCell Cell, char Digit)>>();
        var amountRasters = new List<(FileSizeAmountCell Cell, string[] Rasters)>();
        foreach (FileSizeAmountCell cell in pitchGroup)
        {
            token.ThrowIfCancellationRequested();
            int right = cell.UnitStart - gutter;
            int nominalLeft = right - pitch * cell.Number.Length;
            if (Math.Abs(cell.Amount.Left - nominalLeft) > 1 || Math.Abs(cell.Amount.Right - right) > 1 ||
                nominalLeft < 0) continue;

            string[] glyphs = new string[cell.Number.Length];
            for (int index = 0; index < glyphs.Length; index++)
            {
                // Take the shared core and omit the first boundary pixel,
                // which may include the adjacent glyph's antialiasing.
                var glyph = new Rectangle(nominalLeft + index * pitch + 1, cell.Amount.Top, pitch - 1, cell.Amount.Height);
                byte[] pixels = CopyFragmentedCrop(glyph, size, gray, token);
                if (pixels.Max() - pixels.Min() < 50) break;
                glyphs[index] = Convert.ToBase64String(pixels);
            }
            if (glyphs.Any(string.IsNullOrEmpty)) continue;
            amountRasters.Add((cell, glyphs));
            for (int index = 0; index < glyphs.Length; index++)
            {
                var key = (cell.Amount.Height, glyphs[index]);
                if (!rasterVotes.TryGetValue(key, out var votes)) rasterVotes[key] = votes = [];
                votes.Add((cell, cell.Number[index]));
            }
        }

        foreach (var (cell, glyphs) in amountRasters)
        {
            token.ThrowIfCancellationRequested();
            var disagreements = new List<(int Position, char Digit)>();
            for (int index = 0; index < glyphs.Length; index++)
            {
                char original = cell.Number[index];
                var votes = rasterVotes[(cell.Amount.Height, glyphs[index])];
                // Identical glyphs from multiple other rows indicate where to
                // reread; numbers are never copied from those rows.
                if (votes.Any(vote => !ReferenceEquals(vote.Cell, cell) && vote.Digit == original)) continue;
                var peers = votes.Where(vote => !ReferenceEquals(vote.Cell, cell)).ToArray();
                if (peers.Select(vote => vote.Cell).Distinct().Count() < 2 || peers.Any(vote => vote.Digit != peers[0].Digit) ||
                    (index == 0 && (original == '0' || peers[0].Digit == '0'))) continue;
                disagreements.Add((index, peers[0].Digit));
            }
            if (disagreements.Count != 1) continue;

            RectangleF bounds = cell.Line.Bounds;
            var crop = Rectangle.FromLTRB((int)Math.Floor(bounds.Left) - 4, (int)Math.Floor(bounds.Top) - 4,
                (int)Math.Ceiling(bounds.Right) + 7, (int)Math.Ceiling(bounds.Bottom) + 3);
            if (crop.Width is < 24 or > 108 || crop.Height is < 12 or > 22 || !frame.Contains(crop) ||
                !FileSizeCropIsUnclaimed(primary, crop, cell.Line)) continue;
            byte[] pixels = CopyFragmentedCrop(crop, size, gray, token);
            if (ReadFileSizePixels(pixels, crop, bounds.Right, out int whiteLevel) is not Rectangle ink) continue;
            NormalizeFileSizePixels(pixels, whiteLevel);
            result.Add(new FileSizeAmountReview(cell.Line, cell.Number, disagreements[0].Position,
                disagreements[0].Digit, crop, ink, pixels));
            if (result.Count == 2) break;
        }
        return result;
    }

    private static FileSizeAmountCell? ReadFileSizeAmountCell(NativeResult primary, NativeLine line, Rectangle frame)
    {
        if (line.Words.Count != 2 || line.Words[1].Text != "KB" ||
            !line.Text.EndsWith("KB", StringComparison.Ordinal) || !FileSizeCell.IsMatch(line.Text)) return null;
        var amount = line.Words[0];
        var unit = line.Words[1].Bounds;
        if (amount.Text.Length is < 2 or > 6 || amount.Text.Any(character => !char.IsAsciiDigit(character)) ||
            !line.Text.AsSpan(0, line.Text.Length - 2).TrimEnd().SequenceEqual(amount.Text) ||
            !Valid(amount.Bounds, frame) || !Valid(unit, frame) ||
            !FileSizeCropIsUnclaimed(primary, line.Bounds, line)) return null;
        Rectangle pixels = Rectangle.Round(amount.Bounds);
        return pixels.Height is >= 7 and <= 17 && (RectangleF)pixels == amount.Bounds &&
            unit.Left == (int)unit.Left && pixels.Right < unit.Left
            ? new FileSizeAmountCell(line, pixels, (int)unit.Left) : null;
    }

    internal static bool CorrectFileSizeAmount(NativeResult primary, FileSizeAmountReview review, Response? first, Response? second)
    {
        Rectangle source = review.Crop;
        var padded = new Rectangle(source.Location, new Size(IndependentFocusedRowWidth, source.Height));
        NativeLine cell = review.Cell;
        if ((uint)review.Position >= (uint)review.Original.Length || !char.IsAsciiDigit(review.Digit) ||
            !primary.Lines.Contains(cell) || cell.Words.Count != 2 || cell.Words[0].Text != review.Original ||
            cell.Words[1].Text != "KB" || !cell.Text.EndsWith("KB", StringComparison.Ordinal) ||
            !cell.Text.AsSpan(0, cell.Text.Length - 2).TrimEnd().SequenceEqual(review.Original)) return false;

        string expected = review.Original[..review.Position] + review.Digit + review.Original[(review.Position + 1)..];
        if (expected == review.Original || !FileSizeCropIsUnclaimed(primary, source, cell) ||
            ReadFocusedRow(first, source, independent: false) is not { Words.Count: 2 } proposal ||
            proposal.Words[0].Text != expected || proposal.Words[1].Text != "KB" || !IsFileSizeCell(proposal) ||
            !RectangleF.Inflate(cell.Words[0].Bounds, 2, 2).Contains(proposal.Words[0].Bounds) ||
            !RectangleF.Inflate(cell.Words[1].Bounds, 2, 2).Contains(proposal.Words[1].Bounds) ||
            ReadFocusedRow(second, padded, independent: true) is not { } proof ||
            !FileSizeProof.IsMatch(proof.Text) || proof.Text.Replace(" ", "", StringComparison.Ordinal) != expected + "KB" ||
            !ReadFileSizeWordBounds(proposal, source, review.Ink, out _) ||
            !ReadFileSizeWordBounds(proof, source, review.Ink, out _)) return false;

        cell.Words[0].Text = expected;
        cell.Text = expected + cell.Text[review.Original.Length..];
        RecordRecovery(primary, new Response("file-size-amount", null, [first!.Rows[0], second!.Rows[0]]));
        return true;
    }
}
