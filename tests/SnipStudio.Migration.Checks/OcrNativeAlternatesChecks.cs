using System.Drawing;
using System.Drawing.Text;
using SnipStudio;

internal static partial class Program
{
    private static void CheckNativeAlternates()
    {
        const string phrase = "Please export the sample.";
        const string misread = "Please expott the sample.";
        const string joined = "Flight_01-42.log";
        const string spaced = "Flight _ 01-42.log";
        var corrected = Verify(phrase, misread, "expott\r\nexport\r\nexpott");
        Check(corrected.Text == phrase && corrected.Lines.Single().Words[1].Text == "export" &&
            corrected.RawText == misread && corrected.RecoveryRawText == "expott\r\nexport\r\nexpott",
            "A single independently recovered spelling can beat a repeated misread when every glyph matches");
        Check(Verify(misread, misread, "export").Text == misread &&
            Verify(phrase, misread, "other").Text == misread,
            "Keep real spelling and do not invent a correction without a second reading");
        var file = Verify(joined, spaced, "");
        Check(file.Text == joined && file.Lines[0].Words.Single().Text == joined &&
            file.Lines[0].Words[0].Bounds == file.Lines[0].Bounds,
            "An underscore in a single continuous filename remains in the same selectable word");
        Check(Verify(spaced, spaced, "").Text == spaced &&
            Verify(joined, spaced, "", alterPixel: true).Text == spaced &&
            Verify(joined, spaced, "", protect: true).Text == spaced,
            "The full source raster must support removing spaces and remain clear of protected pixels");

        static TextRecognitionResult Verify(string source, string native, string recovery,
            bool alterPixel = false, bool protect = false)
        {
            using var page = new Bitmap(340, 56);
            using (var draw = Graphics.FromImage(page))
            using (var face = new Font("Arial", 15, GraphicsUnit.Pixel))
            using (var format = StringFormat.GenericTypographic)
            {
                draw.Clear(Color.White);
                draw.TextRenderingHint = TextRenderingHint.SingleBitPerPixelGridFit;
                draw.DrawString(source, face, Brushes.Black, 12, 14, format);
            }
            Rectangle ink = Rectangle.Empty;
            for (int y = 0; y < page.Height; y++)
            for (int x = 0; x < page.Width; x++)
            {
                if (page.GetPixel(x, y).G == 255) continue;
                var pixel = new Rectangle(x, y, 1, 1);
                ink = ink.IsEmpty ? pixel : Rectangle.Union(ink, pixel);
            }
            if (alterPixel) page.SetPixel(ink.Left + 3, ink.Top + 1, Color.Gray);
            var row = new TextLineRegion { Text = native, Bounds = ink };
            string[] parts = native.Split(' ');
            int letters = parts.Sum(p => p.Length), used = 0;
            foreach (string part in parts)
            {
                int left = ink.Left + ink.Width * used / letters;
                used += part.Length;
                int right = ink.Left + ink.Width * used / letters;
                row.Words.Add(new TextWordRegion { Text = part, Bounds = Rectangle.FromLTRB(left, ink.Top, right, ink.Bottom) });
            }
            var read = new TextRecognitionResult { Available = true, RawText = native, RecoveryRawText = recovery, Text = native };
            read.Lines.Add(row);
            if (protect) read.ProtectedGraphics.Add(row.Words[1].Bounds);
            OcrFontProof.FinishWindow(read, page, CancellationToken.None);
            return read;
        }
    }
}
