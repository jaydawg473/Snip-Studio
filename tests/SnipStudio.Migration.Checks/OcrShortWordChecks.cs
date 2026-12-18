using System.Drawing;
using System.Drawing.Text;
using SnipStudio;

internal static partial class Program
{
    private static void CheckShortWords()
    {
        using var image = new Bitmap(180, 48);
        using var font = new Font("Segoe UI", 14, GraphicsUnit.Pixel);
        const string original = "when is safe";
        var result = new TextRecognitionResult { Available = true, Language = "en-US", RawText = original, Text = original };
        var row = InterruptedLine(original, new RectangleF(30, 15, 87, 13),
            ("when", new RectangleF(30, 15, 32, 10)), ("is", new RectangleF(80, 15, 8, 10)),
            ("safe", new RectangleF(93, 15, 24, 10)));
        result.Lines.Add(row);

        void Draw(string value)
        {
            using var g = Graphics.FromImage(image);
            g.Clear(Color.White);
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            using var format = StringFormat.GenericTypographic;
            g.DrawString(value, font, Brushes.Black, 67, 10, format);
        }

        int Recover() => OcrShortWordRecovery.Recover(result, image, CancellationToken.None);
        foreach (string other in new[] { "", "ir", "lt", "11", "!" })
        {
            Draw(other);
            Check(Recover() == 0 && result.Text == original, "Context alone cannot supply a missing word");
        }
        Draw("it");
        image.SetPixel(69, 17, Color.Transparent);
        Check(Recover() == 0, "Transparent gap evidence cannot supply letters");
        Draw("it");
        result.ProtectedGraphics.Add(new RectangleF(68, 15, 7, 10));
        Check(Recover() == 0, "A graphic in a gap is never promoted to text");
        result.ProtectedGraphics.Clear();
        row.RecognitionClipBounds = row.Bounds;
        Check(Recover() == 0, "Do not change words in recognized table cells");
        row.RecognitionClipBounds = RectangleF.Empty;
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            OcrShortWordRecovery.Recover(result, image, cancelled.Token);
            Check(false, "Recognition cancellation is honored");
        }
        catch (OperationCanceledException) { Check(result.Text == original, "Cancelled gap reads preserve the original"); }
        Check(Recover() == 1 && result.Text == "when it is safe" && row.Text == result.Text &&
            row.Words.Count == 4 && row.Words[1].Text == "it" && row.Words[1].Bounds.Left > 62 &&
            row.Words[1].Bounds.Right < 80 && row.Words[1].Bounds.Contains(70, 20) &&
            result.RawText == original, "Restore a proven small word with its own selection and preserve raw OCR");
        Check(Recover() == 0 && row.Words.Count == 4, "Rereading a line does not duplicate a restored word");
    }
}
