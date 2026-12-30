using System.Drawing;
using System.Windows.Forms;
using SnipStudio;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static void CheckFinalImageComparison()
    {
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
}
