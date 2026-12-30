using System.Drawing;
using System.Windows.Forms;
using SnipStudio;

internal static partial class Program
{
    private static void CheckOcrInitials()
    {
        using var image = new Bitmap(180, 44);
        using (var draw = Graphics.FromImage(image))
        using (var font = new Font("Arial", 13, GraphicsUnit.Pixel))
        {
            draw.Clear(Color.White);
            TextRenderer.DrawText(draw, "B. Martin", font, new Point(10, 8), Color.Black, Color.White,
                TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        }
        var pixels = (from x in Enumerable.Range(0, 180) from y in Enumerable.Range(0, 44)
            where image.GetPixel(x, y).G < 255 select new Point(x,y)).ToArray();
        var ink = Rectangle.FromLTRB(pixels.Min(p => p.X), pixels.Min(p => p.Y),
            pixels.Max(p => p.X) + 1, pixels.Max(p => p.Y) + 1);
        var initial = new Rectangle(ink.Left, ink.Top, 11, ink.Height);
        var last = Rectangle.FromLTRB(ink.Left+15, ink.Top, ink.Right, ink.Bottom);
        var result = new TextRecognitionResult { Available = true };
        result.Lines.Add(InterruptedLine("B. Martin", ink, ("B.", initial), ("Martin", last)));
        result.ProtectedGraphics.Add(initial);
        OcrFontProof.VerifyInitials(result, image, default);
        Check(result.ProtectedGraphics.Count == 0, "An initial proven by the entire caption can be edited");
        result.ProtectedGraphics.Add(initial);
        image.SetPixel(ink.Left + 2, ink.Top + 3, Color.Red);
        OcrFontProof.VerifyInitials(result, image, default);
        Check(result.ProtectedGraphics.Count == 1, "A pixel disagreement keeps the suspected graphic protected");
    }
}
