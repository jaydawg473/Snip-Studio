using System.Drawing;
using System.Drawing.Text;
using SnipStudio;

internal static partial class Program
{
    private static void CheckOcrTerminalTable()
    {
        string[][] rows =
        [
            ["Sensor", "Path", "Rate (Hz)", "Scale"],
            ["BB00-27", "Pipe 9", "10.05", "-0.140"],
            ["Q127-04", "", "0.004", "0.625"],
            ["Q127-04", "Rack A", "2.050", "+2.35"],
            ["Z901-12", "Drain", "-0.02", "0.625"],
            ["K700-08", "Loop 2", "0.004", "-1.32"]
        ];
        const int width = 138, height = 29;
        using var image = new Bitmap(width * rows[0].Length, rows.Length * height);
        using var body = new Font("Consolas", 15, GraphicsUnit.Pixel);
        using var heading = new Font("Consolas", 15, FontStyle.Bold, GraphicsUnit.Pixel);
        using var pen = new SolidBrush(Color.FromArgb(32, 32, 32));
        var cells = new List<(int Col, int Row, string Text, Rectangle Ink)>();
        using (var draw = Graphics.FromImage(image))
        using (var format = StringFormat.GenericTypographic)
        {
            draw.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            for (int row = 0; row < rows.Length; row++)
            {
                var font = row == 0 ? heading : body;
                int top = row * height;
                using var paper = new SolidBrush(row == 0 ? Color.FromArgb(227, 231, 230) :
                    row == 3 ? Color.FromArgb(195, 216, 238) : row % 2 == 1 ? Color.White : Color.FromArgb(245, 245, 243));
                draw.FillRectangle(paper, 0, top, image.Width, height);
                draw.FillRectangle(Brushes.LightGray, 0, top + height - 1, image.Width, 1);
                for (int col = 0; col < rows[row].Length; col++)
                {
                    int left = col * width;
                    if (col > 0) draw.FillRectangle(Brushes.LightGray, left, top, 1, height);
                    string text = rows[row][col];
                    if (text.Length == 0) continue;
                    float x = col < 2 ? left + 11 : left + width - 14 - draw.MeasureString(text, font, 4096, format).Width;
                    draw.DrawString(text, font, pen, x, top + 4.25f, format);
                }
            }
        }
        for (int row = 0; row < rows.Length; row++)
        for (int col = 0; col < rows[row].Length; col++)
        {
            if (rows[row][col].Length == 0) continue;
            int left = col * width, top = row * height;
            int paper = image.GetPixel(left + 1, top).ToArgb();
            Rectangle ink = Rectangle.Empty;
            for (int y = top; y < top + height - 1; y++)
            for (int x = left + 1; x < left + width - 1; x++)
            {
                if (image.GetPixel(x, y).ToArgb() == paper) continue;
                var pixel = new Rectangle(x, y, 1, 1);
                ink = ink.IsEmpty ? pixel : Rectangle.Union(ink, pixel);
            }
            cells.Add((col, row, rows[row][col], ink));
        }

        TextRecognitionResult Native()
        {
            var read = new TextRecognitionResult { Available = true };
            foreach (var (col, row, text, box) in cells.OrderBy(c => c.Col))
            {
                if (row == 3 && col == 3) continue;
                string hint = text.Replace('0', 'e').Replace("(Hz)", "(hz)");
                read.Lines.Add(InterruptedLine(hint, box, (hint, box)));
            }
            read.RawText = read.Text = string.Join(Environment.NewLine, read.Lines.Select(l => l.Text));
            return read;
        }
        var result = Native();
        string original = result.RawText;
        Check(OcrFontProof.TryVerifyPanel(result, image, CancellationToken.None) &&
            result.RawText == original && result.Text == string.Join(Environment.NewLine, cells.Select(c => c.Text)) &&
            result.Lines.Select(l => l.Text).SequenceEqual(cells.Select(c => c.Text)),
            "A ruled monospaced table recovers signed values, duplicates and missing cells in row order");
        Check(result.DetectedGrid is { } grid && result.Lines.Count == cells.Count &&
            result.Lines.Zip(cells).All(p => grid.Locate(p.First.Bounds) == (p.Second.Col, p.Second.Row) &&
                p.First.Bounds == p.Second.Ink && p.First.RecognitionClipBounds.Contains(p.Second.Ink) &&
                p.First.Words.All(w => p.First.Bounds.Contains(w.Bounds)) &&
                string.Join(" ", p.First.Words.Select(w => w.Text)) == p.Second.Text),
            "Table cells keep their true word bounds, row and column, including after a blank");

        var protectedRead = Native();
        protectedRead.ProtectedGraphics.Add(cells[^1].Ink);
        Check(!OcrFontProof.TryVerifyPanel(protectedRead, image, CancellationToken.None) &&
            protectedRead.Text == original && protectedRead.DetectedGrid == null &&
            protectedRead.ProtectedGraphics.Single() == cells[^1].Ink,
            "A protected mark blocks table replacement without reordering the original read");
        var marked = Native();
        // Same green level as the paper in a blank cell, distinct RGB.
        image.SetPixel(width + 30, 2 * height + 12, Color.FromArgb(15, 245, 200));
        Check(!OcrFontProof.TryVerifyPanel(marked, image, CancellationToken.None) &&
            marked.Text == original && marked.DetectedGrid == null,
            "A colored mark cannot be discarded as a blank cell");
    }
}
