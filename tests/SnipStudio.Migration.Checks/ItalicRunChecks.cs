using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Forms;
using Recognition = SnipStudio.TextRecognitionResult;
using LineRegion = SnipStudio.TextLineRegion;

internal static partial class Program
{
    private static void CheckItalicStemAndBar()
    {
        using var image = new Bitmap(420, 48, PixelFormat.Format24bppRgb);
        using var face = new Font("Georgia", 13, FontStyle.Italic, GraphicsUnit.Pixel);
        using var format = SnipStudio.OcrFontProof.CreateProofFormat(StringFormatFlags.MeasureTrailingSpaces);
        string[] printed = ["May", "|", "Part", "I", "Summary"];
        var line = new LineRegion();
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.White);
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            int x = 14;
            foreach (string text in printed)
            {
                g.DrawString(text, face, Brushes.Black, x, 10, format);
                int width = (int)Math.Ceiling(g.MeasureString(text, face, 4096, format).Width);
                line.Words.Add(new() { Text = text == "|" ? "I" : text, Bounds = new Rectangle(x, 10, width, 18) });
                x += width + 12;
            }
            line.Bounds = new Rectangle(12, 10, x - 20, 18);
        }
        line.Text = string.Join(" ", line.Words.Select(w => w.Text));
        var result = new Recognition { Available = true, Text = line.Text, RawText = line.Text };
        result.Lines.Add(line);
        SnipStudio.OcrFontProof.RecoverItalicRuns(result, image, default);
        Check(result.Text == string.Join(" ", printed) && line.Words.Select(w => w.Text).SequenceEqual(printed),
            "Distinguish an italic bar from a genuine standalone capital letter in the same heading");
    }

    private static void CheckSerifSpacing()
    {
        const string printed = "Keep six clean bins on the upper rack.";
        using var format = SnipStudio.OcrFontProof.CreateProofFormat(StringFormatFlags.MeasureTrailingSpaces);
        using var face = new Font("Georgia", 15, GraphicsUnit.Pixel);
        foreach (var (bad, correct) in new[] { ("bns", "bins"), ("upperrack.", "upper rack.") })
        {
            using var image = new Bitmap(460, 50, PixelFormat.Format24bppRgb);
            string guess = printed.Replace(correct, bad);
            var line = new LineRegion { Text = guess, Bounds = new Rectangle(12, 10, 395, 20) };
            using (var g = Graphics.FromImage(image))
            {
                g.Clear(Color.White);
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                g.DrawString(printed, face, Brushes.Black, 12, 10, format);
                int index = 0;
                foreach (string word in guess.Split(' '))
                {
                    string visible = word == bad ? correct : word;
                    float x = 12 + g.MeasureString(printed[..index], face, 4096, format).Width;
                    float width = g.MeasureString(visible, face, 4096, format).Width;
                    line.Words.Add(new() { Text = word, Bounds = new RectangleF(x, 12, width, 16) });
                    index += visible.Length + 1;
                }
            }
            var result = new Recognition { Available = true, Text = guess, RawText = guess };
            result.Lines.Add(line);
            SnipStudio.OcrFontProof.RecoverItalicRuns(result, image, default);
            Check(result.Text == printed && result.RawText == guess &&
                string.Join(" ", line.Words.Select(w => w.Text)) == printed,
                "Verify a missing serif letter or gap across a complete line of proportionally spaced text");
        }
    }

    private static void CheckItalicRuns()
    {
        CheckSerifSpacing();
        CheckItalicStemAndBar();
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        using var face = new Font("Cambria", 15, FontStyle.Italic, GraphicsUnit.Pixel);
        foreach (string printed in new[] { "Daily Log | Phase 3 / Gate 4", "Daily Log / Phase 3 / Gate 4" })
        {
            using var image = new Bitmap(320, 48, PixelFormat.Format24bppRgb);
            int width;
            using (var g = Graphics.FromImage(image))
            {
                g.Clear(Color.White);
                TextRenderer.DrawText(g, printed, face, new Point(12, 8), Color.FromArgb(102, 102, 102), Color.White, flags);
                width = TextRenderer.MeasureText(g, printed, face, Size.Empty, flags).Width;
            }
            string guess = printed.Replace("Daily Log", "DailyLog").Replace('|', '/');
            var native = new Recognition { Available = true, RawText = guess, Text = guess };
            var line = new LineRegion { Text = guess, Bounds = new Rectangle(12, 10, width, 17) };
            foreach (string word in guess.Split(' ')) line.Words.Add(new() { Text = word });
            native.Lines.Add(line);
            SnipStudio.OcrFontProof.RecoverItalicRuns(native, image, default);
            Check(native.RawText == guess && native.Text == printed && line.Text == printed &&
                string.Join(" ", line.Words.Select(w => w.Text)) == printed &&
                line.Words.All(w => w.Bounds.Width > 0 && w.Bounds.Height > 0 && line.Bounds.Contains(w.Bounds)),
                "Restore an italic word gap while preserving each independently printed slash or bar");
        }
    }
}
