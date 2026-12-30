#nullable enable
using System;
using System.Drawing;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // Windows can return a title-bar glyph as a word, both in isolation
    // and joined to a label. Inspect only likely command locations. Never
    // discard a one-letter word based on its spelling or position alone.
    internal static void ProtectCommandGlyphs(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        if (result.Lines.Count is < 2 or > 256 || source.Width < 100) return;
        const string family = "Segoe MDL2 Assets";
        var frame = new Rectangle(Point.Empty, source.Size);
        int attempts = 0;
        bool changed = false;
        foreach (var line in result.Lines.ToArray())
        {
            token.ThrowIfCancellationRequested();
            if (result.ProtectedGraphics.Count >= 512 || result.Lines.Count <= 1 || attempts >= 16) break;
            if (line.Words.Count == 0 || !line.ExcludedGraphicBounds.IsEmpty ||
                !line.RecognitionClipBounds.IsEmpty || line.Words.Any(w => w.Footprint != null)) continue;
            var word = line.Words[0];
            var b = word.Bounds;
            if (b.Width is < 6 or > 32 || b.Height is < 5 or > 32 || !line.Bounds.IntersectsWith(b)) continue;
            bool alone = line.Words.Count == 1;
            bool title = b.Top <= 48;
            bool nearLeft = b.Left <= 64;
            bool close = alone && title && b.Right >= source.Width - 56;
            bool maximize = alone && title && b.Right >= source.Width - 120 &&
                word.Text is "o" or "O" or "□" or "0";
            if (alone)
            {
                if (line.Text != word.Text || !maximize && (word.Text is not ("x" or "X" or "×") ||
                    !close && (b.Top > 84 || b.Height <= b.Width))) continue;
            }
            else if (!nearLeft || word.Text.Length is < 1 or > 3 ||
                word.Text.Any(char.IsDigit) || line.Words[1].Bounds.Left < b.Right + 5 ||
                !line.Text.StartsWith(word.Text + " ", StringComparison.Ordinal) ||
                !line.Words.Skip(1).Any(w => w.Text.Any(char.IsLetter))) continue;

            var box = Rectangle.Round(RectangleF.Inflate(b, 3, 3));
            if (!frame.Contains(box) || result.Lines.Any(l => l != line && l.Bounds.IntersectsWith(box)) ||
                line.Words.Skip(1).Any(w => w.Bounds.IntersectsWith(box))) continue;
            attempts++;
            if (Crop(source, line, box) is not { } run) continue;
            string glyph = alone ? (maximize ? "\uE922" : close ? "\uE8BB" : "\uE8C6") :
                run.W * 3 >= run.H * 4 ? "\uE70D" : title ? "\uE8C8" : "";
            if (glyph.Length == 0) continue;
            int size = Math.Max(run.W, run.H);
            if (size is < 8 or > 26) continue;
            using var canvas = new Bitmap(64, Cell);
            using var g = Graphics.FromImage(canvas);
            using var font = new Font(family, size, GraphicsUnit.Pixel);
            if (font.Name != family) return;
            if (!VerifyNativeInk(source, run, glyph, font, canvas, g, box))
            {
                // A thin outline may contain no solid pixel. A neighboring
                // label can supply the paint, but every channel must still
                // match the icon and the full surrounding margin.
                if (alone || glyph != "\uE70D" || LabelPaint(line.Words[1].Bounds, box) is not { } color ||
                    !VerifyNativeInk(source, run, glyph, font, canvas, g, box, color)) continue;
            }
            // Crop locates the baseline using green. Include tinted
            // subpixel edges that are visible in red or blue alone.
            Rectangle icon = run.Area;
            int paper = source.GetPixel(box.Left, box.Top).ToArgb();
            for (int y = box.Top; y < box.Bottom; y++)
            for (int x = box.Left; x < box.Right; x++)
                if (!icon.Contains(x, y) && source.GetPixel(x, y).ToArgb() != paper)
                    icon = Rectangle.Union(icon, new Rectangle(x, y, 1, 1));
            if (alone) result.Lines.Remove(line);
            else
            {
                line.Text = line.Text[(word.Text.Length + 1)..];
                line.Words.RemoveAt(0);
                line.Bounds = line.Words.Select(w => w.Bounds).Aggregate(RectangleF.Union);
                line.ExcludedGraphicBounds = icon;
            }
            if (!result.ProtectedGraphics.Contains(icon)) result.ProtectedGraphics.Add(icon);
            changed = true;
        }
        if (changed) result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));

        Color? LabelPaint(RectangleF bounds, Rectangle box)
        {
            var area = Rectangle.Round(bounds);
            if (!frame.Contains(area) || area.Width is < 2 or > 256 || area.Height is < 4 or > 40) return null;
            var paper = source.GetPixel(box.Left, box.Top);
            byte[] pixels = TextRecognition.ReadPixels(source, area);
            int red = paper.R, green = paper.G, blue = paper.B;
            for (int i = 0; i < pixels.Length; i += 4)
            {
                if (pixels[i+3] != 255) return null;
                if (Math.Abs(pixels[i] - paper.B) > Math.Abs(blue - paper.B)) blue = pixels[i];
                if (Math.Abs(pixels[i+1] - paper.G) > Math.Abs(green - paper.G)) green = pixels[i+1];
                if (Math.Abs(pixels[i+2] - paper.R) > Math.Abs(red - paper.R)) red = pixels[i+2];
            }
            return Color.FromArgb(red, green, blue);
        }
    }
}
