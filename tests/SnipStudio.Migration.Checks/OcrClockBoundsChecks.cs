using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Windows.Forms;
using SnipStudio;

internal static partial class Program
{
    private static void CheckOcrClockBounds()
    {
        using var image = new Bitmap(220, 100, PixelFormat.Format32bppRgb);
        using var face = new Font("Segoe UI", 13, GraphicsUnit.Pixel);
        string[] values = ["00:03:28", "00:15:48", "00:27:18"];
        var paper = Color.FromArgb(226, 237, 248);
        var foreground = Color.FromArgb(27, 43, 60);
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(paper);
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            for (int i = 0; i < values.Length; i++)
            {
                void Draw(string text, int x) => TextRenderer.DrawText(g, text, face,
                    new Point(x, 8 + i * 28), foreground, paper,
                    TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
                Draw(values[i], 14);
                Draw("Complete", 83);
            }
        }

        Rectangle Ink(int row, int left, int right)
        {
            Rectangle bounds = default;
            for (int y = 6 + row * 28; y < 31 + row * 28; y++)
            for (int x = left; x < right; x++)
            {
                if (image.GetPixel(x, y).G == paper.G) continue;
                var pixel = new Rectangle(x, y, 1, 1);
                bounds = bounds.IsEmpty ? pixel : Rectangle.Union(bounds, pixel);
            }
            return bounds;
        }
        var clock = Ink(1, 5, 78);
        var tail = new Rectangle(clock.Right - clock.Width * 2 / 5, clock.Top, clock.Width * 2 / 5, clock.Height);
        var unrelated = new Rectangle(191, 32, 12, 12);
        TextRecognitionResult Read(bool aligned = true, bool extends = false)
        {
            var result = new TextRecognitionResult { Available = true };
            var mark = tail;
            if (extends) mark.Width++;
            result.ProtectedGraphics.Add(mark);
            result.ProtectedGraphics.Add(unrelated);
            void Add(string value, Rectangle bounds, bool owner = false)
            {
                var line = new TextLineRegion { Text = value, Bounds = bounds };
                line.Words.Add(new TextWordRegion { Text = value, Bounds = bounds });
                if (owner) line.ExcludedGraphicBounds = mark;
                result.Lines.Add(line);
            }
            for (int i = 0; i < values.Length; i++)
            {
                Add(i == 2 && !aligned ? "Unclear" : values[i], Ink(i, 5, 78));
                Add("Complete", Ink(i, 80, 175), i == 1);
            }
            result.RawText = result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            OcrFontProof.FinishWindow(result, image, CancellationToken.None);
            return result;
        }

        var exact = Read();
        Check(exact.ProtectedGraphics.SequenceEqual(new RectangleF[] { unrelated }) &&
            exact.Lines[3].ExcludedGraphicBounds.IsEmpty && exact.Text == exact.RawText &&
            exact.Lines[2].Text == values[1] && exact.Lines[2].Bounds == clock,
            "The complete time confirms its seconds belong to the clock and leaves unrelated graphics intact");
        Check(Read(false).ProtectedGraphics.Contains(tail),
            "An isolated clock suffix retains protection without an aligned time column");
        Check(Read(extends: true).ProtectedGraphics.Count == 2,
            "A claimed icon extending beyond the clock is not released");
        var original = image.GetPixel(tail.Left, tail.Top);
        image.SetPixel(tail.Left, tail.Top, Color.FromArgb(original.R ^ 1, original.G, original.B));
        var changed = Read();
        Check(changed.ProtectedGraphics.Contains(tail) && changed.Lines[3].ExcludedGraphicBounds == tail,
            "One changed red channel prevents release even when the green-channel glyphs match");
    }
}
