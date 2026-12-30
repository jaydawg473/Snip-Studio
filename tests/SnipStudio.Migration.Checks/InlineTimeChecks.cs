using System.Drawing;
using System.Windows.Forms;
using SnipStudio;

internal static partial class Program
{
    private static void CheckInlineTime()
    {
        foreach (string printed in new[] { "08:15", "08: IS", "08:19" })
        {
            using var image = new Bitmap(160, 54);
            using var font = new Font("Verdana", 13, GraphicsUnit.Pixel);
            using (var g = Graphics.FromImage(image))
            {
                g.Clear(Color.White);
                TextRenderer.DrawText(g, printed, font, new Point(12, 12), Color.Black, Color.White,
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            }
            Rectangle ink = Rectangle.Empty;
            for (int y = 0; y < image.Height; y++)
            for (int x = 0; x < image.Width; x++)
            {
                if (image.GetPixel(x, y).G == 255) continue;
                var pixel = new Rectangle(x, y, 1, 1);
                ink = ink.IsEmpty ? pixel : Rectangle.Union(ink, pixel);
            }
            int split = ink.Left + ink.Width / 2;
            var row = InterruptedLine("08: IS", ink,
                ("08:", Rectangle.FromLTRB(ink.Left, ink.Top, split, ink.Bottom)),
                ("IS", Rectangle.FromLTRB(split + 2, ink.Top, ink.Right, ink.Bottom)));
            var result = new TextRecognitionResult { Available = true, Text = row.Text, RawText = row.Text };
            result.Lines.Add(row);
            var original = row.Words[1];
            OcrFontProof.ReviewInlineTimes(result, image, default, warnOnly: true);
            Check(row.Text == "08: IS" && result.Text == row.Text && row.Words.Count == 2 &&
                row.Words[1] == original && (printed == "08:15" ?
                    result.BoundaryWarnings.TryGetValue(("IS", original.Bounds), out var warnings) &&
                    warnings.Count == 2 && warnings.Contains(0) && warnings.Contains(1) :
                    result.BoundaryWarnings.Count == 0),
                "Inline time review preserves words and flags only proven minute differences for " + printed);
            result.BoundaryWarnings.Clear();
            OcrFontProof.ReviewInlineTimes(result, image, default, warnOnly: false);
            OcrFontProof.ReviewInlineTimes(result, image, default, warnOnly: false);
            Check(result.RawText == "08: IS" && result.Text == row.Text && (printed == "08:15" ?
                row.Text == printed && row.Words.Count == 1 && row.Words[0].Text == printed &&
                row.Words[0].Bounds == ink : row.Text == "08: IS" && row.Words.Count == 2),
                "Inline time repair needs an exact whole crop match and preserves the raw read for " + printed);
        }
    }
}
