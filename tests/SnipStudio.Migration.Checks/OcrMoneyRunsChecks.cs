using System.Drawing;
using System.Drawing.Text;
using SnipStudio;

internal static partial class Program
{
    private static void CheckMoneyRuns()
    {
        const string printed = "Material (3.75 parts): $14.09";
        const string native = "Material (375 parts): S1409";
        const string alternate = "Material (3_75 parts): S14_o9";
        var repaired = Verify(printed, alternate);
        var words = repaired.Lines.Single().Words;
        Check(repaired.Text == printed && repaired.RawText == native && repaired.RecoveryRawText == alternate &&
            string.Join(" ", words.Select(word => word.Text)) == printed &&
            words.Zip(words.Skip(1)).All(pair => pair.First.Bounds.Right < pair.Second.Bounds.Left),
            "Source pixels certify decimal points, currency and separate editable words");
        Check(Verify(printed, alternate.Replace("14_", "71_")).Text == native &&
            Verify(native, alternate).Text == native && Verify(printed, "").Text == native,
            "Do not infer an amount from a conflicting reading or a missing alternate");
        Check(Verify(printed, alternate, damage: true).Text == native &&
            Verify(printed, alternate, protectedMark: true).Text == native,
            "A single changed channel or a protected mark invalidates money recovery");

        static TextRecognitionResult Verify(string source, string recovered, bool damage = false, bool protectedMark = false)
        {
            using var image = new Bitmap(340, 48);
            using (var g = Graphics.FromImage(image))
            using (var format = (StringFormat)StringFormat.GenericTypographic.Clone())
            using (var font = new Font("Arial", 15, GraphicsUnit.Pixel))
            {
                g.Clear(Color.White);
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                format.Alignment = format.LineAlignment = StringAlignment.Near;
                g.DrawString(source, font, Brushes.Black, 14, 12, format);
            }
            Rectangle bounds = Rectangle.Empty;
            for (int y = 0; y < image.Height; y++)
            for (int x = 0; x < image.Width; x++)
            {
                if (image.GetPixel(x, y).G == 255) continue;
                var pixel = new Rectangle(x, y, 1, 1);
                bounds = bounds.IsEmpty ? pixel : Rectangle.Union(bounds, pixel);
            }
            if (damage)
            {
                Color c = image.GetPixel(bounds.Right - 4, bounds.Top + 4);
                image.SetPixel(bounds.Right - 4, bounds.Top + 4, Color.FromArgb(c.R ^ 1, c.G, c.B));
            }
            var row = new TextLineRegion { Text = native, Bounds = bounds };
            int offset = 0;
            foreach (string word in native.Split(' '))
            {
                int x = bounds.Left + bounds.Width * offset / native.Length;
                int right = bounds.Left + bounds.Width * (offset + word.Length) / native.Length;
                row.Words.Add(new TextWordRegion { Text = word, Bounds = Rectangle.FromLTRB(x, bounds.Top, right, bounds.Bottom) });
                offset += word.Length + 1;
            }
            var read = new TextRecognitionResult
            {
                Available = true, RawText = native, Text = native, RecoveryRawText = recovered
            };
            read.Lines.Add(row);
            if (protectedMark) read.ProtectedGraphics.Add(row.Words[^1].Bounds);
            OcrFontProof.FinishWindow(read, image, CancellationToken.None);
            return read;
        }
    }
}
