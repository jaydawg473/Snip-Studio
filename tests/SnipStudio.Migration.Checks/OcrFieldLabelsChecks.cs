using System.Drawing;
using System.Drawing.Text;
using SnipStudio;

internal static partial class Program
{
    private static void CheckOcrFieldLabels()
    {
        static TextRecognitionResult Sample(bool protect = false, bool rules = true, bool alter = false)
        {
            string[] labels = ["From", "By", "Group"];
            string[] values = ["Zone 2", "Casey", "Second shift"];
            var read = new TextRecognitionResult { Available = true, RawText = "provider" };
            using var image = new Bitmap(400, 136);
            using (var draw = Graphics.FromImage(image))
            using (var format = StringFormat.GenericTypographic)
            using (var font = new Font("Segoe UI", 14, GraphicsUnit.Pixel))
            {
                draw.Clear(Color.White);
                draw.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                for (int i = 0; i < labels.Length; i++)
                {
                    int y = 10 + 40*i;
                    draw.DrawString(labels[i], font, Brushes.Black, 20, y, format);
                    draw.DrawString(values[i], font, Brushes.Black, 110, y, format);
                    if (rules) draw.DrawLine(Pens.LightGray, 8, y+27, 380, y+27);
                    if (i != 1) Add(labels[i], new Rectangle(20, y+3, 48, 14));
                    Add(values[i], new Rectangle(110, y+3, 86, 14));
                }
            }
            if (protect) read.ProtectedGraphics.Add(new Rectangle(19, 48, 38, 21));
            if (alter) image.SetPixel(22, 56, Color.Magenta);
            read.Text = string.Join(Environment.NewLine, read.Lines.Select(l => l.Text));
            OcrFontProof.RecoverFieldLabels(read, image, CancellationToken.None);
            return read;

            void Add(string text, Rectangle bounds)
            {
                var line = new TextLineRegion { Text = text, Bounds = bounds };
                line.Words.Add(new TextWordRegion { Text = text, Bounds = bounds });
                read.Lines.Add(line);
            }
        }

        var restored = Sample();
        Check(restored.Lines.Select(l => l.Text).SequenceEqual(["From", "Zone 2", "By", "Casey", "Group", "Second shift"]) &&
            restored.RawText == "provider" && restored.Lines[2].Words.Single().Bounds == restored.Lines[2].Bounds &&
            restored.Lines[2].Bounds.Right < 55, "A verified short field label is independently selectable before its own value");
        Check(Sample(protect: true).Lines.Count == 5 && Sample(rules: false).Lines.Count == 5 &&
            Sample(alter: true).Lines.Count == 5, "Protected, unruled and changed raster labels are left alone");
    }
}
