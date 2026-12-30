using System.Drawing;
using System.Drawing.Text;
using SnipStudio;

internal static partial class Program
{
    private static void CheckSplitCaption()
    {
        const string raw = "Meet\ning";
        var merged = Read("Meeting");
        Check(merged.Text == "Meeting" && merged.RawText == raw && merged.Lines.Count == 1 &&
            merged.Lines[0].Words.Count == 1 && merged.Lines[0].Words[0].Text == "Meeting" &&
            merged.Lines[0].Words[0].Bounds == new Rectangle(19, 14, 75, 19),
            "A split caption with matching pixels becomes a single selectable word");
        Check(Read("Meet ing").Text == raw && Read("Meating").Text == raw &&
            Read("Meeting", true).Text == raw,
            "Reject a real space, a changed letter or a protected gap despite adjacent OCR boxes");

        static TextRecognitionResult Read(string caption, bool protect = false)
        {
            using var image = new Bitmap(180, 60);
            using (var draw = Graphics.FromImage(image))
            using (var font = new Font("Segoe UI", 17, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var brush = new SolidBrush(Color.FromArgb(219, 226, 238)))
            {
                draw.Clear(Color.FromArgb(27, 26, 31));
                draw.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                draw.DrawString(caption, font, brush, 15, 10);
            }
            var result = new TextRecognitionResult { Available = true, RawText = raw, Text = raw };
            foreach (var (text, x, width) in new[] { ("Meet", 19, 41), ("ing", 60, 34) })
            {
                var line = new TextLineRegion { Text = text, Bounds = new Rectangle(x, 14, width, 19) };
                line.Words.Add(new TextWordRegion { Text = text, Bounds = line.Bounds });
                result.Lines.Add(line);
            }
            if (protect) result.ProtectedGraphics.Add(new Rectangle(59, 15, 4, 10));
            OcrFontProof.ReviewSplitCaption(result, image, CancellationToken.None);
            return result;
        }
    }
}
