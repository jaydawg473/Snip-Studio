using System.Drawing;
using System.Drawing.Text;
using SnipStudio;

internal static partial class Program
{
    private static void CheckClosingPunctuation()
    {
        const string phrase = "Choose \"ready\"";
        using var image = new Bitmap(310, 64);
        using var font = new Font("Segoe UI", 21, GraphicsUnit.Pixel);
        using var format = StringFormat.GenericTypographic;
        using var ink = new SolidBrush(Color.FromArgb(24, 37, 57));
        Color paper = Color.FromArgb(246, 247, 250);
        Rectangle Paint(string suffix)
        {
            using (var g = Graphics.FromImage(image))
            {
                g.Clear(paper);
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                g.DrawString(phrase + suffix, font, ink, 16.5f, 12.5f, format);
            }
            var area = Rectangle.Empty;
            for (int y = 0; y < image.Height; y++)
            for (int x = 0; x < image.Width; x++)
            {
                if (image.GetPixel(x, y).G == paper.G) continue;
                var dot = new Rectangle(x, y, 1, 1);
                area = area.IsEmpty ? dot : Rectangle.Union(area, dot);
            }
            return area;
        }
        var clip = Paint("");
        TextRecognitionResult Read(bool protect = false, bool code = false, bool limit = false)
        {
            var read = new TextRecognitionResult { Available = true, Text = phrase, RawText = phrase, IsCodeLayout = code };
            var line = new TextLineRegion { Text = phrase, Bounds = clip };
            if (limit) line.RecognitionClipBounds = clip;
            line.Words.Add(new TextWordRegion { Text = "Choose", Bounds = new Rectangle(clip.X, clip.Y, 70, clip.Height) });
            line.Words.Add(new TextWordRegion { Text = "\"ready\"", Bounds = Rectangle.FromLTRB(
                clip.Left + 75, clip.Top, clip.Right, clip.Bottom) });
            read.Lines.Add(line);
            if (protect) read.ProtectedGraphics.Add(new Rectangle(clip.Right, clip.Top, 12, clip.Height));
            OcrFontProof.RecoverClosingPunctuation(read, image, default);
            return read;
        }
        Check(Read().Text == phrase, "A closing quote alone never implies a period");
        var printed = Paint(".");
        var recovered = Read();
        OcrFontProof.RecoverClosingPunctuation(recovered, image, default);
        var row = recovered.Lines[0];
        Check(recovered.Text == phrase + "." && row.Text == recovered.Text && row.Words[1].Text == "\"ready\"." &&
            row.Words[1].Bounds.Right == printed.Right && row.Bounds.Right == printed.Right &&
            printed.Right > clip.Right && recovered.RawText == phrase,
            "Restore exactly one proven period and include it in selection without altering provider text");
        Check(Read(protect: true).Text == phrase && Read(code: true).Text == phrase && Read(limit: true).Text == phrase,
            "Leave protected graphics, code, and independently clipped runs alone");
        image.SetPixel(printed.Right - 1, printed.Top + 1, Color.Red);
        Check(Read().Text == phrase, "Unexpected ink near a closing quote invalidates punctuation recovery");
        Paint(",");
        Check(Read().Text == phrase, "A comma is not a period");
    }
}
