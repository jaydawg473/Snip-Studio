using System.Drawing;
using System.Windows.Forms;
using SnipStudio;
using Engine = SnipStudio.WinUI.Backend.OfflineOcrEngine;

internal static partial class Program
{
    private static void CheckNumericRead()
    {
        static string Read(string printed, bool damage = false, bool dark = false)
        {
            using var image = new Bitmap(140, 38);
            using var font = new Font("Georgia", 15, GraphicsUnit.Pixel);
            var paper = dark ? Color.Black : Color.White;
            var ink = dark ? Color.White : Color.Black;
            using (var g = Graphics.FromImage(image))
            {
                g.Clear(paper);
                TextRenderer.DrawText(g, "Send", font, new Point(6, 9), ink, paper,
                    TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
                TextRenderer.DrawText(g, printed, font, new Point(60, 9), ink, paper,
                    TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            }
            if (damage) image.SetPixel(57, 12, Color.Red);
            var row = new Engine.Box(4, 7, 106, 24);
            var first = new Engine.Box(6, 9, 40, 18);
            var number = new Engine.Box(58, 9, 32, 18);
            var primary = new TextRecognitionResult { Available = true, Text = "Send 70" };
            var line = new TextLineRegion { Bounds = row.ToRectangle(), Text = primary.Text };
            line.Words.Add(new TextWordRegion { Text = "Send", Bounds = first.ToRectangle() });
            line.Words.Add(new TextWordRegion { Text = "70", Bounds = number.ToRectangle() });
            primary.Lines.Add(line);
            var alternative = new Engine.Row("Send 7o", row,
                [new("Send", first), new("7o", number)], .99, 2);
            Engine.Merge(primary, new("light", null, [alternative]), image.Size, source: image);
            return primary.Lines.Single().Words.Last().Text;
        }
        Check(Read("70") == "70" && Read("70", dark: true) == "70",
            "A second read must not turn an image-verified zero in an inline number into lowercase o");
        Check(Read("7o") == "7o" && Read("70", damage: true) == "7o",
            "A literal o or additional ink vetoes numeric preservation");
    }
}
