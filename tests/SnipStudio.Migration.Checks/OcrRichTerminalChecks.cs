using System.Drawing;
using System.Windows.Forms;
using SnipStudio;

internal static partial class Program
{
    private static void CheckOcrRichTerminal()
    {
        string[] rows = [@"C:\Local>dir D:\Jobs\*.zip", @"D:\Jobs\run_0019.zip", @"D:\Jobs\run_0020.zip",
            @"C:\Local>type status.log", "Queue ready: 2 jobs."];
        using var normal = new Font("Consolas", 16, GraphicsUnit.Pixel);
        using var bold = new Font(normal, FontStyle.Bold);
        const TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
        using var compact = new Font("Consolas", 15, GraphicsUnit.Pixel);
        foreach (int layout in new[] { 0, 1, 2 })
        foreach (bool dark in new[] { false, true })
        {
            bool mixedSize = layout != 0;
            var paper = dark ? Color.FromArgb(24,24,27) : Color.White;
            var accent = dark ? Color.FromArgb(112,206,243) : Color.FromArgb(30,81,113);
            var ink = dark ? Color.Gainsboro : Color.FromArgb(35,34,39);
            using var image = new Bitmap(405, 178);
            var native = new TextRecognitionResult { Available = true, RawText = "original", Text = "fragmented" };
            using (var draw = Graphics.FromImage(image))
            using (var brush = new SolidBrush(paper))
            {
                draw.Clear(Color.Black);
                draw.FillRectangle(brush, 2, 2, 401, 174);
                for (int i = 0; i < rows.Length; i++)
                {
                    int top = 22 + (i >= 3 ? i+1 : i)*19;
                    if (mixedSize) top = i == 0 ? 21 : 40 + (i-1)*18;
                    if (layout == 2 && i >= 3) top = 94 + (i-3)*19;
                    bool heading = i == 0 || layout != 1 && i == 3;
                    TextRenderer.DrawText(draw, rows[i], heading ? bold : mixedSize ? compact : normal, new Point(17,top),
                        heading ? accent : ink, paper, flags);
                    native.Lines.Add(new TextLineRegion { Text = heading ? "C:" : "run", Bounds = new Rectangle(18,top+5,13,10) });
                }
            }
            Check(OcrFontProof.TryRichTerminal(native, image, default) && native.RawText == "original" &&
                native.Text == string.Join(Environment.NewLine, rows) && native.Lines[1].Words.Single().Text == rows[1] &&
                native.Lines[3].Words[1].Bounds.Top == (layout == 2 ? 99 : mixedSize ? 80 : 103),
                $"Recover a terminal prompt and output at the correct baseline (layout {layout}, dark {dark})");
            image.SetPixel(372, 106, ink);
            native.Text = "original retained";
            Check(!OcrFontProof.TryRichTerminal(native, image, default) && native.Text == "original retained",
                "Unexplained ink in a prompt must reject the entire mixed-weight proof");
        }
    }
}
