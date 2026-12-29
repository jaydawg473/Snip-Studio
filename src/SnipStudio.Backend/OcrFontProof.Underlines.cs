#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // Underlines obscure descenders and the tail of a semicolon. Require an
    // aligned group of address fields followed by a separate labeled field.
    // Preserve all word boxes and the provider's raw readings.
    private static bool RecoverAddressFields(TextRecognitionResult result, Bitmap image,
        List<List<TextLineRegion>> rows, CancellationToken token)
    {
        int count = rows.TakeWhile(r => r.Count is 2 or 3 && r[^1].Text.Contains('@')).Count();
        if (count is < 2 or > 5 || count >= rows.Count || rows[count].Count != 2 ||
            rows[count][1].Text.Contains('@') || rows.Take(count).Count(r => r.Count == 3) > 1) return false;
        var header = rows.Take(count + 1).SelectMany(r => r).ToArray();
        if (result.Lines.Take(header.Length).Except(header).Any() ||
            header.Any(l => !l.ExcludedGraphicBounds.IsEmpty || !l.RecognitionClipBounds.IsEmpty ||
                l.Text.Length is < 1 or > 140 || l.Bounds.Width > 1000 ||
                l.Text != string.Join(" ", l.Words.Select(w => w.Text)))) return false;
        var anchor = rows[0][^1].Bounds;
        if (rows.Take(count + 1).Any(r => Math.Abs(r[^1].Bounds.Left - anchor.Left) > 3 ||
            r[^2].Bounds.Right > anchor.Left - 5 || anchor.Left - r[^2].Bounds.Left > 180 ||
            r[^2].Words.Count != 1 || r[^2].Text.Length > 16)) return false;

        var samples = new List<AddressSample>();
        foreach (var row in rows.Take(count))
        {
            var label = row[^2];
            var link = row[^1];
            if (label.Text.Length > 8 || !label.Text.All(char.IsAsciiLetter) ||
                link.Words.Any(w => w.Text.Count(c => c == '@') != 1 || !w.Text.Contains('.'))) return false;
            foreach (var line in new[] { label, link })
            {
                if (AddressSample.Read(result, image, line, line == link) is not { } sample) return false;
                samples.Add(sample);
            }
        }

        int remaining = 240;
        foreach (int px in Enumerable.Range(10, 16).OrderBy(n => Math.Abs(n - anchor.Height)).Take(6))
        foreach (string family in new[] { "Segoe UI", "Arial", "Calibri", "Tahoma" })
        {
            using var normal = new Font(family, px, GraphicsUnit.Pixel);
            using var underline = new Font(family, px, FontStyle.Underline, GraphicsUnit.Pixel);
            var confirmed = new List<(TextLineRegion Line, string Text)>();
            foreach (var sample in samples)
            {
                token.ThrowIfCancellationRequested();
                if ((remaining -= sample.Cost) < 0) return false;
                if (sample.Match(sample.IsLink ? underline : normal, token) is not { } match) break;
                confirmed.Add((sample.Line, match));
            }
            if (confirmed.Count != samples.Count) continue;
            token.ThrowIfCancellationRequested();
            foreach (var (line, value) in confirmed)
            {
                line.Text = value;
                var words = value.Split(' ');
                for (int i = 0; i < words.Length; i++) line.Words[i].Text = words[i];
            }
            for (int i = 0; i < header.Length; i++) result.Lines[i] = header[i];
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            return true;
        }
        return false;
    }

    // A separate, immutable sample keeps ink, candidate strings and spatial
    // limits together. Only commit a header after every field agrees on one face.
    internal sealed class AddressSample
    {
        private readonly Strip strip;
        private readonly string[] variants;
        private readonly Color paper;
        private readonly Color ink;
        private readonly byte[] original;
        private readonly float dpiX, dpiY;
        internal bool IsLink { get; }
        internal TextLineRegion Line => strip.Row;
        internal int Cost => variants.Length;

        private AddressSample(Bitmap source, Strip run, bool link, string[] choices)
        {
            strip = run;
            variants = choices;
            IsLink = link;
            original = TextRecognition.ReadPixels(source, run.Area);
            int p = 4 * Array.IndexOf(run.Ink, run.Pen);
            ink = Color.FromArgb(original[p + 2], original[p + 1], original[p]);
            paper = source.GetPixel(Math.Max(0, run.Area.Left - 2), run.Area.Top);
            dpiX = source.HorizontalResolution;
            dpiY = source.VerticalResolution;
        }

        internal static AddressSample? Read(TextRecognitionResult result, Bitmap image, TextLineRegion line, bool link)
        {
            var rect = Rectangle.Inflate(Rectangle.Ceiling(line.Bounds), 5, 4);
            if (!new Rectangle(Point.Empty, image.Size).Contains(rect) ||
                result.ProtectedGraphics.Any(g => g.IntersectsWith(rect)) ||
                result.Lines.Any(l => l != line && l.Bounds.IntersectsWith(rect)) ||
                Crop(image, line, rect) is not { } run || run.Area.Left < 1) return null;
            // Ink may project slightly beyond the ends of the underline.
            // Require a contiguous interior line. Both edges remain in the
            // full-color comparison below.
            if (link && (run.W < 8 || !Enumerable.Range(run.H * 2 / 3, run.H - run.H * 2 / 3)
                .Any(y => !run.Ink.AsSpan(y * run.W + 1, run.W - 2).Contains(run.Paper)))) return null;
            var variants = AddressVariants(line.Text, link);
            return variants.Length == 0 ? null : new AddressSample(image, run, link, variants);
        }

        internal string? Match(Font font, CancellationToken token)
        {
            using var format = CreateProofFormat(StringFormatFlags.NoWrap);
            format.Alignment = IsLink ? StringAlignment.Near : StringAlignment.Center;
            format.LineAlignment = StringAlignment.Center;
            using var canvas = new Bitmap(strip.W + 50, Cell);
            if (dpiX is >= 48 and <= 600 && dpiY is >= 48 and <= 600) canvas.SetResolution(dpiX, dpiY);
            using var draw = Graphics.FromImage(canvas);
            draw.TextRenderingHint = TextRenderingHint.AntiAlias;
            using var brush = new SolidBrush(ink);
            string? match = null;
            foreach (string value in variants)
            {
                token.ThrowIfCancellationRequested();
                if (!Matches(value, ink))
                {
                    // A short antialiased label may not have a fully covered
                    // pixel. Only accept an endpoint color if all source
                    // channels still match at every pixel, including edges.
                    var solid = paper.G >= 128 ? Color.Black : Color.White;
                    if (IsLink || solid.ToArgb() == ink.ToArgb() || !Matches(value, solid)) continue;
                }
                if (match != null) return null;
                match = value;
            }
            return match;

            bool Matches(string value, Color color)
            {
                brush.Color = color;
                return Reproduces(value, 0, Cell) || (!IsLink && Reproduces(value, 1, Cell)) ||
                    Reproduces(value, 0, Cell - 1) || (!IsLink && Reproduces(value, 1, Cell - 1));
            }

            // Centering can move a glyph by half a pixel on either axis.
            bool Reproduces(string text, int parity, int height)
            {
                Color color = brush.Color;
                int width = strip.W + 48 + parity;
                draw.Clear(paper);
                draw.DrawString(text, font, brush, new RectangleF(Pad, 0, width - 2 * Pad, height), format);
                draw.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
                var pixels = TextRecognition.ReadPixels(canvas);
                var bounds = Bounds(pixels, canvas.Width, 0, canvas.Width, strip.Paper);
                if (bounds.Size != strip.Area.Size || bounds.Left <= 0 ||
                    bounds.Right >= canvas.Width || bounds.Bottom >= Cell) return false;
                int changes = 0;
                for (int y = 0; y < strip.H; y++)
                {
                    var actual = original.AsSpan(4 * y * strip.W, 4 * strip.W);
                    var expected = pixels.AsSpan(4 * ((bounds.Y + y) * canvas.Width + bounds.X), 4 * strip.W);
                    if (expected.SequenceEqual(actual)) continue;
                    // Adjacent GDI+ edge shades can straddle the midpoint
                    // (e.g. 116 and 133 on a black-on-white diagonal). Require
                    // the same ink support, full strokes and neutral channels.
                    // Only unchanged labels qualify. A correction or a link
                    // still requires identical pixels.
                    if (IsLink || text != Line.Text || ink.R != ink.G || ink.B != ink.G ||
                        paper.R != paper.G || paper.B != paper.G) return false;
                    for (int i = 0; i < actual.Length; i += 4)
                    {
                        if (actual.Slice(i, 4).SequenceEqual(expected.Slice(i, 4))) continue;
                        int a = actual[i], b = expected[i];
                        if (++changes > 6 || Math.Abs(a - b) * 8 > Math.Abs(color.G - paper.G) ||
                            actual[i + 3] != expected[i + 3] ||
                            actual[i + 1] != a || actual[i + 2] != a ||
                            expected[i + 1] != b || expected[i + 2] != b ||
                            a == paper.G || b == paper.G || a == color.G || b == color.G) return false;
                    }
                }
                return true;
            }
        }
    }

    private static string[] AddressVariants(string text, bool link)
    {
        var variants = new List<string> { text };
        for (int i = 0; i < text.Length; i++)
        {
            char other = link ? text[i] switch
            {
                'q' => 'g', 'g' => 'q', ':' => ';', ';' => ':', _ => text[i]
            } : i == 0 ? (char.IsAsciiLetterUpper(text[i]) ? char.ToLowerInvariant(text[i]) :
                char.ToUpperInvariant(text[i])) : text[i];
            if (other == text[i]) continue;
            int n = variants.Count;
            if (n >= 32) return [];
            for (int j = 0; j < n; j++)
                variants.Add(variants[j][..i] + other + variants[j][(i + 1)..]);
        }
        return variants.ToArray();
    }
}
