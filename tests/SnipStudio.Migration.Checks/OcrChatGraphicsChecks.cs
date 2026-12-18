using System.Drawing;
using SnipStudio;

internal static partial class Program
{
    private static void CheckChatGraphics()
    {
        using var image = new Bitmap(150, 40);
        var icon = new Rectangle(5, 10, 12, 13);
        var label = new Rectangle(22, 11, 74, 11);
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.White);
            g.DrawLines(Pens.Blue, new Point[] { new(5,10),new(12,10),new(16,14),new(16,22),new(5,22),new(5,10) });
        }
        var result = PunctuationFixtureRead("C) document", ["C)", "document"], [icon, label]);
        OcrChatGraphics.Protect(result, image, CancellationToken.None);
        Check(result.Text == "C) document" && result.ProtectedGraphics.Count == 0,
            "Keep list labels without evidence of a folded corner");
        using (var g = Graphics.FromImage(image))
            g.DrawLines(Pens.Blue, new Point[] { new(12,10),new(12,14),new(16,14) });
        OcrChatGraphics.Protect(result, image, CancellationToken.None);
        Check(result.Text == "document" && result.RawText == "C) document" &&
            result.Lines[0].Bounds == label && result.Lines[0].Words.Count == 1 &&
            result.ProtectedGraphics.Contains(icon) && result.Lines[0].ExcludedGraphicBounds == icon,
            "A folded document glyph stays outside editable text and erase bounds");
    }
}
