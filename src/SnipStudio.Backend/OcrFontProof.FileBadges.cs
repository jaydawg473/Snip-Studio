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
        int restored = 0;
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
            if (joined && !row.Text.StartsWith(prefix.Text + " ", StringComparison.Ordinal)) continue;
            bool truncated = joined && !Filename(row.Text);
            if (truncated && (row.Words.Count != 2 || files.Length < 3 ||
                row.Words[1].Text.Length is < 3 or > 40 || !row.Words[1].Text.Any(char.IsLetter))) continue;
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
            if (truncated)
            {
                if (restored >= 6 || !RepeatedPageTab(image, area, pixels, files, start, frame, token)) continue;
                restored++;
                if (!RestoreBadgeFilename(result, image, row, area, token)) continue;
                row.ExcludedGraphicBounds = area;
                result.ProtectedGraphics.Add(area);
                changed = true;
                continue;
            }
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

    // An envelope has a closed border and two converging folds above an
    // otherwise empty body. Never treat the recognized letters as evidence.
    internal static bool HasEnvelopeBadge(Rectangle area, byte[] pixels)
    {
        int w = area.Width, h = area.Height;
        if (h < 10 || w <= h || w > 2 * h || w > 56 || pixels.Length != w * h * 4) return false;
        int At(int x, int y) => BitConverter.ToInt32(pixels, (w * y + x) * 4);
        int edge = At(w / 2, 0), fill = At(w / 2, h - 3);
        if (edge == fill) return false;
        int left = 0, right = w - 1;
        while (left <= 2 && At(left, h - 3) != edge) left++;
        while (right >= w - 3 && At(right, h - 3) != edge) right--;
        if (left > 2 || right < w - 3 || right - left < h) return false;
        for (int x = left; x <= right; x++)
            if (At(x, 0) != edge || At(x, h - 1) != edge) return false;
        int folds = 0, prior = 0;
        bool closed = false;
        for (int y = 1; y < h - 1; y++)
        {
            if (At(left, y) != edge || At(right, y) != edge) return false;
            int first = right, last = left, count = 0;
            for (int x = left + 1; x < right; x++)
            {
                int pixel = At(x, y);
                if (pixel == fill) continue;
                if (pixel != edge) return false;
                first = Math.Min(first, x);
                last = x;
                count++;
            }
            if (count == right - left - 1 && (y == 1 || y == h - 2)) continue;
            if (count == 0)
            {
                if (!closed && (folds < h / 3 || 2 * prior < right - left - 4)) return false;
                closed = true;
                continue;
            }
            int step = first - left;
            if (closed || y > h * 2 / 3 || count > 4 || Math.Abs(first + last - left - right) > 2 ||
                step < prior || step - prior > 3) return false;
            for (int x = first + 2; x <= last - 2; x++)
                if (At(x, y) != fill) return false;
            prior = step;
            folds++;
        }
        return closed;
    }

    // A title bar or editor tab can have just one icon. In this limited
    // location require the full document or envelope, including its outline.
    internal static void SeparateCaptionIcon(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        if (result.Lines.Count is < 2 or > 160 || result.ProtectedGraphics.Count >= 512) return;
        var first = result.Lines.OrderBy(l => l.Bounds.Top).First();
        if (first.Bounds.Top > 60) return;
        var row = result.Lines.Where(l => l.Words.Count > 0 && l.Words[0].Text.Length is >= 1 and <= 4 &&
            l.Words[0].Bounds.Left < 80 && l.Bounds.Top <= first.Bounds.Bottom)
            .MinBy(l => l.Bounds.Left);
        if (row == null || !row.ExcludedGraphicBounds.IsEmpty || !row.RecognitionClipBounds.IsEmpty ||
            row.Words.Any(w => w.Footprint != null)) return;
        var prefix = row.Words[0];
        var area = Rectangle.FromLTRB((int)Math.Floor(prefix.Bounds.Left), (int)Math.Floor(prefix.Bounds.Top),
            (int)Math.Ceiling(prefix.Bounds.Right), (int)Math.Ceiling(prefix.Bounds.Bottom));
        if (area.Height is < 10 or > 40 || area.Width is < 10 or > 56 || area.Left > area.Height * 3 ||
            !new Rectangle(Point.Empty, source.Size).Contains(area) ||
            result.Lines.Any(l => l != row && area.IntersectsWith(Rectangle.Round(l.Bounds)))) return;
        bool joined = row.Words.Count > 1;
        bool Neighbor(RectangleF b) => b.Left - area.Right is >= 3 and <= 36 &&
            Math.Abs(b.Top + b.Height / 2 - (area.Top + area.Height / 2f)) <= area.Height * .35;
        var caption = joined ? row : result.Lines.Where(l => l.Words.Count > 0 && Neighbor(l.Bounds))
            .MinBy(l => l.Bounds.Left);
        if (caption == null || !caption.ExcludedGraphicBounds.IsEmpty ||
            !Neighbor(caption.Words[joined ? 1 : 0].Bounds) ||
            joined && !caption.Text.StartsWith(prefix.Text + " ", StringComparison.Ordinal)) return;
        string text = joined ? caption.Text[(prefix.Text.Length + 1)..] : caption.Text;
        if (!text.Any(char.IsLetter)) return;
        token.ThrowIfCancellationRequested();
        byte[] pixels = TextRecognition.ReadPixels(source, area);
        if (!HasEnvelopeBadge(area, pixels) &&
            !(HasDocumentBadge(area, pixels) && Regex.IsMatch(text, @"\.[a-zA-Z0-9]{1,10}\z"))) return;
        if (joined)
        {
            caption.Text = text;
            caption.Words.RemoveAt(0);
            caption.Bounds = caption.Words.Select(w => w.Bounds).Aggregate(RectangleF.Union);
        }
        else result.Lines.Remove(row);
        caption.ExcludedGraphicBounds = area;
        if (!result.ProtectedGraphics.Contains(area)) result.ProtectedGraphics.Add(area);
        result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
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

    // Compare complete candidate filenames, including punctuation and spaces,
    // against the raster. A version-like string is not sufficient evidence.
    internal static void VerifyFileVersions(TextRecognitionResult result, Bitmap image, CancellationToken token)
    {
        var frame = new Rectangle(Point.Empty, image.Size);
        Bitmap? canvas = null;
        Graphics? g = null;
        int probes = 0;
        bool changed = false;
        try
        {
            foreach (var line in result.Lines)
            {
                token.ThrowIfCancellationRequested();
                if (probes >= 24) break;
                if (line.Words.Count is < 1 or > 16 || line.Words.Any(w => w.Footprint != null || w.Text.Contains(' ')) ||
                    line.Text.Length is < 7 or > 120 || line.Bounds.Width is <= 20 or >= 1024 ||
                    line.Bounds.Height is < 6 or > 30 || !line.Text.Contains('.') ||
                    !line.Text.Any(char.IsAsciiDigit) ||
                    !Regex.IsMatch(line.Text, @"\.[a-zA-Z0-9]{1,10}\z") ||
                    string.Join(" ", line.Words.Select(w => w.Text)) != line.Text) continue;

                var tight = Regex.Replace(line.Text, @" (?=[.-][a-zA-Z0-9])", "");
                string version = Regex.Replace(tight, @"(?<![\da-zA-Z])[0-9OIl]{1,6}(?:\.[0-9OIl]{1,6}){1,4}(?![\da-zA-Z])",
                    m => m.Value.Any(char.IsAsciiDigit) ? m.Value.Replace('O', '0').Replace('I', '1').Replace('l', '1') : m.Value);
                string suffix = Regex.Replace(version, @"(?<=\d[-_][A-Za-z])[Il](?=\.)", "1");
                if (suffix == line.Text) continue;
                var box = Rectangle.Intersect(frame, Rectangle.FromLTRB((int)Math.Floor(line.Bounds.Left) - 2,
                    (int)Math.Floor(line.Bounds.Top) - 3, (int)Math.Ceiling(line.Bounds.Right) + 3,
                    (int)Math.Ceiling(line.Bounds.Bottom) + 3));
                if (box.Width < 10 || box.Height < 8 || result.ProtectedGraphics.Any(b => b.IntersectsWith(box)) ||
                    result.Lines.Any(l => l != line && l.Bounds.IntersectsWith(box)) ||
                    Crop(image, line, box) is not { } strip) continue;
                probes++;
                canvas ??= new Bitmap(1100, Cell);
                if (g == null)
                {
                    g = Graphics.FromImage(canvas);
                    g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                }
                // Only collapse a gap if a fully rendered alternative proves
                // the source omits that gap. Preserve other words in the row.
                string[] variants = new[] { line.Text, tight, version, suffix }.Distinct().ToArray();
                // Some system controls use DrawString even alongside
                // TextRenderer controls. Compare all three color channels
                // for this second renderer before repairing a caption.
                using var format = StringFormat.GenericDefault;
                string? confirmed = null;
                foreach (int size in Enumerable.Range(9, 16).OrderBy(n => Math.Abs(n * .9 - strip.H)).Take(7))
                {
                    token.ThrowIfCancellationRequested();
                    using var font = new Font("Segoe UI", size, GraphicsUnit.Pixel);
                    foreach (string value in variants)
                    {
                        if (!CellMatches(strip, value, font, canvas, g) &&
                            !CellMatches(strip, value, font, canvas, g, transparent: true) &&
                            (strip.Area.Left < 2 || !VerifyCellColors(image, strip, value, font, canvas, g, format))) continue;
                        if (confirmed != null && confirmed != value) { confirmed = line.Text; break; }
                        confirmed = value;
                    }
                    if (confirmed != null) break;
                }
                if (confirmed == null || confirmed == line.Text) continue;

                for (int i = line.Words.Count - 1; i > 0; i--)
                {
                    var word = line.Words[i];
                    if (!Regex.IsMatch(word.Text, @"^[.-][A-Za-z0-9]")) continue;
                    var previous = line.Words[i-1];
                    previous.Bounds = RectangleF.Union(previous.Bounds, word.Bounds);
                    line.Words.RemoveAt(i);
                }
                string[] words = confirmed.Split(' ');
                for (int i = 0; i < words.Length; i++) line.Words[i].Text = words[i];
                line.Text = confirmed;
                line.Bounds = strip.Area;
                if (words.Length == 1) line.Words[0].Bounds = strip.Area;
                changed = true;
            }
        }
        finally
        {
            g?.Dispose();
            canvas?.Dispose();
            if (changed) result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
        }
    }
}
