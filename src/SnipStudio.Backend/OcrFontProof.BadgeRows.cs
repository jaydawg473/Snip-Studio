#nullable enable
using System;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // An icon returned as a digit plus punctuation can be followed by just
    // the first word of a filename. Require a bordered sheet, a projecting
    // colored tab and a second copy of that shape in the same filename list.
    private static bool RepeatedPageTab(Bitmap image, Rectangle area, byte[] pixels,
        TextLineRegion[] files, RectangleF start, Rectangle frame, CancellationToken token)
    {
        int w = area.Width, h = area.Height;
        if (w is < 10 or > 28 || h <= w || h > 2 * w) return false;
        int At(int x, int y) => BitConverter.ToInt32(pixels, 4 * (y * w + x));
        int edge = At(w - 1, 0), page = At(w - 2, 1), paper = At(0, 0);
        if (edge == page || edge == paper) return false;
        int inset = 1;
        while (inset < 4 && At(inset, 0) == paper) inset++;
        for (int x = inset; x < w; x++)
            if (At(x, 0) != edge || At(x, h - 1) != edge) return false;
        int top = 0, depth = 0, tab = 0;
        for (int y = 1; y < h - 1; y++)
        {
            if (At(w - 1, y) != edge || At(w - 2, y) != page) return false;
            if (At(0, y) == paper)
            {
                if (At(inset, y) != edge) return false;
                continue;
            }
            if (depth == 0) { top = y; tab = At(0, y); }
            if (y != top + depth || At(0, y) != tab || At(1, y) != tab) return false;
            depth++;
        }
        if (top < h / 3 || depth < 3 || depth > h / 2 || tab == edge || tab == page) return false;
        var accent = Color.FromArgb(tab);
        if (accent.GetSaturation() < .25) return false;
        for (int x = 0; x < w * 2 / 3; x++)
            if (At(x, top) != tab || At(x, top + depth - 1) != tab) return false;

        var peers = files.Where(l => Math.Abs(l.Bounds.Left - start.Left) <= 2 &&
            Math.Abs(l.Bounds.Top - start.Top) > h).Take(16).ToArray();
        if (peers.Length < 3) return false;
        foreach (var file in peers)
        {
            token.ThrowIfCancellationRequested();
            int mid = (int)Math.Round(file.Bounds.Top + file.Bounds.Height / 2);
            for (int dy = -3; dy <= 3; dy++)
            {
                var other = new Rectangle(area.X, mid - h / 2 + dy, w, h);
                if (!frame.Contains(other) || other.IntersectsWith(area) ||
                    image.GetPixel(other.Right - 1, other.Top).ToArgb() != edge) continue;
                byte[] copy = TextRecognition.ReadPixels(image, other);
                int otherTab = BitConverter.ToInt32(copy, top * w * 4);
                if (otherTab == paper || otherTab == page || otherTab == edge) continue;
                int i = 0;
                for (; i < pixels.Length; i += 4)
                {
                    int expected = BitConverter.ToInt32(pixels, i);
                    if (BitConverter.ToInt32(copy, i) != (expected == tab ? otherTab : expected)) break;
                }
                if (i == pixels.Length) return true;
            }
        }
        return false;
    }

    private static bool RestoreBadgeFilename(TextRecognitionResult result, Bitmap image,
        TextLineRegion row, Rectangle icon, CancellationToken token)
    {
        var first = row.Words[1];
        int left = (int)Math.Floor(first.Bounds.Left) - 3;
        var box = Rectangle.FromLTRB(left, icon.Top - 1, image.Width, icon.Bottom + 2);
        if (left < icon.Right || box.Width is < 32 or > 1024 || box.Top < 0 || box.Bottom > image.Height ||
            result.ProtectedGraphics.Any(mark => mark.IntersectsWith(box) || mark.IntersectsWith(icon)) ||
            result.Lines.Any(l => l != row && (l.Bounds.IntersectsWith(box) || l.ExcludedGraphicBounds.IntersectsWith(box))) ||
            Crop(image, row, box) is not { } run || Math.Abs(run.Area.Left - first.Bounds.Left) > 2 ||
            run.Area.Right < first.Bounds.Right + run.H || run.H is < 6 or > 24) return false;

        // Decode the row independently. Neither a neighboring filename nor
        // the icon supplies characters or an extension. Retain the known word
        // and require a unique complete RGB render, including punctuation.
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
        using var canvas = new Bitmap(run.W + 64, Cell);
        using var draw = Graphics.FromImage(canvas);
        draw.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        using var brush = new SolidBrush(Gray(run.Pen));
        var budget = new WorkBudget();
        foreach (int px in Enumerable.Range(9, 16).OrderBy(px => Math.Abs(px - run.H * 1.1)).Take(6))
        {
            token.ThrowIfCancellationRequested();
            using var font = new Font("Segoe UI", px, GraphicsUnit.Pixel);
            var atlas = MakeAtlas(font, draw.TextRenderingHint, run.Paper, brush, format);
            string? value = Decode(run, atlas, text => text.StartsWith(first.Text + " ", StringComparison.Ordinal) &&
                Regex.IsMatch(text, @"\.[a-zA-Z0-9]{1,10}\z") &&
                VerifyCellColors(image, run, text, font, canvas, draw, format), budget, token);
            if (budget.Exhausted) return false;
            if (value == null || Words(run, value, font, draw, format) is not { Count: >= 2 } words ||
                Math.Abs(words[0].Bounds.Right - first.Bounds.Right) > 2) continue;
            row.Text = value;
            row.Bounds = run.Area;
            row.Words.Clear();
            row.Words.AddRange(words);
            return true;
        }
        return false;
    }
}
