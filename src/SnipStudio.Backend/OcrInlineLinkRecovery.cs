using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SnipStudio;

internal static class OcrInlineLinkRecovery
{
    // Windows sometimes skips a dotted link entirely at one scale and
    // confuses its underline with descenders at another. Look only between
    // existing row fragments and never change the image the user edits.
    internal static async Task<int> RecoverAsync(Bitmap source, TextRecognitionResult result, int maximumDimension,
        Func<Bitmap, Rectangle, CancellationToken, Task<TextRecognitionResult>> read, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!result.Available || result.DetectedGrid != null || Math.Abs(result.TextAngle ?? 0) > 2 ||
            result.Lines.Count is < 2 or > 256) return 0;

        int recovered = 0, probes = 0, attempts = 0;
        for (int i = 0; i + 1 < result.Lines.Count && attempts < 4 && probes < 32; i++)
        {
            token.ThrowIfCancellationRequested();
            var left = result.Lines[i];
            var right = result.Lines[i + 1];
            RectangleF a = left.Bounds, b = right.Bounds;
            if (left.Words.Count == 0 || right.Words.Count == 0 ||
                !left.RecognitionClipBounds.IsEmpty || !right.RecognitionClipBounds.IsEmpty ||
                !right.ExcludedGraphicBounds.IsEmpty || a.Height is < 7 or > 26 || b.Height is < 7 or > 26 ||
                Math.Abs(a.Bottom - b.Bottom) > 3 || Math.Abs(a.Top - b.Top) > 5 ||
                b.Left - a.Right is < 36 or > 768 || a.Right < 0 || b.Left > source.Width) continue;

            int x0 = (int)Math.Ceiling(a.Right) + 1, x1 = (int)Math.Floor(b.Left) - 1;
            probes++;
            int underline = FindUnderline(source, x0, x1, (int)Math.Round(Math.Max(a.Bottom, b.Bottom)));
            if (underline < 0) continue;
            int height = (int)Math.Ceiling(Math.Max(a.Height, b.Height));
            var crop = Rectangle.FromLTRB(x0, Math.Max(0, underline - height - 5),
                x1, Math.Min(source.Height, underline + 6));
            if (crop.Width > maximumDimension / 3 || crop.Height > maximumDimension / 3 ||
                result.ProtectedGraphics.Any(box => box.IntersectsWith(crop)) ||
                result.Lines.Any(line => line != left && line != right && line.Bounds.IntersectsWith(crop))) continue;

            attempts++;
            var first = await Read(crop, 2).ConfigureAwait(false);
            if (!Link(first, crop)) continue;
            var second = await Read(crop, 3).ConfigureAwait(false);
            if (!Link(second, crop) || first.Text != second.Text ||
                Math.Abs(first.Bounds.Left - second.Bounds.Left) > 3 ||
                Math.Abs(first.Bounds.Right - second.Bounds.Right) > 3) continue;

            var joined = new TextLineRegion
            {
                Text = left.Text + " " + second.Text + " " + right.Text,
                Bounds = RectangleF.Union(RectangleF.Union(a, b), second.Bounds),
                ExcludedGraphicBounds = left.ExcludedGraphicBounds
            };
            joined.Words.AddRange(left.Words);
            joined.Words.AddRange(second.Words);
            joined.Words.AddRange(right.Words);
            token.ThrowIfCancellationRequested();
            result.Lines[i] = joined;
            result.Lines.RemoveAt(i + 1);
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(line => line.Text));
            recovered++;

            async Task<TextLineRegion> Read(Rectangle area, int scale)
            {
                token.ThrowIfCancellationRequested();
                using var image = Prepare(source, area, underline, scale);
                var pass = await read(image, area, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                TextRecognition.RecordRecoveryRead(result, pass);
                return pass.Available && Math.Abs(pass.TextAngle ?? 0) <= 2 && pass.Lines.Count == 1
                    ? pass.Lines[0] : null;
            }
        }
        return recovered;
    }

    private static bool Link(TextLineRegion line, Rectangle crop) =>
        line != null && line.Words.Count == 1 && line.Text == line.Words[0].Text &&
        line.Text.Length >= 4 && line.Text.Any(char.IsLetter) && line.Text.Contains('.') &&
        !line.Text.Any(char.IsWhiteSpace) && line.Bounds.Width >= crop.Width * .75 &&
        line.Bounds.Height >= 5 && ((RectangleF)crop).Contains(line.Bounds);

    private static int FindUnderline(Bitmap image, int start, int end, int bottom)
    {
        // A solid rule or a blank gutter must never trigger OCR.
        for (int y = Math.Max(0, bottom - 1); y <= Math.Min(image.Height - 1, bottom + 5); y++)
        {
            int transitions = 0;
            int previous = image.GetPixel(start, y).G;
            for (int x = start + 1; x < end; x++)
            {
                int current = image.GetPixel(x, y).G;
                if (Math.Max(current, previous) >= 240 && Math.Abs(current - previous) >= 45) transitions++;
                previous = current;
            }
            if (transitions >= (end - start) * .75) return y;
        }
        return -1;
    }

    private static Bitmap Prepare(Bitmap source, Rectangle crop, int underline, int scale)
    {
        using var copy = source.Clone(crop, PixelFormat.Format32bppArgb);
        for (int y = 0; y < copy.Height; y++)
        for (int x = 0; x < copy.Width; x++)
        {
            int gray = crop.Y + y == underline ? 255 : Math.Max(0, copy.GetPixel(x, y).G * 2 - 255);
            copy.SetPixel(x, y, Color.FromArgb(gray, gray, gray));
        }
        var image = new Bitmap(copy.Width * scale, copy.Height * scale);
        using var graphics = Graphics.FromImage(image);
        graphics.Clear(Color.White);
        graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
        graphics.DrawImage(copy, 0, 0, image.Width, image.Height);
        return image;
    }
}
