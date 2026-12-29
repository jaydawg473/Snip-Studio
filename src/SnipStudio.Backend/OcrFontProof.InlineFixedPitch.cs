#nullable enable
using System;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // A code fragment in proportional text does not share the surrounding
    // font, column origin or zoom. Use the provider only to find likely
    // fixed-pitch runs and to anchor a short prefix, never to fill a cell.
    private static bool MayUseFixedPitch(TextLineRegion line)
    {
        if (line.Text.Length < 14 || line.Bounds.Height < 10 || !line.Text.Any(char.IsAsciiDigit) ||
            !line.Text.Any(char.IsAsciiLetter) || line.Text.Any(c => c < ' ' || c > '~')) return false;
        float mean = line.Bounds.Width / line.Text.Length;
        if (mean is < 6 or > 22) return false;
        int similar = 0;
        foreach (var word in line.Words)
        {
            if (word.Text.Length < 3) continue;
            if (Math.Abs(word.Bounds.Width / word.Text.Length - mean) > mean * .22) return false;
            similar++;
        }
        return similar >= 3;
    }

    private static TextLineRegion? ReadInlineFixedPitch(Strip strip, CancellationToken token)
    {
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
        using var sample = new Bitmap(128, Cell);
        using var probe = Graphics.FromImage(sample);
        using var canvas = new Bitmap(strip.W + 160, Cell);
        using var draw = Graphics.FromImage(canvas);
        using var brush = new SolidBrush(Gray(strip.Pen));
        probe.TextRenderingHint = draw.TextRenderingHint = TextRenderingHint.AntiAlias;
        var raster = new MonoRaster(canvas.Width);
        var native = strip.Row.Text;
        int attempts = 0;
        foreach (string family in new[] { "Consolas", "Cascadia Mono", "Lucida Console" })
        {
            using var basis = new Font(family, 16, GraphicsUnit.Pixel);
            if (basis.Name != family) continue;
            float estimate = 16f * strip.W / (probe.MeasureString("M", basis, 4096, format).Width * native.Length);
            foreach (float size in Enumerable.Range(24, 33).Select(n => n / 2f).OrderBy(n => Math.Abs(n - estimate)).Take(5))
            {
                using var font = new Font(family, size, GraphicsUnit.Pixel);
                float pitch = probe.MeasureString("M", font, 4096, format).Width;
                if (pitch < 6 || Math.Abs(strip.W / pitch - native.Length) > 2.5) continue;
                for (int phase = 0; phase < 16; phase++)
                {
                    token.ThrowIfCancellationRequested();
                    float dx = (phase % 4) * .25f, dy = (phase / 4) * .25f;
                    probe.Clear(Gray(strip.Paper));
                    probe.DrawString(native[..5], font, brush, Pad + dx, Pad + dy, format);
                    probe.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
                    var bytes = TextRecognition.ReadPixels(sample);
                    var area = Bounds(bytes, sample.Width, 0, sample.Width, strip.Paper);
                    if (area.Width < 12 || area.Width > strip.W || area.Height > strip.H ||
                        area.Bottom >= Cell - 1 || area.Right >= sample.Width - 1) continue;
                    bool matches = false;
                    for (int top = 0; !matches && top <= strip.H - area.Height; top++)
                    {
                        matches = true;
                        for (int y = 0; matches && y < area.Height; y++)
                        for (int x = 0; x < area.Width - 2; x++)
                            if (bytes[4 * ((area.Top + y) * sample.Width + area.Left + x) + 1] != strip.Ink[(top + y) * strip.W + x])
                            { matches = false; break; }
                    }
                    if (!matches) continue;
                    if (++attempts > 6 || raster.Exhausted) return null;
                    // FractionalRow accepts a unique character for each cell,
                    // then compares the complete row including all spaces.
                    string? value = FractionalRow(strip, new Atlas([], pitch), font, format, canvas,
                        draw, brush, [], raster, token, Pad - area.Left, dy, dx);
                    if (value == null || !value.StartsWith(native[..5], StringComparison.Ordinal) ||
                        Words(strip, value, font, draw, format) is not { Count: > 0 } words) continue;
                    var decoded = new TextLineRegion { Text = value, Bounds = strip.Area };
                    decoded.Words.AddRange(words);
                    return decoded;
                }
            }
        }
        return null;
    }
}
