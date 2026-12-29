using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Forms;
using Recognition = SnipStudio.TextRecognitionResult;
using LineRegion = SnipStudio.TextLineRegion;

internal static partial class Program
{
    private static void CheckItalicRuns()
    {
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
