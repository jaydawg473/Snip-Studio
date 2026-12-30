using System.Drawing;
using System.Windows.Forms;
using SnipStudio;

internal static partial class Program
{
    private static void CheckFormGap()
    {
        foreach (bool dark in new[] { true, false })
        {
            using var image = new Bitmap(452, 168);
            using var face = new Font("Segoe UI", 13, GraphicsUnit.Pixel);
            using var background = new SolidBrush(dark ? Color.FromArgb(45, 49, 57) : Color.White);
            var ink = dark ? Color.FromArgb(224, 230, 240) : Color.Black;
            var read = new TextRecognitionResult { Available = true };
            using (var g = Graphics.FromImage(image))
            {
                g.Clear(dark ? Color.FromArgb(21, 24, 30) : Color.WhiteSmoke);
                string[] labels = ["Alias", "ID", "Server"];
                string[] values = ["North", "00762", "Office"];
                const TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.NoPadding |
                    TextFormatFlags.NoPrefix;
                for (int i = 0; i < 3; i++)
                {
                    int top = 14 + i * 45;
                    g.FillRectangle(background, 185, top, 230, 24);
                    g.DrawRectangle(Pens.Gray, 185, top, 230, 24);
                    g.DrawRectangle(Pens.Silver, 186, top + 1, 228, 22);
                    TextRenderer.DrawText(g, labels[i], face, new Point(16, top + 4), ink, flags);
                    TextRenderer.DrawText(g, values[i], face, new Point(188, top + 4), ink, background.Color, flags);
                    Add(labels[i], 16);
                    if (i != 1) Add(values[i], 188);

                    void Add(string text, int x)
                    {
                        int width = TextRenderer.MeasureText(g, text, face, Size.Empty, flags).Width;
                        var row = new TextLineRegion { Text = text, Bounds = new Rectangle(x, top + 6, width, 12) };
                        row.Words.Add(new TextWordRegion { Text = text, Bounds = row.Bounds });
                        read.Lines.Add(row);
                    }
                }
                g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
            }
            string raw = read.Text = read.RawText = string.Join(Environment.NewLine, read.Lines.Select(l => l.Text));
            read.ProtectedGraphics.Add(new Rectangle(300, 67, 8, 6));
            OcrFontProof.RecoverEditFields(read, image, default);
            Check(read.Text == raw, "A protected field cannot supply an omitted value");
            read.ProtectedGraphics.Clear();
            image.SetPixel(312, 71, Color.FromArgb(1, background.Color.G, background.Color.B));
            OcrFontProof.RecoverEditFields(read, image, default);
            Check(read.Text == raw, "A nonmatching red pixel in a field prevents numeric reconstruction");
            image.SetPixel(312, 71, background.Color);
            OcrFontProof.RecoverEditFields(read, image, default);
            OcrFontProof.RecoverEditFields(read, image, default);
            Check(read.RawText == raw && read.Lines.Count == 6 && read.Lines[3].Text == "00762" &&
                read.Lines[3].Words.Single().Text == "00762" &&
                read.Lines[3].RecognitionClipBounds.Contains(read.Lines[3].Bounds) &&
                read.Text == string.Join(Environment.NewLine, "Alias", "North", "ID", "00762", "Server", "Office"),
                "A wide form gutter and double border must preserve the missing number once, with leading zeroes: " + read.Text);
        }
    }
}
