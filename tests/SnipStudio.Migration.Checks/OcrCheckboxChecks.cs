using System.Drawing;
using SnipStudio;

internal static partial class Program
{
    private static void CheckOcrCheckbox()
    {
        static TextRecognitionResult Read(bool ink = false, bool damaged = false, bool item = false)
        {
            using var source = new Bitmap(202, 100);
            var result = new TextRecognitionResult { Available = true };
            using (var g = Graphics.FromImage(source))
            {
                g.Clear(Color.White);
                g.DrawLine(Pens.Gray, 0, 0, 0, 99);
                for (int i = 0; i < 3; i++)
                {
                    int y = 6 + 30 * i;
                    g.FillRectangle(Brushes.DimGray, 3, y, 13, 13);
                    g.FillRectangle(Brushes.WhiteSmoke, 4, y + 1, 11, 11);
                    var label = new RectangleF(20, y, 57, 13);
                    if (i < 2)
                    {
                        var row = InterruptedLine("Check", label, ("Check", label));
                        row.ExcludedGraphicBounds = new Rectangle(2, y - 1, 15, 15);
                        result.ProtectedGraphics.Add(row.ExcludedGraphicBounds);
                        result.Lines.Add(row);
                        continue;
                    }
                    var box = new RectangleF(0, y - 2, 16.5f, 16);
                    string prefix = item ? "2)" : "O)";
                    result.Lines.Add(InterruptedLine(prefix + " Inspect", RectangleF.Union(box, label),
                        (prefix, box), ("Inspect", label)));
                }
            }
            if (ink) source.SetPixel(1, 73, Color.Black);
            if (damaged) source.SetPixel(3, 66, Color.Gray);
            result.RawText = result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            OcrFontProof.ProtectFormChoices(result, source, CancellationToken.None);
            return result;
        }

        var corrected = Read();
        Check(corrected.Lines[^1].Words.Single().Text == "Inspect" &&
            corrected.Lines[^1].ExcludedGraphicBounds == new RectangleF(2, 65, 15, 15) &&
            corrected.RawText.EndsWith("O) Inspect", StringComparison.Ordinal) &&
            corrected.Text.EndsWith(Environment.NewLine + "Inspect", StringComparison.Ordinal),
            "A padded punctuation read matching two protected checkbox images stays out of the caption");
        foreach (var read in new[] { Read(ink: true), Read(damaged: true), Read(item: true) })
            Check(read.Text == read.RawText && read.Lines[^1].Words.Count == 2 && read.ProtectedGraphics.Count == 2,
                "Extra ink, a different checkbox or a numbered item prevents punctuation removal");
    }
}
