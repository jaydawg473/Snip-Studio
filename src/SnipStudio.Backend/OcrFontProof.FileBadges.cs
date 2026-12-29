#nullable enable
using System;
using System.Drawing;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // A single-color app tile can look like "a" to OCR. Leaving it in the
    // source inflates the font estimate and paints over the icon during edits.
    // Never discard the first token just because the second looks like a file.
    internal static void SeparateFileBadges(TextRecognitionResult result, Bitmap image, CancellationToken token)
    {
        static bool Filename(string value) => value.Length is >= 5 and <= 160 &&
            Regex.IsMatch(value, @"\.[a-zA-Z0-9]{1,10}\z");
        static float Mid(RectangleF box) => box.Top + box.Height / 2;
        var frame = new Rectangle(Point.Empty, image.Size);
        var files = result.Lines.Where(l => Filename(l.Text) && l.Words.Count > 0).ToArray();
        if (files.Length == 0) return;
        bool changed = false;
        foreach (var row in result.Lines.Where(l => l.Words.Count > 0 && l.Words[0].Text.Length is 1 or 2 &&
            l.ExcludedGraphicBounds.IsEmpty && l.RecognitionClipBounds.IsEmpty &&
            l.Words.All(w => w.Footprint == null)).Take(160).ToArray())
        {
            token.ThrowIfCancellationRequested();
            if (result.ProtectedGraphics.Count >= 512) break;
            var prefix = row.Words[0];
            var mark = prefix.Bounds;
            if (mark.Width is < 9 or > 36 || mark.Height is < 10 or > 40) continue;
            bool joined = row.Words.Count > 1;
            if (joined && (!Filename(row.Text) || !row.Text.StartsWith(prefix.Text + " ", StringComparison.Ordinal))) continue;
            float tolerance = Math.Max(5, mark.Height * .32f);
            var label = joined ? row : files.FirstOrDefault(f => f.Bounds.Left - mark.Right is >= 2 and <= 32 &&
                Math.Abs(Mid(f.Bounds) - Mid(mark)) <= tolerance);
            if (label == null) continue;
            var start = label.Words[joined ? 1 : 0].Bounds;
            if (start.Left - mark.Right is < 2 or > 32 || Math.Abs(Mid(start) - Mid(mark)) > tolerance ||
                start.Height * .8 > mark.Height || mark.Height > start.Height * 2.3) continue;
            Rectangle probe = Rectangle.Intersect(frame, Rectangle.FromLTRB((int)Math.Floor(mark.Left) - 2,
                (int)Math.Floor(mark.Top) - 2, Math.Min((int)start.Left, (int)Math.Ceiling(mark.Right) + 2),
                (int)Math.Ceiling(mark.Bottom) + 2));
            if (probe.Width < 10 || probe.Height < 10 || Crop(image, row, probe) is not { } icon ||
                Math.Abs(icon.W - mark.Width) > 2 || Math.Abs(icon.H - mark.Height) > 2 ||
                result.Lines.Any(l => l != row && l.Bounds.IntersectsWith(icon.Area))) continue;
            var area = icon.Area;
            byte[] pixels = TextRecognition.ReadPixels(image, area);
            bool sheet = HasDocumentBadge(area, pixels);
            bool besideSize = sheet && result.Lines.Any(other =>
                other.Bounds.Left > label.Bounds.Right && Math.Abs(Mid(other.Bounds) - Mid(start)) < 5 &&
                StorageSize.IsMatch(other.Text));
            if (!besideSize && (!(sheet || IsAppTile(area, pixels)) ||
                !RepeatedBadgeCore(image, area, files, start, frame, sheet))) continue;

            if (!result.ProtectedGraphics.Contains(area)) result.ProtectedGraphics.Add(area);
            if (joined)
            {
                row.Text = row.Text[(prefix.Text.Length + 1)..];
                row.Words.RemoveAt(0);
                row.Bounds = row.Words.Select(w => w.Bounds).Aggregate(RectangleF.Union);
            }
            else result.Lines.Remove(row);
            if (label.ExcludedGraphicBounds.IsEmpty) label.ExcludedGraphicBounds = area;
            changed = true;
        }
        if (changed) result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
    }

    private static bool IsAppTile(Rectangle area, byte[] pixels)
    {
        if (area.Width < 11 || Math.Abs(area.Width - area.Height) > 2) return false;
        int solid = 0;
        for (int i = 0; i < pixels.Length; i += 4)
            if (Math.Max(pixels[i], Math.Max(pixels[i+1], pixels[i+2])) -
                Math.Min(pixels[i], Math.Min(pixels[i+1], pixels[i+2])) >= 55) solid++;
        return solid * 2 >= area.Width * area.Height;
    }

    private static bool RepeatedBadgeCore(Bitmap image, Rectangle area, TextLineRegion[] files,
        RectangleF start, Rectangle frame, bool sheet)
    {
        // Ignore only the outer antialiased border blended into the selected row.
        Rectangle core = Rectangle.Inflate(area, -2, -2);
        var sample = TextRecognition.ReadPixels(image, core);
        int examined = 0;
        foreach (var file in files)
        {
            var word = file.Words.Take(2).FirstOrDefault(w => Math.Abs(w.Bounds.Left - start.Left) <= 3);
            if (word == null || Math.Abs(word.Bounds.Top - start.Top) < area.Height) continue;
            if (++examined > 12) break;
            // Fractional scaling can change the thickness of a page border.
            // Accept a second independently verified page at this indentation.
            var other = Rectangle.Round(file.ExcludedGraphicBounds);
            if (sheet && !other.IsEmpty && !area.IntersectsWith(other) && frame.Contains(other) &&
                Math.Abs(other.Left - area.Left) <= 1 && Math.Abs(other.Width - area.Width) <= 1 &&
                Math.Abs(other.Height - area.Height) <= 1 &&
                HasDocumentBadge(other, TextRecognition.ReadPixels(image, other))) return true;
            var copy = core;
            copy.Y += (int)Math.Round(word.Bounds.Top + word.Bounds.Height/2 - start.Top - start.Height/2);
            for (int offset = -2; offset <= 2; offset++)
            {
                Rectangle test = copy;
                test.Offset(0, offset);
                if (frame.Contains(test) && !area.IntersectsWith(test) &&
                    sample.AsSpan().SequenceEqual(TextRecognition.ReadPixels(image, test))) return true;
            }
        }
        return false;
    }

    // Small document glyph with a uniform page, outline, and solid colored tab
    // projecting to the left. A number, letter or ordinary bullet is not a tab.
    private static bool HasDocumentBadge(Rectangle a, byte[] pixels)
    {
        int width = a.Width, height = a.Height;
        if (width < 10 || height <= width || height > 2 * width) return false;
        int At(int x, int y) => BitConverter.ToInt32(pixels, 4 * (y * width + x));
        int border = At(width - 1, 0), page = At(width - 3, 2);
        if (border == page || border == At(0, 0)) return false;
        for (int x = 2; x < width; x++)
            if (At(x, 0) != border || At(x, height - 1) != border) return false;
        int heightOfBand = 0, color = 0;
        for (int y = 1; y < height - 1; y++)
        {
            if (At(width - 1, y) != border) return false;
            if (At(width - 3, y) != page)
            {
                // At fractional DPI one horizontal rule can occupy two rows.
                if (y != 1 && y != height - 2 || At(0, y) != At(0, 0)) return false;
                for (int x = 2; x < width; x++) if (At(x, y) != border) return false;
                continue;
            }
            if (At(0, y) == At(0, 0)) continue;
            if (heightOfBand == 0) color = At(0, y);
            if (y < height / 3 || At(0, y) != color || color == page || color == border) return false;
            for (int x = 1; x < width * 2 / 3; x++) if (At(x, y) != color) return false;
            heightOfBand++;
        }
        return heightOfBand >= 3 && heightOfBand <= height / 2;
    }

    // Verify the entire run in its own pixels. Dotted identifiers can contain
    // real letters (notably release channels), so a numeric parse isn't proof.
    private static void VerifyFileVersions(TextRecognitionResult result, Bitmap image, CancellationToken token)
    {
        var candidates = result.Lines.Where(l => l.Words.Count == 1 && l.Words[0].Footprint == null &&
            l.Text.Length is >= 7 and <= 120 && l.Text == l.Words[0].Text &&
            l.Bounds.Width is > 20 and < 1024 && l.Bounds.Height is >= 6 and <= 30 &&
            Regex.IsMatch(l.Text, @"\.[a-zA-Z0-9]{1,10}\z") && l.Text.Count(c => c == '.') >= 2)
            .Take(48).ToArray();
        if (candidates.Length == 0) return;
        var frame = new Rectangle(Point.Empty, image.Size);
        using var canvas = new Bitmap(1100, Cell);
        using var g = Graphics.FromImage(canvas);
        bool changed = false;
        int probes = 0;
        foreach (var line in candidates)
        {
            token.ThrowIfCancellationRequested();
            string alternative = Regex.Replace(line.Text, @"(?<![\da-zA-Z])[0-9OIl]{1,6}(?:\.[0-9OIl]{1,6}){1,4}(?![\da-zA-Z])",
                m => m.Value.Any(char.IsAsciiDigit) ? m.Value.Replace('O', '0').Replace('I', '1').Replace('l', '1') : m.Value);
            if (alternative == line.Text) continue;
            var box = Rectangle.Intersect(frame, Rectangle.FromLTRB((int)Math.Floor(line.Bounds.Left) - 2,
                (int)Math.Floor(line.Bounds.Top) - 3, (int)Math.Ceiling(line.Bounds.Right) + 3,
                (int)Math.Ceiling(line.Bounds.Bottom) + 3));
            if (box.Width < 10 || box.Height < 8 || result.ProtectedGraphics.Any(b => b.IntersectsWith(box)) ||
                result.Lines.Any(l => l != line && l.Bounds.IntersectsWith(box)) ||
                Crop(image, line, box) is not { } strip) continue;
            if (probes++ >= 24) break;
            // First try the common UI face, keeping the probe bounded even
            // on large lists of build artifacts.
            foreach (int size in Enumerable.Range(9, 16).OrderBy(n => Math.Abs(n * .9 - strip.H)).Take(5))
            {
                using var font = new Font("Segoe UI", size, GraphicsUnit.Pixel);
                if (CellMatches(strip, line.Text, font, canvas, g)) break;
                if (!CellMatches(strip, alternative, font, canvas, g)) continue;
                line.Text = line.Words[0].Text = alternative;
                line.Bounds = line.Words[0].Bounds = strip.Area;
                changed = true;
                break;
            }
        }
        if (changed) result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
    }
}
