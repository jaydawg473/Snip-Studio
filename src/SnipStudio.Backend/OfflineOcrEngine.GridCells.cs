#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NativeLine = SnipStudio.TextLineRegion;
using NativeResult = SnipStudio.TextRecognitionResult;

namespace SnipStudio.WinUI.Backend;

internal static partial class OfflineOcrEngine
{
    private sealed record GridReview(NativeLine Original, Rectangle Cell, Rectangle Crop, int Priority);

    // Use the existing offline reader for a bounded batch of cells with unaccounted
    // ink or common letter/number ambiguities. Keep its input local to the cell.
    private static async Task ReviewGridCellsAsync(NativeResult primary, Size size, byte[] gray,
        string root, string host, CancellationToken token)
    {
        var grid = primary.DetectedGrid!;
        var reviews = new List<GridReview>();
        foreach (var group in primary.Lines.GroupBy(line => grid.Locate(line.Bounds)))
        {
            token.ThrowIfCancellationRequested();
            if (group.Key.Column < 0 || group.Key.Row < 0 || group.Count() != 1) continue;
            var line = group.First();
            var cell = grid.Cell(group.Key.Column, group.Key.Row);
            if (line.Text.Length is < 4 or > 80 || line.Bounds.Width > 300 || cell.Height is < 14 or > 48 ||
                !((RectangleF)cell).Contains(line.Bounds) || !line.ExcludedGraphicBounds.IsEmpty ||
                primary.ProtectedGraphics.Any(graphic => graphic.IntersectsWith(cell))) continue;
            int bg = gray[(cell.Top + 1) * size.Width + cell.Left + 1];
            if (bg < 195) continue;
            int left = cell.Right, right = -1, top = cell.Bottom, bottom = -1;
            for (int y = cell.Top + 2; y < cell.Bottom - 2; y++)
            for (int x = cell.Left; x < cell.Right; x++)
            {
                if (gray[y * size.Width + x] >= bg - 65) continue;
                left = Math.Min(left, x);
                right = Math.Max(right, x);
                top = Math.Min(top, y);
                bottom = y;
            }
            if (bottom - top is < 6 or > 15 || right - left is < 18 or > 302 ||
                Math.Abs(left - line.Bounds.Left) > 3 || right < line.Bounds.Right - 4) continue;
            var crop = Rectangle.Intersect(cell, Rectangle.FromLTRB(left - 3, top - 3, right + 4, bottom + 4));
            if (crop.Height is < 12 or > 22 || crop.Width is < 24 or > 309) continue;
            string value = line.Text;
            int priority = right >= line.Bounds.Right + 5 ? 3 :
                value.Any(char.IsDigit) && (value.Contains("OO") || value.Contains(".D") || value.Contains(" I")) ? 2 :
                value.Any(char.IsDigit) && value.Any(char.IsLetter) &&
                value.Split(' ').Any(word => word.Length >= 3 && word[0] == '8' && char.IsLetter(word[1])) ? 1 : 0;
            if (priority > 0) reviews.Add(new GridReview(line, cell, crop, priority));
        }
        var batch = reviews.OrderByDescending(review => review.Priority).Take(6).ToArray();
        if (batch.Length == 0) return;
        var crops = batch.Select(review => new AnchorCrop(review.Crop.Width, review.Crop.Height,
            CopyFragmentedCrop(review.Crop, size, gray, token))).ToArray();
        Response?[]? responses = batch.Length == 1
            ? [await ReadLocalAsync(batch[0].Crop.Size, crops[0].Gray, root, host, null, null,
                token, ReadMode.LineAnchor).ConfigureAwait(false)]
            : await ReadAnchorBatchAsync(root, host, crops, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (responses?.Length != batch.Length) return;
        var accepted = new List<Row>();
        for (int i = 0; i < batch.Length; i++)
        {
            var (original, cell, crop, priority) = batch[i];
            var response = responses[i];
            if (response is not { Kind: "gap-anchor", Rows.Length: >= 1 and <= 4 } ||
                response.Panel?.ToRectangle() != new RectangleF(0, 0, crop.Width, crop.Height) ||
                response.Rows.Any(row => !IsCandidate(row) || row.Agreement > 10) ||
                response.Rows.Sum(row => row.Agreement) > 10) continue;
            var winner = response.Rows[0];
            if (winner.Confidence < .97 || winner.Agreement < 6 ||
                ReadInterruptedRow(winner, crop, 6, 10) is not { } corrected ||
                !GridReadCorroborates(original.Text, corrected.Text, priority == 3)) continue;
            var bounds = corrected.Words.Select(word => word.Bounds).Aggregate(RectangleF.Union);
            if (Math.Abs(bounds.Left - original.Bounds.Left) > 4 || Math.Abs(bounds.Right - (crop.Right - 3)) > 4 ||
                corrected.Words.Any(word => !HasInterruptedWordInk(word.Bounds, size, gray))) continue;
            corrected.Bounds = bounds;
            corrected.RecognitionClipBounds = cell;
            primary.Lines[primary.Lines.IndexOf(original)] = corrected;
            accepted.Add(winner);
        }
        if (accepted.Count > 0) RecordRecovery(primary, new Response("grid-cells", null, accepted.ToArray()));
    }

    internal static bool GridReadCorroborates(string original, string proposed, bool missingTail)
    {
        if (original == proposed || proposed.Length > 100) return false;
        string prior = original.Replace(" .", "."), next = proposed;
        if (prior.Length < 4 || (missingTail ? next.Length <= prior.Length : next.Length != prior.Length)) return false;
        int differences = 0;
        for (int index = 0; index < prior.Length; index++)
        {
            char a = prior[index], b = next[index];
            if (a == b) continue;
            if (++differences > 2 || (a, b) is not (('O' or 'D', '0') or ('8', 'B') or ('1', 'L') or ('I', 'l')))
                return false;
        }
        return missingTail ? next[prior.Length] == ' ' && next[prior.Length..].Any(char.IsLetterOrDigit) :
            differences > 0;
    }
}
