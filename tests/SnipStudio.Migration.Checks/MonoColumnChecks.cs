using System.Drawing;
using System.Drawing.Text;
using SnipStudio;

internal static partial class Program
{
    private static void CheckMonoColumns()
    {
        string[] printed = ["pack/007", "bin/028", "slot", "map_Key", "bin/034"];
        string[] guesses = ["pack/007", "bin/028", "sIot", "map Key", "bin /034"];
        const int step = 40;
        using var image = new Bitmap(348, step * printed.Length);
        using var mono = new Font("Consolas", 18, GraphicsUnit.Pixel);
        using var normal = new Font("Segoe UI", 16, GraphicsUnit.Pixel);
        using var format = StringFormat.GenericTypographic;
        TextRecognitionResult Render(bool shift)
        {
            var native = new TextRecognitionResult { Available = true, Language = "en-US" };
            using var g = Graphics.FromImage(image);
            g.Clear(Color.White);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            for (int i = 0; i < printed.Length; i++)
            {
                int x = shift && i == 1 ? 19 : 17, y = 8 + step * i;
                g.DrawString(printed[i], mono, Brushes.RoyalBlue, x, y, format);
                g.DrawString("In stock", normal, Brushes.Black, 200, y, format);
                float width = g.MeasureString(printed[i], mono, 500, format).Width;
                var box = new RectangleF(x + 1, y + 4, width - 2, 15);
                native.Lines.Add(InterruptedLine(guesses[i], box, (guesses[i], box)));
                native.Lines.Add(new TextLineRegion { Text = "In stock", Bounds = new Rectangle(201, y + 4, 61, 15) });
            }
            native.Text = native.RawText = string.Join(Environment.NewLine, native.Lines.Select(l => l.Text));
            return native;
        }

        var shifted = Render(true);
        OcrFontProof.RecoverMonoColumns(shifted, image, default);
        Check(shifted.Text == shifted.RawText, "Two different physical origins cannot establish one column grid");

        var read = Render(false);
        var other = read.Lines.Where((_, i) => i % 2 == 1).ToArray();
        string raw = read.RawText;
        OcrFontProof.RecoverMonoColumns(read, image, default);
        Check(read.RawText == raw && read.Lines.Where((_, i) => i % 2 == 0).Select(l => l.Text).SequenceEqual(printed) &&
            read.Lines.Where((_, i) => i % 2 == 1).SequenceEqual(other) &&
            read.Text == string.Join(Environment.NewLine, printed.SelectMany(s => new[] { s, "In stock" })),
            "Read a short word, underscore and slash without modifying other table fields or losing leading zeros");
        Check(read.Lines[6].Words.Count == 1 && read.Lines[6].Words[0].Text == printed[3] &&
            read.Lines[6].Words[0].Bounds == read.Lines[6].Bounds, "The restored identifier retains its visible ink bounds");

        var guarded = Render(false);
        guarded.ProtectedGraphics.Add(guarded.Lines[4].Bounds);
        // Preserve the entire green plane while changing one interior color.
        int px = (int)guarded.Lines[6].Bounds.Left + 7, py = (int)guarded.Lines[6].Bounds.Top + 6;
        Color old = image.GetPixel(px, py);
        image.SetPixel(px, py, Color.FromArgb(old.R ^ 1, old.G, old.B));
        OcrFontProof.RecoverMonoColumns(guarded, image, default);
        Check(guarded.Lines[4].Text == guesses[2] && guarded.Lines[6].Text == guesses[3] &&
            guarded.Lines[8].Text == printed[4], "Skip protected and color-mismatched cells independently");
    }
}
