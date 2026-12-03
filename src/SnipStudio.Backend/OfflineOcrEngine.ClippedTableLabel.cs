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
    internal sealed record ClippedTableLabelRead(Rectangle Crop, NativeLine Representative,
        NativeLine[] Copies, byte[] OriginalPixels);

    private static async Task TryRecoverClippedTableLabelsAsync(NativeResult primary, Size size, byte[] gray,
        string root, string host, CancellationToken token)
    {
        if (!File.Exists(Path.Combine(root, TranslationRuntimeTrust.InterruptedLineModel)) ||
            FindClippedTableLabel(primary, size, gray, token) is not { } plan) return;

        byte[] pixels = (byte[])plan.OriginalPixels.Clone();
        var sorted = (byte[])pixels.Clone();
        Array.Sort(sorted);
        int background = sorted[sorted.Length / 2];
        if (background < 145 || background - sorted[0] < 50) return;
        NormalizeFileSizePixels(pixels, background - 5);

        Response? first = await ReadLocalAsync(plan.Crop.Size, pixels, root, host, null, null,
            token, ReadMode.LineAnchor).ConfigureAwait(false);
        if (ReadClippedTableLabelStem(plan.Representative, plan.Crop, first) is not { } stem) return;

        var padded = new Size(IndependentFocusedRowWidth, plan.Crop.Height);
        Response? second = await ReadLocalAsync(padded, PadFocusedRow(pixels, plan.Crop.Size), root, host, null, null,
            token, ReadMode.InterruptedLine).ConfigureAwait(false);
        MergeClippedTableLabel(primary, size, gray, plan, stem, second, token);
    }

    internal static ClippedTableLabelRead? FindClippedTableLabel(NativeResult primary, Size size, byte[] gray,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!primary.Available || primary.Lines.Count is < 8 or > 256 || !ValidEdgeRaster(size, gray) ||
            primary.TextAngle is double angle && (!double.IsFinite(angle) || Math.Abs(angle) > 1)) return null;

        var frame = new Rectangle(Point.Empty, size);
        NativeLine? header = primary.Lines.SingleOrDefaultMatching(line => line.Text == "Type" &&
            line.Words.Count == 1 && line.Words[0].Text == "Type" && Valid(line.Bounds, frame));
        if (header is null) return null;

        var candidates = primary.Lines.Where(line => line.Bounds.Top >= header.Bounds.Bottom + 5 &&
            Math.Abs(line.Bounds.Left - header.Bounds.Left) <= 3 && Valid(line.Bounds, frame) &&
            TryGetClippedLabelText(line, out _, out _)).GroupBy(line =>
                (line.Text, line.Bounds.Left, line.Bounds.Width, line.Bounds.Height))
            .Where(group => group.Count() >= 3).OrderByDescending(group => group.Count());

        foreach (var group in candidates.Take(3))
        {
            NativeLine[] rows = group.OrderBy(line => line.Bounds.Top).ToArray();
            foreach (NativeLine representative in rows.Take(3))
            {
                token.ThrowIfCancellationRequested();
                Rectangle crop = ClippedLabelCrop(representative.Bounds);
                if (crop.Width is < 50 or > 160 || crop.Height is < 12 or > 25 || !frame.Contains(crop) ||
                    !FileSizeCropIsUnclaimed(primary, crop, representative)) continue;
                byte[] pixels = CopyFragmentedCrop(crop, size, gray, token);
                var copies = rows.Where(line => SameClippedLabelRaster(primary, size, gray, crop.Size, pixels, line, token))
                    .ToArray();
                if (copies.Length >= 3) return new ClippedTableLabelRead(crop, representative, copies, pixels);
            }
        }
        return null;
    }

    internal static string? ReadClippedTableLabelStem(NativeLine original, Rectangle source, Response? response)
    {
        if (response is not { Kind: "gap-anchor", Rows.Length: >= 1 and <= 4 } ||
            response.Panel?.ToRectangle() != new RectangleF(0, 0, source.Width, source.Height)) return null;

        // The two recognizers can tokenize the clipping dots differently. The
        // first proves every visible letter, with all returned variants agreeing.
        string? stem = null;
        int votes = 0;
        foreach (Row row in response.Rows)
        {
            if (ReadInterruptedRow(row, source, 2, 10) is not { } candidate ||
                !ClippedLabelReadMatches(original, candidate) ||
                !TryGetClippedLabelText(candidate, out string following, out _, modelVariant: true) ||
                (stem != null && stem != following)) return null;
            stem = following;
            votes += row.Agreement;
        }
        return votes is >= 6 and <= 10 ? stem : null;
    }

    internal static int MergeClippedTableLabel(NativeResult primary, Size size, byte[] gray, ClippedTableLabelRead plan,
        string stem, Response? second, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var padded = new Rectangle(plan.Crop.Location, new Size(IndependentFocusedRowWidth, plan.Crop.Height));
        NativeLine original = plan.Representative;
        if (!TryGetClippedLabelText(original, out string oldStem, out string marker) || stem == oldStem ||
            Math.Abs(stem.Length - oldStem.Length) > 2 || CountSharedInOrder(oldStem, stem) < Math.Min(stem.Length, oldStem.Length) - 2 ||
            ReadFocusedRow(second, padded, independent: true) is not { } proof ||
            !ClippedLabelReadMatches(original, proof) ||
            !TryGetClippedLabelText(proof, out string readStem, out string readMarker) || stem != readStem ||
            marker != readMarker) return 0;

        NativeLine[] matches = plan.Copies.Where(line => line.Text == original.Text && primary.Lines.Contains(line) &&
            SameClippedLabelRaster(primary, size, gray, plan.Crop.Size, plan.OriginalPixels, line, token)).ToArray();
        if (matches.Length < 3 || !matches.Contains(original)) return 0;
        token.ThrowIfCancellationRequested();
        string corrected = stem + marker;
        foreach (NativeLine line in matches)
        {
            line.Words[1].Text = corrected;
            line.Text = line.Words[0].Text + " " + corrected;
        }
        RecordRecovery(primary, new Response("clipped-table-label", null, [second!.Rows[0]]));
        return matches.Length;
    }

    private static Rectangle ClippedLabelCrop(RectangleF bounds) => Rectangle.FromLTRB((int)Math.Floor(bounds.Left) - 4,
        (int)Math.Floor(bounds.Top) - 3, (int)Math.Ceiling(bounds.Right) + 7, (int)Math.Ceiling(bounds.Bottom) + 2);

    private static bool SameClippedLabelRaster(NativeResult primary, Size size, byte[] gray, Size referenceSize,
        byte[] pixels, NativeLine line, CancellationToken token)
    {
        Rectangle crop = ClippedLabelCrop(line.Bounds);
        return crop.Size == referenceSize && new Rectangle(Point.Empty, size).Contains(crop) &&
            FileSizeCropIsUnclaimed(primary, crop, line) && CopyFragmentedCrop(crop, size, gray, token).AsSpan().SequenceEqual(pixels);
    }

    private static bool ClippedLabelReadMatches(NativeLine original, NativeLine read) => read.Words.Count == 2 &&
        read.Words[0].Text == original.Words[0].Text && CorrespondingInterruptedWord(original.Words[0].Bounds, read.Words[0].Bounds) &&
        CorrespondingInterruptedWord(original.Words[1].Bounds, read.Words[1].Bounds);

    private static bool TryGetClippedLabelText(NativeLine line, out string stem, out string marker, bool modelVariant = false)
    {
        stem = marker = "";
        if (line.Words.Count != 2 || line.Words[0].Text.Length is < 3 or > 24 ||
            !line.Words[0].Text.All(char.IsAsciiLetter) || line.Words[1].Text.Length is < 4 or > 24 ||
            line.Text != line.Words[0].Text + " " + line.Words[1].Text) return false;
        string last = line.Words[1].Text;
        int end = last.Length;
        while (end > 0 && last[end - 1] is '.' or '…') end--;
        stem = last[..end];
        marker = last[end..];
        return stem.Length >= 3 && stem.All(char.IsAsciiLetter) &&
            (marker is "..." or "…" || modelVariant && marker.Length is >= 2 and <= 5);
    }
}
