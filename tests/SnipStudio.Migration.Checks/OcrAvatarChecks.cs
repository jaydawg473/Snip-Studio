using System.Drawing;
using SnipStudio;

internal static partial class Program
{
    private static void CheckOcrChatGraphics()
    {
        using var source = new Bitmap(420, 200);
        var result = new TextRecognitionResult { Available = true, RawText = "original" };
        static TextLineRegion Line(string text, Rectangle area)
        {
            var line = new TextLineRegion { Text = text, Bounds = area };
            line.Words.Add(new TextWordRegion { Text = text, Bounds = area });
            return line;
        }
        using (var g = Graphics.FromImage(source))
        {
            g.Clear(Color.White);
            for (int i = 0; i < 3; i++)
            {
                var mark = new Rectangle(16, 15 + i * 60, 30, 30);
                g.FillEllipse(Brushes.Teal, mark);
                if (i > 0) g.FillEllipse(Brushes.White, Rectangle.Inflate(mark, -3, -3));
                result.Lines.Add(Line(i == 1 ? "0" : "O", mark));
                result.Lines.Add(Line("Message", new Rectangle(54, mark.Top + 2, 76, 14)));
            }
        }
        var first = result.Lines[0];
        var second = result.Lines[2];
        var third = result.Lines[4];
        OcrChatGraphics.ProtectAvatars(result, source, default);
        Check(result.Lines.Count == 6 && result.ProtectedGraphics.Count == 0,
            "An isolated filled marker beside hollow characters is insufficient to discard an OCR line");
        using (var g = Graphics.FromImage(source)) g.FillEllipse(Brushes.Teal, third.Bounds);
        OcrChatGraphics.ProtectAvatars(result, source, default);
        Check(result.Text == "Message\r\n0\r\nMessage\r\nMessage" && ReferenceEquals(result.Lines[1], second) &&
            result.RawText == "original" && result.ProtectedGraphics.Count == 2 &&
            result.ProtectedGraphics.Contains(first.Bounds) && result.ProtectedGraphics.Contains(third.Bounds),
            "Protect repeated solid avatars, preserve hollow zeros, duplicate text and raw evidence");
        OcrChatGraphics.ProtectAvatars(result, source, default);
        Check(result.Lines.Count == 4 && result.ProtectedGraphics.Count == 2,
            "A second avatar pass preserves the remaining caption and existing protections");
    }
}
