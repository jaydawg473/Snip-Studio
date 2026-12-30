using System.Drawing;
using System.Drawing.Text;
using SnipStudio;

internal static partial class Program
{
    private static void CheckOcrInlineIntervals()
    {
        const string heading = "Exports / receipts";
        const string prefix = "Collect parcels between", interval = "11:20-13:45", suffix = "today.";
        const string sentence = prefix + " " + interval + " " + suffix;
        using var image = new Bitmap(550, 100);
        using var title = new Font("Arial", 18, FontStyle.Bold, GraphicsUnit.Pixel);
        using var body = new Font("Arial", 15, GraphicsUnit.Pixel);
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.FormatFlags |= StringFormatFlags.NoWrap;
        format.LineAlignment = StringAlignment.Center;
        float leftEnd, rightStart, end, headingEnd;
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.White);
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
            g.DrawString(heading, title, Brushes.Black, new RectangleF(16, 8, 510, 30), format);
            g.DrawString(sentence, body, Brushes.Black, new RectangleF(16, 51, 510, 23), format);
            leftEnd = 16 + g.MeasureString(prefix, body, 2048, format).Width;
            rightStart = 20 + g.MeasureString(prefix + " " + interval, body, 2048, format).Width;
            end = 16 + g.MeasureString(sentence, body, 2048, format).Width;
            headingEnd = 16 + g.MeasureString(heading, title, 2048, format).Width;
        }
        var result = new TextRecognitionResult { Available = true, RecoveryRawText = "11:20-18:45" };
        var first = new TextLineRegion { Text = "Exports I receipts", Bounds = new RectangleF(16, 12, headingEnd - 16, 22) };
        var before = new TextLineRegion { Text = prefix, Bounds = new RectangleF(16, 54, leftEnd - 16, 18) };
        var after = new TextLineRegion { Text = suffix, Bounds = new RectangleF(rightStart, 54, end - rightStart, 18) };
        result.Lines.AddRange([first, before, after]);
        OcrFontProof.RecoverInlineIntervals(result, image, CancellationToken.None);
        Check(result.Lines.Count == 3 && first.Text == "Exports I receipts" && before.Text == prefix,
            "An independently reported time that disagrees with the source cannot join fields");
        result.RecoveryRawText += "\r\n" + interval + "\n" + heading;
        result.ProtectedGraphics.Add(new RectangleF(leftEnd + 4, 56, 8, 8));
        OcrFontProof.RecoverInlineIntervals(result, image, CancellationToken.None);
        Check(first.Text == heading && first.Words[1].Text == "/" && result.Lines.Count == 3,
            "A verified slash replaces the stem without crossing a protected graphic");
        result.ProtectedGraphics.Clear();
        OcrFontProof.RecoverInlineIntervals(result, image, CancellationToken.None);
        Check(result.Lines.Count == 2 && before.Text == sentence &&
            result.Text == heading + Environment.NewLine + sentence &&
            before.Words.Single(w => w.Text == interval).Bounds is var span &&
            span.Left >= leftEnd && span.Right <= rightStart,
            "An independently recovered interval must fit the complete rendered sentence and keep its own word bounds");

        // Force an adjacent gray level on the diagonal, even if this
        // machine replays both font-cache states identically.
        void CheckEdge(int wordIndex, int change, bool accept)
        {
            var area = Rectangle.Ceiling(first.Words[wordIndex].Bounds);
            for (int x = area.Left; x < area.Right; x++)
            for (int y = area.Top; y < area.Bottom; y++)
            {
                var color = image.GetPixel(x, y);
                if (color.G is <= 32 or >= 220) continue;
                int level = color.G + change;
                var hint = new TextLineRegion { Text = "Exports I receipts",
                    Bounds = new RectangleF(16, 12, headingEnd - 16, 22) };
                var trial = new TextRecognitionResult { Available = true, RecoveryRawText = heading };
                trial.Lines.Add(hint);
                try
                {
                    image.SetPixel(x, y, Color.FromArgb(level, level, level));
                    OcrFontProof.RecoverInlineIntervals(trial, image, CancellationToken.None);
                    Check(accept ? hint.Text == heading && hint.Words.Count == 3 && hint.Words[1].Text == "/"
                        : hint.Text == "Exports I receipts" && hint.Words.Count == 0,
                        $"Missing word boxes, altered word {wordIndex}, intensity shift {change}");
                }
                finally { image.SetPixel(x, y, color); }
                return;
            }
            throw new InvalidOperationException("Missing antialiased edge in the inline interval fixture.");
        }
        CheckEdge(1, 12, true);
        CheckEdge(1, 32, false);
        CheckEdge(0, 12, false);
    }
}
