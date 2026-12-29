#nullable enable
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // A scanned label is not a flat desktop raster. Only attempt the separate
    // noisy-print comparison for a single isolated word under vertical stripes.
    // The stripes are a location cue only. They supply no characters.
    internal static void RecoverPrintedIdentifiers(TextRecognitionResult result, Bitmap image, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!result.Available || result.IsCodeLayout || result.DetectedGrid != null ||
            result.Lines.Count is 0 or > 96 || !(Math.Abs(result.TextAngle ?? 0) <= .25)) return;
        int inspected = 0;
        foreach (var line in result.Lines)
        {
            token.ThrowIfCancellationRequested();
            var box = line.Bounds;
            if (line.Words.Count != 1 || line.Words[0].Text != line.Text || line.Words[0].Bounds != box ||
                line.Words[0].Footprint != null || !line.ExcludedGraphicBounds.IsEmpty ||
                !line.RecognitionClipBounds.IsEmpty || line.Text.Length is < 8 or > 24 ||
                !PrintedCode(line.Text) || !(box.Height >= 8 && box.Height <= 13) ||
                !(box.Width >= 48 && box.Width <= 240) ||
                !new RectangleF(Point.Empty, image.Size).Contains(box)) continue;
            double pitch = (box.Width + 1d) / line.Text.Length;
            if (pitch is < 6 or > 10.5) continue;
            int top = (int)Math.Floor(box.Top) - 2, bottom = (int)Math.Ceiling(box.Bottom) + 2;
            var area = Rectangle.FromLTRB((int)Math.Floor(box.Left) - 2, (int)Math.Floor(box.Top - 3.4 * box.Height),
                (int)Math.Ceiling(box.Right) + 2, bottom);
            if (!new Rectangle(Point.Empty, image.Size).Contains(area) ||
                result.ProtectedGraphics.Any(g => g.IntersectsWith(area)) ||
                result.Lines.Any(other => other != line && other.Bounds.IntersectsWith(area))) continue;
            if (++inspected > 16) break;
            var pixels = TextRecognition.ReadPixels(image, area);
            int Green(int x, int y) => pixels[4 * ((y - area.Y) * area.Width + x - area.X) + 1];
            for (int i = 3; i < pixels.Length; i += 4)
                if (pixels[i] != 255) return;
            int dark = 0, light = 0, transitions = 0, unstable = 0;
            bool previous = false;
            for (int x = area.Left; x < area.Right; x++)
            {
                int v = Green(x, area.Top);
                bool mark = v < 140;
                if (v < 120) dark++;
                if (v > 176) light++;
                if (x > area.Left && mark != previous) transitions++;
                if (mark != (Green(x, (int)(box.Top - 2 * box.Height)) < 140) ||
                    mark != (Green(x, (int)(box.Top - 2.7 * box.Height)) < 140)) unstable++;
                previous = mark;
            }
            if (dark < area.Width / 5 || light < area.Width / 5 ||
                transitions < 10 || unstable > area.Width / 12) continue;

            // Require a clear, subtly textured paper margin and strong contrast.
            int low = 255, high = 0, n = 0;
            var tones = new byte[(bottom - top) * (area.Width - 2)];
            for (int y = top; y < bottom; y++)
            for (int x = area.Left + 1; x < area.Right - 1; x++)
            {
                int v = Green(x, y);
                tones[n++] = (byte)v;
                if (y != top && y != bottom - 1) continue;
                low = Math.Min(low, v);
                high = Math.Max(high, v);
            }
            if (low < 175 || high - low is < 6 or > 48) continue;
            Array.Sort(tones);
            int paper = tones[(int)Math.Round(.80 * n)], pen = tones[(int)Math.Ceiling(.01 * n)];
            if (paper - pen < 110) continue;
            var ink = new double[(bottom - top) * area.Width];
            for (int y = top; y < bottom; y++)
            for (int x = area.Left; x < area.Right; x++)
            {
                int v = Green(x, y);
                if ((x == area.Left || x == area.Right - 1) && paper - v > 35) return;
                ink[(y - top) * area.Width + x - area.Left] =
                    Math.Clamp((paper - v - 6d) / (paper - pen - 6d), 0, 1);
            }
            // A single expensive attempt per screenshot, including abstentions.
            string? read = MatchPrintedCode(ink, area.Width, bottom - top, box.Left + box.Width / 2d - area.Left,
                box.Top + box.Height / 2d - top, pitch, line.Text.Length, token);
            if (read == null || read == line.Text || !PrintedCode(read)) return;
            int changes = 0;
            for (int i = 0; i < read.Length; i++)
                if (read[i] != line.Text[i] && (!char.IsAsciiLetterOrDigit(read[i]) ||
                    !char.IsAsciiLetterOrDigit(line.Text[i]) || ++changes > read.Length / 4)) return;
            token.ThrowIfCancellationRequested();
            line.Text = line.Words[0].Text = read;
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            return;
        }
    }

    private static bool PrintedCode(string text) => text.Any(char.IsAsciiLetter) &&
        text.Count(char.IsAsciiDigit) >= 2 && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '/' or '.');

    private sealed record PrintedFit(string Text, double Mean, double Worst, double Gap);

    // Compare all 94 printable non-space ASCII glyphs, including punctuation
    // and case competitors, with one face, pitch and offset for the whole word.
    // The recognizer supplies the box and cell count only. Neither its spelling
    // nor the apparent format of an identifier contributes to the score.
    private static string? MatchPrintedCode(double[] ink, int width, int height, double centerX,
        double centerY, double pitch, int count, CancellationToken token)
    {
        const int cellWidth = 16, cellHeight = 22, letters = 94, stride = cellWidth * letters;
        using var atlas = new Bitmap(stride, cellHeight, PixelFormat.Format32bppRgb);
        atlas.SetResolution(96, 96);
        using var graphics = Graphics.FromImage(atlas);
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.FormatFlags |= StringFormatFlags.NoWrap;
        format.LineAlignment = format.Alignment = StringAlignment.Center;
        graphics.TextRenderingHint = TextRenderingHint.AntiAlias;
        using var brush = new SolidBrush(Color.Black);
        PrintedFit? best = null, next = null;
        var samples = new double[stride * cellHeight];
        var errors = new double[letters];
        var energies = new double[letters];
        var word = new char[count];
        foreach (string face in new[] { "Consolas", "Cascadia Mono", "Lucida Console", "Courier New" })
        for (int size = 13; size <= 15; size++)
        {
            token.ThrowIfCancellationRequested();
            using var font = new Font(face, size, FontStyle.Regular, GraphicsUnit.Pixel);
            if (font.Name != face) continue;
            double scale = pitch / graphics.MeasureString("M", font, 2048, format).Width;
            if (!(scale >= .75 && scale <= 1.22)) continue;
            graphics.Clear(Color.White);
            for (int k = 0; k < letters; k++)
                graphics.DrawString(((char)(33 + k)).ToString(), font, brush,
                    new RectangleF(k * cellWidth, 0, cellWidth, cellHeight), format);
            graphics.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
            byte[] raster = TextRecognition.ReadPixels(atlas);
            for (int k = 0; k < samples.Length; k++) samples[k] = (255 - raster[k * 4 + 1]) / 255d;
            for (int phaseX = -1; phaseX <= 1; phaseX++)
            for (int phaseY = -1; phaseY <= 1; phaseY++)
            {
                double sum = 0, worst = 0, gap = double.PositiveInfinity;
                for (int i = 0; i < count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    double cx = centerX + phaseX * .5 + (i - (count - 1) * .5) * pitch;
                    int left = (int)Math.Floor(cx - pitch * .5 + .5), right = (int)Math.Floor(cx + pitch * .5 + .5);
                    if (left < 0 || right > width) return null;
                    Array.Clear(errors);
                    Array.Clear(energies);
                    double mass = 0;
                    for (int y = 0; y < height; y++)
                    {
                        double fy = 10.5 + (y + .5 - centerY - phaseY * .5) / scale;
                        int iy = (int)Math.Floor(fy);
                        if (iy < 0 || iy >= cellHeight - 1) continue;
                        fy -= iy;
                        for (int x = left; x < right; x++)
                        {
                            double fx = 7.5 + (x + .5 - cx) / scale;
                            int ix = (int)Math.Floor(fx);
                            if (ix < 0 || ix >= cellWidth - 1) continue;
                            fx -= ix;
                            double actual = ink[y * width + x];
                            mass += actual * actual;
                            int p = iy * stride + ix;
                            for (int k = 0; k < letters; k++, p += cellWidth)
                            {
                                double value = (samples[p] * (1 - fx) + samples[p + 1] * fx) * (1 - fy) +
                                    (samples[p + stride] * (1 - fx) + samples[p + stride + 1] * fx) * fy;
                                double delta = value - actual;
                                errors[k] += delta * delta;
                                energies[k] += value * value;
                            }
                        }
                    }
                    double first = double.PositiveInfinity, second = double.PositiveInfinity;
                    for (int k = 0; k < letters; k++)
                    {
                        double error = errors[k] / Math.Max(1, mass + energies[k]);
                        if (error < first) { second = first; first = error; word[i] = (char)(33 + k); }
                        else second = Math.Min(second, error);
                    }
                    worst = Math.Max(worst, first);
                    gap = Math.Min(gap, second - first);
                    sum += first;
                    if (sum > .075 * count) break;
                }
                if (sum > .075 * count) continue;
                var fit = new PrintedFit(new string(word), sum / count, worst, gap);
                if (best == null || fit.Mean < best.Mean) { next = best; best = fit; }
                else if (next == null || fit.Mean < next.Mean) next = fit;
            }
        }
        // Residual bounds are conservative acceptance limits, not probabilities.
        return best is { Mean: <= .055, Worst: <= .10, Gap: >= .025 } &&
            next != null && next.Text == best.Text ? best.Text : null;
    }
}
