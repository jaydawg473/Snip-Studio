using System.Drawing;
using System.Windows.Forms;
using SnipStudio;

internal static partial class Program
{
    private static void CheckOcrShortCells()
    {
        CheckShortLabels(12, "C34");
        CheckShortLabels(13, "97%");
        CheckShortLabels(13, "00:47:30", fragmented: true);
    }

    private static void CheckShortLabels(int size, string lastLabel, bool fragmented = false)
    {
        using var image = new Bitmap(313, 154);
        var read = new TextRecognitionResult { Available = true };
        string[,] cells = { { "Device", "Rack", "Room" }, { "Pump", "x37", "South" },
            { "Fan", "x68", "West" }, { "Panel", "", "East" }, { "Motor", lastLabel, "North" } };
        if (fragmented) cells[1, 2] = "12:05 AM";
        using (var g = Graphics.FromImage(image))
        using (var font = new Font("Segoe UI", size, GraphicsUnit.Pixel))
        {
            g.Clear(Color.White);
            for (int c = 0; c < 3; c++)
                g.DrawLine(Pens.LightGray, 101 + 100 * c, 2, 101 + 100 * c, 25);
            for (int r = 1; r < 5; r++)
                g.FillRectangle(r == 2 ? Brushes.Gainsboro : Brushes.Black, 6, 26 + 21 * (r - 1), 296, 21);
            for (int c = 0; c < 3; c++)
            for (int r = 0; r < 5; r++)
            {
                string text = cells[r, c];
                if (text == "") continue;
                var ink = new Rectangle(12 + c * 100, r == 0 ? 6 : 30 + (r - 1) * 21, 46, 13);
                var paper = r == 0 ? Color.White : r == 2 ? Color.Gainsboro : Color.Black;
                TextRenderer.DrawText(g, text, font, new Rectangle(ink.Left, ink.Top - 2, 78, 18),
                    r is 0 or 2 ? Color.Black : Color.White, paper,
                    TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
                if (fragmented && r == 1 && c == 2)
                {
                    var a = new Rectangle(ink.Left, ink.Top, 32, 13);
                    var b = new Rectangle(ink.Left + 35, ink.Top, 24, 13);
                    read.Lines.Add(InterruptedLine("12:05", a, ("12:05", a)));
                    read.Lines.Add(InterruptedLine("AM", b, ("AM", b)));
                    continue;
                }
                if (c != 1 || r == 0) read.Lines.Add(InterruptedLine(text, ink, (text, ink)));
            }
        }
        using var damaged = (Bitmap)image.Clone();
        damaged.SetPixel(145, 31, Color.Red);
        OcrFontProof.RecoverShortCells(read, damaged, default);
        Check(read.Lines.Count == (fragmented ? 12 : 11) && read.DetectedGrid == null, "Damaged short labels cannot partially change a list");
        OcrFontProof.RecoverShortCells(read, image, default);
        Check(read.DetectedGrid != null && read.Lines.Select(l => l.Text).SequenceEqual(
            cells.Cast<string>().Where(s => s.Length > 0)),
            "Native list proof recovers short codes across a selected row without filling a blank cell");
    }
}
