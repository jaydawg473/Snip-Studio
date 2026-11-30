using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Windows.Forms;
using SnipStudio;

internal static partial class Program
{
    private static void CheckOcrTextWeight()
    {
        const string label = "No text was detected";
        foreach ((int size, FontStyle expected) in new[] { (12, FontStyle.Regular), (13, FontStyle.Bold) })
        {
            using var source = new Bitmap(460, 46, PixelFormat.Format24bppRgb);
            using var font = new Font("Tahoma", size, expected, GraphicsUnit.Pixel);
            using (Graphics graphics = Graphics.FromImage(source))
            {
                graphics.Clear(Color.White);
                TextRenderer.DrawText(graphics, label, font, new Point(4, 4), Color.Black, Color.White,
                    TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            }
            VerifySourceWeight(source, label, Color.Black, Color.White, expected, $"Tahoma {size}px");
        }

        const string message = "please do shading on all tabs";
        foreach (FontStyle expected in new[] { FontStyle.Regular, FontStyle.Bold })
        {
            using var source = new Bitmap(460, 46, PixelFormat.Format24bppRgb);
            using var font = new Font("Segoe UI", 15, expected, GraphicsUnit.Pixel);
            using (Graphics graphics = Graphics.FromImage(source))
            {
                graphics.Clear(Color.Black);
                graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                graphics.DrawString(message, font, Brushes.White, new PointF(4, 4), StringFormat.GenericTypographic);
            }
            VerifySourceWeight(source, message, Color.White, Color.Black, expected, "Segoe UI on dark");
        }
    }

    private static void VerifySourceWeight(Bitmap source, string text, Color foreground, Color background, FontStyle expected, string sample)
    {
        var bounds = new Rectangle(Point.Empty, source.Size);
        SourceTextStyle initial = SourceTextMatcher.Estimate(source, bounds, text, foreground, background, CancellationToken.None);
        SourceTextStyle refined = SourceTextMatcher.RefineSizeOnUi(source, bounds, text, foreground, background, initial, CancellationToken.None);
        Check((refined.Style & FontStyle.Bold) == expected,
            $"Source weight {sample} stays {expected}; matched {refined.FontFamily} {refined.Style} at {refined.FontSizePixels:0.#} px");
    }
}
