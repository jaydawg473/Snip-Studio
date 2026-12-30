using System.Drawing;
using System.Windows.Forms;
using SnipStudio;

internal static partial class Program
{
    private static void CheckProseRuns()
    {
        static TextRecognitionResult Read(string family, bool damage = false, bool protect = false)
        {
            using var image = new Bitmap(310, 152);
            using var font = new Font(family, 13, GraphicsUnit.Pixel);
            var paper = Color.FromArgb(21, 30, 32);
            var ink = Color.FromArgb(222, 228, 234);
            var result = new TextRecognitionResult { Available = true };
            using (var g = Graphics.FromImage(image))
            {
                g.Clear(paper);
                Add("The green box is ready.", "The green box is ready.", 8);
                Add("Power cord on the desk.", "Power cord onthe desk.", 34);
                Add("Wait for me by the gate.", "Wat for me by the gate.", 60);
                Add("The floor is at level B.", "The floor is atlevel B.", 86);
                Add("A pair of boots is here.", "A pair ofboots is here.", 112);
                void Add(string printed, string read, int y)
                {
                    TextRenderer.DrawText(g, printed, font, new Point(12, y), ink, paper,
                        TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
                    var row = new TextLineRegion { Text = read, Bounds = new Rectangle(9, y, 245, 20) };
                    foreach (var word in read.Split(' ')) row.Words.Add(new TextWordRegion { Text = word });
                    result.Lines.Add(row);
                }
            }
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(r => r.Text));
            if (damage) image.SetPixel(8, 40, Color.Red);
            if (protect) result.ProtectedGraphics.Add(new Rectangle(80, 37, 20, 10));
            OcrFontProof.ReviewProseRuns(result, image, default);
            return result;
        }
        foreach (var family in new[] { "Tahoma", "Georgia" })
        {
            var result = Read(family);
            var row = result.Lines[1];
            Check(row.Text == "Power cord on the desk." && row.Words.Count == 5 &&
                row.Words[2].Text == "on" && row.Words[2].Bounds.Right < row.Words[3].Bounds.Left &&
                result.Lines[2].Text == "Wait for me by the gate." &&
                result.Lines[3].Text == "The floor is at level B.",
                "Native prose proof restores a dropped space, word geometry and missing letters in " + family);
            var words = result.Lines[4].Words;
            Check(result.Text.EndsWith("A pair of boots is here.", StringComparison.Ordinal) &&
                words.Count == 6 && words[2].Text == "of" && words[3].Text == "boots" &&
                words[2].Bounds.Right <= words[3].Bounds.Left,
                "Verified prose can separate adjacent serif tips without overlapping word boxes in " + family);
        }
        Check(Read("Georgia", damage: true).Lines[1].Text == "Power cord onthe desk." &&
            Read("Tahoma", protect: true).Lines[1].Text == "Power cord onthe desk.",
            "Stray source ink or a protected graphic prevents prose changes");
    }
}
