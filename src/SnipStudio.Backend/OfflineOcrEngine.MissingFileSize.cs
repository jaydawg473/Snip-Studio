#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NativeLine = SnipStudio.TextLineRegion;
using NativeResult = SnipStudio.TextRecognitionResult;

namespace SnipStudio.WinUI.Backend;

internal static partial class OfflineOcrEngine
{
    private static readonly Regex FileSizeCell = new(
        @"\A[0-9]+(?:,[0-9]{3})*(?:\.[0-9]+)? +(?:[KMGTP]B|bytes)\z", RegexOptions.CultureInvariant);
    private static readonly Regex FileSizeProof = new(
        @"\A[0-9]+(?:,[0-9]{3})*(?:\.[0-9]+)? *(?:[KMGTP]B|bytes)\z", RegexOptions.CultureInvariant);
    private static readonly Regex FileSizeColumnAnchor = new(
        @"\A[0-9]+(?:,[0-9]{3})*(?:\.[0-9]+)? *(?:[KMGTP]B|K8|KS|bytes)\z", RegexOptions.CultureInvariant);
    private static readonly Regex FileSizePlacementAnchor = new(
        @"\A[0-9]+(?:,[0-9]{3})*(?:\.[0-9]+)?(?: *(?:[A-Z]{2}|K8|bytes))?\z", RegexOptions.CultureInvariant);

    internal sealed record MissingFileSizeRead(Rectangle Crop, Rectangle Ink, byte[] Pixels,
        NativeLine Date, NativeLine Type, NativeLine Previous, NativeLine Next);

    private sealed record FileSizeRow(NativeLine Date, NativeLine Type, NativeLine Size);
    private sealed record FileSizeUnitGlyph(Rectangle Bounds, byte[] Opacity);

    private static async Task TryRecoverMissingFileSizesAsync(NativeResult primary, Size size, byte[] gray,
        string root, string host, CancellationToken token)
    {
        if (!File.Exists(Path.Combine(root, TranslationRuntimeTrust.InterruptedLineModel))) return;

        bool verifiedUnit = false;
        foreach (MissingFileSizeRead plan in FindMissingFileSizes(primary, size, gray, token))
        {
            Response? first = await ReadLocalAsync(plan.Crop.Size, plan.Pixels, root, host, null, null,
                token, ReadMode.LineAnchor).ConfigureAwait(false);
            if (ReadFocusedRow(first, plan.Crop, independent: false) is not NativeLine proposal ||
                !IsFileSizeCell(proposal)) continue;

            var padded = new Size(IndependentFocusedRowWidth, plan.Crop.Height);
            Response? second = await ReadLocalAsync(padded, PadFocusedRow(plan.Pixels, plan.Crop.Size),
                root, host, null, null, token, ReadMode.InterruptedLine).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (MergeMissingFileSize(primary, plan, first, second) &&
                proposal.Words.Count == 2 && proposal.Words[1].Text == "KB")
            {
                verifiedUnit = true;
                RecoverCorroboratedFileSizeUnits(primary, size, gray, proposal, token);
            }
        }
        if (!verifiedUnit) await TryRecoverRepeatedFileSizeUnitsAsync(primary, size, gray, root, host, token)
            .ConfigureAwait(false);
    }

    internal static List<MissingFileSizeRead> FindMissingFileSizes(NativeResult primary, Size size, byte[] gray,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var plans = new List<MissingFileSizeRead>();
        if (!primary.Available || primary.Lines.Count is < 11 or > 256 || !ValidEdgeRaster(size, gray) ||
            primary.TextAngle is double angle && (!double.IsFinite(angle) || Math.Abs(angle) > 1))
            return plans;

        var frame = new Rectangle(Point.Empty, size);
        NativeLine[] lines = primary.Lines.Where(line =>
            Valid(line.Bounds, frame) && line.Bounds.Height is >= 8 and <= 18).ToArray();
        NativeLine[] dates = lines.Where(IsFileSizeDate).ToArray();
        // Native OCR can confuse every KB in a column with K8 or KS. Those
        // cells locate the column only. Both focused reads still have to
        // agree on the literal digits and a valid unit before restoring text.
        NativeLine[] sizes = lines.Where(line => line.Text is { Length: >= 3 and <= 32 } &&
            FileSizeColumnAnchor.IsMatch(line.Text)).ToArray();
        List<FileSizeRow> sizeRows = FindFileSizeRows(lines, dates, sizes);

        if (sizeRows.Count < 3) return plans;
        foreach (NativeLine date in dates.OrderBy(line => line.Bounds.Top))
        {
            token.ThrowIfCancellationRequested();
            if (sizes.Any(line => IsFileSizeRow(date.Bounds, line.Bounds))) continue;

            FileSizeRow[] neighbors = sizeRows.Where(row =>
                Math.Abs(row.Date.Bounds.Left - date.Bounds.Left) <= 4 &&
                Math.Abs(FileSizeCenter(row.Date.Bounds) - FileSizeCenter(date.Bounds)) <= 160)
                .OrderBy(row => row.Date.Bounds.Top).ToArray();
            FileSizeRow? previous = neighbors.LastOrDefault(row => row.Date.Bounds.Top < date.Bounds.Top);
            FileSizeRow? next = neighbors.FirstOrDefault(row => row.Date.Bounds.Top > date.Bounds.Top);
            if (previous is null || next is null) continue;

            float right = (previous.Size.Bounds.Right + next.Size.Bounds.Right) / 2;
            float typeLeft = (previous.Type.Bounds.Left + next.Type.Bounds.Left) / 2;
            if (!AlignedFileSizeRow(previous, right, typeLeft) || !AlignedFileSizeRow(next, right, typeLeft)) continue;

            FileSizeRow[] column = neighbors.Where(row => AlignedFileSizeRow(row, right, typeLeft)).ToArray();
            if (column.Length < 3) continue;

            float left = column.Min(row => row.Size.Bounds.Left);
            NativeLine? type = lines.SingleOrDefaultMatching(line =>
                Math.Abs(line.Bounds.Left - typeLeft) <= 4 && IsFileSizeType(line, date, left));
            if (type is null) continue;

            int cropRight = Math.Min(size.Width, (int)Math.Ceiling(right) + 9);
            int cropLeft = Math.Min(cropRight - 24, (int)Math.Floor(left) - 4);
            int cropTop = (int)Math.Floor(Math.Min(date.Bounds.Top, type.Bounds.Top)) - 4;
            int cropBottom = (int)Math.Ceiling(Math.Max(date.Bounds.Bottom, type.Bounds.Bottom)) + 2;
            var crop = Rectangle.FromLTRB(cropLeft, cropTop, cropRight, cropBottom);
            if (crop.Width is < 24 or > 108 || crop.Height is < 12 or > 22 || !frame.Contains(crop) ||
                !FileSizeCropIsUnclaimed(primary, crop)) continue;

            byte[] pixels = CopyFragmentedCrop(crop, size, gray, token);
            if (ReadFileSizePixels(pixels, crop, right, out int whiteLevel) is not Rectangle ink) continue;

            NativeLine[] placement = lines.Where(line =>
                line.Bounds.Left >= crop.Left && line.Bounds.Right <= crop.Right &&
                line.Text is { Length: <= 32 } && FileSizePlacementAnchor.IsMatch(line.Text))
                .OrderBy(line => line.Bounds.Top).ToArray();
            NativeLine before = placement.LastOrDefault(line => line.Bounds.Bottom <= crop.Top) ?? previous.Size;
            NativeLine after = placement.FirstOrDefault(line => line.Bounds.Top >= crop.Bottom) ?? next.Size;
            var focused = Rectangle.Intersect(crop,
                Rectangle.FromLTRB(ink.Left - 9, ink.Top - 4, ink.Right + 8, ink.Bottom + 3));
            if (focused.Width < 24 || focused.Height < 12) continue;

            byte[] normalized = CopyFragmentedCrop(focused, size, gray, token);
            NormalizeFileSizePixels(normalized, whiteLevel);
            plans.Add(new MissingFileSizeRead(focused, ink, normalized, date, type, before, after));
            if (plans.Count == 3) break;
        }
        return plans;
    }

    private static List<FileSizeRow> FindFileSizeRows(NativeLine[] lines, NativeLine[] dates, NativeLine[] sizes)
    {
        var sizeRows = new List<FileSizeRow>();
        foreach (NativeLine existing in sizes)
        {
            NativeLine? date = dates.SingleOrDefaultMatching(line =>
                IsFileSizeRow(line.Bounds, existing.Bounds) && line.Bounds.Right <= existing.Bounds.Left - 35);
            if (date is null) continue;

            NativeLine? type = lines.SingleOrDefaultMatching(line => IsFileSizeType(line, date, existing.Bounds.Left));
            if (type is not null) sizeRows.Add(new FileSizeRow(date, type, existing));
        }
        return sizeRows;
    }

    internal static int RecoverCorroboratedFileSizeUnits(NativeResult primary, Size size, byte[] gray,
        NativeLine confirmed, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // The confirmed row has already been accepted by both focused reads.
        // Matching its rendered unit can corroborate repeated neighboring units
        // without borrowing their numbers or starting another OCR process.
        if (confirmed.Words.Count != 2 || confirmed.Words[1].Text != "KB" ||
            !ValidEdgeRaster(size, gray)) return 0;

        List<FileSizeRow> rows = FindFileSizeRows(primary, size);
        FileSizeRow? anchor = rows.SingleOrDefaultMatching(row => row.Size.Text == confirmed.Text &&
            row.Size.Words.Count == 2 && row.Size.Words[1].Bounds == confirmed.Words[1].Bounds);
        if (anchor is null || ReadFileSizeUnitGlyph(primary, anchor.Size, size, gray, token) is not { } reference)
            return 0;

        return CorrectMatchingFileSizeUnits(primary, size, gray, FileSizeColumn(rows, anchor), reference, token);
    }

    private static async Task TryRecoverRepeatedFileSizeUnitsAsync(NativeResult primary, Size size, byte[] gray,
        string root, string host, CancellationToken token)
    {
        if (!primary.Available || primary.Lines.Count is < 11 or > 256 || !ValidEdgeRaster(size, gray) ||
            (primary.TextAngle is double angle && (!double.IsFinite(angle) || Math.Abs(angle) > 1))) return;

        List<FileSizeRow> rows = FindFileSizeRows(primary, size);
        if (rows.Count < 3) return;

        // Only try an additional read for a genuinely repeated unit in the same
        // column. Prefer a short number so both models can confirm it exactly.
        var candidates = new List<(FileSizeRow Row, FileSizeUnitGlyph Glyph)>();
        foreach (FileSizeRow row in rows)
            if (AmbiguousFileSizeUnit(row.Size) && ReadFileSizeUnitGlyph(primary, row.Size, size, gray, token) is { } glyph)
                candidates.Add((row, glyph));

        foreach (var sample in candidates.OrderBy(candidate => candidate.Row.Size.Text.Length).Take(6))
        {
            FileSizeRow[] column = FileSizeColumn(rows, sample.Row);
            if (candidates.Count(candidate => column.Contains(candidate.Row) &&
                EquivalentFileSizeUnit(sample.Glyph, candidate.Glyph)) < 3) continue;
            NativeLine source = sample.Row.Size;
            var crop = Rectangle.FromLTRB((int)Math.Floor(source.Bounds.Left) - 9, (int)Math.Floor(source.Bounds.Top) - 4,
                (int)Math.Ceiling(source.Bounds.Right) + 8, (int)Math.Ceiling(source.Bounds.Bottom) + 3);
            if (crop.Width is < 24 or > 108 || crop.Height is < 12 or > 24 ||
                !new Rectangle(Point.Empty, size).Contains(crop) || !FileSizeCropIsUnclaimed(primary, crop, source)) continue;

            byte[] pixels = CopyFragmentedCrop(crop, size, gray, token);
            if (ReadFileSizePixels(pixels, crop, source.Bounds.Right, out int whiteLevel) is not Rectangle ink) continue;
            NormalizeFileSizePixels(pixels, whiteLevel);
            Response? first = await ReadLocalAsync(crop.Size, pixels, root, host, null, null,
                token, ReadMode.LineAnchor).ConfigureAwait(false);
            if (ReadFocusedRow(first, crop, independent: false) is not { Words.Count: 2 } proposal ||
                proposal.Words[0].Text != source.Words[0].Text || proposal.Words[1].Text != "KB" ||
                !ReadFileSizeWordBounds(proposal, crop, ink, out _) ||
                !RectangleF.Inflate(sample.Glyph.Bounds, 2, 2).Contains(proposal.Words[1].Bounds)) return;

            var padded = new Rectangle(crop.Location, new Size(IndependentFocusedRowWidth, crop.Height));
            Response? second = await ReadLocalAsync(padded.Size, PadFocusedRow(pixels, crop.Size), root, host, null, null,
                token, ReadMode.InterruptedLine).ConfigureAwait(false);
            if (ReadFocusedRow(second, padded, independent: true) is not { } proof ||
                !FileSizeProof.IsMatch(proof.Text) || proposal.Text.Replace(" ", "") != proof.Text.Replace(" ", "") ||
                !ReadFileSizeWordBounds(proof, crop, ink, out _)) return;

            token.ThrowIfCancellationRequested();
            if (CorrectMatchingFileSizeUnits(primary, size, gray, column, sample.Glyph, token) > 0)
                RecordRecovery(primary, new Response("repeated-file-size-unit", null, [first!.Rows[0], second!.Rows[0]]));
            return;
        }
    }

    private static List<FileSizeRow> FindFileSizeRows(NativeResult primary, Size size)
    {
        var frame = new Rectangle(Point.Empty, size);
        NativeLine[] lines = primary.Lines.Where(line => Valid(line.Bounds, frame) &&
            line.Bounds.Height is >= 8 and <= 18).ToArray();
        NativeLine[] dates = lines.Where(IsFileSizeDate).ToArray();
        NativeLine[] sizes = lines.Where(line => line.Text.Length <= 32 && FileSizeColumnAnchor.IsMatch(line.Text)).ToArray();
        return FindFileSizeRows(lines, dates, sizes);
    }

    private static FileSizeRow[] FileSizeColumn(List<FileSizeRow> rows, FileSizeRow anchor) => rows.Where(row =>
        AlignedFileSizeRow(row, anchor.Size.Bounds.Right, anchor.Type.Bounds.Left) &&
        Math.Abs(row.Date.Bounds.Left - anchor.Date.Bounds.Left) <= 4).ToArray();

    private static bool AmbiguousFileSizeUnit(NativeLine cell) =>
        cell.Words.Count == 2 && cell.Words[1].Text is ("K8" or "KS") &&
        cell.Text.EndsWith(cell.Words[1].Text, StringComparison.Ordinal) &&
        cell.Text.AsSpan(0, cell.Text.Length - 2).TrimEnd().SequenceEqual(cell.Words[0].Text);

    private static int CorrectMatchingFileSizeUnits(NativeResult primary, Size size, byte[] gray,
        FileSizeRow[] column, FileSizeUnitGlyph reference, CancellationToken token)
    {
        if (column.Length < 3) return 0;

        var confirmedCells = new List<NativeLine>();
        foreach (FileSizeRow row in column)
        {
            NativeLine cell = row.Size;
            token.ThrowIfCancellationRequested();
            if (!AmbiguousFileSizeUnit(cell) || ReadFileSizeUnitGlyph(primary, cell, size, gray, token) is not { } candidate ||
                !EquivalentFileSizeUnit(reference, candidate)) continue;

            confirmedCells.Add(cell);
        }
        token.ThrowIfCancellationRequested();
        foreach (NativeLine cell in confirmedCells)
        {
            cell.Words[1].Text = "KB";
            cell.Text = cell.Text[..^2] + "KB";
        }
        if (confirmedCells.Count != 0) primary.Text = string.Join(Environment.NewLine, primary.Lines.Select(line => line.Text));
        return confirmedCells.Count;
    }

    private static FileSizeUnitGlyph? ReadFileSizeUnitGlyph(NativeResult primary, NativeLine cell, Size size,
        byte[] gray, CancellationToken token)
    {
        RectangleF bounds = cell.Words[1].Bounds;
        if (!Valid(bounds, new Rectangle(Point.Empty, size))) return null;
        Rectangle crop = Rectangle.Round(bounds);
        if ((RectangleF)crop != bounds || crop.Width is < 8 or > 24 || crop.Height is < 6 or > 18 ||
            cell.ExcludedGraphicBounds.IntersectsWith(crop) || primary.ProtectedGraphics.Any(bounds.IntersectsWith))
            return null;

        byte[] opacity = CopyFragmentedCrop(crop, size, gray, token);
        int light = opacity.Max(), dark = opacity.Min();
        int range = light - dark;
        if (light < 145 || range < 50) return null;
        for (int index = 0; index < opacity.Length; index++)
            opacity[index] = (byte)(((light - opacity[index]) * 255 + range / 2) / range);
        return new FileSizeUnitGlyph(crop, opacity);
    }

    private static bool EquivalentFileSizeUnit(FileSizeUnitGlyph reference, FileSizeUnitGlyph candidate)
    {
        if (reference.Bounds.Size != candidate.Bounds.Size || Math.Abs(reference.Bounds.X - candidate.Bounds.X) > 2)
            return false;

        // Compare every source pixel after removing background and contrast.
        // The small tolerance allows a selected Explorer row's tinted background.
        int totalDifference = 0;
        for (int index = 0; index < reference.Opacity.Length; index++)
        {
            int difference = Math.Abs(reference.Opacity[index] - candidate.Opacity[index]);
            if (difference > 12) return false;
            totalDifference += difference;
        }
        return totalDifference <= reference.Opacity.Length * 3;
    }

    internal static bool MergeMissingFileSize(NativeResult primary, MissingFileSizeRead plan, Response? first, Response? second)
    {
        Rectangle source = plan.Crop;
        var padded = new Rectangle(source.Location, new Size(IndependentFocusedRowWidth, source.Height));
        int previousIndex = primary.Lines.IndexOf(plan.Previous);
        int nextIndex = primary.Lines.IndexOf(plan.Next);
        int typeIndex = primary.Lines.IndexOf(plan.Type);
        if (previousIndex < 0 || nextIndex <= previousIndex || typeIndex < 0 ||
            !primary.Lines.Contains(plan.Date) || !FileSizeCropIsUnclaimed(primary, source) ||
            ReadFocusedRow(first, source, independent: false) is not NativeLine line ||
            ReadFocusedRow(second, padded, independent: true) is not NativeLine proof ||
            !IsFileSizeCell(line) || !FileSizeProof.IsMatch(proof.Text) ||
            line.Text.Replace(" ", "") != proof.Text.Replace(" ", "") ||
            !ReadFileSizeWordBounds(line, source, plan.Ink, out RectangleF bounds) ||
            !ReadFileSizeWordBounds(proof, source, plan.Ink, out _))
            return false;

        // Row-first and column-first output both keep the recovered cell in its table position.
        int index = typeIndex > previousIndex && typeIndex < nextIndex ? typeIndex + 1 : nextIndex;
        line.Bounds = bounds;
        line.RecognitionClipBounds = source;
        primary.Lines.Insert(index, line);
        RecordRecovery(primary, new Response("missing-file-size", null, [first!.Rows[0], second!.Rows[0]]));
        return true;
    }

    private static bool IsFileSizeCell(NativeLine line) =>
        line.Text is { Length: >= 3 and <= 32 } && FileSizeCell.IsMatch(line.Text);

    private static bool IsFileSizeDate(NativeLine line) =>
        line.Words.Count is 2 or 3 && NumericDate.IsMatch(line.Words[0].Text) &&
        line.Words[^1].Text is "AM" or "PM" &&
        (line.Words.Count == 2 || ClockTime.IsMatch(line.Words[1].Text));

    private static bool IsFileSizeType(NativeLine line, NativeLine date, float sizeLeft) =>
        line.Bounds.Left >= date.Bounds.Right + 14 && line.Bounds.Right <= sizeLeft - 10 &&
        line.Text.Length >= 3 && line.Text.Any(char.IsLetter) && !IsFileSizeCell(line) &&
        IsFileSizeRow(line.Bounds, date.Bounds);

    private static float FileSizeCenter(RectangleF bounds) => bounds.Top + bounds.Height / 2;

    private static bool IsFileSizeRow(RectangleF first, RectangleF second) =>
        Math.Abs(FileSizeCenter(first) - FileSizeCenter(second)) <= 4;

    private static bool AlignedFileSizeRow(FileSizeRow row, float right, float typeLeft) =>
        Math.Abs(row.Size.Bounds.Right - right) <= 4 && Math.Abs(row.Type.Bounds.Left - typeLeft) <= 4;

    private static bool FileSizeCropIsUnclaimed(NativeResult primary, RectangleF crop, NativeLine? own = null) =>
        !primary.ProtectedGraphics.Any(crop.IntersectsWith) &&
        !primary.Lines.Any(line => (!ReferenceEquals(line, own) && line.Bounds.IntersectsWith(crop)) ||
            line.ExcludedGraphicBounds.IntersectsWith(crop));

    private static void NormalizeFileSizePixels(byte[] pixels, int whiteLevel)
    {
        for (int index = 0; index < pixels.Length; index++)
            pixels[index] = (byte)Math.Min(255, (pixels[index] * 255 + whiteLevel / 2) / whiteLevel);
    }

    private static T? SingleOrDefaultMatching<T>(this IEnumerable<T> source, Func<T, bool> matches) where T : class
    {
        T? match = null;
        foreach (T item in source)
        {
            if (!matches(item)) continue;
            if (match is not null) return null;
            match = item;
        }
        return match;
    }

    private static Rectangle? ReadFileSizePixels(byte[] pixels, Rectangle crop, float columnRight, out int whiteLevel)
    {
        var sorted = (byte[])pixels.Clone();
        Array.Sort(sorted);
        int background = sorted[sorted.Length / 2];
        whiteLevel = background - 5;
        if (background < 145) return null;

        int left = crop.Right;
        int top = crop.Bottom;
        int right = crop.Left;
        int bottom = crop.Top;
        int count = 0;
        for (int y = 0; y < crop.Height; y++)
        {
            for (int x = 0; x < crop.Width; x++)
            {
                if (pixels[y * crop.Width + x] >= background - 35) continue;
                left = Math.Min(left, crop.Left + x);
                top = Math.Min(top, crop.Top + y);
                right = Math.Max(right, crop.Left + x + 1);
                bottom = Math.Max(bottom, crop.Top + y + 1);
                count++;
            }
        }

        if (left <= crop.Left || top <= crop.Top || right >= crop.Right || bottom >= crop.Bottom ||
            right - left < 14 || bottom - top is < 7 or > 17 || Math.Abs(right - columnRight) > 4 ||
            count < 16 || count * 100 > (right - left) * (bottom - top) * 60)
            return null;

        return Rectangle.FromLTRB(left, top, right, bottom);
    }

    private static bool ReadFileSizeWordBounds(NativeLine line, Rectangle source, Rectangle ink, out RectangleF bounds)
    {
        var inkPadding = RectangleF.Inflate(ink, 3, 3);
        bounds = RectangleF.Empty;
        foreach (var word in line.Words)
        {
            if (!Valid(word.Bounds, source) || !word.Bounds.IntersectsWith(ink) || !inkPadding.Contains(word.Bounds))
                return false;

            bounds = bounds.IsEmpty ? word.Bounds : RectangleF.Union(bounds, word.Bounds);
        }

        return RectangleF.Inflate(bounds, 3, 3).Contains(ink);
    }
}
