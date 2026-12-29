#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace SnipStudio;

internal static class OcrBinaryGlyphs
{
    // The filename shape only limits work. Test both readings of one stem
    // against the whole token, including the position of the extension.
    internal static void Recover(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!result.Available || result.IsCodeLayout || result.HasUncertainClippedText ||
            result.Lines.Count is 0 or > 256 || !(Math.Abs(result.TextAngle ?? 0) <= .25)) return;

        var frame = new Rectangle(Point.Empty, source.Size);
        var changes = new List<(TextLineRegion Row, string Alternate, bool Tie)>();
        int remaining = 4;
        foreach (var row in result.Lines)
        {
            token.ThrowIfCancellationRequested();
            if (remaining == 0) break;
            if (row.Words.Count != 1 || row.Words[0].Text != row.Text || row.Words[0].Footprint != null ||
                !string.IsNullOrEmpty(row.AlternativeSpelling) || Alternate(row.Text) is not string other) continue;
            var word = row.Words[0].Bounds;
            if (!(word.Width is >= 20 and <= 420 && word.Height is >= 7 and <= 28) ||
                !((RectangleF)frame).Contains(word) || !RectangleF.Inflate(word, 2, 2).Contains(row.Bounds) ||
                !RectangleF.Inflate(row.Bounds, 2, 2).Contains(word)) continue;
            var crop = Rectangle.Inflate(Rectangle.Round(word), 4, 4);
            if (!frame.Contains(crop) || !row.RecognitionClipBounds.IsEmpty && !row.RecognitionClipBounds.Contains(crop) ||
                result.ProtectedGraphics.Any(g => g.IntersectsWith(crop)) ||
                result.Lines.Any(line => line.ExcludedGraphicBounds.IntersectsWith(crop) ||
                    line != row && (line.Bounds.IntersectsWith(crop) || line.Words.Any(w => w.Bounds.IntersectsWith(crop)))))
                continue;
            remaining--;
            try
            {
                var proof = Compare(source, crop, row.Text, other, token);
                if (proof.Alternate) changes.Add((row, other, proof.Original));
            }
            catch (Exception error) when (error is ArgumentException or ExternalException)
            {
                // Leave the original intact when the rasterizer cannot complete both comparisons.
            }
        }

        token.ThrowIfCancellationRequested();
        bool changed = false;
        foreach (var (row, alternate, tie) in changes)
        {
            if (tie)
            {
                if (!PreferSoftwareTerm(result, row, alternate))
                {
                    row.AlternativeSpelling = alternate;
                    continue;
                }
                row.AlternativeSpelling = row.Text;
            }
            row.Text = row.Words[0].Text = alternate;
            changed = true;
        }
        if (changed)
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
    }

    // Context breaks a proven raster tie only in a process or file listing.
    // A bare word, code sample or part number has no such convention. Keep the
    // provider spelling for review even when the conventional form ranks first.
    internal static bool PreferSoftwareTerm(TextRecognitionResult result, TextLineRegion row, string alternate)
    {
        if (result.IsCodeLayout || alternate != Alternate(row.Text)) return false;
        int dot = alternate.IndexOf('.');
        string component = alternate[(dot + 1)..^4];
        if (component is not ("API" or "CLI" or "DI" or "GUI" or "IO" or "IPC" or "UI" or "WMI"))
            return false;
        if (result.Lines.Any(other => other != row &&
            (other.Text == row.Text || other.Text == alternate))) return false;

        var label = row.Bounds;
        bool OnRow(TextLineRegion field) => field.Bounds.Height > 0 &&
            Math.Abs(label.Top + label.Bottom - field.Bounds.Top - field.Bounds.Bottom) <= label.Height * .8;
        foreach (var cell in result.Lines)
        {
            if (cell == row || !OnRow(cell) || cell.Bounds.IntersectsWith(label)) continue;
            if (cell.Text.Length is > 0 and <= 10 && cell.Text.All(char.IsAsciiDigit) &&
                result.Lines.Any(h => h.Bounds.Bottom < label.Top &&
                    (h.Text.Equals("PID", StringComparison.OrdinalIgnoreCase) ||
                     h.Text.Equals("Process ID", StringComparison.OrdinalIgnoreCase)) &&
                    Math.Abs(h.Bounds.Left - cell.Bounds.Left) <= Math.Max(5 * label.Height, h.Bounds.Width)) &&
                result.Lines.Any(f => OnRow(f) && (OcrFontProof.StorageSize.IsMatch(f.Text) ||
                    f.Text.Length > 1 && f.Text.EndsWith('%') && char.IsAsciiDigit(f.Text[0]))))
                return true;
            if (OcrFontProof.StorageSize.IsMatch(cell.Text) && result.Lines.Any(peer =>
                peer != row && !OnRow(peer) && Math.Abs(peer.Bounds.Left - label.Left) <= label.Height &&
                (peer.Text.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                 peer.Text.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))))
                return true;
        }
        return false;
    }

    private static string? Alternate(string text)
    {
        if (text.Length is < 8 or > 64 || !char.IsAsciiLetter(text[0]) ||
            !(text.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
              text.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))) return null;
        int dot = text.IndexOf('.'), end = text.Length - 4;
        if (dot < 1 || end - dot - 1 is < 2 or > 4 || !char.IsAsciiLetterOrDigit(text[dot - 1])) return null;
        for (int i = 1; i < dot; i++)
            if (!char.IsAsciiLetterOrDigit(text[i]) && text[i] is not ('-' or '_')) return null;
        int stem = -1;
        for (int i = dot + 1; i < end; i++)
        {
            if (!char.IsAsciiLetter(text[i])) return null;
            if (text[i] is not ('I' or 'l')) continue;
            if (stem >= 0) return null;
            stem = i;
        }
        return stem < 0 ? null : text[..stem] + (text[stem] == 'I' ? 'l' : 'I') + text[(stem + 1)..];
    }

    private static (bool Original, bool Alternate) Compare(Bitmap source, Rectangle crop,
        string original, string alternate, CancellationToken token)
    {
        byte[] pixels = TextRecognition.ReadPixels(source, crop);
        int paper = BitConverter.ToInt32(pixels);
        var ink = Ink(pixels, crop.Width, paper, out int pen);
        if (ink.IsEmpty || Math.Abs(Color.FromArgb(pen).G - Color.FromArgb(paper).G) < 75) return default;

        using var model = new Bitmap(crop.Width + 56, 64);
        using var draw = Graphics.FromImage(model);
        using var brush = new SolidBrush(Color.FromArgb(pen));
        using var format = OcrFontProof.CreateProofFormat();
        bool first = false, second = false;
        bool edgeOriginal = false, edgeAlternate = false;
        int[]? observed = null;
        foreach (string family in new[] { "Segoe UI", "Tahoma", "Arial", "Calibri", "Consolas" })
        for (int size = Math.Max(9, ink.Height - 1); size <= Math.Min(32, ink.Height * 2); size++)
        {
            token.ThrowIfCancellationRequested();
            using var font = new Font(family, size, GraphicsUnit.Pixel);
            foreach (var mode in new[] { TextRenderingHint.AntiAliasGridFit, TextRenderingHint.ClearTypeGridFit })
            {
                draw.TextRenderingHint = mode;
                if (Math.Abs(draw.MeasureString(original, font, 2048, format).Width - ink.Width) > 12 &&
                    Math.Abs(draw.MeasureString(alternate, font, 2048, format).Width - ink.Width) > 12) continue;
                var a = Render(original, font);
                var b = Render(alternate, font);
                first |= a.Exact;
                second |= b.Exact;
                if (first && second) return (true, true);
                if (first || second || mode != TextRenderingHint.AntiAliasGridFit ||
                    a.Area.Size != ink.Size || a.Area != b.Area || !Gray(paper) || !Gray(pen) ||
                    Math.Abs(draw.MeasureString(original, font, 2048, format).Width -
                        draw.MeasureString(alternate, font, 2048, format).Width) > .01f) continue;
                observed ??= CopyInk(pixels, crop.Width, ink);
                var edge = CompareSharedEdges(observed, CopyInk(a.Pixels, model.Width, a.Area),
                    CopyInk(b.Pixels, model.Width, b.Area), ink.Width, paper, pen);
                edgeOriginal |= edge.Original;
                edgeAlternate |= edge.Alternate;
            }
        }
        // Only exact full-color matches participate in contextual tie handling.
        // Conflicting edge evidence retains the provider's reading.
        return (first, second || !first && edgeAlternate && !edgeOriginal);

        (bool Exact, byte[] Pixels, Rectangle Area) Render(string text, Font font)
        {
            draw.Clear(Color.FromArgb(paper));
            draw.DrawString(text, font, brush, 6, 4, format);
            draw.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
            byte[] rendered = TextRecognition.ReadPixels(model);
            var area = Ink(rendered, model.Width, paper, out _);
            if (area.Size != ink.Size) return (false, rendered, area);
            for (int y = 0; y < ink.Height; y++)
                if (!pixels.AsSpan(4 * ((ink.Top + y) * crop.Width + ink.Left), ink.Width * 4).SequenceEqual(
                    rendered.AsSpan(4 * ((area.Top + y) * model.Width + area.Left), ink.Width * 4)))
                    return (false, rendered, area);
            return (true, rendered, area);
        }
    }

    private static int[] CopyInk(byte[] pixels, int width, Rectangle area)
    {
        var source = MemoryMarshal.Cast<byte, int>(pixels.AsSpan());
        var copy = new int[area.Width * area.Height];
        for (int y = 0; y < area.Height; y++)
            source.Slice((area.Top + y) * width + area.Left, area.Width).CopyTo(copy.AsSpan(y * area.Width));
        return copy;
    }

    private static bool Gray(int argb) => argb >> 24 == -1 && (argb & 0xffffff) == (argb & 255) * 0x010101;

    // The same GDI+ diagonal can move one antialiasing level between draws.
    // Only allow that on shared, already-inked edges. The entire differing
    // letter and two columns on either side must match the winner exactly.
    internal static (bool Original, bool Alternate) CompareSharedEdges(ReadOnlySpan<int> source,
        ReadOnlySpan<int> a, ReadOnlySpan<int> b, int width, int paper, int pen)
    {
        if (width <= 0 || source.Length % width != 0 || source.Length != a.Length || a.Length != b.Length ||
            !Gray(paper) || !Gray(pen) || Math.Abs((paper & 255) - (pen & 255)) < 160) return default;
        int height = source.Length / width;
        int left = width, right = -1, votes = 0, rows = 0, lastRow = -1, support = 0, count = 0;
        bool original = true, alternate = true;
        Span<int> edges = stackalloc int[4];
        for (int i = 0; i < source.Length; i++)
        {
            int pixel = source[i], first = a[i], second = b[i];
            if (!Gray(pixel) || !Gray(first) || !Gray(second)) return default;
            if (first != second)
            {
                original &= pixel == first;
                alternate &= pixel == second;
                if (!original && !alternate) return default;
                left = Math.Min(left, i % width);
                right = Math.Max(right, i % width);
                if (Math.Abs((first & 255) - (second & 255)) < 80) continue;
                votes++;
                if (lastRow != i / width) { lastRow = i / width; rows++; }
                continue;
            }
            if (pixel == first)
            {
                if (pixel != paper) support++;
                continue;
            }
            if (count == edges.Length || pixel == paper || first == paper || pixel == pen || first == pen ||
                Math.Abs((pixel & 255) - (first & 255)) is < 8 or > 20) return default;
            edges[count++] = i;
        }
        if (count < 2 || support < count * 60 || votes < 8 || rows < 3 ||
            right - left + 1 > height || left < 2 || right >= width - 2) return default;
        foreach (int i in edges[..count])
        {
            int x = i % width, y = i / width;
            if (x >= left - 2 && x <= right + 2) return default;
            // Both levels must lie on the same stroke transition. Reject
            // isolated speckles or modified flat fills, including the paper.
            bool darker = false, lighter = false;
            for (int v = Math.Max(0, y - 1); v <= Math.Min(y + 1, height - 1); v++)
            for (int u = Math.Max(0, x - 1); u <= Math.Min(x + 1, width - 1); u++)
            {
                int j = v * width + u;
                if (source[j] != a[j] || a[j] != b[j]) continue;
                darker |= source[j] < Math.Min(source[i], a[i]);
                lighter |= source[j] > Math.Max(source[i], a[i]);
            }
            if (!darker || !lighter) return default;
        }
        return (original, alternate);
    }

    // A uniform opaque border is required on every side of each candidate.
    private static Rectangle Ink(byte[] buffer, int width, int paper, out int pen)
    {
        var pixels = MemoryMarshal.Cast<byte, int>(buffer.AsSpan());
        int height = pixels.Length / width, left = width, top = height, right = -1, bottom = -1;
        int contrast = 0;
        pen = paper;
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int pixel = pixels[y * width + x];
            if (pixel >> 24 != -1) return Rectangle.Empty;
            if (pixel == paper) continue;
            if (x == 0 || x == width - 1 || y == 0 || y == height - 1) return Rectangle.Empty;
            left = Math.Min(x, left);
            top = Math.Min(y, top);
            right = Math.Max(x, right);
            bottom = Math.Max(y, bottom);
            int delta = Math.Abs((pixel & 0xff00) - (paper & 0xff00));
            if (delta > contrast) { contrast = delta; pen = pixel; }
        }
        return right < 0 ? Rectangle.Empty : Rectangle.FromLTRB(left, top, right + 1, bottom + 1);
    }
}
