using System.Drawing;
using System.Drawing.Text;
using SnipStudio;

internal static partial class Program
{
    private static void CheckFileListSpacing()
    {
        using var bitmap = new Bitmap(470, 140);
        using var label = OcrFontProof.CreateProofFormat(StringFormatFlags.NoWrap);
        label.LineAlignment = label.Alignment = StringAlignment.Center;
        using var token = OcrFontProof.CreateProofFormat();
        Check(token.Alignment == StringAlignment.Near && token.LineAlignment == StringAlignment.Near &&
            token.Trimming == StringTrimming.None && !token.FormatFlags.HasFlag(StringFormatFlags.NoWrap),
            "Centered field layout cannot change file and date layout or wrap rules");
        using var font = new Font("Arial", 18, GraphicsUnit.Pixel);
        var result = new TextRecognitionResult { Available = true };
        using (var g = Graphics.FromImage(bitmap))
        using (var format = StringFormat.GenericTypographic)
        {
            g.Clear(Color.White);
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            void Cell(string printed, string read, int x, int y)
            {
                g.DrawString(printed, font, Brushes.Black, x, y, format);
                var bounds = new RectangleF(x, y + 2, g.MeasureString(printed, font, 2048, format).Width, 19);
                result.Lines.Add(InterruptedLine(read, bounds, (read, bounds)));
            }
            Cell("Notes.Report.xls", "Notes. Report.xls", 16, 8);
            Cell("11/9/2026", "1 1/9/2026", 260, 8);
            Cell("Notes. Report.xls", "Notes. Report.xls", 16, 40);
            Cell("1 1/9/2026", "1 1/9/2026", 260, 40);
            Cell("Notes.Invoice.xls", "Notes.lnvoice.xls", 16, 72);
            Cell("7/19/2026", "7119/2026", 260, 72);
            Cell("Notes.Report.xls", "Notes. Report.xls", 16, 104);
            Cell("9/19/2026", "9/19/2026", 260, 104);
            g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
        }
        result.ProtectedGraphics.Add(result.Lines[6].Bounds);
        string raw = result.RawText = result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
        OcrFileListSpacing.Recover(result, bitmap, CancellationToken.None);
        Check(result.Lines[0].Text == "Notes.Report.xls" && result.Lines[1].Text == "11/9/2026" &&
            result.Lines[0].Words.Single().Text == result.Lines[0].Text, "Join only spaces absent from file list pixels");
        Check(result.Lines[2].Text == "Notes. Report.xls" && result.Lines[3].Text == "1 1/9/2026" &&
            result.Lines[6].Text == "Notes. Report.xls" && result.RawText == raw,
            "File list recovery preserves printed spaces, protected graphics and provider output");
        Check(result.Lines[4].Text == "Notes.Invoice.xls" && result.Lines[5].Text == "7/19/2026",
            "Only complete raster evidence can distinguish a capital I or a missing date slash. " +
            $"Read {result.Lines[4].Text} and {result.Lines[5].Text}");
    }
}
