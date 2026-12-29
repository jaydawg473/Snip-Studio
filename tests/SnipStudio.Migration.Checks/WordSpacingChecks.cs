using System.Drawing;
using System.Drawing.Text;
using SnipStudio;

internal static partial class Program
{
    private static void CheckWordSpacing()
    {
        string[] printed = ["Parts list", "Open order", "Orange labels", "Rack 280", "Band - Blue",
            "SlideDeck", "Post code", "Lamp 512", "Area 14"];
        string[] guesses = ["Parts list", "Open order", "Orangelabels", "Rack280", "Band -Blue",
            "SlideDeck", "Postcode", "Lamp512", "Area14"];
        const int step = 26;
        using var image = new Bitmap(215, step * printed.Length);
        using var font = new Font("Tahoma", 12, GraphicsUnit.Pixel);
        using var format = StringFormat.GenericTypographic;
        using var brush = new SolidBrush(Color.FromArgb(31, 31, 31));
        var read = new TextRecognitionResult { Available = true, Language = "en-US" };
        Point gap;
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.White);
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            for (int i = 0; i < printed.Length; i++)
            {
                int y = 5 + step * i;
                g.DrawString(printed[i], font, brush, 13, y, format);
                var box = new RectangleF(13, y + 1, g.MeasureString(printed[i], font, 500, format).Width, 14);
                var line = new TextLineRegion { Text = guesses[i], Bounds = box };
                foreach (string word in guesses[i].Split(' '))
                    line.Words.Add(new TextWordRegion { Text = word, Bounds = box });
                read.Lines.Add(line);
            }
            gap = new Point(13 + (int)Math.Round(g.MeasureString("Area", font, 500, format).Width) + 1,
                12 + step * 8);
        }
        Color old = image.GetPixel(gap.X, gap.Y);
        image.SetPixel(gap.X, gap.Y, Color.FromArgb(old.R ^ 1, old.G, old.B));
        read.ProtectedGraphics.Add(read.Lines[6].Bounds);
        read.Lines[7].RecognitionClipBounds = read.Lines[7].Bounds;
        string raw = read.Text = read.RawText = string.Join(Environment.NewLine, guesses);
        OcrFontProof.RecoverWordSpacing(read, image, default);
        var expected = printed.Take(6).Concat(guesses.Skip(6)).ToArray();
        Check(read.Lines.Select(l => l.Text).SequenceEqual(expected) && read.RawText == raw &&
            read.Text == string.Join(Environment.NewLine, expected),
            "Insert a single image-confirmed space between words, before digits and after punctuation");
        Check(read.Lines.Skip(2).Take(3).All(l => string.Join(" ", l.Words.Select(w => w.Text)) == l.Text &&
            l.Words.All(w => l.Bounds.Contains(w.Bounds)) &&
            l.Words.Zip(l.Words.Skip(1)).All(p => p.First.Bounds.Right < p.Second.Bounds.Left)),
            "Selections follow each word in the corrected labels");
        Check(read.Lines.Skip(5).Select(l => l.Text).SequenceEqual(guesses.Skip(5)),
            "Preserve compact spelling, protected art, clip boundaries and a changed red channel inside a gap");
    }
}
