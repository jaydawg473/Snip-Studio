using System.Drawing;
using System.Windows.Forms;
using SnipStudio;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static void CheckFinalImageComparison()
    {
        CheckReviewRendering();
        foreach (bool dark in new[] { false, true })
        {
            using var image = new Bitmap(320, 100);
            using var font = new Font("Segoe UI", 16, GraphicsUnit.Pixel);
            using (var g = Graphics.FromImage(image))
            {
                var paper = dark ? Color.Black : Color.White;
                g.Clear(paper);
                foreach (var (text, y) in new[] { ("5046", 12), ("Warehouse", 50) })
                    TextRenderer.DrawText(g, text, font, new Point(12, y), dark ? Color.White : Color.Black,
                        paper, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            }
            var result = new TextRecognitionResult { Available = true };
            var box = new Rectangle(12, 14, 36, 16);
            var word = new TextWordRegion { Text = "5O46", Bounds = box };
            var row = new TextLineRegion { Text = word.Text, Bounds = box };
            row.Words.Add(word);
            result.Lines.Add(row);
            var second = new TextRecognitionResult { Available = true };
            second.Lines.Add(InterruptedLine("5046", box, ("5046", box)));
            OfflineOcrEngine.CompareFinalWords(result, image, second, default);
            var marks = OcrUncertainty.Find(result.Lines, result);
            Check(marks.Count == 1 && marks[0].Start == 1 && marks[0].LineIndex == 0 &&
                marks[0].Bounds.X > box.Left && marks[0].Bounds.X < box.Right && row.Text == "5O46",
                "Final comparison flags a substituted digit at its exact index and preserves the copy");
            // Swap the hypotheses. The source pixels have not changed.
            // A bad secondary read must not turn a correct digit yellow.
            (word.Text, row.Text) = ("5046", "5046");
            second.Lines[0].Words[0].Text = second.Lines[0].Text = "5O46";
            result.ReviewReads.Clear();
            result.ReviewReads.Add(("5O46", box, null));
            OfflineOcrEngine.CompareFinalWords(result, image, second, default);
            Check(OcrUncertainty.Find(result.Lines, result).Count == 0,
                "An exact pixel match defeats a false warning from a competing read");
            OfflineOcrEngine.FindMissingText(result, image, default);
            Check(result.PossibleMissingText.Count == 1 && result.PossibleMissingText[0].Contains(35, 60),
                "Flag an entire omitted word even when neither reader saw it");
            result.PossibleMissingText.Clear();
            result.ProtectedGraphics.Add(new RectangleF(0, 44, 220, 50));
            OfflineOcrEngine.FindMissingText(result, image, default);
            Check(result.PossibleMissingText.Count == 0, "Do not highlight protected graphics as missing text");
            using var stop = new CancellationTokenSource();
            stop.Cancel();
            try
            {
                OfflineOcrEngine.CheckFinalImageAsync(result, image, stop.Token).GetAwaiter().GetResult();
                Check(false, "Cancelled image verification must stop");
            }
            catch (OperationCanceledException) { Check(true, "Cancelled image verification stops"); }
        }
    }

    private static void CheckReviewRendering()
    {
        foreach (var (printed, other, size, bold, clearType) in new[]
        {
            ("09:17", "O9:17", 15, true, false),
            (@"E:\Tools\Data", @"E:\TooIs\Data", 13, false, true),
            ("35", "3S", 13, false, false)
        })
        {
            using var image = new Bitmap(192, 54);
            using var font = new Font(bold || clearType ? "Segoe UI" : "Georgia", size,
                bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);
            Color background = clearType ? Color.White : Color.FromArgb(32,31,37);
            Color ink = clearType ? Color.Black : Color.FromArgb(171,201,246);
            using (var g = Graphics.FromImage(image))
            {
                g.Clear(background);
                if (clearType)
                {
                    g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                    using var brush = new SolidBrush(ink);
                    g.DrawString(printed, font, brush, 18, 12);
                }
                else
                    TextRenderer.DrawText(g, printed, font, new Point(18, 12), ink, background,
                        TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            }
            var bounds = Rectangle.Empty;
            for (int y = 0; y < image.Height; y++)
            for (int x = 0; x < image.Width; x++)
            {
                if (image.GetPixel(x, y).ToArgb() == background.ToArgb()) continue;
                var pixel = new Rectangle(x, y, 1, 1);
                bounds = bounds.IsEmpty ? pixel : Rectangle.Union(bounds, pixel);
            }
            if (!bold && !clearType) image.SetPixel(bounds.Left - 2, bounds.Top + 1, ink);
            var read = new TextRecognitionResult { Available = true };
            var line = InterruptedLine(printed, bounds, (printed, bounds));
            read.Lines.Add(line);
            read.ReviewReads.Add((other, bounds, null));
            var second = new TextRecognitionResult { Available = true };
            Check(OcrUncertainty.Find(read.Lines, read).Count == 1, "A competing read starts flagged " + printed);
            OfflineOcrEngine.CompareFinalWords(read, image, second, default);
            Check(OcrUncertainty.Find(read.Lines, read).Count == 0 && line.Text == printed,
                "Only exact pixels dismiss a competing read " + printed);
            read.VerifiedWords.Clear();
            read.ReviewReads.Clear();
            read.WeakReadings.Add((printed, bounds, [printed.Length - 1]));
            OfflineOcrEngine.CompareFinalWords(read, image, second, default);
            Check(OcrUncertainty.Find(read.Lines, read).Count == 0 && line.Text == printed,
                "Unique printed final character clears a weak vote " + printed);
            read.VerifiedWords.Clear();
            read.WeakReadings.Clear();
            read.ReviewReads.Add((printed, bounds, [0, 1]));
            OfflineOcrEngine.CompareFinalWords(read, image, second, default);
            Check(OcrUncertainty.Find(read.Lines, read).Count == 2,
                "Multiple weak glyphs retain their warnings " + printed);
            read.ReviewReads.Clear();
            read.ReviewReads.Add((other, bounds, null));
            image.SetPixel(bounds.Left, bounds.Top, Color.Red);
            OfflineOcrEngine.CompareFinalWords(read, image, second, default);
            Check(OcrUncertainty.Find(read.Lines, read).Count == 1 && line.Text == printed,
                "A mismatched color keeps the warning " + printed);
        }
    }
}
