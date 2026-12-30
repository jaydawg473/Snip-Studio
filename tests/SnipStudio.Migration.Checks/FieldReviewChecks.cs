using System.Drawing;
using System.Windows.Forms;
using SnipStudio;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static void CheckFieldReview()
    {
        foreach (bool dark in new[] { true, false })
        {
            using var image = new Bitmap(380, 172);
            using var font = new Font("Segoe UI", 14, GraphicsUnit.Pixel);
            using var paper = new SolidBrush(dark ? Color.FromArgb(57, 57, 57) : Color.White);
            var ink = dark ? Color.White : Color.Black;
            var read = new TextRecognitionResult { Available = true };
            using (var g = Graphics.FromImage(image))
            {
                g.Clear(dark ? Color.FromArgb(32, 32, 32) : Color.White);
                string[] labels = ["Port", "Limit", "Station", "Route"];
                string[] values = ["42", "00606", "830", "70"];
                for (int i = 0; i < 4; i++)
                {
                    int top = 10 + i * 40;
                    g.FillRectangle(paper, 126, top, 230, 25);
                    g.DrawRectangle(Pens.Gray, 126, top, 229, 24);
                    if (dark) g.DrawRectangle(Pens.White, 127, top + 1, 227, 22);
                    const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
                    TextRenderer.DrawText(g, labels[i], font, new Point(12, top + 4), ink, flags);
                    TextRenderer.DrawText(g, values[i], font, new Point(130, top + 4), ink, paper.Color, flags);
                    read.Lines.Add(InterruptedLine(labels[i], new Rectangle(12, top + 7, 50, 11)));
                    if (i != 1) read.Lines.Add(InterruptedLine(values[i], new Rectangle(130, top + 7, 24, 11)));
                }
            }
            string original = read.RawText = read.Text = string.Join(Environment.NewLine, read.Lines.Select(l => l.Text));
            byte[] gray = new byte[image.Width * image.Height];
            for (int y = 0; y < image.Height; y++)
            for (int x = 0; x < image.Width; x++)
            {
                var p = image.GetPixel(x, y);
                gray[y * image.Width + x] = (byte)((p.B + 6 * p.G + 3 * p.R) / 10);
            }
            void Review() => OfflineOcrEngine.ReviewFieldGaps(read, image, gray, default);
            Review();
            Review();
            Check(read.PossibleMissingText.Count == 1 && read.PossibleMissingText[0].Contains(145, 62) &&
                new RectangleF(128, 52, 226, 21).Contains(read.PossibleMissingText[0]) &&
                read.Text == original && read.RawText == original && read.Lines.Count == 7,
                "A missed framed value gets one ink-only warning without changing the recognized text");
            read.PossibleMissingText.Clear();
            var area = new Rectangle(130, 57, 40, 11);
            read.ProtectedGraphics.Add(area);
            Review();
            read.ProtectedGraphics.Clear();
            read.Lines[2].ExcludedGraphicBounds = area;
            Review();
            read.Lines[2].ExcludedGraphicBounds = RectangleF.Empty;
            read.Lines.Add(InterruptedLine("00606", area));
            Review();
            Check(read.PossibleMissingText.Count == 0, "Protected, excluded and recognized fields stay unmarked");
            read.Lines.RemoveAt(read.Lines.Count - 1);
            for (int y = 52; y < 73; y++)
                Array.Fill(gray, paper.Color.R, y * image.Width + 128, 226);
            Review();
            // Two compact glyphs in 13 columns with four parallel stems.
            for (int y = 58; y < 68; y++)
                foreach (int x in new[] { 130, 134, 138, 142 }) gray[y * image.Width + x] = ink.R;
            Review();
            Check(read.PossibleMissingText.Count == 1, "Narrow multi-stroke value matches a four-field form");
            read.PossibleMissingText.Clear();
            read.Lines.RemoveRange(5, 2);
            Review();
            Check(read.PossibleMissingText.Count == 0, "Narrow values require a third corroborating field");
            for (int y = 52; y < 73; y++)
                Array.Fill(gray, paper.Color.R, y * image.Width + 128, 226);
            for (int y = 56; y < 68; y++) gray[y * image.Width + 131] = ink.R;
            Review();
            Check(read.PossibleMissingText.Count == 0, "Blank edits and a lone insertion caret are valid");
        }
    }
}
