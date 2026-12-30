using System.Drawing;
using System.Windows.Forms;
using SnipStudio;

internal static partial class Program
{
    private static void CheckOcrNativeStops()
    {
        static string Read(string printed, string read, bool damage = false, bool protect = false)
        {
            using var source = new Bitmap(320, 64);
            using var font = new Font("Segoe UI", 11, GraphicsUnit.Point);
            using (var g = Graphics.FromImage(source))
            {
                g.Clear(Color.White);
                TextRenderer.DrawText(g, printed, font, new Point(20, 8), Color.Black, Color.White,
                    TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
            }
            var bounds = Rectangle.Empty;
            for (int y = 0; y < source.Height; y++)
            for (int x = 0; x < source.Width; x++)
            {
                if (source.GetPixel(x, y).G == 255) continue;
                var point = new Rectangle(x, y, 1, 1);
                bounds = bounds.IsEmpty ? point : Rectangle.Union(bounds, point);
            }
            if (damage) source.SetPixel(bounds.Left - 1, bounds.Top, Color.Red);
            var result = new TextRecognitionResult { Available = true, Text = read + " Next" };
            result.Lines.Add(InterruptedLine(result.Text, new Rectangle(12, 5, 270, 32),
                (read, bounds), ("Next", new Rectangle(176, 12, 44, 12))));
            if (protect) result.ProtectedGraphics.Add(bounds);
            OcrFontProof.RecoverNativeStops(result, source, default);
            return result.Text;
        }
        Check(Read("$8.71.", "$8-71.") == "$8.71. Next" && Read("ready.", "ready") == "ready. Next",
            "Native decimal points and missing sentence stops require complete word matches");
        Check(Read("8-71", "8-71") == "8-71 Next" && Read("ready", "ready") == "ready Next" &&
            Read("ready.", "ready", damage: true) == "ready Next" &&
            Read("ready.", "ready", protect: true) == "ready Next",
            "Retain genuine ranges, unchanged words, disputed margins and protected graphics");
    }
}
