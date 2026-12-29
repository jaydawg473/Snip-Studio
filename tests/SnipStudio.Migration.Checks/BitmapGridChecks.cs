using System.Drawing;
using System.Drawing.Text;
using SnipStudio;

internal static partial class Program
{
    private static void CheckBitmapGrid()
    {
        string[][] printed =
        [
            ["Code", "Reading", "Band", "Remark"],
            ["P-101", "82.05", "K07", "Test"],
            ["P-102", "65.48", "K08", ""],
            ["P-103", "90.10", "K12", "Wait / OK"],
            ["P-104", "99.84", "K07", ""]
        ];
        using var page = new Bitmap(518, 170);
        using var format = StringFormat.GenericTypographic;
        using var font = new Font("Arial", 16, GraphicsUnit.Pixel);
        using var bold = new Font("Arial", 16, FontStyle.Bold, GraphicsUnit.Pixel);
        var initial = new List<TextLineRegion>();
        using (var g = Graphics.FromImage(page))
        {
            g.Clear(Color.Ivory);
            g.FillRectangle(Brushes.DarkSlateGray, 7, 6, 503, 153);
            for (int r = 0; r < printed.Length; r++)
            for (int c = 0; c < 4; c++)
            {
                int x = 8 + 125 * c, y = 7 + 30 * r;
                g.FillRectangle(r == 0 ? Brushes.Gainsboro : r == 3 && c == 3 ? Brushes.PapayaWhip : Brushes.White,
                    x, y, 124, 29);
                string value = printed[r][c];
                if (value == "") continue;
                var face = r == 0 ? bold : font;
                g.TextRenderingHint = r == 0 ? TextRenderingHint.AntiAliasGridFit : TextRenderingHint.SingleBitPerPixelGridFit;
                g.DrawString(value, face, Brushes.Black, x + 10, y + 5, format);
                if (r == 4 && c == 1) continue;
                string hint = (r, c) switch
                {
                    (2, 1) => "6548",
                    (2, 2) => "(08",
                    (3, 0) => "p-103",
                    (3, 3) => "Wait f OK",
                    _ => value
                };
                float w = g.MeasureString(value, face, 1024, format).Width;
                var box = r == 0 ? new RectangleF(x + 10, y + 4, w + 2, 20) :
                    new RectangleF(x + 11, y + 8, w - 5, 14);
                initial.Add(InterruptedLine(hint, box, (hint, box)));
            }
        }
        TextRecognitionResult Read(bool protect = false)
        {
            var result = new TextRecognitionResult { Available = true };
            result.Lines.AddRange(initial.OrderBy(line => line.Bounds.Left).ThenBy(line => line.Bounds.Top));
            result.RawText = result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            if (protect) result.ProtectedGraphics.Add(initial[5].Bounds);
            OcrFontProof.Recover(result, page, CancellationToken.None);
            return result;
        }
        var success = Read();
        Check(success.DetectedGrid is { X.Length: 5, Y.Length: 6 } &&
            success.Lines.Select(l => l.Text).SequenceEqual(printed.SelectMany(row => row).Where(t => t != "")) &&
            success.RawText.Contains("6548") && success.Lines.Single(l => l.Text == "Wait / OK").Words.Count == 3,
            "Inset bitmap sheet preserves blanks, case, decimal points, highlighted text and a missing number");
        Check(Read(true).DetectedGrid == null, "A protected image prevents bitmap grid replacement");
        page.SetPixel(428, 78, Color.FromArgb(254, 255, 255));
        Check(Read().DetectedGrid == null, "A one-channel mark in an otherwise empty cell must not be discarded");
        page.SetPixel(428, 78, Color.White);
        page.SetPixel(132, 80, Color.White);
        Check(Read().DetectedGrid == null, "A broken divider cannot establish a column");
    }
}
