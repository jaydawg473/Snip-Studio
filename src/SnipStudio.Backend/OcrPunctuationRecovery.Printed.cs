#nullable enable
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrPunctuationRecovery
{
    // Proportional text cannot use the fixed-pitch reader. Only apply a
    // replacement when the *entire row* renders back to the captured ink.
    private static readonly Regex ShortCode = new(@"\b[0-9]{2}-[0-9]{2,}", RegexOptions.CultureInvariant);
    private static readonly Regex MidPeriod = new(@"[a-z]\. [a-z]", RegexOptions.CultureInvariant);

    internal static int VerifyPrintedRows(TextRecognitionResult result, Bitmap image, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!result.Available || result.DetectedGrid != null || result.Lines.Count > 128 ||
            Math.Abs(result.TextAngle ?? 0) > .25) return 0;
        int budget = 4, changed = 0;
        foreach (var row in result.Lines)
        {
            if (budget <= 0) break;
            if (row.Text.Length is < 10 or > 100 || row.Words.Count < 3 ||
                !row.RecognitionClipBounds.IsEmpty || !row.ExcludedGraphicBounds.IsEmpty ||
                row.Bounds.Width is < 50 or > 960 || row.Bounds.Height is < 6 or > 26) continue;
            var code = ShortCode.Match(row.Text);
            var period = MidPeriod.Match(row.Text);
            if (!code.Success && !period.Success) continue;
            int pos = code.Success ? code.Index : period.Index + 1;
            if (pos < 5) continue;
            int index = -1, offset = 0, cursor = 0;
            for (int j = 0; j < row.Words.Count; j++)
            {
                var part = row.Words[j].Text;
                if (string.IsNullOrEmpty(part)) break;
                int at = row.Text.IndexOf(part, cursor, StringComparison.Ordinal);
                if (at < 0) break;
                cursor = at + part.Length;
                if (at <= pos && cursor >= pos + (code.Success ? 2 : 1))
                {
                    index = j;
                    offset = at;
                    break;
                }
            }
            if (index < 0) continue;
            Rectangle area = Rectangle.Intersect(new Rectangle(Point.Empty, image.Size),
                Rectangle.Ceiling(RectangleF.Inflate(row.Bounds, 4, 4)));
            if (area.IsEmpty || result.ProtectedGraphics.Any(g => g.IntersectsWith(area))) continue;
            budget--;
            string? replacement;
            try { replacement = MatchPrintedRow(image, area, row.Text, pos, code.Success, token); }
            catch (Exception e) when (e is ArgumentException or ExternalException) { continue; }
            if (replacement == null || replacement == row.Text) continue;
            token.ThrowIfCancellationRequested();
            var word = row.Words[index];
            word.Text = replacement.Substring(offset, word.Text.Length);
            row.Text = replacement;
            changed++;
        }
        if (changed != 0) result.Text = string.Join(Environment.NewLine, result.Lines.Select(r => r.Text));
        return changed;
    }

    private static string? MatchPrintedRow(Bitmap image, Rectangle box, string text, int pos, bool code,
        CancellationToken token)
    {
        var bg = image.GetPixel(box.Left, box.Top);
        if (bg.A != 255) return null;
        var fg = bg;
        int w = box.Width, h = box.Height;
        byte[] pixels = new byte[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                var c = image.GetPixel(x + box.Left, y + box.Top);
                if (c.A != 255) return null;
                pixels[y * w + x] = c.G;
                if (Math.Abs(c.G - bg.G) > Math.Abs(fg.G - bg.G)) fg = c;
            }
        if (Math.Abs(fg.G - bg.G) < 100) return null;
        int left = w, top = h, bottom = 0, right = 0;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if (Math.Abs(pixels[y * w + x] - bg.G) > 20)
                {
                    left = Math.Min(left, x);
                    right = Math.Max(right, x + 1);
                    top = Math.Min(top, y);
                    bottom = Math.Max(bottom, y);
                }
        if (left < 1 || top < 1 || bottom >= h - 1) return null;
        using var model = new Bitmap(w + 48, 56, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(model);
        using var brush = new SolidBrush(fg);
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
        string? verified = null;
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
        int remaining = 500;
        foreach (string name in new[] { "Segoe UI", "Calibri", "Arial", "Tahoma" })
        {
            for (int size = Math.Max(9, bottom - top); size <= Math.Min(30, (bottom - top + 1) * 1.55); size++)
            {
                using var font = new Font(name, size, GraphicsUnit.Pixel);
                if (Math.Abs(g.MeasureString(text, font, 2048, format).Width - (right - left)) > 24) continue;
                foreach (var mode in new[] { TextRenderingHint.AntiAliasGridFit, TextRenderingHint.ClearTypeGridFit })
                {
                    g.TextRenderingHint = mode;
                    int prefix = (int)g.MeasureString(text[..pos], font, 2048, format).Width;
                    if (prefix < 24 || prefix >= w) continue;
                    if (!Fits(text, prefix - 4, font)) continue;
                    if (Fits(text, w, font)) return null;
                    if (!code)
                    {
                        string choice = text[..pos] + "," + text[(pos + 1)..];
                        if (Fits(choice, w, font)) verified = choice;
                        continue;
                    }

                    var buffer = text.ToCharArray();
                    foreach (char a in alphabet)
                    {
                        buffer[pos] = a;
                        int limit = (int)g.MeasureString(new string(buffer, 0, pos + 1), font, 2048, format).Width;
                        // The measured advance is relative to the text origin. Remove
                        // the left gutter before checking the first glyph so a
                        // narrow candidate cannot pass on unchanged prefix ink.
                        if (!Fits(new string(buffer), left + limit - 3, font)) continue;
                        foreach (char b in alphabet)
                        {
                            buffer[pos + 1] = b;
                            string candidate = new(buffer);
                            if (!Fits(candidate, w, font)) continue;
                            if (verified != null && verified != candidate) return null;
                            verified = candidate;
                        }
                    }
                }
            }
        }
        return remaining > 0 ? verified : null;

        bool Fits(string candidate, int columns, Font fontForMatch)
        {
            token.ThrowIfCancellationRequested();
            if (columns <= 0 || columns > w || --remaining < 0) return false;
            g.Clear(bg);
            g.DrawString(candidate, fontForMatch, brush, 6, 4, format);
            g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
            byte[] test = global::SnipStudio.WinUI.Backend.OcrMonospace.Green(model);
            int width = model.Width, x0 = width, y0 = model.Height;
            for (int y = 0; y < model.Height; y++)
                for (int x = 0; x < width; x++)
                    if (Math.Abs(test[y * width + x] - bg.G) > 20)
                    {
                        if (x < x0) x0 = x;
                        if (y < y0) y0 = y;
                    }
            if (x0 == width || x0 + columns - left > width || y0 + h - top > model.Height) return false;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < columns; x++)
                {
                    int xx = x + x0 - left, yy = y + y0 - top;
                    int value = xx < 0 || yy < 0 ? bg.G : test[yy * width + xx];
                    if (value != pixels[y * w + x]) return false;
                }
            if (columns == w)
                for (int y = 0; y < model.Height; y++)
                    for (int x = 0; x < width; x++)
                        if ((x < x0 - left || x >= x0 + w - left || y < y0 - top || y >= y0 + h - top) &&
                            test[y * width + x] != bg.G) return false;
            return true;
        }
    }
}
