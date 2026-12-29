using System.Drawing;
using System.Drawing.Text;
using System.Windows.Forms;
using SnipStudio;

internal static partial class Program
{
    private static void CheckSparseTableRecovery()
    {
        using var image = new Bitmap(620, 8 * 32);
        using var font = new Font("Segoe UI", 14, GraphicsUnit.Pixel);
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
        using (var g = Graphics.FromImage(image)) g.Clear(Color.White);
        // Supply deterministic native cells, exercising the same table
        // recovery entry point with unrelated labels and unclipped pixels.
        TextLineRegion Cell(int row, int x, string printed, string? native = null, bool right = false)
        {
            int y = row * 32 + 6;
            using (var g = Graphics.FromImage(image))
            {
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                if (right) x -= (int)Math.Round(g.MeasureString(printed, font, 240, format).Width);
                g.DrawString(printed, font, Brushes.Black, x, y, format);
            }
            var box = Rectangle.Empty;
            for (int j = y; j < y + 24; j++)
            for (int i = x; i < Math.Min(x + 200, image.Width); i++)
            {
                if (image.GetPixel(i, j).G == 255) continue;
                var pixel = new Rectangle(i, j, 1, 1);
                box = box.IsEmpty ? pixel : Rectangle.Union(pixel, box);
            }
            return InterruptedLine(native ?? printed, box, (native ?? printed, box));
        }
        var read = new TextRecognitionResult { Available = true };
        string[] revisions = ["Revision", "", "9.42.6", "2.12", "", "", "6.17.3", ""];
        for (int i = 0; i < revisions.Length; i++)
        {
            string name = i switch { 0 => "Module", 2 => "Lost.v7.xml", 5 => "Real .log", _ => $"Unit{i}.bin" };
            read.Lines.Add(Cell(i, 12, name, i == 2 ? "Lost.v7 .xml" : name));
            read.Lines.Add(Cell(i, 230, i == 0 ? "Kind" : "Data"));
            read.Lines.Add(Cell(i, 430, i == 0 ? "Length" : $"{80 + i} KB", right: true));
            if (revisions[i] != "") read.Lines.Add(Cell(i, 468, revisions[i], i == 2 ? "9.426" : revisions[i]));
        }
        var ordered = read.Lines.ToArray();
        read.Lines.Reverse();
        read.Text = read.RawText = string.Join(Environment.NewLine, read.Lines.Select(l => l.Text));
        string raw = read.RawText;
        for (int pass = 0; pass < 2; pass++)
        {
            OcrFontProof.ReviewListRows(read, image, CancellationToken.None);
            Check(read.Lines.SequenceEqual(ordered) && read.RawText == raw &&
                read.Lines.Any(l => l.Text == "Lost.v7.xml" && l.Words.Single().Text == l.Text) &&
                read.Lines.Any(l => l.Text == "9.42.6" && l.Words.Single().Text == l.Text) &&
                read.Lines.Any(l => l.Text == "Real .log") && read.Lines.Any(l => l.Text == "2.12"),
                "Sparse versions, exact filename gaps and genuine decimal points survive repeated review");
        }

        using (var g = Graphics.FromImage(image)) g.Clear(Color.White);
        read.Lines.Clear();
        for (int i = 0; i < 8; i++)
        {
            read.Lines.Add(Cell(i, 38, i == 0 ? "Author" : $"Team{i}"));
            read.Lines.Add(Cell(i, 145, i == 0 ? "Topic" : "Alert"));
            if (i != 1) read.Lines.Add(Cell(i, 239, i == 0 ? "Category" : "New"));
            var amount = Cell(i, 430, i switch { 0 => "Bytes", 4 => "7 MB", _ => $"{18 + i} KB" }, right: true);
            if (i != 4) read.Lines.Add(amount);
        }
        read.Text = read.RawText = string.Join(Environment.NewLine, read.Lines.Select(l => l.Text));
        OcrFontProof.ReviewListRows(read, image, CancellationToken.None);
        Check(read.Lines.Count(l => l.Text == "7 MB") == 1 && read.Lines.Count(l => l.Text == "19 KB") == 1 &&
            read.Lines.Count == 31, "A blank category does not prevent recovery of another row's attachment size");

        CheckConditionalCellFill();
        CheckRuledIdentifiers();
        CheckMissingCodeColumn();
    }

    private static void CheckMissingCodeColumn()
    {
        using var image = new Bitmap(301, 145, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
        using var font = new Font("Tahoma", 11, GraphicsUnit.Pixel);
        string[] codes = ["Unit", "A-32", "F-17", "D-65", "B-51", "C-78"];
        var read = new TextRecognitionResult { Available = true };
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix |
            TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter;
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.Gray);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            for (int row = 0; row < codes.Length; row++)
            for (int col = 0; col < 3; col++)
            {
                int x = col * 100, y = row * 24;
                string text = col == 0 ? row == 0 ? "Batch" : $"Lot {20 + row}" :
                    col == 1 ? codes[row] : row == 0 ? "State" : "New";
                if (row == 0)
                {
                    using var gradient = new System.Drawing.Drawing2D.LinearGradientBrush(
                        new Rectangle(x, y, 100, 24), Color.White, Color.Gainsboro, 90f);
                    g.FillRectangle(gradient, x + 1, y + 1, 99, 23);
                }
                else g.FillRectangle(row % 2 == 0 ? Brushes.AliceBlue : Brushes.White, x + 1, y + 1, 99, 23);
                TextRenderer.DrawText(g, text, font, new Rectangle(x + 6, y, 88, 24), Color.Black, flags);
                if (col == 1 && row == 2) continue;
                string native = col == 1 && row != 0 ? "7" + text[1..] : text;
                var box = new Rectangle(x + 6, y + 6, 46, 12);
                read.Lines.Add(InterruptedLine(native, box, (native, box)));
            }
        }
        read.Text = read.RawText = string.Join(Environment.NewLine, read.Lines.Select(l => l.Text));
        Check(OcrFontProof.TryVerifyPanel(read, image, CancellationToken.None) &&
            read.Lines.Where(l => l.Bounds.Left is > 100 and < 200).Select(l => l.Text).SequenceEqual(codes) &&
            read.RawText.Contains("7-32") && read.Lines.Count == 18,
            "A neighboring column supplies only a candidate font when no native code was correct");
    }

    private static void CheckRuledIdentifiers()
    {
        using var image = new Bitmap(451, 181, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
        using var font = new Font("Calibri", 16, GraphicsUnit.Pixel);
        using var layout = (StringFormat)StringFormat.GenericTypographic.Clone();
        layout.FormatFlags |= StringFormatFlags.NoWrap;
        layout.LineAlignment = StringAlignment.Center;
        var read = new TextRecognitionResult { Available = true };
        string[] codes = ["Station", "B3 / inlet", "B5 / outlet", "B9 / pump", "BS / data", "C6 / return"];
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.DarkSlateGray);
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
            for (int row = 0; row < codes.Length; row++)
            for (int column = 0; column < 3; column++)
            {
                int x = column * 150, y = row * 30;
                g.FillRectangle(row % 2 == 0 ? Brushes.AliceBlue : Brushes.White, x + 1, y + 1, 149, 29);
                string text = column == 0 ? codes[row] : column == 1 ? "Line" : "Pending";
                g.DrawString(text, font, Brushes.Black, new RectangleF(x + 6, y, 138, 30), layout);
                string native = row == 2 && column == 0 ? "BS / outlet" : text;
                var box = new Rectangle(x + 6, y + 6, 94, 18);
                read.Lines.Add(InterruptedLine(native, box, (native, box)));
            }
        }
        read.Text = read.RawText = string.Join(Environment.NewLine, read.Lines.Select(l => l.Text));
        OcrFontProof.Recover(read, image, CancellationToken.None);
        Check(read.Lines.Where(l => l.Bounds.Left < 150).Select(l => l.Text).SequenceEqual(codes) &&
            read.RawText.Contains("BS / outlet") && read.Lines[6].Words[0].Text.StartsWith("B5"),
            "A digit is restored only when the full rendered identifier matches, preserving genuine letter pairs");
    }

    private static void CheckConditionalCellFill()
    {
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
        using var image = new Bitmap(380, 224, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
        using var font = new Font("Segoe UI", 15, GraphicsUnit.Pixel);
        var result = new TextRecognitionResult { Available = true };
        string[] units = ["Unit", "KG", "KG", "ML", "KG", "", "KG"];
        int[] edges = [0, 188, 292, image.Width];
        for (int row = 0; row < units.Length; row++)
        for (int column = 0; column < 3; column++)
        {
            int x = edges[column], y = 32 * row;
            string text = column switch
            {
                0 => row == 0 ? "Label" : $"Material {row}",
                1 => row == 0 ? "Total" : (row + 25).ToString(),
                _ => units[row]
            };
            Color paper = row == 0 ? Color.Navy : row == 2 && column == 1 ? Color.LightYellow :
                row % 2 == 1 ? Color.White : Color.AliceBlue;
            using (var g = Graphics.FromImage(image))
            using (var fill = new SolidBrush(paper))
            {
                g.FillRectangle(fill, x, y, edges[column + 1] - x, 32);
                if (column > 0) g.DrawLine(Pens.Gray, x, y, x, y + 31);
                if (text.Length > 0) TextRenderer.DrawText(g, text, font, new Point(x + 10, y + 6),
                    row == 0 ? Color.White : Color.Black, paper, flags);
            }
            if (text.Length == 0 || column == 2 && row is 1 or 2 or 4) continue;
            var box = Rectangle.Empty;
            for (int i = x + 2; i < edges[column + 1]; i++)
            for (int j = y + 1; j < y + 31; j++)
            {
                if (image.GetPixel(i, j).G == paper.G) continue;
                var pixel = new Rectangle(i, j, 1, 1);
                box = box.IsEmpty ? pixel : Rectangle.Union(box, pixel);
            }
            result.Lines.Add(InterruptedLine(text, box, (text, box)));
        }
        result.Text = result.RawText = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
        Check(OcrFontProof.TryVerifyPanel(result, image, CancellationToken.None) && result.DetectedGrid != null &&
            result.Lines.Count == 20 && result.Lines.Where(l => l.Bounds.Left > edges[2]).Select(l => l.Text)
                .SequenceEqual(units.Where(s => s.Length > 0)) &&
            result.Lines.Any(l => l.Text == "27" && l.Bounds.Top is > 64 and < 96),
            "Conditional formatting in one cell permits recovery of repeated units and preserves the empty cell");
    }
}
