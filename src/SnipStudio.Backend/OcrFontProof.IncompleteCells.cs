#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // A narrow slash can be returned as a digit and a preceding comma as a
    // period. Keep every other digit and test both marks together. A genuine
    // integer or a damaged glyph must never become a guessed measurement.
    private static void RecoverFractionalMeasurements(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        if (result.IsCodeLayout || result.Lines.Count > 160) return;
        int remaining = 4;
        foreach (var line in result.Lines)
        {
            string hint = line.Text;
            if (hint.Length is < 4 or > 72 || line.Bounds.Width > 440 || line.Bounds.Height is < 6 or > 24 ||
                !line.ExcludedGraphicBounds.IsEmpty || line.Words.Any(w => w.Footprint != null) ||
                string.Join(" ", line.Words.Select(w => w.Text)) != hint) continue;
            var match = Regex.Match(hint, @"(?:^| )(?<n>(?:[0-9]{1,4}-)?[0-9]{1,4}[1Il|][0-9]{1,4})(?:[""″]| (?:in|inches|cm|mm))\z",
                RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
            if (!match.Success) continue;
            var number = match.Groups["n"];
            int comma = number.Index - 2;
            bool period = comma > 0 && hint[comma] == '.' && char.IsAsciiLetter(hint[comma - 1]);
            var choices = new List<string> { hint };
            void TryComma(string text)
            {
                if (period) choices.Add(text[..comma] + ',' + text[(comma + 1)..]);
            }
            TryComma(hint);
            for (int i = number.Index + 1; i < number.Index + number.Length - 1; i++)
            {
                if (hint[i] is not ('1' or 'I' or 'l' or '|') ||
                    !char.IsAsciiDigit(hint[i - 1]) || !char.IsAsciiDigit(hint[i + 1])) continue;
                string fraction = hint[..i] + '/' + hint[(i + 1)..];
                choices.Add(fraction);
                TryComma(fraction);
            }
            if (choices.Count > 8) continue;
            var box = Rectangle.Ceiling(RectangleF.Inflate(line.Bounds, 3, 3));
            if (!new Rectangle(Point.Empty, source.Size).Contains(box) ||
                !line.RecognitionClipBounds.IsEmpty && !line.RecognitionClipBounds.Contains(box) ||
                result.ProtectedGraphics.Any(mark => mark.IntersectsWith(box)) ||
                result.Lines.Any(other => other != line && (other.Bounds.IntersectsWith(box) ||
                    other.ExcludedGraphicBounds.IntersectsWith(box))) || Crop(source, line, box) is not { } s) continue;
            if (--remaining < 0) break;
            using var canvas = new Bitmap(s.W + 48, Cell);
            using var g = Graphics.FromImage(canvas);
            using var format = CreateProofFormat(StringFormatFlags.MeasureTrailingSpaces);
            if (ProveCellReadings([s], [choices.ToArray()], source, canvas, g, format,
                TextRenderingHint.AntiAliasGridFit, token) && line.Text != hint)
                result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
        }
    }

    // Native OCR sometimes supplies a suffix only in the full panel read,
    // or an entire missing cell only in a separate region read. Neither has
    // reliable coordinates. Test them against the isolated ink of the grid,
    // requiring one common unhinted typeface and baseline across the group.
    private static bool ReadUnhintedCells(List<Strip> rows, TextRecognitionResult result, Bitmap source,
        Bitmap canvas, Graphics g, StringFormat format, CancellationToken token)
    {
        if (result.RecoveryRawText is not { Length: > 0 and <= 16384 } raw ||
            rows.Count is < 3 or > 96 || rows.Count(s => s.Row.Text.Length == 0) > 4 ||
            rows.Any(s => s.Row.Text.Length > 80 || s.W > 480 || s.H > 24)) return false;
        var separate = raw.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length <= 64 && t.Any(char.IsAsciiLetterOrDigit) && !t.Any(char.IsControl))
            .Distinct(StringComparer.Ordinal).Take(13).ToArray();
        string[] Candidates(Strip s)
        {
            string hint = s.Row.Text;
            if (hint.Length == 0) return separate;
            var candidates = new HashSet<string>(StringComparer.Ordinal) { hint };
            if (hint.Length < 3) return [hint];
            int start = 0;
            while ((start = raw.IndexOf(hint + " ", start, StringComparison.Ordinal)) >= 0)
            {
                int at = start;
                start += hint.Length + 1;
                if (at > 0 && !char.IsWhiteSpace(raw[at - 1])) continue;
                int end = start;
                while (end < raw.Length && !char.IsWhiteSpace(raw[end])) end++;
                if (end - start is >= 1 and <= 16) candidates.Add(raw[at..end]);
                if (candidates.Count > 5) return [hint];
            }
            return candidates.ToArray();
        }
        return ProveCellReadings(rows, rows.Select(Candidates).ToArray(), source, canvas, g, format,
            TextRenderingHint.AntiAlias, token);
    }

    private static bool ProveCellReadings(IReadOnlyList<Strip> cells, string[][] choices, Bitmap source,
        Bitmap canvas, Graphics g, StringFormat format, TextRenderingHint mode, CancellationToken token)
    {
        if (choices.Any(c => c.Length is 0 or > 12)) return false;
        // A missing suffix can make the widest cell a poor size estimate.
        // Prefer a native run with no competing reading.
        int seed = Enumerable.Range(0, cells.Count).Where(i => cells[i].Row.Text.Length >= 3)
            .OrderBy(i => choices[i].Length > 1).ThenByDescending(i => cells[i].Row.Text.Length).FirstOrDefault(-1);
        if (seed < 0) return false;
        var data = cells.Select(s => TextRecognition.ReadPixels(source, s.Area)).ToArray();
        var paper = cells.Select(s => source.GetPixel(s.Area.Left - 1, s.Area.Top)).ToArray();
        var ink = cells.Select((s, i) => Color.FromArgb(BitConverter.ToInt32(data[i], 4 * Array.IndexOf(s.Ink, s.Pen)))).ToArray();
        var order = Enumerable.Range(0, cells.Count).OrderBy(i => i == seed ? 0 : 1).ToArray();
        using var brush = new SolidBrush(Color.Black);
        int renders = 420;
        var previous = g.TextRenderingHint;
        try
        {
            g.TextRenderingHint = mode;
            var anchor = cells[seed];
            foreach (string family in new[] { "Segoe UI", "Arial", "Calibri", "Tahoma" })
            foreach (var style in new[] { FontStyle.Regular, FontStyle.Bold })
            {
                token.ThrowIfCancellationRequested();
                using var probe = new Font(family, 16, style, GraphicsUnit.Pixel);
                float width = g.MeasureString(anchor.Row.Text, probe, 4096, format).Width;
                if (width < 1) continue;
                int estimate = (int)Math.Round(16 * anchor.W / width);
                foreach (int size in new[] { estimate, estimate + 1, estimate - 1 })
                {
                    if (size is < 9 or > 28) continue;
                    using var font = new Font(family, size, style, GraphicsUnit.Pixel);
                    if (!choices[seed].Any(t => Fits(seed, t, font))) continue;
                    foreach (float offset in new[] { 0f, .5f, .25f, .75f, .1f, .2f, .3f, .4f, .6f, .7f, .8f, .9f })
                    {
                        var verified = new (string Text, List<TextWordRegion> Words)[cells.Count];
                        int count = 0, changes = 0;
                        foreach (int i in order)
                        {
                            var s = cells[i];
                            string? winner = null;
                            foreach (string text in choices[i])
                            {
                                if (!Fits(i, text, font)) continue;
                                token.ThrowIfCancellationRequested();
                                if (--renders < 0) return false;
                                g.Clear(paper[i]);
                                brush.Color = ink[i];
                                g.DrawString(text, font, brush, Pad, Pad + offset, format);
                                g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
                                int stride = s.W + 32;
                                var bytes = TextRecognition.ReadPixels(canvas, new Rectangle(0, 0, stride, Cell));
                                var r = Bounds(bytes, stride, 0, stride, s.Paper);
                                if (r.Size != s.Area.Size || r.Right >= stride - 1 || r.Bottom >= Cell - 1) continue;
                                int y = 0;
                                while (y < s.H && data[i].AsSpan(y * s.W * 4, s.W * 4).SequenceEqual(
                                    bytes.AsSpan(4 * ((r.Top + y) * stride + r.Left), s.W * 4))) y++;
                                if (y != s.H)
                                {
                                    if (mode != TextRenderingHint.AntiAlias) continue;
                                    int Edge(int end) => Pad - r.Left + (int)g.MeasureString(text[..end], font, 4096, format).Width;
                                    if (text == s.Row.Text)
                                    {
                                        bool label = text.All(c => char.IsAsciiLetter(c) || c is '.' or ' ') &&
                                            MatchesNativeLetterEdge(data[i], bytes, stride, r, paper[i].ToArgb());
                                        // Unhinted glyph coverage can round differently on the
                                        // two sides of a letter. Keep this exception inside a
                                        // single existing prefix and compare all digits exactly.
                                        if (!label)
                                        {
                                            if (text.Length < 3 || !char.IsAsciiLetter(text[0]) ||
                                                !text[1..].All(char.IsAsciiDigit) || --renders < 0) continue;
                                            // A short code may not sample all 16 levels. Use
                                            // the same font and brushes for a reference ramp.
                                            g.Clear(paper[i]);
                                            g.DrawString("AaBbWw0123456789", font, brush, Pad, Pad + offset, format);
                                            g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
                                            var ramp = TextRecognition.ReadPixels(canvas,
                                                new Rectangle(0, 0, Math.Min(canvas.Width, 220), Cell));
                                            if (!MatchesPairedCoverage(data[i], bytes, stride, r, 0, Edge(1),
                                                prefix: true, ramp)) continue;
                                        }
                                    }
                                    else
                                    {
                                        // A separate read must supply the entire appended token.
                                        // Never permit a shade change on its digits or in the label.
                                        int at = s.Row.Text.Length + 1;
                                        if (at <= 1 || text.Length < at + 2 ||
                                            !text.StartsWith(s.Row.Text + " ", StringComparison.Ordinal) ||
                                            !char.IsPunctuation(text[at]) || !text[(at + 1)..].All(char.IsAsciiDigit))
                                            continue;
                                        if (!TransfersMarkerInk(data[i], bytes, stride, r, Edge(at), Edge(at + 1))) continue;
                                    }
                                }
                                if (winner != null) return false;
                                winner = text;
                            }
                            if (winner == null || Words(s, winner, font, g, format) is not { Count: > 0 } words) break;
                            if (winner != s.Row.Text && ++changes > 4) break;
                            verified[i] = (winner, words);
                            count++;
                        }
                        if (count != cells.Count) continue;
                        if (cells.Count == 1 && changes == 0) return false;
                        token.ThrowIfCancellationRequested();
                        for (int i = 0; i < cells.Count; i++)
                        {
                            var line = cells[i].Row;
                            line.Text = verified[i].Text;
                            line.Bounds = cells[i].Area;
                            line.Words.Clear();
                            line.Words.AddRange(verified[i].Words);
                        }
                        return true;
                    }
                }
            }
            return false;
        }
        finally { g.TextRenderingHint = previous; }

        bool Fits(int i, string text, Font font) =>
            Math.Abs(g.MeasureString(text, font, 4096, format).Width - cells[i].W) <= 5;
    }

    // For an unchanged native label alone, the lightest antialias level may
    // round to the paper shade. Require one such pixel on the inside of the
    // ink rectangle and exactly the same color elsewhere in this rendering.
    internal static bool MatchesNativeLetterEdge(byte[] actual, byte[] rendered, int stride, Rectangle ink, int paper)
    {
        int shade = paper, nearest = paper, distance = int.MaxValue;
        var colors = new HashSet<int>();
        for (int y = 0; y < ink.Height; y++)
        for (int x = 0; x < ink.Width; x++)
        {
            int color = BitConverter.ToInt32(rendered, 4 * ((ink.Top + y) * stride + ink.Left + x));
            colors.Add(color);
            if (colors.Count > 16) return false;
            int gap = Math.Abs(((color >> 8) & 255) - ((paper >> 8) & 255));
            if (gap > 0 && gap < distance) { distance = gap; nearest = color; }
            int observed = BitConverter.ToInt32(actual, 4 * (y * ink.Width + x));
            if (color == observed) continue;
            if (shade != paper || color != paper && observed != paper ||
                x == 0 || x == ink.Width - 1 || y == 0 || y == ink.Height - 1) return false;
            shade = color == paper ? observed : color;
        }
        return colors.Count == 16 && distance <= 9 && shade == nearest && (shade >> 24) == (paper >> 24) &&
            Math.Abs((shade & 255) - (paper & 255)) is >= 1 and <= 9 &&
            Math.Abs(((shade >> 16) & 255) - ((paper >> 16) & 255)) is >= 1 and <= 9;
    }

    // The two sampled shades can move along a slanted stroke. Require
    // opposite steps within the mark. Never accept a difference in the
    // appended digits, background, solid ink, alpha or another channel.
    internal static bool TransfersMarkerInk(byte[] actual, byte[] rendered, int stride, Rectangle ink,
        int left, int right) => MatchesPairedCoverage(actual, rendered, stride, ink, left, right, prefix: false);

    internal static bool MatchesPairedCoverage(byte[] actual, byte[] rendered, int stride, Rectangle ink,
        int left, int right, bool prefix, byte[]? reference = null)
    {
        if (left < 0 || right > ink.Width || right - left < 2) return false;
        var colors = new HashSet<int>();
        if (reference != null)
        {
            for (int k = 0; k < reference.Length; k += 4)
            {
                colors.Add(BitConverter.ToInt32(reference, k));
                if (colors.Count > 16) return false;
            }
        }
        int first = -1, second = -1;
        int Expected(int n) => BitConverter.ToInt32(rendered,
            4 * ((ink.Top + n / ink.Width) * stride + ink.Left + n % ink.Width));
        for (int n = 0; n < ink.Width * ink.Height; n++)
        {
            int color = Expected(n);
            colors.Add(color);
            if (colors.Count > 16) return false;
            if (color == BitConverter.ToInt32(actual, 4 * n)) continue;
            int x = n % ink.Width;
            if (x < left || x >= right || second >= 0) return false;
            if (first < 0) first = n;
            else second = n;
        }
        if (second < 0 || colors.Count != 16) return false;
        int dx = Math.Abs(second % ink.Width - first % ink.Width);
        int dy = second / ink.Width - first / ink.Width;
        if (prefix)
        {
            if (dy != 0 || dx < 3 || first % ink.Width >= left + (right - left) / 2 ||
                second % ink.Width < left + (right - left) / 2 || first < ink.Width ||
                second >= (ink.Height - 1) * ink.Width) return false;
        }
        else if (!(dy == 0 && dx == 1 || dy == 1 && dx is 1 or 2)) return false;
        var ramp = colors.OrderBy(rgb => (rgb >> 8) & 255).ToArray();
        if (ramp.Select(rgb => (rgb >> 8) & 255).Distinct().Count() != ramp.Length) return false;
        int Step(int n)
        {
            int a = Array.IndexOf(ramp, Expected(n)), b = Array.IndexOf(ramp, BitConverter.ToInt32(actual, 4 * n));
            return a is > 0 and < 15 && b is > 0 and < 15 ? b - a : 0;
        }
        int delta = Step(first);
        return Math.Abs(delta) == 1 && Step(second) == (prefix ? delta : -delta);
    }
}
