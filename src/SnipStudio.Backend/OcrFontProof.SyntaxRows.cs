#nullable enable
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // Code layout fits gaps between word boxes without reading detached
    // ink at the top or bottom of the cell. Prove the pane on a staged
    // copy so a failed proof cannot disturb indentation or original words.
    private static void RecoverCodePunctuation(TextRecognitionResult result, Bitmap image, CancellationToken token)
    {
        static bool Candidate(char c) => c == ' ' || !char.IsAscii(c) && char.IsPunctuation(c);
        if (result.Lines.Count is < 4 or > 64 || !result.Lines.Any(l => l.Text.Any(Candidate)) ||
            result.Lines.Any(l => l.Text.Length is < 1 or > 200 || l.Words.Count > 200 ||
                !l.RecognitionClipBounds.IsEmpty || !l.ExcludedGraphicBounds.IsEmpty ||
                !string.IsNullOrEmpty(l.AlternativeSpelling) || l.Words.Any(w => w.Footprint != null))) return;
        token.ThrowIfCancellationRequested();
        var proof = new TextRecognitionResult { Available = true };
        proof.ProtectedGraphics.AddRange(result.ProtectedGraphics);
        foreach (var line in result.Lines)
        {
            var copy = new TextLineRegion { Text = line.Text, Bounds = line.Bounds };
            foreach (var word in line.Words)
                copy.Words.Add(new TextWordRegion { Text = word.Text, Bounds = word.Bounds });
            proof.Lines.Add(copy);
        }
        RecoverTextPane(proof, image, token);
        if (proof.Lines.Count != result.Lines.Count) return;

        var rows = result.Lines.ToArray();
        bool changed = false, replay = false;
        for (int i = 0; i < rows.Length; i++)
        {
            var line = proof.Lines[i];
            // Code rows use the first glyph's X for indentation on copy.
            // Keep indentation, letters, digits and ASCII punctuation.
            string before = rows[i].Text, after = line.Text.TrimStart(' ');
            if (before == after) continue;
            if (before.Length != after.Length || !rows[i].Bounds.IntersectsWith(line.Bounds) ||
                string.Join(" ", line.Words.Select(w => w.Text)) != after) return;
            for (int j = 0; j < before.Length; j++)
            {
                if (before[j] == after[j]) continue;
                if (!Candidate(before[j]) || !char.IsAscii(after[j]) || !char.IsPunctuation(after[j])) return;
                if (before[j] != ' ' || after[j] != '_') replay = true;
            }
            line.Text = after;
            rows[i] = line;
            changed = true;
        }
        if (!changed || !CoversOriginal(result, rows)) return;
        if (replay && !ReplayCodePunctuation(image,
            rows.Where((row, i) => row != result.Lines[i]).ToArray(), token)) return;
        token.ThrowIfCancellationRequested();
        result.Lines.Clear();
        result.Lines.AddRange(rows);
        result.Text = string.Join(Environment.NewLine, rows.Select(l => l.Text));
    }

    // When a gap contains other punctuation or OCR used a typographic
    // variant, also require one fixed-pitch font to reproduce every ARGB
    // pixel of every changed row, including real spaces and overhangs.
    private static bool ReplayCodePunctuation(Bitmap image, TextLineRegion[] rows, CancellationToken token)
    {
        var strips = new (Strip Run, Rectangle Box)[rows.Length];
        var frame = new Rectangle(Point.Empty, image.Size);
        for (int i = 0; i < rows.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var box = Rectangle.Inflate(Rectangle.Ceiling(rows[i].Bounds), 1, 1);
            if (box.Width > 1280 || box.Height > Cell || !frame.Contains(box) ||
                Crop(image, rows[i], box) is not { } run) return false;
            strips[i] = (run, box);
        }
        using var canvas = new Bitmap(strips.Max(s => s.Box.Width) + Cell, Cell);
        using var g = Graphics.FromImage(canvas);
        int height = strips.Max(s => s.Run.H);
        foreach (int size in Enumerable.Range(12, 16).OrderBy(n => Math.Abs(n - height)))
        foreach (string family in new[] { "Consolas", "Cascadia Mono", "Courier New", "Lucida Console" })
        {
            token.ThrowIfCancellationRequested();
            using var font = new Font(family, size, GraphicsUnit.Pixel);
            if (font.Name != family) continue;
            int pitch = CellWidth(g, "M", font);
            if (CellWidth(g, "iW ", font) != pitch * 3 ||
                strips.Any(s => Math.Abs(s.Run.Row.Text.Length * pitch - s.Run.W) > pitch)) continue;
            bool matched = true;
            foreach (var (run, box) in strips)
            {
                token.ThrowIfCancellationRequested();
                if (VerifyNativeInk(image, run, run.Row.Text, font, canvas, g, box)) continue;
                matched = false;
                break;
            }
            if (matched) return true;
        }
        return false;
    }

    // A highlighted editor row gives the height of a whole line, including
    // extra spacing above and below the font. Recover the common grid only
    // inside a bounded viewport. The tabs and status controls keep their
    // original text, word geometry and graphic exclusions.
    internal static void RecoverSyntaxRows(TextRecognitionResult result, Bitmap image, CancellationToken token)
    {
        int w = image.Width, h = image.Height;
        if (!result.Available || result.DetectedGrid != null || result.IsCaptionedDialog ||
            Math.Abs(result.TextAngle ?? 0) > 1) return;
        if (result.IsCodeLayout)
        {
            RecoverCodePunctuation(result, image, token);
            return;
        }
        if (w is < 220 or > 1920 || h is < 120 or > 1080 ||
            result.Lines.Count is < 6 or > 160 ||
            result.Lines.Count(l => l.Text.IndexOfAny(['[', ']', '(', ')', '=', ';', '{', '}']) >= 0) < 2) return;
        token.ThrowIfCancellationRequested();
        int paper = image.GetPixel(0, h / 2).ToArgb();
        if ((paper >>> 24) != 255 || image.GetPixel(w - 1, h / 2).ToArgb() != paper ||
            image.GetPixel(w - 1, 0).ToArgb() == paper || image.GetPixel(w - 1, h - 1).ToArgb() == paper) return;

        var pixels = TextRecognition.ReadPixels(image);
        int At(int x, int y) => BitConverter.ToInt32(pixels, 4 * (y * w + x));
        int top = h / 2, bottom = top;
        while (top > 0 && At(0, top - 1) == paper && At(w - 1, top - 1) == paper) top--;
        while (bottom < h && At(0, bottom) == paper && At(w - 1, bottom) == paper) bottom++;
        var pane = Rectangle.FromLTRB(0, top, w, bottom);
        if (top < 12 || h - bottom < 12 || pane.Height < 72 ||
            result.ProtectedGraphics.Any(p => p.IntersectsWith(pane))) return;
        var header = result.Lines.Where(l => l.Bounds.Bottom <= top).ToArray();
        var footer = result.Lines.Where(l => l.Bounds.Top >= bottom).ToArray();
        var original = new TextRecognitionResult();
        original.Lines.AddRange(result.Lines.Where(l => l.Bounds.IntersectsWith(pane)));
        if (header.Length == 0 || footer.Length == 0 || original.Lines.Count is < 4 or > 128 ||
            header.Length + original.Lines.Count + footer.Length != result.Lines.Count ||
            original.Lines.Any(l => !pane.Contains(Rectangle.Ceiling(l.Bounds)) ||
                !l.ExcludedGraphicBounds.IsEmpty || !string.IsNullOrEmpty(l.AlternativeSpelling) ||
                l.Words.Any(t => t.Footprint != null || !pane.Contains(Rectangle.Ceiling(t.Bounds))))) return;

        // The active line has a solid top edge spanning the viewport and
        // one uninterrupted right edge. Validate its full fill below.
        int active = top, left = 0, right = 0;
        for (; active < bottom; active++)
        {
            right = w;
            while (right > 7 * w / 8 && At(right - 1, active) == paper) right--;
            if (right <= 7 * w / 8) continue;
            left = right - 1;
            while (left > 0 && At(left - 1, active) == At(right - 1, active)) left--;
            if (right - left >= w * 3 / 4) break;
        }
        if (active >= bottom) return;
        int shade = At(left, active), end = active;
        while (end < bottom && At(right - 1, end) == shade) end++;
        int pitch = end - active;
        if (pitch is < 12 or > 36 || (shade >>> 24) != 255) return;
        int first = top + (active - top) % pitch, count = (bottom - first) / pitch;
        if (count is < 4 or > 64) return;

        // Normalize each channel's coverage independently, exactly as in
        // TryNativeEditor. Reject even a faint non-paper pixel if it has
        // no measurable coverage. A single continuous margin rule may
        // run into the left edge of the highlight, outside any glyphs.
        int rule = paper, ruleTop = -1, ruleBottom = -1, inkTop = pitch, inkBottom = 0;
        for (int y = top; y < bottom; y++)
        {
            token.ThrowIfCancellationRequested();
            bool selected = y >= active && y < end;
            int fill = selected ? shade : paper;
            for (int x = 0; x < w; x++)
            {
                int pixel = At(x, y), offset = 4 * (y * w + x);
                if ((pixel >>> 24) != 255) return;
                byte mask = 0;
                if (x == left && !selected && pixel != paper)
                {
                    if (ruleTop < 0) { ruleTop = y; rule = pixel; }
                    if (pixel != rule) return;
                    ruleBottom = y + 1;
                }
                else if (x < left || x >= right)
                {
                    if (pixel != paper) return;
                }
                else if (pixel != fill)
                {
                    if (x == left || x == right - 1 || y < first || y >= first + count * pitch) return;
                    mask = EditorCoverage(pixels, offset, fill);
                    if (mask == 0) return;
                    int scan = (y - first) % pitch;
                    inkTop = Math.Min(inkTop, scan);
                    inkBottom = Math.Max(inkBottom, scan + 1);
                }
                for (int channel = 0; channel < 3; channel++)
                    pixels[offset + channel] = (mask & (1 << channel)) == 0 ? (byte)255 : (byte)0;
            }
        }
        if (ruleTop >= 0)
        {
            if (ruleBottom - ruleTop < 3 * pitch) return;
            for (int y = ruleTop; y < ruleBottom; y++)
                if ((y < active || y >= end) && image.GetPixel(left, y).ToArgb() != rule) return;
        }
        if (inkBottom == 0 || original.Lines.Any(l => l.Bounds.Top < first ||
            l.Bounds.Bottom > first + count * pitch || l.Bounds.Left < left || l.Bounds.Right > right)) return;

        // Only discard fully blank scanlines. Pack the cells without
        // resampling, then require the existing native font proof to
        // reproduce every glyph, overhang, space and punctuation mark.
        for (int step = Math.Min(pitch, Cell - 2 * Pad); step >= Math.Max(pitch - 8, inkBottom - inkTop); step--)
        {
            token.ThrowIfCancellationRequested();
            int trim = (pitch - step) / 2;
            if (trim > inkTop || trim + step < inkBottom) continue;
            using var view = new Bitmap(w, Math.Max(100, count * step + 4), PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(view)) g.Clear(Color.White);
            var region = new Rectangle(0, 2, w, step * count);
            var bits = view.LockBits(region, ImageLockMode.WriteOnly, view.PixelFormat);
            try
            {
                for (int row = 0; row < count; row++)
                {
                    token.ThrowIfCancellationRequested();
                    for (int y = 0; y < step; y++)
                        Marshal.Copy(pixels, 4 * w * (first + row * pitch + trim + y),
                            bits.Scan0 + (row * step + y) * bits.Stride, 4 * w);
                }
            }
            finally { view.UnlockBits(bits); }

            var local = new TextRecognitionResult { Available = true };
            foreach (var line in original.Lines)
            {
                int row = (int)((line.Bounds.Top + line.Bounds.Height / 2 - first) / pitch);
                int dy = 2 - first - trim - row * (pitch - step);
                RectangleF Shift(RectangleF box) => new(box.X, box.Y + dy, box.Width, box.Height);
                var copy = new TextLineRegion { Text = line.Text, Bounds = Shift(line.Bounds) };
                foreach (var word in line.Words)
                    copy.Words.Add(new TextWordRegion { Text = word.Text, Bounds = Shift(word.Bounds) });
                local.Lines.Add(copy);
            }
            if (!TryNativeEditor(local, view, token, step, 2)) continue;
            foreach (var line in local.Lines)
            {
                int row = ((int)line.Bounds.Top - 2) / step;
                int dy = first + trim + row * (pitch - step) - 2;
                RectangleF Restore(RectangleF box) => new(box.X, box.Y + dy, box.Width, box.Height);
                line.Bounds = Restore(line.Bounds);
                foreach (var word in line.Words) word.Bounds = Restore(word.Bounds);
                // The editor's left padding is already represented in
                // the source X coordinates of this independently drawn row.
                line.Text = line.Text.TrimStart(' ');
            }
            if (!CoversOriginal(original, local.Lines)) return;
            token.ThrowIfCancellationRequested();
            result.Lines.Clear();
            result.Lines.AddRange(header);
            result.Lines.AddRange(local.Lines);
            result.Lines.AddRange(footer);
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            return;
        }
    }
}
