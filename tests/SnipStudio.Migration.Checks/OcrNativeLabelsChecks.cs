using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Forms;
using SnipStudio;

internal static partial class Program
{
    private static void CheckNativeLabels()
    {
        using var legacy = new Font("Microsoft Sans Serif", 16, GraphicsUnit.Pixel);
        var system = Control.DefaultFont.Name;
        // Some installations substitute a fallback for the legacy family.
        // Always exercise an actual Windows control font in both modes.
        string family = legacy.Name == "Microsoft Sans Serif" ? legacy.Name : system;
        Probe(family, false);
        Probe(system, true);

        static void Probe(string family, bool overlay)
        {
            const string intact = "Department";
            const string printed = "Part-0007";
            const string native = "Part-0002";
            const int step = 36;
            using var image = new Bitmap(260, 3 * step, PixelFormat.Format32bppRgb);
            using var face = new Font(family, 16, GraphicsUnit.Pixel);
            using (var g = Graphics.FromImage(image))
            {
                g.Clear(Color.White);
                int index = 0;
                foreach (var value in new[] { printed, intact, "OK" })
                {
                    var position = new Point(16, 6 + step * index++);
                    const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix |
                        TextFormatFlags.SingleLine;
                    if (overlay) TextRenderer.DrawText(g, value, face, position, Color.Black, flags);
                    else TextRenderer.DrawText(g, value, face, position, Color.Black, Color.White, flags);
                }
            }
            var bounds = new Rectangle[3];
            for (int y = 0; y < image.Height; y++)
            for (int x = 0; x < image.Width; x++)
            {
                if (image.GetPixel(x, y).G == 255) continue;
                ref Rectangle box = ref bounds[y / step];
                var point = new Rectangle(x, y, 1, 1);
                box = box.IsEmpty ? point : Rectangle.Union(box, point);
            }
            string raw = string.Join(Environment.NewLine, native, intact, "QX");
            TextRecognitionResult Read(bool protect = false)
            {
                var result = new TextRecognitionResult { Available = true, RawText = raw, Text = raw };
                foreach (var text in new[] { native, intact, "QX" })
                {
                    var box = bounds[result.Lines.Count];
                    result.Lines.Add(InterruptedLine(text, box, (text, box)));
                }
                if (protect)
                {
                    result.ProtectedGraphics.Add(bounds[0]);
                    result.Lines[2].RecognitionClipBounds = bounds[2];
                }
                OcrFontProof.Recover(result, image, default);
                return result;
            }
            var read = Read();
            string expected = string.Join(Environment.NewLine, printed, intact, "OK");
            Check(read.Text == expected && read.RawText == raw && read.Lines.Count == 3 &&
                read.Lines.All(l => l.Words.Single().Text == l.Text && l.Words[0].Bounds == l.Bounds),
                $"{family} recovers a short GDI label and exact digits using a separate intact control");
            Check(Read(true).Text == raw, $"{family} leaves protected and clipped control labels intact");
            int x0 = bounds[0].Left + 2, y0 = bounds[0].Top + 1;
            image.SetPixel(x0, y0, image.GetPixel(x0, y0).G > 127 ? Color.Black : Color.White);
            Check(Read().Lines[0].Text == native, $"{family} requires an unaltered raster for the entire control");
        }
    }
}
