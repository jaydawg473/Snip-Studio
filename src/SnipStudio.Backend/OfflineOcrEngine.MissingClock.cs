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
    private static readonly Regex NumericDate = new(
        @"\A[0-9]{1,2}/[0-9]{1,2}/[0-9]{4}\z", RegexOptions.CultureInvariant);
    private static readonly Regex ClockTime = new(
        @"\A(?:0?[1-9]|1[0-2]):[0-5][0-9]\z", RegexOptions.CultureInvariant);

    private static async Task TryRecoverMissingClocksAsync(NativeResult primary, Size size, byte[] gray,
        string root, string host, CancellationToken token)
    {
        if (!primary.Available || primary.Lines.Count is < 6 or > 256 ||
            (primary.TextAngle is double angle && (!double.IsFinite(angle) || Math.Abs(angle) > 1)) ||
            !File.Exists(Path.Combine(root, TranslationRuntimeTrust.InterruptedLineModel))) return;

        int cellsRead = 0;
        var verifiedReads = new List<(Size Size, byte[] Pixels, Response First, Response Second)>();
        foreach (NativeLine line in primary.Lines)
        {
            token.ThrowIfCancellationRequested();
            if (line.Words.Count != 2 || !NumericDate.IsMatch(line.Words[0].Text) ||
                line.Words[1].Text is not ("AM" or "PM") ||
                line.Text != line.Words[0].Text + " " + line.Words[1].Text) continue;
            RectangleF date = line.Words[0].Bounds, period = line.Words[1].Bounds;
            RectangleF frame = new(Point.Empty, size);
            if (!Valid(date, frame) || !Valid(period, frame) ||
                Math.Abs(date.Top - period.Top) > 3 || Math.Abs(date.Bottom - period.Bottom) > 3) continue;
            var crop = Rectangle.FromLTRB((int)Math.Ceiling(date.Right), (int)Math.Floor(Math.Min(date.Top, period.Top)) - 2,
                (int)Math.Floor(period.Left), (int)Math.Ceiling(Math.Max(date.Bottom, period.Bottom)) + 2);
            if (crop.Width is < 24 or > 48 || crop.Height is < 12 or > 22 || !frame.Contains(crop) ||
                (!line.RecognitionClipBounds.IsEmpty && !line.RecognitionClipBounds.Contains(crop)) ||
                line.ExcludedGraphicBounds.IntersectsWith(crop) ||
                primary.ProtectedGraphics.Any(((RectangleF)crop).IntersectsWith) ||
                primary.Lines.Any(other => !ReferenceEquals(other, line) && other.Bounds.IntersectsWith(crop)))
                continue;

            // Anchor the gap to a date/time column already recognized elsewhere.
            if (primary.Lines.Count(other => other.Words.Count == 3 &&
                Math.Abs(other.Words[0].Bounds.Left - date.Left) <= 3 &&
                Math.Abs(other.Words[0].Bounds.Top - date.Top) <= 160 &&
                Math.Abs(other.Words[2].Bounds.Left - period.Left) <= 4 &&
                NumericDate.IsMatch(other.Words[0].Text) && ClockTime.IsMatch(other.Words[1].Text) &&
                other.Words[2].Text is "AM" or "PM") < 2) continue;
            byte[] pixels = CopyFragmentedCrop(crop, size, gray, token);
            var sorted = (byte[])pixels.Clone();
            Array.Sort(sorted);
            int background = sorted[sorted.Length / 2];
            if (background < 145 || !HasClockInk(pixels, crop.Width, background - 35)) continue;
            int whiteLevel = background - 5;
            for (int index = 0; index < pixels.Length; index++)
                pixels[index] = (byte)Math.Min(255, (pixels[index] * 255 + whiteLevel / 2) / whiteLevel);

            if (++cellsRead > 3) break;
            // Explorer often repeats a timestamp. Reuse the two-model read
            // only when this cell has the exact same prepared clock pixels.
            var cached = verifiedReads.Find(read => read.Size == crop.Size && read.Pixels.AsSpan().SequenceEqual(pixels));
            Response? first = cached.First ?? await ReadLocalAsync(crop.Size, pixels, root, host, null, null,
                token, ReadMode.LineAnchor).ConfigureAwait(false);
            if (ReadFocusedRow(first, crop, independent: false) is not { Words.Count: 1 } clock ||
                !ClockTime.IsMatch(clock.Text)) continue;
            var padded = new Rectangle(crop.Location, new Size(IndependentFocusedRowWidth, crop.Height));
            Response? second = cached.Second ?? await ReadLocalAsync(padded.Size, PadFocusedRow(pixels, crop.Size), root, host, null, null,
                token, ReadMode.InterruptedLine).ConfigureAwait(false);
            if (ReadFocusedRow(second, padded, independent: true) is not { Words.Count: 1 } proof ||
                clock.Text != proof.Text || !Valid(clock.Words[0].Bounds, crop) || !Valid(proof.Words[0].Bounds, crop)) continue;
            RectangleF overlap = RectangleF.Intersect(clock.Words[0].Bounds, proof.Words[0].Bounds);
            if (overlap.Width < crop.Width * .45 || overlap.Height < 5) continue;

            token.ThrowIfCancellationRequested();
            if (cached.First is null) verifiedReads.Add((crop.Size, pixels, first!, second!));
            line.Words.Insert(1, clock.Words[0]);
            line.Text = string.Join(" ", line.Words.Select(word => word.Text));
            RecordRecovery(primary, new Response("missing-clock", null, [first!.Rows[0], second!.Rows[0]]));
        }
    }

    private static bool HasClockInk(byte[] pixels, int width, int threshold)
    {
        int ink = 0, left = width, right = -1;
        for (int index = 0; index < pixels.Length; index++)
        {
            if (pixels[index] >= threshold) continue;
            int x = index % width;
            left = Math.Min(left, x);
            right = Math.Max(right, x);
            ink++;
        }
        return left >= 1 && right < width - 1 && right - left >= width / 2 &&
            ink >= width && ink <= pixels.Length * .45;
    }
}
