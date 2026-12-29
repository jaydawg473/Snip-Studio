using System.Drawing;
using System.Drawing.Text;
using SnipStudio;

internal static partial class Program
{
    private static void CheckViewerHeader()
    {
        var exact = Read(true, "125%");
        Check(exact.Lines.Count == 2 && exact.Lines[0].Text == "Map 72.jpg" && exact.Lines[1].Text == "125%" &&
            exact.Lines[0].Bounds.X > 30 && exact.Lines[1].Words.Single().Text == "125%" &&
            exact.ProtectedGraphics.Count == 3, "Viewer navigation graphics stay out of the verified file name and zoom percentage");
        foreach (var negative in new[] { Read(false, "125%"), Read(true, "12S%") })
            Check(negative.Lines.Count == 1 && negative.Lines[0].Text == "< Map 72 .jpg" &&
                negative.ProtectedGraphics.Count == 0, "Do not infer viewer controls from prose or misinterpret letters as digits");

        static TextRecognitionResult Read(bool controls, string percentage)
        {
            var result = new TextRecognitionResult { Available = true, RecoveryRawText = "Map 72.jpg" };
            var header = new TextLineRegion { Text = "< Map 72 .jpg", Bounds = new Rectangle(11, 12, 109, 17) };
            foreach (var part in new[] { ("<",11,10), ("Map",38,25), ("72",68,15), (".jpg",83,22) })
                header.Words.Add(new TextWordRegion { Text = part.Item1, Bounds = new Rectangle(part.Item2, 13, part.Item3, 16) });
            result.Lines.Add(header);
            using var screen = new Bitmap(505, 120);
            using var face = new Font("Segoe UI", 14, GraphicsUnit.Pixel);
            using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
            using (var draw = Graphics.FromImage(screen))
            {
                draw.Clear(Color.FromArgb(28, 29, 30));
                draw.TextRenderingHint = TextRenderingHint.AntiAlias;
                using var ink = new SolidBrush(Color.White);
                using var pen = new Pen(ink, 2);
                if (controls)
                {
                    draw.DrawLines(pen, new Point[] { new(20, 12), new(12, 20), new(20, 28) });
                    draw.DrawLine(pen, 360, 20, 370, 20);
                    draw.DrawLine(pen, 460, 20, 470, 20);
                    draw.DrawLine(pen, 465, 15, 465, 25);
                }
                format.FormatFlags |= StringFormatFlags.NoWrap;
                format.LineAlignment = StringAlignment.Center;
                draw.DrawString("Map 72.jpg", face, ink, new RectangleF(38, 0, 240, 40), format);
                format.Alignment = StringAlignment.Center;
                draw.DrawString(percentage, face, ink, new RectangleF(390, 0, 50, 40), format);
            }
            OcrFontProof.RecoverViewerHeader(result, screen, CancellationToken.None);
            return result;
        }
    }
}
