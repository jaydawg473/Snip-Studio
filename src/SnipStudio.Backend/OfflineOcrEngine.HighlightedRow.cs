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
    private const int IndependentFocusedRowWidth = 310;
    internal sealed record HighlightedFilenameRead(NativeLine Original, Rectangle Source, int Background);

    private static async Task TryRecoverHighlightedFilenameAsync(NativeResult primary, Size size, byte[] gray,
        string root, string host, CancellationToken token)
    {
        HighlightedFilenameRead? plan = FindHighlightedFilename(primary, size, gray, token);
        if (plan is null || !File.Exists(Path.Combine(root, TranslationRuntimeTrust.InterruptedLineModel))) return;

        Rectangle crop = plan.Source;
        byte[] pixels = CopyFragmentedCrop(crop, size, gray, token);
        int whiteLevel = plan.Background - 5;
        for (int index = 0; index < pixels.Length; index++)
            pixels[index] = (byte)Math.Min(255, (pixels[index] * 255 + whiteLevel / 2) / whiteLevel);

        Response? first = await ReadLocalAsync(crop.Size, pixels, root, host, null, null,
            token, ReadMode.LineAnchor).ConfigureAwait(false);
        if (ReadFocusedRow(first, crop, independent: false) is not NativeLine proposal ||
            !KeepsHighlightedFilenameAnchors(plan.Original.Text, proposal.Text)) return;

        // The second recognizer expects a wider physical line. Blank right
        // padding gives it that input without admitting the next table cell.
        var paddedSize = new Size(IndependentFocusedRowWidth, crop.Height);
        Response? second = await ReadLocalAsync(paddedSize, PadFocusedRow(pixels, crop.Size), root, host, null, null,
            token, ReadMode.InterruptedLine).ConfigureAwait(false);
        MergeHighlightedFilename(primary, plan, first, second, size, gray, token);
    }

    internal static HighlightedFilenameRead? FindHighlightedFilename(NativeResult primary, Size size, byte[] gray,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!primary.Available || primary.Lines.Count is < 6 or > 256 || !ValidEdgeRaster(size, gray) ||
            primary.TextAngle is double angle && (!double.IsFinite(angle) || Math.Abs(angle) > 1))
            return null;

        var frame = new Rectangle(Point.Empty, size);
        HighlightedFilenameRead? found = null;
        foreach (NativeLine line in primary.Lines)
        {
            token.ThrowIfCancellationRequested();
            RectangleF bounds = line.Bounds;
            if (!Valid(bounds, frame) || bounds.Height is < 8 or > 18 || bounds.Width is < 56 or > 242 ||
                !LooksLikeFracturedFilename(line)) continue;

            Rectangle crop = Rectangle.FromLTRB((int)Math.Floor(bounds.Left) - 3, (int)Math.Floor(bounds.Top) - 2,
                (int)Math.Ceiling(bounds.Right) + 11, (int)Math.Ceiling(bounds.Bottom));
            if (!frame.Contains(crop) || crop.Height is < 12 or > 22 || crop.Top < 3 || crop.Bottom > size.Height - 4 ||
                (!line.RecognitionClipBounds.IsEmpty && !line.RecognitionClipBounds.Contains(crop)) ||
                line.ExcludedGraphicBounds.IntersectsWith(crop) || primary.ProtectedGraphics.Any(((RectangleF)crop).IntersectsWith))
                continue;

            int gutterEnd = size.Width;
            bool hasNeighbor = false;
            foreach (NativeLine other in primary.Lines)
            {
                if (ReferenceEquals(other, line)) continue;
                if (other.Bounds.IntersectsWith(crop) || other.ExcludedGraphicBounds.IntersectsWith(crop))
                { hasNeighbor = false; break; }
                RectangleF next = other.Bounds;
                if (next.Left < crop.Right || Math.Abs(bounds.Top - next.Top) > 4 || Math.Abs(bounds.Bottom - next.Bottom) > 5)
                    continue;
                gutterEnd = Math.Min(gutterEnd, (int)Math.Floor(next.Left));
                if (Valid(next, frame) && next.Width >= 16) hasNeighbor = true;
            }
            if (!hasNeighbor || gutterEnd - crop.Right < 36 ||
                !TryReadHighlightBackground(crop, gutterEnd, size, gray, out int background) ||
                ReadHighlightedInk(crop, size, gray, background) is not Rectangle ink ||
                Math.Abs(ink.Left - bounds.Left) > 4 || Math.Abs(ink.Right - bounds.Right) > 7)
                continue;

            if (found is not null) return null;
            found = new HighlightedFilenameRead(line, crop, background);
        }
        return found;
    }

    internal static bool MergeHighlightedFilename(NativeResult primary, HighlightedFilenameRead plan,
        Response? first, Response? second, Size size, byte[] gray, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Rectangle source = plan.Source;
        var padded = new Rectangle(source.Location, new Size(IndependentFocusedRowWidth, source.Height));
        if (FindHighlightedFilename(primary, size, gray, token) != plan ||
            ReadFocusedRow(first, source, independent: false) is not NativeLine line ||
            ReadFocusedRow(second, padded, independent: true) is not NativeLine proof ||
            !String.Equals(line.Text, proof.Text, StringComparison.Ordinal) ||
            !KeepsHighlightedFilenameAnchors(plan.Original.Text, line.Text) ||
            !ValidateHighlightedFilenameInk(line, proof, plan, size, gray, out RectangleF bounds))
            return false;

        token.ThrowIfCancellationRequested();
        line.Bounds = bounds;
        line.RecognitionClipBounds = source;
        line.ExcludedGraphicBounds = plan.Original.ExcludedGraphicBounds;
        primary.Lines[primary.Lines.IndexOf(plan.Original)] = line;
        RecordRecovery(primary, new Response("highlighted-filename", null, [first!.Rows[0], second!.Rows[0]]));
        primary.RecoveryPasses++;
        return true;
    }

    private static bool LooksLikeFracturedFilename(NativeLine line)
    {
        if (line.Words.Count is < 3 or > 8 || line.Text.Length is < 12 or > 96 ||
            line.Text.Contains("...", StringComparison.Ordinal) || line.Text.Contains('\u2026') ||
            line.Text.Any(char.IsControl) || IsHighlightedFilename(line.Text)) return false;
        string first = line.Words[0].Text;
        return HighlightedFilenamePrefix(first) >= 4 && first.Count(character => character == '.') >= 2 &&
            first.Count(char.IsAsciiDigit) >= 2;
    }

    private static int HighlightedFilenamePrefix(string name)
    {
        int length = 0;
        while (length < name.Length && char.IsAsciiLetter(name[length])) length++;
        return length < name.Length && name[length] is '-' or '_' ? length : 0;
    }

    private static bool IsHighlightedFilename(string text)
    {
        if (text.Length is < 12 or > 96 || text.Contains("...", StringComparison.Ordinal) ||
            text.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not (' ' or '-' or '_' or '.')))
            return false;
        int extension = text.LastIndexOf('.');
        return extension > 0 && text.Length - extension is >= 3 and <= 6 &&
            text.AsSpan(extension + 1).ToString().All(char.IsAsciiLetter);
    }

    private static bool KeepsHighlightedFilenameAnchors(string original, string proposed)
    {
        if (!IsHighlightedFilename(proposed)) return false;
        int prefix = HighlightedFilenamePrefix(original);
        if (prefix < 4 || !proposed.StartsWith(original[..(prefix + 1)], StringComparison.Ordinal)) return false;
        string prior = new(original.Where(char.IsAsciiLetterOrDigit).ToArray());
        string next = new(proposed.Where(char.IsAsciiLetterOrDigit).ToArray());
        string priorDigits = new(prior.Where(char.IsAsciiDigit).ToArray());
        string nextDigits = new(next.Where(char.IsAsciiDigit).ToArray());
        if (next.Length < prior.Length || next.Length - prior.Length > 4 ||
            nextDigits.Length - priorDigits.Length is < 0 or > 2 ||
            CountSharedInOrder(priorDigits, nextDigits) != priorDigits.Length) return false;
        int shared = CountSharedInOrder(prior, next);
        return shared >= prior.Length - 2 && shared * 100 >= next.Length * 82;
    }

    private static bool TryReadHighlightBackground(Rectangle crop, int gutterEnd, Size size,
        byte[] gray, out int background)
    {
        int first = crop.Right + 5;
        int second = Math.Min(gutterEnd - 13, crop.Right + 37);
        int middle = crop.Top + crop.Height / 2;
        background = gray[middle * size.Width + first];
        if (background is < 185 or > 235) return false;

        for (int y = crop.Top; y < crop.Bottom; y++)
            if (!Uniform(y, first, background, 9) || !Uniform(y, second, background, 9)) return false;
        return HasWhiteEdge(crop.Top - 2, -1) && HasWhiteEdge(crop.Bottom + 2, 1);

        bool HasWhiteEdge(int start, int direction)
        {
            for (int step = 0; step < 6; step++, start += direction)
            {
                if (start < 0 || start >= size.Height) break;
                if (Uniform(start, first, 255, 7) && Uniform(start, second, 255, 7)) return true;
            }
            return false;
        }

        bool Uniform(int y, int x, int value, int tolerance)
        {
            int matching = 0;
            for (int column = x; column < x + 12; column++)
                if (Math.Abs(gray[y * size.Width + column] - value) <= tolerance) matching++;
            return matching >= 11;
        }
    }

    private static Rectangle? ReadHighlightedInk(Rectangle crop, Size size, byte[] gray, int background)
    {
        int left = crop.Right, right = crop.Left, top = crop.Bottom, bottom = crop.Top, count = 0;
        int cutoff = background - 40;
        for (int x = crop.Left; x < crop.Right; x++)
            for (int y = crop.Top; y < crop.Bottom; y++)
            {
                if (gray[y * size.Width + x] >= cutoff) continue;
                left = Math.Min(left, x); right = Math.Max(right, x + 1);
                top = Math.Min(top, y); bottom = Math.Max(bottom, y + 1);
                count++;
            }
        int area = crop.Width * crop.Height;
        if (count * 100 < area * 7 || count * 100 > area * 45 || left <= crop.Left || right >= crop.Right ||
            top <= crop.Top || bottom - top is < 7 or > 17 || (right - left) * 100 < crop.Width * 68)
            return null;
        return Rectangle.FromLTRB(left, top, right, bottom);
    }

    private static byte[] PadFocusedRow(byte[] pixels, Size source)
    {
        byte[] padded = new byte[IndependentFocusedRowWidth * source.Height];
        Array.Fill(padded, (byte)255);
        for (int y = 0; y < source.Height; y++)
            Buffer.BlockCopy(pixels, y * source.Width, padded, y * IndependentFocusedRowWidth, source.Width);
        return padded;
    }

    private static NativeLine? ReadFocusedRow(Response? response, Rectangle source, bool independent)
    {
        int highestAgreement = independent ? 6 : 10;
        if (response is null || response.Kind != (independent ? "gap-row" : "gap-anchor") ||
            response.Panel?.ToRectangle() != new RectangleF(0, 0, source.Width, source.Height) ||
            response.Rows is not { Length: >= 1 and <= 4 } || (independent && response.Rows.Length != 1) ||
            response.Rows.Any(row => row is null || row.Agreement < 2 || row.Agreement > highestAgreement) ||
            response.Rows.Sum(row => row.Agreement) > highestAgreement)
            return null;

        Row winner = response.Rows[0];
        return winner.Confidence >= .98 &&
            (independent || !response.Rows.Skip(1).Any(other => other.Agreement >= winner.Agreement - 1))
            ? ReadInterruptedRow(winner, source, independent ? 4 : 6, highestAgreement) : null;
    }

    private static bool ValidateHighlightedFilenameInk(NativeLine first, NativeLine second, HighlightedFilenameRead plan,
        Size size, byte[] gray, out RectangleF bounds)
    {
        bounds = RectangleF.Empty;
        if (first.Words.Count != second.Words.Count || first.Words.Count is < 1 or > 8 ||
            ReadHighlightedInk(plan.Source, size, gray, plan.Background) is not Rectangle ink) return false;

        RectangleF source = plan.Source;
        for (int index = 0; index < first.Words.Count; index++)
        {
            var left = first.Words[index];
            var right = second.Words[index];
            RectangleF overlap = RectangleF.Intersect(left.Bounds, right.Bounds);
            if (left.Text != right.Text || !Valid(left.Bounds, source) || !Valid(right.Bounds, source) ||
                overlap.Width < Math.Min(left.Bounds.Width, right.Bounds.Width) * .75f ||
                overlap.Height < Math.Min(left.Bounds.Height, right.Bounds.Height) * .7f ||
                !HasInterruptedWordInk(left.Bounds, size, gray))
                return false;
            bounds = bounds.IsEmpty ? left.Bounds : RectangleF.Union(bounds, left.Bounds);
        }
        return Math.Abs(bounds.Left - ink.Left) <= 4 && Math.Abs(bounds.Right - ink.Right) <= 4 &&
            RectangleF.Inflate(bounds, 2, 3).Contains(ink);
    }
}
