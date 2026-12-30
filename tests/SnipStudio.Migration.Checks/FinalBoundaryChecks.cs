using System.Drawing;
using System.Windows.Forms;
using SnipStudio;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static void CheckFinalBoundaries()
    {
        foreach (bool dark in new[] { false, true })
        {
            using var bitmap = new Bitmap(364, 174);
            using var font = new Font("Georgia", 13, GraphicsUnit.Pixel);
            var paper = dark ? Color.FromArgb(21, 30, 32) : Color.White;
            var ink = dark ? Color.FromArgb(222, 228, 234) : Color.Black;
            var result = new TextRecognitionResult { Available = true };
            using (var g = Graphics.FromImage(bitmap))
            {
                g.Clear(paper);
                void Draw(string printed, string read, int y)
                {
                    TextRenderer.DrawText(g, printed, font, new Point(12, y), ink, paper,
                        TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
                    var row = new TextLineRegion { Text = read, Bounds = new Rectangle(9, y, 315, 20) };
                    int x = 12;
                    foreach (string text in read.Split(' '))
                    {
                        int width = TextRenderer.MeasureText(g, text, font, Size.Empty,
                            TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
                        row.Words.Add(new TextWordRegion { Text = text, Bounds = new Rectangle(x, y, width, 16) });
                        x += width + 3;
                    }
                    result.Lines.Add(row);
                }
                Draw("Light from the open door.", "Light from the open door.", 8);
                Draw("A pair of boots is here.", "A pair ofboots is here.", 34);
                Draw("Two birds in the window.", "Two birds in the win dow.", 60);
                Draw("Clouds over the mountain.", "Clouds over the mountain.", 86);
                Draw("The box is on the floor.", "The box is onthe floor.", 112);
                Draw("They sent out the note.", "They sent out the", 138);
                var tail = result.Lines[^1];
                int end = TextRenderer.MeasureText(g, tail.Text, font, Size.Empty,
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
                tail.Bounds = new Rectangle(9, 138, end + 3, 20);
            }
            result.ProtectedGraphics.Add(new Rectangle(18, 115, 55, 10));
            string before = string.Join("\n", result.Lines.Select(l => l.Text));
            var boxes = result.Lines.SelectMany(l => l.Words).Select(w => w.Bounds).ToArray();
            OcrFontProof.CheckFinalBoundaries(result, bitmap, default);
            OcrFontProof.CheckFinalBoundaries(result, bitmap, default);
            var flags = OcrUncertainty.Find(result.Lines, result);
            Check(flags.Select(f => (f.LineIndex, f.Start)).SequenceEqual(new[] { (1, 9), (2, 19), (2, 21) }),
                "Flag both kinds of space error exactly once without marking correct or protected text");
            Check(result.PossibleMissingText.Count == 1 &&
                result.PossibleMissingText[0].Left >= result.Lines[^1].Bounds.Right,
                "Find omitted trailing words on an otherwise correct row without painting its prefix");
            Check(before == string.Join("\n", result.Lines.Select(l => l.Text)) &&
                boxes.SequenceEqual(result.Lines.SelectMany(l => l.Words).Select(w => w.Bounds)),
                "A second verification cannot change copied text or source boxes");
            OcrFontProof.ReviewProseRuns(result, bitmap, default);
            Check(result.Lines[^1].Text == "They sent out the note." &&
                result.Lines[^1].Words[^1].Text == "note.",
                "Only the correction pass may restore pixel-verified trailing prose");
        }
    }
}
