using System.Drawing;
using System.Windows.Forms;
using SnipStudio;

internal static partial class Program
{
    private static void CheckTableOmissions()
    {
        // Missing cells can be interleaved with genuine blanks. Keep equal
        // values on different rows and preserve a selected row's contrast.
        using var image = new Bitmap(324, 181);
        using var face = new Font("Segoe UI", 13, GraphicsUnit.Pixel);
        string[,] values = {
            { "Room", "Count", "Status" },
            { "Office", "0", "" },
            { "Kitchen", "14", "Open" },
            { "Den", "7", "Open" },
            { "Lobby", "", "Closed" },
            { "Attic", "0", "Open" }
        };
        var read = new TextRecognitionResult { Available = true };
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.White);
            for (int c = 0; c < 3; c++)
                g.DrawLine(Pens.LightGray, 108 + 102*c, 2, 108 + 102*c, 25);
            for (int r = 1; r <= 5; r++)
                g.FillRectangle(r == 3 ? Brushes.WhiteSmoke : Brushes.Black, 6, 26 + 21*(r-1), 306, 21);
            for (int c = 0; c < 3; c++)
            for (int r = 0; r <= 5; r++)
            {
                string text = values[r, c];
                if (text.Length == 0) continue;
                var box = new Rectangle(12 + 102*c, r == 0 ? 6 : 30 + 21*(r-1), 48, 13);
                Color bg = r == 0 ? Color.White : r == 3 ? Color.WhiteSmoke : Color.Black;
                TextRenderer.DrawText(g, text, face, new Rectangle(box.Left, box.Top-2, 88, 18),
                    r is 0 or 3 ? Color.Black : Color.White, bg,
                    TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
                if (text.Length != 1) read.Lines.Add(InterruptedLine(text, box, (text, box)));
            }
        }
        string original = read.Text = read.RawText = string.Join(Environment.NewLine, read.Lines.Select(x => x.Text));
        image.SetPixel(176, 98, Color.Red);
        OcrFontProof.RecoverShortCells(read, image, default);
        Check(read.DetectedGrid == null && read.Text == original, "A damaged blank cell invalidates the entire reconstruction");
        image.SetPixel(176, 98, Color.Black);
        OcrFontProof.RecoverShortCells(read, image, default);
        OcrFontProof.RecoverShortCells(read, image, default);
        Check(read.RawText == original && read.DetectedGrid is { } grid &&
            read.Lines.Select(l => l.Text).SequenceEqual(values.Cast<string>().Where(t => t.Length > 0)) &&
            read.Lines.Where(l => l.Text.Length == 1).Select(l => grid.Locate(l.Bounds)).SequenceEqual(
                new[] { (1, 1), (1, 3), (1, 5) }), "Recover repeated zeroes and a selected digit once without filling empty cells");
    }
}
