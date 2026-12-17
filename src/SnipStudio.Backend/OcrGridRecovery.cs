using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SnipStudio;

internal static class OcrGridRecovery
{
    private const int Padding = 10;
    private const int Scale = 2;

    internal sealed record Grid(int[] X, int[] Y)
    {
        internal Rectangle Cell(int column, int row) =>
            Rectangle.FromLTRB(X[column] + 1, Y[row] + 1, X[column + 1], Y[row + 1]);

        internal (int Column, int Row) Locate(RectangleF bounds) =>
            (Array.FindIndex(X, edge => edge > bounds.Left + bounds.Width / 2) - 1,
             Array.FindIndex(Y, edge => edge > bounds.Top + bounds.Height / 2) - 1);
    }

    // One bounded pass over a padded, rule-free copy. A full grid can have
    // entire numeric columns missing, with no recognized neighbors to anchor them.
    internal static async Task<int> RecoverAsync(Bitmap source, TextRecognitionResult primary, int maximumDimension,
        Func<Bitmap, Size, CancellationToken, Task<TextRecognitionResult>> read, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Size padded = new(source.Width + Padding * 2, source.Height + Padding * 2);
        if (!primary.Available || primary.Lines.Count is < 8 or > 512 ||
            source.Width < 320 || source.Height < 120 || (long)padded.Width * padded.Height > 2_000_000 ||
            Math.Max(padded.Width, padded.Height) > maximumDimension / Scale ||
            Math.Abs(primary.TextAngle ?? 0) > 2) return 0;

        byte[] pixels = TextRecognition.ReadPixels(source);
        Grid grid = Detect(pixels, source.Size, token);
        if (grid == null) return 0;

        TextRecognitionResult second;
        using (var prepared = new Bitmap(padded.Width * Scale, padded.Height * Scale, PixelFormat.Format32bppArgb))
        {
            DrawCells(source, pixels, grid, prepared, token);
            second = await read(prepared, padded, token).ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
        TextRecognition.RecordRecoveryRead(primary, second);
        if (!second.Available || Math.Abs(second.TextAngle ?? 0) > 2 || second.Lines.Count > 512 ||
            second.Lines.Sum(line => (long)line.Words.Count) > 4096) return 0;

        var planned = new List<TextLineRegion>(primary.Lines);
        var conflicts = new List<(TextLineRegion Old, TextLineRegion New, Rectangle Cell)>();
        int recovered = 0;
        foreach (var line in second.Lines)
        {
            token.ThrowIfCancellationRequested();
            // Windows sometimes puts a trailing number into the preceding
            // description. Partition by word centers before comparing cells.
            var words = line.Words.Where(word => !string.IsNullOrWhiteSpace(word.Text))
                .Select(word => new TextWordRegion { Text = word.Text, Bounds = Offset(word.Bounds) });
            foreach (var group in words.GroupBy(word => grid.Locate(word.Bounds)))
            {
                token.ThrowIfCancellationRequested();
                if (planned.Count >= 2048) return 0;
                var (column, row) = group.Key;
                if (column < 0 || row < 0) continue;
                Rectangle cell = grid.Cell(column, row);
                var bounds = group.Select(word => word.Bounds).Aggregate(RectangleF.Union);
                if (!((RectangleF)cell).Contains(bounds) || bounds.Height < 3 ||
                    primary.ProtectedGraphics.Any(graphic => graphic.IntersectsWith(bounds)) ||
                    !HasVisibleInk(pixels, source.Width, cell, bounds)) continue;

                string text = group.Count() == line.Words.Count ? line.Text : string.Join(" ", group.Select(word => word.Text));
                if (string.IsNullOrWhiteSpace(text) || !text.Any(char.IsLetterOrDigit)) continue;
                var candidate = new TextLineRegion { Bounds = bounds, Text = text, RecognitionClipBounds = cell };
                candidate.Words.AddRange(group);
                var existing = planned.Where(old => old.Bounds.IntersectsWith(bounds)).ToArray();
                if (existing.Length == 0)
                {
                    planned.Add(candidate);
                    recovered++;
                }
                else if (existing.Length > 1 && existing.All(item => item.ExcludedGraphicBounds.IsEmpty &&
                    item.RecognitionClipBounds.IsEmpty && grid.Locate(item.Bounds) == group.Key &&
                    Math.Abs(item.Bounds.Top - bounds.Top) <= 3) &&
                    text.Contains('-') && !text.Contains(' '))
                {
                    var ordered = existing.OrderBy(item => item.Bounds.Left).ToArray();
                    string combined = string.Concat(ordered.Select(item => item.Text));
                    if (combined.Replace('I', 'l') != text.Replace('I', 'l') ||
                        ordered.Zip(ordered.Skip(1), (a, b) => b.Bounds.Left - a.Bounds.Right).Any(gap => gap > 3))
                        continue;
                    foreach (var item in existing) planned.Remove(item);
                    if (combined == text)
                        planned.Add(candidate);
                    else
                    {
                        var joined = new TextLineRegion { Text = combined, Bounds = bounds, RecognitionClipBounds = cell };
                        joined.Words.Add(new TextWordRegion { Text = combined, Bounds = bounds });
                        planned.Add(joined);
                        if (conflicts.Count < 64 && cell.Width <= 720 && cell.Height <= 80)
                            conflicts.Add((joined, candidate, cell));
                    }
                    recovered++;
                }
                else if (existing.Length == 1 && grid.Locate(existing[0].Bounds) == group.Key &&
                    ExtendsFragment(existing[0], candidate))
                {
                    planned[planned.IndexOf(existing[0])] = candidate;
                    recovered++;
                }
                else if (existing.Length == 1 && existing[0].Text != text &&
                    existing[0].ExcludedGraphicBounds.IsEmpty && existing[0].RecognitionClipBounds.IsEmpty &&
                    existing[0].Text.Length >= 3 && text.Length >= 3 && conflicts.Count < 64 &&
                    grid.Locate(existing[0].Bounds) == group.Key && SameRun(existing[0].Bounds, bounds) &&
                    cell.Width <= 720 && cell.Height <= 80)
                    conflicts.Add((existing[0], candidate, cell));
            }
        }
        if (conflicts.Count >= 2)
            recovered += await ConfirmConflictsAsync(source, pixels, conflicts, planned, primary,
                maximumDimension, read, token).ConfigureAwait(false);
        recovered += CheckClippedLabels(planned, grid, pixels, source.Size, token);
        token.ThrowIfCancellationRequested();
        primary.DetectedGrid = grid;
        if (recovered == 0) return 0;
        primary.Lines.Clear();
        primary.Lines.AddRange(planned.OrderBy(line => grid.Locate(line.Bounds).Row)
            .ThenBy(line => grid.Locate(line.Bounds).Column)
            .ThenBy(line => line.Bounds.Top).ThenBy(line => line.Bounds.Left));
        primary.Text = string.Join(Environment.NewLine, primary.Lines.Select(line => line.Text));
        return recovered;
    }

    // An image can end at the baseline, cutting off every descender.
    // Use complete glyphs from this image only when the entire visible
    // raster agrees, including the spaces. Never extrapolate a number or ID.
    internal static int CheckClippedLabels(List<TextLineRegion> lines, Grid grid, byte[] pixels,
        Size size, CancellationToken token)
    {
        int count = 0;
        if (grid.Y[^1] != size.Height) return 0;
        foreach (var line in lines.Where(item => item.Bounds.Bottom >= size.Height - 7).ToArray())
        {
            token.ThrowIfCancellationRequested();
            var (column, row) = grid.Locate(line.Bounds);
            if (column < 0 || row != grid.Y.Length - 2 || line.Text.Length is < 9 or > 64 ||
                !line.ExcludedGraphicBounds.IsEmpty || line.Words.Count < 2 ||
                line.Text.Any(ch => !char.IsLetter(ch) && ch is not (' ' or '-' or ':')) ||
                line.Bounds.Width is < 45 or > 380 || line.Bounds.Height is < 7 or > 20 ||
                string.Join(" ", line.Words.Select(w => w.Text)) != line.Text) continue;
            var cell = grid.Cell(column, row);
            var area = Rectangle.Round(line.Bounds);
            area.Inflate(1, 0);
            if (!cell.Contains(area)) continue;
            string match = null;
            var votes = new HashSet<int>();
            foreach (var other in lines)
            {
                var (x, y) = grid.Locate(other.Bounds);
                if (x != column || y < 0 || y >= row || other.Text.Length != line.Text.Length ||
                    other.Bounds.Height < line.Bounds.Height + 2 ||
                    Math.Abs(other.Bounds.Left - line.Bounds.Left) > 1 ||
                    Math.Abs(other.Bounds.Right - line.Bounds.Right) > 1 ||
                    Math.Abs(other.Bounds.Top - grid.Y[y] - (line.Bounds.Top - grid.Y[row])) > 1 ||
                    !other.ExcludedGraphicBounds.IsEmpty) continue;
                int dy = grid.Y[y] - grid.Y[row];
                if (area.Top + dy < 0 || !MatchesRaster(area, dy)) continue;
                if (match != null && match != other.Text) { votes.Clear(); break; }
                match = other.Text;
                votes.Add(y);
            }
            if (votes.Count < 2 || match == line.Text ||
                !line.Text.Zip(match, (a,b) => a == b || (a,b) is ('o','p') or ('a','q') or ('v','y')).All(ok => ok))
                continue;
            var corrected = new TextLineRegion { Text = match, Bounds = line.Bounds, RecognitionClipBounds = cell };
            int offset = 0;
            foreach (var word in line.Words)
            {
                corrected.Words.Add(new TextWordRegion { Text = match.Substring(offset, word.Text.Length),
                    Bounds = word.Bounds, Footprint = word.Footprint });
                offset += word.Text.Length + 1;
            }
            lines[lines.IndexOf(line)] = corrected;
            count++;
        }
        return count;

        bool MatchesRaster(Rectangle area, int dy)
        {
            int ink = 0;
            for (int y = area.Top; y < area.Bottom; y++)
            for (int x = area.Left; x < area.Right; x++)
            {
                int a = Gray(pixels, size.Width, x, y), b = Gray(pixels, size.Width, x, y + dy);
                if (Math.Abs(a - b) > 12) return false;
                if (a < 150) ink++;
            }
            return ink >= 32;
        }
    }

    private static bool SameRun(RectangleF original, RectangleF alternative)
    {
        var overlap = RectangleF.Intersect(original, alternative);
        return overlap.Width >= original.Width * .9f &&
            overlap.Height >= Math.Max(original.Height, alternative.Height) * .6f &&
            Math.Abs(original.Left - alternative.Left) <= 4;
    }

    // Compare a second scale only for conflicting cells, in one bounded strip.
    // Do not rewrite an ID from a single alternative reading or infer a value
    // from neighboring rows. Keep punctuation and significant spaces intact.
    private static async Task<int> ConfirmConflictsAsync(Bitmap source, byte[] pixels,
        List<(TextLineRegion Old, TextLineRegion New, Rectangle Cell)> conflicts, List<TextLineRegion> planned,
        TextRecognitionResult primary, int maximumDimension,
        Func<Bitmap, Size, CancellationToken, Task<TextRecognitionResult>> read, CancellationToken token)
    {
        const int scale = 3;
        int width = conflicts.Max(pair => pair.Cell.Width) + 2 * Padding;
        if (width * scale > maximumDimension) return 0;
        int limit = Math.Min(maximumDimension / scale, 800_000 / width);
        int height = Padding;
        var slots = new List<Rectangle>();
        foreach (var pair in conflicts)
        {
            if (height + pair.Cell.Height + Padding > limit) break;
            slots.Add(new Rectangle(Padding, height, pair.Cell.Width, pair.Cell.Height));
            height += pair.Cell.Height + Padding;
        }
        if (slots.Count < 2) return 0;
        using var strip = new Bitmap(width * scale, height * scale);
        using (Graphics graphics = Graphics.FromImage(strip))
        {
            graphics.Clear(Color.White);
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            for (int i = 0; i < slots.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                DrawCell(graphics, source, pixels, conflicts[i].Cell, slots[i].Location, scale);
            }
        }
        var check = await read(strip, new Size(width, height), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        TextRecognition.RecordRecoveryRead(primary, check);
        if (!check.Available || Math.Abs(check.TextAngle ?? 0) > 2 || check.Lines.Count > 256) return 0;
        int changes = 0;
        for (int i = 0; i < slots.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var (old, candidate, cell) = conflicts[i];
            // A wrapped heading may lose its second line on pass two. Only
            // repair spurious gaps if the third read sees the same letters.
            foreach (var line in check.Lines.Where(line => line.Words.Count == 1 &&
                ((RectangleF)slots[i]).Contains(line.Bounds) && line.Text.All(char.IsLetter)))
            {
                var mapped = line.Bounds;
                mapped.Offset(cell.X - slots[i].X, cell.Y - slots[i].Y);
                var split = planned.FirstOrDefault(item => item.Text.Contains(' ') &&
                    item.Text.Replace(" ", "") == line.Text && item.ExcludedGraphicBounds.IsEmpty &&
                    item.RecognitionClipBounds.IsEmpty && ((RectangleF)cell).Contains(item.Bounds) &&
                    SameRun(item.Bounds, mapped) && Math.Abs(item.Bounds.Right - mapped.Right) <= 2 &&
                    item.Words.Zip(item.Words.Skip(1), (a, b) => b.Bounds.Left - a.Bounds.Right).All(gap => gap <= 2));
                if (split == null || split == old) continue;
                var joined = new TextLineRegion { Text = line.Text, Bounds = mapped, RecognitionClipBounds = cell };
                joined.Words.Add(new TextWordRegion { Text = line.Text, Bounds = mapped });
                planned[planned.IndexOf(split)] = joined;
                changes++;
            }
            var index = planned.IndexOf(old);
            if (index < 0) continue;
            var expected = candidate.Bounds;
            expected.Offset(slots[i].X - cell.X, slots[i].Y - cell.Y);
            var third = check.Lines.FirstOrDefault(line =>
                Math.Abs(line.Bounds.Left - expected.Left) <= 3 &&
                Math.Abs(line.Bounds.Top - expected.Top) <= 3 &&
                ((RectangleF)slots[i]).Contains(line.Bounds));
            if (third == null) continue;
            bool full = Math.Abs(third.Bounds.Right - expected.Right) <= 4;
            if (full && old.Words.Count == 1 && third.Words.Count == 1 &&
                CorroboratesLetterShapes(old.Text, candidate.Text, third.Text))
            {
                var corrected = new TextLineRegion { Text = third.Text, Bounds = old.Bounds, RecognitionClipBounds = cell };
                corrected.Words.Add(new TextWordRegion { Text = third.Text, Bounds = old.Bounds });
                planned[index] = corrected;
                changes++;
                continue;
            }
            if (!full || third.Text != candidate.Text || !KeepsSeparators(old.Text, candidate.Text) ||
                !PreservesNumbers(old.Text, candidate.Text))
            {
                if (ConfirmWords(old, candidate, third, slots[i], cell, pixels, source.Width) is { } reviewed)
                {
                    planned[index] = reviewed;
                    changes++;
                }
                continue;
            }
            planned[index] = candidate;
            changes++;
        }
        return changes;
    }

    internal static bool CorroboratesLetterShapes(string original, string second, string third)
    {
        if (third == original || original.Length != second.Length || original.Length != third.Length) return false;
        for (int i = 0; i < original.Length; i++)
        {
            if (original[i] == second[i] && original[i] == third[i]) continue;
            if (original[i] is not ('l' or 'I') || second[i] is not ('l' or 'I') ||
                third[i] != 'l' || (original[i] != 'l' && second[i] != 'l')) return false;
        }
        return true;
    }

    private static bool PreservesNumbers(string before, string after)
    {
        // Never substitute or drop a recognized digit in a quantity or ID.
        // New digits may be recovered from letters, e.g. a D read as a zero.
        int offset = 0;
        foreach (char digit in before.Where(char.IsDigit))
        {
            int match = after.IndexOf(digit, offset);
            if (match < 0) return false;
            offset = match + 1;
        }
        return before.Any(char.IsLetter) || before.Where(char.IsDigit).SequenceEqual(after.Where(char.IsDigit));
    }

    private static bool KeepsSeparators(string before, string after)
    {
        int offset = 0;
        foreach (char ch in before)
        {
            if (ch is not (',' or '.' or '-' or '/' or '"' or ':' or '*' or '+')) continue;
            int match = after.IndexOf(ch, offset);
            if (match < 0 && ch == '.' && after.Contains(':') && !before.Any(char.IsDigit)) continue;
            if (match < 0) return false;
            offset = match + 1;
        }
        return true;
    }

    // Small runs of identical asterisks often appear as a quote plus a
    // single star. Require two reads of the suffix and measure the actual
    // repeated strokes in the space between the original words.
    internal static string ReadMarker(byte[] pixels, int width, Rectangle gap, string token)
    {
        if (gap.Width is < 9 or > 90 || gap.Height is < 7 or > 28 ||
            gap.Left < 0 || gap.Top < 0 || gap.Right > width || (long)gap.Bottom * width * 4 > pixels.Length)
            return null;
        string suffix = token.TrimStart('"', '\'', '*');
        if (!token.Contains('*') || suffix.Length is < 1 or > 8 || !suffix.All(char.IsLetter)) return null;
        int paper = Gray(pixels, width, gap.Left, gap.Top);
        if (paper < 180) return null;
        int[] strokes = new int[gap.Width];
        for (int x = 0; x < gap.Width; x++)
        for (int y = 0; y < gap.Height; y++)
            if (Gray(pixels, width, gap.Left + x, gap.Top + y) < paper - 70) strokes[x] |= 1 << y;
        int left = Array.FindIndex(strokes, ink => ink != 0);
        if (left < 0) return null;
        int end = Array.IndexOf(strokes, 0, left);
        if (end < 0 || !strokes.Skip(end).Any(bits => System.Numerics.BitOperations.PopCount((uint)bits) >= gap.Height / 2))
            return null;
        int length = end - left;
        for (int pitch = 3; pitch <= 9; pitch++)
        {
            if (length % pitch != 0 || length / pitch is < 2 or > 8) continue;
            var glyph = strokes.AsSpan(left, pitch);
            if (glyph[0] == glyph[pitch / 2] || glyph[0] == 0 || glyph[0] != glyph[^1]) continue;
            int union = 0, cross = -1;
            foreach (int bits in glyph) { union |= bits; cross &= bits; }
            if (cross == 0 || union >= (1 << (gap.Height * 2 / 3)) ||
                System.Numerics.BitOperations.PopCount((uint)union) < 3) continue;
            int at = left + pitch;
            while (at < end && glyph.SequenceEqual(strokes.AsSpan(at, pitch))) at += pitch;
            if (at == end) return new string('*', length / pitch) + suffix;
        }
        return null;
    }

    // Reads can disagree elsewhere in a sentence. Preserve the original
    // punctuation, whitespace and geometry outside the corroborated words.
    internal static TextLineRegion ConfirmWords(TextLineRegion old, TextLineRegion second, TextLineRegion third,
        Rectangle slot, Rectangle cell, byte[] pixels = null, int width = 0)
    {
        if (old.Words.Count is < 2 or > 64 || !((RectangleF)cell).Contains(old.Bounds)) return null;
        var result = new TextLineRegion { Bounds = old.Bounds, RecognitionClipBounds = cell };
        var text = new System.Text.StringBuilder();
        int cursor = 0;
        for (int i = 0; i < old.Words.Count; i++)
        {
            var word = old.Words[i];
            int start = old.Text.IndexOf(word.Text, cursor, StringComparison.Ordinal);
            if (start < 0) return null;
            text.Append(old.Text, cursor, start - cursor);
            cursor = start + word.Text.Length;
            if (pixels != null && i > 0 && start > 0 && old.Text[start - 1] == ' ' &&
                word.Bounds.Left - old.Words[i - 1].Bounds.Right >= 9)
            {
                var gap = Rectangle.FromLTRB((int)Math.Ceiling(old.Words[i - 1].Bounds.Right),
                    (int)Math.Floor(old.Bounds.Top), (int)Math.Floor(word.Bounds.Left), (int)Math.Ceiling(old.Bounds.Bottom));
                var marker = second.Words.FirstOrDefault(w => w.Text.Contains('*') &&
                    gap.Contains((int)(w.Bounds.Left + w.Bounds.Width / 2), (int)(w.Bounds.Top + w.Bounds.Height / 2)));
                if (marker != null && cell.Contains(gap) && third.Words.Any(w => w.Text == marker.Text &&
                    Math.Abs(w.Bounds.Left - slot.Left - (marker.Bounds.Left - cell.Left)) <= 3) &&
                    ReadMarker(pixels, width, gap, marker.Text) is { } recovered)
                {
                    result.Words.Add(new TextWordRegion { Text = recovered, Bounds = marker.Bounds });
                    text.Append(recovered).Append(' ');
                }
            }
            if (i + 1 < old.Words.Count && word.Text.Any(char.IsDigit))
            {
                var right = old.Words[i + 1];
                var joined = RectangleF.Union(word.Bounds, right.Bounds);
                string compound = word.Text + "-" + right.Text;
                var shifted = joined;
                shifted.Offset(slot.X - cell.X, slot.Y - cell.Y);
                if (right.Bounds.Left - word.Bounds.Right is >= 0 and <= 9 &&
                    old.Text.AsSpan(cursor).StartsWith(" " + right.Text, StringComparison.Ordinal) &&
                    second.Words.Any(w => w.Text == compound && SameRun(joined, w.Bounds) &&
                        Math.Abs(joined.Right - w.Bounds.Right) <= 3) &&
                    third.Words.Any(w => w.Text == compound && SameRun(shifted, w.Bounds) &&
                        Math.Abs(shifted.Right - w.Bounds.Right) <= 3))
                {
                    result.Words.Add(new TextWordRegion { Text = compound, Bounds = joined });
                    text.Append(compound);
                    cursor += 1 + right.Text.Length;
                    i++;
                    continue;
                }
            }
            // Preserve the original case and digits. Restore spaces only
            // where separate boxes account for a complete dimension string.
            if (word.Text.Length >= 5 && word.Text.Count(c => c is 'x' or 'X' or '×') >= 2 &&
                word.Text.All(c => char.IsDigit(c) || c is 'x' or 'X' or '×' or '.' or ','))
            {
                var parts = second.Words.Where(w => word.Bounds.Contains(w.Bounds.Left + w.Bounds.Width / 2,
                    w.Bounds.Top + w.Bounds.Height / 2)).OrderBy(w => w.Bounds.Left).ToArray();
                if (parts.Length >= 5 && string.Equals(string.Concat(parts.Select(w => w.Text)), word.Text,
                        StringComparison.OrdinalIgnoreCase) &&
                    parts.Zip(parts.Skip(1), (a,b) => b.Bounds.Left - a.Bounds.Right).All(gap => gap >= 1))
                {
                    int at = 0;
                    foreach (var part in parts)
                    {
                        string value = word.Text.Substring(at, part.Text.Length);
                        if (at > 0) text.Append(' ');
                        text.Append(value);
                        result.Words.Add(new TextWordRegion { Text = value, Bounds = part.Bounds });
                        at += value.Length;
                    }
                    continue;
                }
            }
            var next = second.Words.FirstOrDefault(other => other.Text != word.Text &&
                other.Text.Length >= 3 && SameRun(word.Bounds, other.Bounds) &&
                Math.Abs(word.Bounds.Right - other.Bounds.Right) <= 3);
            if (next != null && KeepsSeparators(word.Text, next.Text) &&
                (PreservesNumbers(word.Text, next.Text) || (word.Text[0] == '8' && next.Text[0] == 'B' &&
                    word.Text[1..] == next.Text[1..] && word.Text[1..].TrimEnd(',', '.').All(char.IsUpper))) &&
                word.Text.Any(char.IsLetter) && next.Text.Any(char.IsLetter))
            {
                var expected = next.Bounds;
                expected.Offset(slot.X - cell.X, slot.Y - cell.Y);
                if (third.Words.Any(other => other.Text == next.Text && SameRun(expected, other.Bounds) &&
                    Math.Abs(expected.Right - other.Bounds.Right) <= 3))
                {
                    result.Words.Add(new TextWordRegion { Text = next.Text, Bounds = word.Bounds });
                    text.Append(next.Text);
                    continue;
                }
            }
            result.Words.Add(word);
            text.Append(word.Text);
        }
        result.Text = text.Append(old.Text, cursor, old.Text.Length - cursor).ToString();
        return result.Text == old.Text ? null : result;
    }

    private static RectangleF Offset(RectangleF bounds)
    {
        bounds.Offset(-Padding, -Padding);
        return bounds;
    }

    private static bool ExtendsFragment(TextLineRegion old, TextLineRegion candidate)
    {
        if (!old.ExcludedGraphicBounds.IsEmpty || !old.RecognitionClipBounds.IsEmpty ||
            string.IsNullOrWhiteSpace(old.Text) || !candidate.Text.StartsWith(old.Text, StringComparison.Ordinal))
            return false;
        var tolerance = candidate.Bounds;
        tolerance.Inflate(2, 2);
        return tolerance.Contains(old.Bounds) && candidate.Bounds.Right - old.Bounds.Right > old.Bounds.Height * .65f;
    }

    private static Grid Detect(byte[] pixels, Size size, CancellationToken token)
    {
        var columns = new int[size.Width];
        var rows = new int[size.Height];
        int light = 0;
        for (int y = 0; y < size.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < size.Width; x++)
            {
                int offset = (y * size.Width + x) * 4;
                if (pixels[offset + 3] != 255) return null;
                int green = pixels[offset + 1];
                if (green >= 180) light++;
                // Ignore colored header bars. Only nearly continuous neutral
                // rules can define the borders of a cell.
                if (green >= 170 || Math.Abs(pixels[offset] - green) > 12 ||
                    Math.Abs(pixels[offset + 2] - green) > 12) continue;
                columns[x]++;
                rows[y]++;
            }
        }
        if (light < size.Width * size.Height * .6) return null;
        int[] xEdges = Edges(columns, size.Height);
        int[] yEdges = Edges(rows, size.Width);
        if (xEdges.Length is < 4 or > 33 || yEdges.Length is < 6 or > 129 ||
            (xEdges.Length - 1) * (yEdges.Length - 1) > 1024) return null;
        return new Grid(xEdges, yEdges);
    }

    private static int[] Edges(int[] counts, int length)
    {
        var result = new List<int> { -1 };
        for (int index = 0; index < counts.Length; index++)
        {
            if (counts[index] < length * .8) continue;
            if (index - result[^1] < 8) result[^1] = index;
            else result.Add(index);
        }
        if (counts.Length - result[^1] >= 8) result.Add(counts.Length);
        return result.ToArray();
    }

    private static int Gray(byte[] pixels, int width, int x, int y)
    {
        int offset = (y * width + x) * 4;
        return (3 * pixels[offset + 2] + 6 * pixels[offset + 1] + pixels[offset]) / 10;
    }

    private static bool HasVisibleInk(byte[] pixels, int width, Rectangle cell, RectangleF bounds)
    {
        int background = Gray(pixels, width, cell.Left + 1, cell.Top + 1);
        Rectangle area = Rectangle.Intersect(cell, Rectangle.Ceiling(bounds));
        int left = area.Right, top = area.Bottom, right = -1, bottom = -1;
        for (int y = area.Top; y < area.Bottom; y++)
        for (int x = area.Left; x < area.Right; x++)
        {
            if (Math.Abs(Gray(pixels, width, x, y) - background) < 16) continue;
            left = Math.Min(left, x);
            right = Math.Max(right, x);
            top = Math.Min(top, y);
            bottom = y;
        }
        if (bottom - top < 2) return false;
        // A small square outline in a checkbox column can read as several
        // letters. Require four straight sides before treating it as graphics.
        if (right - left is >= 8 and <= 24 && Math.Abs(right - left - (bottom - top)) <= 1)
        {
            bool Ink(int x, int y) => Math.Abs(Gray(pixels, width, x, y) - background) >= 16;
            for (int x = left + 2; x <= right - 2; x++)
                if (!Ink(x, top) || !Ink(x, bottom)) return true;
            for (int y = top + 2; y <= bottom - 2; y++)
                if (!Ink(left, y) || !Ink(right, y)) return true;
            return false;
        }
        return true;
    }

    private static void DrawCells(Bitmap source, byte[] pixels, Grid grid, Bitmap destination, CancellationToken token)
    {
        using Graphics graphics = Graphics.FromImage(destination);
        graphics.Clear(Color.White);
        graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
        for (int row = 0; row < grid.Y.Length - 1; row++)
        {
            token.ThrowIfCancellationRequested();
            for (int column = 0; column < grid.X.Length - 1; column++)
            {
                Rectangle cell = grid.Cell(column, row);
                DrawCell(graphics, source, pixels, cell, new Point(cell.Left + Padding, cell.Top + Padding), Scale);
            }
        }
    }

    private static void DrawCell(Graphics graphics, Bitmap source, byte[] pixels, Rectangle cell, Point origin, int scale)
    {
        int background = Gray(pixels, source.Width, cell.Left + 1, cell.Top + 1);
        bool invert = background < 160;
        if (!invert && background <= 235)
        {
            // A pale highlighted header may still use white lettering.
            int lighter = 0, darker = 0;
            for (int y = cell.Top + 2; y < cell.Bottom - 2; y++)
            for (int x = cell.Left + 2; x < cell.Right - 2; x++)
            {
                int difference = Gray(pixels, source.Width, x, y) - background;
                if (difference >= 16) lighter++;
                if (difference <= -16) darker++;
            }
            invert = lighter >= 12 && lighter > darker * 3;
        }
        var inner = Rectangle.Inflate(cell, 0, invert ? -1 : -2);
        var target = new Rectangle(origin.X * scale, (origin.Y + inner.Y - cell.Y) * scale,
            inner.Width * scale, inner.Height * scale);
        if (!invert)
        {
            graphics.DrawImage(source, target, inner, GraphicsUnit.Pixel);
            return;
        }
        float gain = 255f / (255 - background);
        using var attributes = new ImageAttributes();
        attributes.SetColorMatrix(new ColorMatrix
        {
            Matrix00 = -gain, Matrix11 = -gain, Matrix22 = -gain,
            Matrix40 = gain, Matrix41 = gain, Matrix42 = gain
        });
        graphics.DrawImage(source, target, inner.X, inner.Y, inner.Width, inner.Height, GraphicsUnit.Pixel, attributes);
    }
}
