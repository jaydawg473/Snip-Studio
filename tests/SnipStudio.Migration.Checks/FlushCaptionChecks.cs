using System.Drawing;
using SnipStudio;

internal static partial class Program
{
    private static void CheckFlushCaption()
    {
        using var image = new Bitmap(608, 310);
        using (var g = Graphics.FromImage(image))
        using (var stroke = new Pen(Color.Black, 2))
        {
            g.Clear(Color.White);
            g.FillRectangle(Brushes.Gainsboro, 0, 0, 608, 48);
            g.DrawLine(stroke, 571, 16, 587, 32);
            g.DrawLine(stroke, 571, 32, 587, 16);
            g.FillRectangle(Brushes.WhiteSmoke, 0, 230, 608, 80);
            foreach (int x in new[] { 262, 434 })
            {
                g.FillRectangle(Brushes.Gray, x, 245, 156, 48);
                g.FillRectangle(Brushes.White, x + 2, 247, 152, 44);
            }
        }
        TextRecognitionResult Read()
        {
            var result = new TextRecognitionResult { Available = true, Language = "en-US" };
            void Add(string text, Rectangle bounds)
            {
                var line = new TextLineRegion { Text = text, Bounds = bounds };
                line.Words.Add(new TextWordRegion { Text = text, Bounds = bounds });
                result.Lines.Add(line);
            }
            Add("Copy", new Rectangle(20, 13, 56, 20));
            Add("Retry", new Rectangle(313, 263, 54, 21));
            Add("Source", new Rectangle(40, 94, 62, 20));
            Add("X", new Rectangle(570, 15, 18, 18));
            Add("X", new Rectangle(40, 152, 16, 18));
            Add("Cancel", new Rectangle(478, 261, 68, 16));
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            OcrFontProof.FinishWindow(result, image, CancellationToken.None);
            return result;
        }
        var ok = Read();
        Check(ok.IsCaptionedDialog && ok.Lines.Select(l => l.Text).SequenceEqual(
            ["Copy", "Source", "X", "Retry", "Cancel"]) && ok.ProtectedGraphics.Any(g => g.Contains(579, 24)),
            "A flush dialog title with a drawn close control keeps a real X and orders scaled buttons independently");
        image.SetPixel(579, 17, Color.Black);
        var damaged = Read();
        Check(!damaged.IsCaptionedDialog && damaged.Lines.Count(l => l.Text == "X") == 2 &&
            !damaged.ProtectedGraphics.Any(g => g.Contains(579, 24)),
            "A mark outside the diagonals prevents suppression of a potential heading");
    }
}
