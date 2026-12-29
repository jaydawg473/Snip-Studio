using System.Drawing;
using System.Windows.Forms;
using SnipStudio;

internal static partial class Program
{
    private static void CheckNumericControls()
    {
        foreach (var (value, clipped) in new[] { ("7", false), ("003", false), ("42", true) })
        {
            using var image = Draw(value, clipped: clipped);
            var input = Sample();
            var original = input.Lines.ToArray();
            Read(input, image);
            Read(input, image);
            Check(input.Lines.Count == 3 && input.Lines[0] == original[0] && input.Lines[2] == original[1] &&
                input.Lines[1].Text == value && input.Lines[1].Words.Single().Text == value &&
                input.Lines[1].Bounds == input.Lines[1].Words[0].Bounds &&
                new RectangleF(93, 17, 75, 23).Contains(input.Lines[1].Bounds) &&
                input.Text == $"Wait{Environment.NewLine}{value}{Environment.NewLine}seconds" &&
                input.RawText == "Wait seconds", "Recover only the visible digits of a spin edit once, before its unit");
        }
        foreach (string value in new[] { "", "1.5", "-2", "Z" })
        {
            using var image = Draw(value);
            Unchanged(Sample(), image, "An empty or unsupported spin value cannot supply a partial count");
        }
        using var marked = Draw("9");
        var occupied = Sample();
        occupied.Lines.Insert(1, Line("9", 99, 8));
        Read(occupied, marked);
        Check(occupied.Lines.Count == 3, "A recognized value cannot be duplicated");
        var protectedEdit = Sample();
        protectedEdit.ProtectedGraphics.Add(new RectangleF(100, 18, 8, 20));
        Unchanged(protectedEdit, marked, "A protected graphic excludes the edit from recovery");
        marked.SetPixel(140, 29, Color.Cyan);
        Unchanged(Sample(), marked, "A red-channel difference outside the value invalidates the full-field proof");
        using var plain = Draw("9", false);
        Unchanged(Sample(), plain, "A shaded side strip alone does not prove a spin edit");

        static void Read(TextRecognitionResult input, Bitmap image) =>
            OcrFontProof.RecoverNumericControls(input, image, CancellationToken.None);

        static void Unchanged(TextRecognitionResult input, Bitmap image, string reason)
        {
            var lines = input.Lines.ToArray();
            Read(input, image);
            Check(input.Lines.SequenceEqual(lines) && input.Text == "Wait seconds", reason);
        }

        static TextRecognitionResult Sample()
        {
            var result = new TextRecognitionResult { Available = true, Text = "Wait seconds", RawText = "Wait seconds" };
            result.Lines.AddRange([Line("Wait", 8, 42), Line("seconds", 205, 55)]);
            return result;
        }

        static TextLineRegion Line(string text, int x, int width)
        {
            var line = new TextLineRegion { Text = text, Bounds = new RectangleF(x, 22, width, 12) };
            line.Words.Add(new TextWordRegion { Text = text, Bounds = line.Bounds });
            return line;
        }

        static Bitmap Draw(string value, bool arrows = true, bool clipped = false)
        {
            var image = new Bitmap(282, 68);
            using var g = Graphics.FromImage(image);
            g.Clear(Color.WhiteSmoke);
            g.FillRectangle(Brushes.White, 92, 16, 93, 25);
            g.DrawRectangle(Pens.DarkGray, 92, 16, 92, 24);
            g.FillRectangle(Brushes.Gainsboro, 168, 17, 16, 23);
            if (arrows)
                for (int i = 0; i < 3; i++)
                {
                    g.FillRectangle(Brushes.Black, 176 - i, 20 + i, 2 * i + 1, 1);
                    g.FillRectangle(Brushes.Black, 176 - i, 36 - i, 2 * i + 1, 1);
                }
            using var font = new Font("Segoe UI", 14, GraphicsUnit.Pixel);
            const TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
            if (clipped)
                TextRenderer.DrawText(g, value, font, new Rectangle(94, 18, 73, 21), Color.Black, Color.White, flags);
            else
                TextRenderer.DrawText(g, value, font, new Point(97, 18), Color.Black, Color.White, flags);
            g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
            return image;
        }
    }
}
