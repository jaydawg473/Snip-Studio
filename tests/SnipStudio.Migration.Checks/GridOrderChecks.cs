using System.Drawing;
using System.Drawing.Text;
using SnipStudio;

internal static partial class Program
{
    private static void CheckGridOrder()
    {
        string[,] labels =
        {
            { "Batch", "Zone", "Lane", "Action" },
            { "0072", "East", "6K", "Dispatch" },
            { "0073", "West", "4", "Collect" },
            { "0074", "North", "", "Dispatch" },
            { "0075", "South", "12", "Return" },
            { "0076", "West", "5F", "Collect" }
        };
        const int pitch = 72, width = 180;
        using var image = new Bitmap(4 * width, 6 * pitch + 1);
        using var font = new Font("Segoe UI", 28, GraphicsUnit.Pixel);
        using var heading = new Font("Segoe UI Semibold", 24, GraphicsUnit.Pixel);
        using var fmt = (StringFormat)StringFormat.GenericTypographic.Clone();
        fmt.FormatFlags |= StringFormatFlags.NoWrap;
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.Black);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            for (int row = 0; row < 6; row++)
            {
                int top = row * pitch;
                g.FillRectangle(row == 0 ? Brushes.MidnightBlue : row % 2 == 0 ?
                    Brushes.DarkSlateGray : Brushes.Black, 0, top, image.Width, pitch - 1);
                g.FillRectangle(Brushes.DimGray, 0, top + pitch - 1, image.Width, 1);
                for (int column = 0; column < 4; column++)
                    g.DrawString(labels[row, column], row == 0 ? heading : font, Brushes.White,
                        column * width + 14, top + 14, fmt);
            }
        }
        var read = new TextRecognitionResult { Available = true };
        for (int column = 0; column < 4; column++)
        for (int row = 0; row < 6; row++)
        {
            string value = labels[row, column];
            if (value.Length == 0 || column == 2 && row == 1) continue;
            int x = column * width, y = row * pitch;
            int paper = image.GetPixel(x, y).G;
            var ink = Rectangle.Empty;
            for (int j = y; j < y + pitch - 1; j++)
            for (int i = x; i < x + width; i++)
            {
                if (image.GetPixel(i, j).G == paper) continue;
                var pixel = new Rectangle(i, j, 1, 1);
                ink = ink.IsEmpty ? pixel : Rectangle.Union(ink, pixel);
            }
            read.Lines.Add(InterruptedLine(value, ink, (value, ink)));
        }
        read.RawText = read.Text = string.Join(Environment.NewLine, read.Lines.Select(l => l.Text));
        string raw = read.RawText;
        read.ProtectedGraphics.Add(new Rectangle(2 * width + 8, pitch + 6, 80, 52));
        Check(!OcrFontProof.TryVerifyPanel(read, image, CancellationToken.None) && read.Text == raw,
            "An unexplained graphic in the missing cell leaves native OCR intact");
        read.ProtectedGraphics.Clear();
        using (var extra = (Bitmap)image.Clone())
        {
            extra.SetPixel(width - 22, pitch + 34, Color.Red);
            Check(!OcrFontProof.TryVerifyPanel(read, extra, CancellationToken.None) && read.Text == raw,
                "A colored suffix with the same green as the background prevents a complete table proof");
        }
        Check(OcrFontProof.TryVerifyPanel(read, image, CancellationToken.None) &&
            read.RawText == raw && read.Lines.Select(l => l.Text).SequenceEqual(labels.Cast<string>().Where(v => v.Length > 0)) &&
            read.Lines[6].Words.Single().Text == "6K" &&
            read.DetectedGrid is { } grid && grid.Locate(read.Lines[6].Bounds) == (2, 1),
            "High-DPI ruled rows preserve leading zeros, recover a short code once and retain the blank lane");
    }
}
