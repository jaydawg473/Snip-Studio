using System.Drawing;
using System.Windows.Forms;
using SnipStudio;

internal static partial class Program
{
    private static void CheckCommandGlyphs()
    {
        using var img = new Bitmap(360, 150);
        using var symbols = new Font("Segoe MDL2 Assets", 14, GraphicsUnit.Pixel);
        using var face = new Font("Segoe UI", 14, GraphicsUnit.Pixel);
        using var copy = new Font("Segoe MDL2 Assets", 16, GraphicsUnit.Pixel);
        using (var g = Graphics.FromImage(img))
        {
            g.Clear(Color.White);
            void Draw(int x, int y, Font font, string text, Color ink) =>
                TextRenderer.DrawText(g, text, font, new Point(x, y), ink, Color.White,
                    TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
            Draw(14, 10, copy, "\uE8C8", Color.ForestGreen);
            Draw(45, 10, face, "Transfer", Color.Black);
            Draw(326, 10, symbols, "\uE8BB", Color.Black);
            Draw(295, 11, face, "x", Color.Black);
            Draw(251, 10, symbols, "\uE922", Color.Black);
            Draw(203, 11, face, "o", Color.Black);
            Draw(14, 96, symbols, "\uE70D", Color.DarkBlue);
            Draw(45, 96, face, "Progress", Color.DarkBlue);
            Draw(326, 100, symbols, "\uE8BB", Color.Black);
        }
        Rectangle Ink(int x, int y, int width)
        {
            var ink = Rectangle.Empty;
            for (int j = y; j < y + 25; j++)
            for (int i = x; i < x + width; i++)
            {
                if (img.GetPixel(i, j).ToArgb() == Color.White.ToArgb()) continue;
                var dot = new Rectangle(i, j, 1, 1);
                ink = ink.IsEmpty ? dot : Rectangle.Union(ink, dot);
            }
            return ink;
        }
        var maximize = Ink(247, 6, 24);
        var letter = Ink(198, 6, 22);
        var top = Ink(321, 6, 28);
        var badge = Ink(10, 6, 24);
        var expand = Ink(10, 92, 24);
        var name = Ink(40, 6, 70);
        var detail = Ink(40, 92, 70);
        TextRecognitionResult Read()
        {
            var r = new TextRecognitionResult { Available = true };
            var x = Ink(291, 6, 22);
            var body = Ink(321, 96, 28);
            r.Lines.Add(InterruptedLine("[] Transfer", Rectangle.Union(badge, name), ("[]", badge), ("Transfer", name)));
            r.Lines.Add(InterruptedLine("x", top, ("x", top)));
            r.Lines.Add(InterruptedLine("x", x, ("x", x)));
            r.Lines.Add(InterruptedLine("v Progress", Rectangle.Union(expand, detail), ("v", expand), ("Progress", detail)));
            r.Lines.Add(InterruptedLine("x", body, ("x", body)));
            r.Lines.Add(InterruptedLine("o", maximize, ("o", maximize)));
            r.Lines.Add(InterruptedLine("o", letter, ("o", letter)));
            r.Text = r.RawText = string.Join(Environment.NewLine, r.Lines.Select(l => l.Text));
            OcrFontProof.ProtectCommandGlyphs(r, img, CancellationToken.None);
            return r;
        }
        var read = Read();
        Check(read.Text == string.Join(Environment.NewLine, "Transfer", "x", "Progress", "x", "o") &&
            read.RawText.StartsWith("[] Transfer", StringComparison.Ordinal) &&
            read.Lines[0].Words.Single().Bounds == name && read.Lines[2].Words.Single().Bounds == detail,
            "A title, link and close button retain label geometry, typed x and a body symbol");
        Check(read.ProtectedGraphics.Count == 4 && read.ProtectedGraphics.Contains(maximize) && read.ProtectedGraphics.Contains(top) &&
            read.ProtectedGraphics.Contains(badge) && read.ProtectedGraphics.Contains(expand),
            "Protected chrome consists only of fully matched icon pixels");
        img.SetPixel(top.Left - 1, top.Top, Color.FromArgb(254, 255, 255));
        var protectedText = Read();
        Check(protectedText.Lines.Count == 6 && !protectedText.ProtectedGraphics.Contains(top),
            "A single changed channel outside the icon prevents dropping a recognized word");
    }
}
