#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // A file viewer can group its back chevron with the title and omit
    // the separate zoom percentage. Require all three controls on one
    // flat strip, a corroborated title and a fully verified numeric label.
    internal static void RecoverViewerHeader(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        if (result.IsCodeLayout || result.DetectedGrid != null || result.Lines.Count is 0 or > 96 ||
            source.Width is < 256 or > 4096 || result.RecoveryRawText.Length is 0 or > 16384) return;
        var line = result.Lines[0];
        if (line.Words.Count < 2 || line.Words[0].Text is not ("<" or "‹") ||
            line.Text.Length is < 6 or > 128 || line.Bounds.Top is < 4 or > 48 ||
            line.Bounds.Height is < 11 or > 30 || line.Bounds.Left > 60 || line.Bounds.Right > source.Width - 80 ||
            !line.ExcludedGraphicBounds.IsEmpty || !line.RecognitionClipBounds.IsEmpty ||
            line.Words.Any(w => w.Footprint != null)) return;
        string name = Regex.Replace(string.Join(" ", line.Words.Skip(1).Select(w => w.Text)),
            @" +(?=\.[A-Za-z0-9]{1,8}\z)", "");
        if (!Regex.IsMatch(name, @"\.[A-Za-z0-9]{1,8}\z") ||
            !result.RecoveryRawText.Contains(name, StringComparison.Ordinal)) return;
        var band = new Rectangle(0, (int)line.Bounds.Y - 3, source.Width, (int)line.Bounds.Height + 7);
        if (band.Bottom > source.Height || result.Lines.Skip(1).Any(l => l.Bounds.IntersectsWith(band)) ||
            result.ProtectedGraphics.Any(g => g.IntersectsWith(band))) return;
        token.ThrowIfCancellationRequested();
        byte[] pixels = TextRecognition.ReadPixels(source, band);
        byte paper = pixels[1];
        bool Ink(int x, int y) => Math.Abs(pixels[(y * band.Width + x) * 4 + 1] - paper) > 18;
        var pieces = new List<Rectangle>();
        for (int x = 0; x < band.Width; x++)
        {
            int top = band.Height, bottom = -1;
            for (int y = 0; y < band.Height; y++)
            {
                if (!Ink(x, y)) continue;
                if (y == 0 || y == band.Height - 1) return;
                top = Math.Min(top, y);
                bottom = y;
            }
            if (bottom < 0) continue;
            var slice = Rectangle.FromLTRB(x, top, x + 1, bottom + 1);
            if (pieces.Count != 0 && x - pieces[^1].Right <= 4)
                pieces[^1] = Rectangle.Union(pieces[^1], slice);
            else pieces.Add(slice);
        }
        if (pieces.Count < 5) return;
        Rectangle back = pieces[0], minus = pieces[^3], scale = pieces[^2], plus = pieces[^1];
        if (back.Height < 10 || back.Height < 1.25 * back.Width || back.Height > 2.5 * back.Width ||
            Math.Abs(back.Left - line.Words[0].Bounds.Left) > 3 || pieces[1].Left - back.Right < 6 || pieces[^4].Right + 3 > minus.Left ||
            scale.Left < 3 || scale.Right + 3 >= band.Width ||
            minus.Left < line.Bounds.Right + 8 || minus.Height > 4 || minus.Width < 7 ||
            Math.Abs(minus.Width - plus.Width) > 2 || Math.Abs(plus.Height - plus.Width) > 2 ||
            Math.Abs(plus.Top + plus.Height / 2 - minus.Top - minus.Height / 2) > 2 ||
            scale.Width is < 10 or > 80 || scale.Height is < 6 or > 22) return;
        for (int y = back.Top; y < back.Bottom; y++)
        {
            double edge = Math.Abs(2 * (y - back.Top) / (back.Height - 1.0) - 1) * (back.Width - 1);
            bool any = false;
            for (int x = back.Left; x < back.Right; x++)
                if (Ink(x, y))
                {
                    if (Math.Abs(x - back.Left - edge) > 3) return;
                    any = true;
                }
            if (!any) return;
        }
        int mid = plus.Top + plus.Height / 2;
        for (int x = 1; x < plus.Width - 1; x++)
            if (!Ink(plus.Left + x, mid)) return;
        for (int y = plus.Top + 1; y < plus.Bottom - 1; y++)
            if (!Ink(plus.Left + plus.Width / 2, y)) return;
        var titleBox = Rectangle.FromLTRB(pieces[1].Left - 3, band.Top, pieces[^4].Right + 3, band.Bottom);
        var numericBox = Rectangle.FromLTRB(scale.Left - 3, band.Top, scale.Right + 3, band.Bottom);
        var zoom = new TextLineRegion();
        if (Crop(source, line, titleBox) is not { } title || Crop(source, zoom, numericBox) is not { } number ||
            MatchIntervalLine(source, title, new[] { name }, token) is not { } verified ||
            ReadCenteredPercent(source, number, token) is not { } value) return;
        token.ThrowIfCancellationRequested();
        foreach (var control in new[] { back, minus, plus })
            result.ProtectedGraphics.Add(new Rectangle(control.X, control.Y + band.Top, control.Width, control.Height));
        line.Bounds = title.Area;
        line.Text = verified.Text;
        line.Words.Clear();
        line.Words.AddRange(verified.Words);
        zoom.Bounds = number.Area;
        zoom.Text = value;
        zoom.Words.Add(new TextWordRegion { Text = value, Bounds = number.Area });
        result.Lines.Insert(1, zoom);
        result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
    }

    // Bounded search of whole-number zoom levels. Centering can move a
    // glyph half a pixel according to the parity of the control size.
    private static string? ReadCenteredPercent(Bitmap image, Strip strip, CancellationToken token)
    {
        byte[] target = TextRecognition.ReadPixels(image, strip.Area);
        int pen = Array.IndexOf(strip.Ink, strip.Pen) * 4;
        Color paper = image.GetPixel(strip.Area.Left - 1, strip.Area.Top);
        if (pen < 0 || paper.G != strip.Paper) return null;
        using var brush = new SolidBrush(Color.FromArgb(target[pen + 2], target[pen + 1], target[pen]));
        using var canvas = new Bitmap(strip.W + 32, Cell);
        using var g = Graphics.FromImage(canvas);
        g.TextRenderingHint = TextRenderingHint.AntiAlias;
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.FormatFlags |= StringFormatFlags.NoWrap;
        format.Alignment = format.LineAlignment = StringAlignment.Center;
        foreach (int size in Enumerable.Range(10, 15).OrderBy(n => Math.Abs(n - strip.H * 1.3)).Take(4))
        {
            using var font = new Font("Segoe UI", size, GraphicsUnit.Pixel);
            for (int count = 1; count <= 3; count++)
            {
                if (Math.Abs(g.MeasureString(new string('0', count) + "%", font, 400, format).Width - strip.W) > 3) continue;
                string? winner = null;
                for (int level = 5; level <= 400; level += 5)
                {
                    string label = level.ToString(CultureInfo.InvariantCulture) + "%";
                    if (label.Length != count + 1) continue;
                    token.ThrowIfCancellationRequested();
                    for (int phase = 0; phase < 4; phase++)
                    {
                        g.Clear(paper);
                        g.DrawString(label, font, brush,
                            new RectangleF(0, 0, canvas.Width - (phase & 1), Cell - (phase >> 1)), format);
                        g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
                        var rendered = TextRecognition.ReadPixels(canvas);
                        var ink = Bounds(rendered, canvas.Width, 0, canvas.Width, strip.Paper);
                        if (ink.Size != strip.Area.Size) continue;
                        int y = 0;
                        for (; y < strip.H; y++)
                            if (!target.AsSpan(y * strip.W * 4, strip.W * 4).SequenceEqual(
                                rendered.AsSpan(((y + ink.Top) * canvas.Width + ink.Left) * 4, strip.W * 4))) break;
                        if (y != strip.H) continue;
                        if (winner != null && winner != label) return null;
                        winner = label;
                        break;
                    }
                }
                if (winner != null) return winner;
            }
        }
        return null;
    }
}
