#nullable enable
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // A standalone Windows list has a nested border and an optional scrollbar.
    // Its aligned timestamps or tags can split into entire columns in OCR.
    // Read the opaque text surface as a single native editor, retaining the
    // original result unless every row is reproduced on a common glyph grid.
    internal static bool TryNativeList(TextRecognitionResult result, Bitmap image, CancellationToken token)
    {
        int w = image.Width, h = image.Height;
        if (w < 224 || h < 104 || result.Lines.Count < 4) return false;
        int At(int x, int y) => image.GetPixel(x, y).ToArgb();
        int edge = At(0, 0), rim = At(1, 1), paper = At(2, 2);
        if (edge == rim || (uint)edge >> 24 != 255 || (uint)rim >> 24 != 255 ||
            At(w-1, h-1) != edge || At(w-2, h-2) != rim || At(2, h-3) != paper) return false;
        token.ThrowIfCancellationRequested();
        int end = w-2;
        while (end > w-42 && At(end-1, 2) != paper) end--;
        // On light controls the inner frame and the editing paper may
        // coincide. Identify the scrollbar by both uninterrupted rails
        // before excluding it. A blank top row alone is insufficient.
        if (paper == rim)
        {
            if (end == w-2 || end <= w-42) return false;
            int rail = At(end, 2);
            for (int y = 2; y < h-2; y++)
                if (At(end, y) != rail || At(w-3, y) != rail) return false;
            end--;
        }
        if (end < 222 || end != w-2 && (w-end is < 10 or >= 42 || At(end, 2) != rim)) return false;
        for (int x = 1; x < w-1; x++)
            if (At(x, 0) != edge || At(x, h-1) != edge ||
                At(x, 1) != rim || At(x, h-2) != rim) return false;
        for (int y = 2; y < h-2; y++)
            if (At(0, y) != edge || At(w-1, y) != edge || At(1, y) != rim ||
                At(w-2, y) != rim || At(end, y) != rim) return false;

        var viewport = Rectangle.FromLTRB(2, 2, end, h-2);
        var staged = new TextRecognitionResult { Available = true };
        static RectangleF Shift(RectangleF r, int d) => new(r.X+d, r.Y+d, r.Width, r.Height);
        foreach (var line in result.Lines)
        {
            if (!viewport.Contains(Rectangle.Ceiling(line.Bounds))) return false;
            var local = new TextLineRegion { Text = line.Text, Bounds = Shift(line.Bounds, -2) };
            foreach (var word in line.Words)
                local.Words.Add(new TextWordRegion { Text = word.Text, Bounds = Shift(word.Bounds, -2) });
            staged.Lines.Add(local);
        }
        using var crop = image.Clone(viewport, PixelFormat.Format32bppArgb);
        if (!TryNativeEditor(staged, crop, token) && !TryFixedListRows(staged, crop, token)) return false;
        foreach (var line in staged.Lines)
        {
            line.Bounds = Shift(line.Bounds, 2);
            foreach (var word in line.Words) word.Bounds = Shift(word.Bounds, 2);
        }

        // A short number or descender may be classified as an icon.
        // Outside a verified timestamp, require that both native OCR
        // and the full raster proof independently read the same word
        // and that the mark covers only a fraction of that word.
        bool IsVerifiedText(RectangleF mark)
        {
            foreach (var line in staged.Lines)
            foreach (var word in line.Words)
            {
                if (!RectangleF.Inflate(word.Bounds, 1, 1).Contains(mark)) continue;
                if (word == line.Words[0] && word.Text.Contains(':') &&
                    word.Text.All(c => char.IsAsciiDigit(c) || c is ':' or '.')) return true;
                // An inline numeric label may have been marked as an icon.
                // Require its entire spelling twice at the same coordinates.
                if (word.Text.Length is >= 2 and <= 10 && word.Text.EndsWith(':') &&
                    word.Text[..^1].All(char.IsAsciiDigit) && word.Bounds.IntersectsWith(mark) &&
                    result.Lines.Any(original => original.Words.Any(native =>
                        native.Text == word.Text && native.Bounds.Contains(mark) &&
                        RectangleF.Inflate(native.Bounds, 2, 2).Contains(word.Bounds)))) return true;
                if (mark.Width * 2 < word.Bounds.Width && word.Text.Count(char.IsAsciiLetter) >= 4 &&
                    result.Lines.Any(original => original.Words.Any(native =>
                        native.Text == word.Text && native.Bounds.Contains(mark)))) return true;
            }
            return false;
        }
        var proven = result.ProtectedGraphics.Where(IsVerifiedText).ToHashSet();
        if (!CoversOriginal(result, staged.Lines, numericCells: proven)) return false;
        token.ThrowIfCancellationRequested();
        result.ProtectedGraphics.RemoveAll(proven.Contains);
        result.Lines.Clear();
        result.Lines.AddRange(staged.Lines);
        result.IsCodeLayout = false;
        result.Text = staged.Text;
        return true;
    }

    // Compact multiline controls can have only two blank pixels between
    // baselines, and a timestamp alone doesn't imply source code. Cluster
    // OCR fragments by row to propose line spacing. Require exact measured
    // font height and a full raster match, including each missing fragment.
    private static bool TryFixedListRows(TextRecognitionResult staged, Bitmap crop, CancellationToken token)
    {
        var centers = staged.Lines.Select(l => l.Bounds.Top + l.Bounds.Height / 2).Order().ToArray();
        var rows = new System.Collections.Generic.List<float>();
        foreach (float center in centers)
            if (rows.Count == 0 || center - rows[^1] >= 6) rows.Add(center);
        if (rows.Count < 4) return false;
        // Blank lines between sections have no OCR rectangles. Use the
        // typical gap to estimate how many physical baselines were crossed.
        var gaps = rows.Skip(1).Select((y, i) => y - rows[i]).Order().ToArray();
        float typical = gaps[gaps.Length / 2];
        int intervals = gaps.Sum(gap => Math.Max(1, (int)Math.Round(gap / typical)));
        int step = (int)Math.Round((rows[^1] - rows[0]) / intervals);
        if (step is < 8 or > 32 || step * (intervals + 1) > crop.Height ||
            rows.Any(center => Math.Abs(Math.IEEERemainder(center - rows[0], step)) > 3)) return false;
        // The first row starts directly on the inner paper for a list,
        // one scanline below the rim for a native multiline edit control.
        return TryNativeEditor(staged, crop, token, step, 1, allowListGap: true) ||
               TryNativeEditor(staged, crop, token, step, 0, allowListGap: true);
    }
}
