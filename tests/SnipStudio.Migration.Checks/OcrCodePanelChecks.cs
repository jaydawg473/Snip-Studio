using System.Drawing;
using System.Windows.Forms;
using SnipStudio;

internal static partial class Program
{
    private static void CheckOcrCodePanel()
    {
        string[] rows =
        [
            "SELECT part_no, work_id FROM sample_view",
            "WHERE part_no IN ('P01', 'P10', 'B09')",
            "AND num_left <> 0",
            "GROUP BY work_id, part_no",
            "ORDER BY part_no;"
        ];
        using var font = new Font("Consolas", 15, GraphicsUnit.Pixel);
        using var image = new Bitmap(412, 135);
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix |
            TextFormatFlags.SingleLine;
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.White);
            g.DrawRectangle(Pens.Gray, 0, 0, 411, 134);
            g.FillRectangle(Brushes.Gainsboro, 394, 2, 16, 131);
            for (int i = 0; i < rows.Length; i++)
                TextRenderer.DrawText(g, rows[i], font, new Point(7, 3 + i * 18), Color.Black, Color.White, flags);
        }
        TextRecognitionResult Native()
        {
            var read = new TextRecognitionResult { Available = true, RawText = "unchanged", Text = "fragmented" };
            for (int i = 0; i < rows.Length; i++)
                read.Lines.Add(new TextLineRegion
                {
                    Text = rows[i].Replace('_', ' ').Replace("P10", "PlO"),
                    Bounds = new Rectangle(8, 7 + i * 18, rows[i].Length * 8 - 3, 10)
                });
            return read;
        }
        var actual = Native();
        Check(OcrFontProof.TryReadMonoRows(actual, image, default) &&
            actual.Text == string.Join(Environment.NewLine, rows) && actual.RawText == "unchanged" &&
            actual.Lines[2].Words[1].Text == "num_left" && actual.Lines[2].Words[1].Bounds.Left >= 37,
            "A standalone framed editor recovers dropped underscores, punctuation and digits on the original grid");
        var protection = Native();
        protection.ProtectedGraphics.Add(new Rectangle(12, 9, 8, 6));
        Check(!OcrFontProof.TryCodePanel(protection, image, default) && protection.Text == "fragmented",
            "Protected marks veto standalone editor recovery");
        var damaged = Native();
        image.SetPixel(371, 45, Color.Black);
        Check(!OcrFontProof.TryCodePanel(damaged, image, default) && damaged.Text == "fragmented",
            "Unexplained ink next to an editor row prevents partial replacements");
    }
}
