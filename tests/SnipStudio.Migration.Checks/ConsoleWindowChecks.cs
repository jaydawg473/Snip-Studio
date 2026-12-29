using System.Drawing;
using System.Drawing.Text;
using Recognition = SnipStudio.TextRecognitionResult;
using LineRegion = SnipStudio.TextLineRegion;

internal static partial class Program
{
    private static void CheckConsoleWindow()
    {
        using var image = new Bitmap(540, 215);
        using var face = new Font("Cascadia Mono", 18, GraphicsUnit.Pixel);
        using var heading = new Font("Segoe UI", 16, GraphicsUnit.Pixel);
        using var format = SnipStudio.OcrFontProof.CreateProofFormat(StringFormatFlags.MeasureTrailingSpaces);
        string[] rows = ["[Start] Read events", "Waiting: 012 files", "[Write] Item_004.txt", "Saved: 012 files"];
        var title = new LineRegion { Text = "Diagnostics", Bounds = new Rectangle(46, 11, 99, 22) };
        var native = new Recognition { Available = true, Language = "en-US" };
        native.Lines.Add(title);
        native.Lines.Add(new LineRegion { Text = "x", Bounds = new Rectangle(168, 16, 13, 13) });
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.Black);
            g.FillRectangle(Brushes.DimGray, 0, 0, image.Width, 40);
            g.FillRectangle(Brushes.Black, 8, 4, 190, 36);
            g.FillRectangle(Brushes.SteelBlue, 17, 14, 19, 16);
            g.DrawLine(Pens.Silver, 169, 17, 179, 27);
            g.DrawLine(Pens.Silver, 179, 17, 169, 27);
            g.FillRectangle(Brushes.White, 209, 21, 14, 2);
            g.FillRectangle(Brushes.White, 215, 15, 2, 14);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.DrawString(title.Text, heading, Brushes.White, 46, 11, format);
            for (int i = 0; i < rows.Length; i++)
            {
                int y = 55 + i * 34;
                g.DrawString(rows[i], face, i == 1 ? Brushes.Gold : Brushes.White, 24, y, format);
                // Omit one prefix and an entire line from the native read.
                if (i == 2) continue;
                int start = i == 0 ? rows[i].IndexOf("Read", StringComparison.Ordinal) : 0;
                float pitch = g.MeasureString("M", face, 4096, format).Width;
                native.Lines.Add(new LineRegion { Text = rows[i][start..],
                    Bounds = new RectangleF(27 + start * pitch, y + 3, (rows[i].Length - start) * pitch - 6, 17) });
            }
        }
        string raw = native.RawText = native.Text = string.Join(Environment.NewLine, native.Lines.Select(l => l.Text));
        using (var extra = (Bitmap)image.Clone())
        {
            using (var g = Graphics.FromImage(extra))
                g.DrawString("Retry", face, Brushes.Red, 24, 186, format);
            Check(!SnipStudio.OcrFontProof.TryReadMonoRows(native, extra, default) && native.Text == raw,
                "An unaccounted red row on black prevents treating the console read as complete");
        }
        Check(SnipStudio.OcrFontProof.TryReadMonoRows(native, image, default) && native.RawText == raw &&
            native.Lines[0] == title && native.Lines.Skip(1).Select(l => l.Text).SequenceEqual(rows) &&
            native.ProtectedGraphics.Any(r => r.Contains(174, 22)) &&
            native.ProtectedGraphics.Any(r => r.Contains(216, 22)),
            "Keep the terminal tab title, protect its controls and recover complete color-coded output");
        Check(native.Lines.Skip(1).All(l => string.Join(" ", l.Words.Select(w => w.Text)) == l.Text &&
            l.Words.All(w => l.Bounds.Contains(w.Bounds))),
            "Recovered terminal words follow the source ink without including the tab controls");
    }
}
