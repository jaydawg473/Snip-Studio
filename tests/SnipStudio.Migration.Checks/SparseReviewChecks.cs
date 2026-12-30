using System.Drawing;
using System.Windows.Forms;
using SnipStudio;

internal static partial class Program
{
    private static void CheckSparseReview()
    {
        using var image = new Bitmap(324, 196);
        using var face = new Font("Segoe UI", 13, GraphicsUnit.Pixel);
        string[,] cells = {
            { "Item", "Grade", "Zone" },
            { "Panel", "K", "North" },
            { "Sheet", "B", "West" },
            { "Strip", "03", "" },
            { "Motor", "R", "East" },
            { "Clamp", "", "West" },
            { "Box", "A", "South" },
            { "Tube", "F", "West" }
        };
        var read = new TextRecognitionResult { Available = true };
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.White);
            for (int c = 0; c < 3; c++) g.DrawLine(Pens.LightGray, 108 + 102*c, 2, 108 + 102*c, 25);
            g.FillRectangle(Brushes.WhiteSmoke, 6, 47, 306, 21);
            for (int c = 0; c < 3; c++)
            for (int r = 0; r < cells.GetLength(0); r++)
            {
                string text = cells[r,c];
                if (text.Length == 0) continue;
                var box = new Rectangle(12 + 102*c, r == 0 ? 6 : 32 + 21*(r-1), c == 1 && r > 0 ? 9 : 48, 11);
                TextRenderer.DrawText(g, text, face, new Rectangle(box.Left, box.Top-3, 88, 18),
                    Color.Black, r == 2 ? Color.WhiteSmoke : Color.White,
                    TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
                if (c != 1 || r is 0 or 1 or 4) read.Lines.Add(InterruptedLine(text, box, (text, box)));
            }
        }
        string original = read.RawText = read.Text = string.Join(Environment.NewLine, read.Lines.Select(l => l.Text));
        read.ProtectedGraphics.Add(new Rectangle(114, 53, 8, 10));
        OcrFontProof.RecoverShortCells(read, image, default, warnOnly: true);
        Check(read.PossibleMissingText.Count == 0, "Protected graphics cannot supply a missing sparse cell");
        read.ProtectedGraphics.Clear();
        OcrFontProof.RecoverShortCells(read, image, default, warnOnly: true);
        OcrFontProof.RecoverShortCells(read, image, default, warnOnly: true);
        Check(read.Text == original && read.DetectedGrid == null && read.PossibleMissingText.Count == 4 &&
            read.PossibleMissingText.Select(b => (int)((b.Top - 26) / 21) + 1).SequenceEqual(new[] { 2, 3, 6, 7 }) &&
            read.PossibleMissingText.All(b => b.Left > 108 && b.Right < 210),
            "Only occupied short cells are marked once and the column-major replay remains unchanged");
        read.PossibleMissingText.Clear();
        var siblings = read.Lines.Where(l => l.Text is "K" or "R").ToArray();
        foreach (var line in siblings) read.Lines.Remove(line);
        OcrFontProof.RecoverShortCells(read, image, default);
        Check(read.DetectedGrid == null && read.Text == original, "Do not infer a letter column without a read peer");
        read.Lines.AddRange(siblings);
        OcrFontProof.RecoverShortCells(read, image, default);
        Check(read.RawText == original && read.DetectedGrid is { } grid &&
            read.Lines.Select(l => l.Text).SequenceEqual(cells.Cast<string>().Where(t => t.Length > 0)) &&
            read.Lines.Where(l => l.Text == "03").Select(l => grid.Locate(l.Bounds)).Single() == (1, 3),
            "Restore proven letters and a leading zero in row order without filling neighboring blanks");
    }
}
