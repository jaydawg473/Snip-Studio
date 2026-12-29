using System.Drawing;
using System.Drawing.Text;
using System.Windows.Forms;
using SnipStudio;

internal static partial class Program
{
    private static void CheckPairedReadouts()
    {
        using var image = new Bitmap(530, 145);
        using var font = new Font("Segoe UI", 15, GraphicsUnit.Pixel);
        string[] labels = ["Speed", "Temperature", "Motor 3 at 81% load", "Unit 6 at 32% load", "Area 5 / D", "Room 9 / E"];
        var boxes = new List<Rectangle>();
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.FromArgb(28, 42, 55));
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            for (int i = 0; i < labels.Length; i++)
            {
                int x = 14 + (i % 2) * 260, y = 9 + (i / 2) * 43;
                const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
                TextRenderer.DrawText(g, labels[i], font, new Point(x, y), Color.White, flags);
                boxes.Add(new Rectangle(x, y, TextRenderer.MeasureText(g, labels[i], font, new Size(224, 34), flags).Width, 21));
            }
        }

        TextRecognitionResult Read(string alternate, bool protect = false)
        {
            var result = new TextRecognitionResult { Available = true, RecoveryRawText = alternate };
            foreach (int i in new[] { 0, 2, 4, 1, 3, 5 })
            {
                string text = i == 3 ? "Unit 6 at load" : labels[i];
                var line = new TextLineRegion { Text = text, Bounds = boxes[i] };
                line.Words.Add(new TextWordRegion { Text = text, Bounds = boxes[i] });
                result.Lines.Add(line);
            }
            if (protect) result.ProtectedGraphics.Add(boxes[3]);
            OcrFontProof.RecoverPairedReadouts(result, image, CancellationToken.None);
            return result;
        }

        var fixedRows = Read("Unit 6 at32% load");
        Check(fixedRows.Lines.Select(l => l.Text).SequenceEqual(labels) &&
            fixedRows.Text == string.Join(Environment.NewLine, labels) &&
            fixedRows.Lines[3].Words[3].Text == "32%" &&
            fixedRows.Lines[3].Words.All(w => boxes[3].Contains(Rectangle.Round(w.Bounds))),
            "Paired instrument readings recover the missing percent, preserve word positions and read across rows");
        foreach (var unchanged in new[] { Read("Unit 6 at82% load"), Read("Unit 6 at32% load", true) })
            Check(unchanged.Lines[4].Text == "Unit 6 at load" && unchanged.Lines[1].Text == labels[2],
                "A conflicting reading or protected image cannot trigger a corrected percentage or reordering");
    }
}
