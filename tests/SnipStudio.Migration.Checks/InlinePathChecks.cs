using System.Drawing;
using System.Windows.Forms;
using SnipStudio;

internal static partial class Program
{
    private static void CheckInlinePathGap()
    {
        const string path = @"E:\Temp\Tasks\Logs";
        const string original = "Open" + "\n" + "again";
        foreach (bool dark in new[] { true, false })
        {
            using var image = new Bitmap(380, 48);
            using var font = new Font("Arial", 15, GraphicsUnit.Pixel);
            var paper = dark ? Color.FromArgb(24,24,27) : Color.White;
            var ink = dark ? Color.Gainsboro : Color.Black;
            const TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
            int prefixEnd, endStart, end;
            using (var g = Graphics.FromImage(image))
            {
                g.Clear(paper);
                int x = 16;
                int Width(string s) => TextRenderer.MeasureText(g, s, font, Size.Empty, flags).Width;
                void Print(string s)
                {
                    TextRenderer.DrawText(g, s, font, new Point(x, 12), ink, paper, flags);
                    x += Width(s);
                }
                Print("Open");
                prefixEnd = x;
                x += Width(" ");
                Print(path);
                x += Width(" ");
                endStart = x;
                Print("again");
                end = x;
            }
            TextRecognitionResult Read(bool protect)
            {
                var result = new TextRecognitionResult { Available = true, Text = original, RawText = original };
                foreach (var (word, a, b) in new[] { ("Open", 16, prefixEnd), ("again", endStart, end) })
                {
                    var bounds = new Rectangle(a, 14, b-a, 16);
                    var line = new TextLineRegion { Text = word, Bounds = bounds };
                    line.Words.Add(new TextWordRegion { Text = word, Bounds = bounds });
                    result.Lines.Add(line);
                }
                if (protect) result.ProtectedGraphics.Add(new Rectangle(prefixEnd+8, 16, 8, 8));
                OcrFontProof.ReviewInlinePathGap(result, image, CancellationToken.None);
                return result;
            }
            var proof = Read(false);
            Check(proof.Text == "Open " + path + " again" && proof.RawText == original &&
                proof.Lines.Count == 1 && proof.Lines[0].Words.Count == 3 &&
                proof.Lines[0].Words[1].Bounds.Left > prefixEnd && proof.Lines[0].Words[1].Bounds.Right < endStart,
                "Verify an omitted path against both flanking words, retaining its precise position and the raw read");
            Check(Read(true).Text == original, "Never bridge a protected graphic");
            image.SetPixel(endStart+2, 14, Color.Red);
            Check(Read(false).Text == original, "Require the full line to match even when only the suffix changed");
        }
    }
}
