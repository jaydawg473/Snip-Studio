using System.Drawing;
using System.Drawing.Text;
using SnipStudio;

internal static partial class Program
{
    private static void CheckMonoPane()
    {
        string[] rows =
        [
            "record = read_file(input_path)",
            "if record.count >= 12:",
            "for key in record.keys():",
            "save(key, \"keep _ and .\")",
            "log(\"ok\")",
            "finish(record)"
        ];
        int[] left = [26, 26, 62, 98, 62, 26];
        using var image = new Bitmap(540, 268);
        using var titleFont = new Font("Segoe UI", 16, GraphicsUnit.Pixel);
        using var font = new Font("Consolas", 18, GraphicsUnit.Pixel);
        using var format = StringFormat.GenericTypographic;
        using (var g = Graphics.FromImage(image))
        using (var stroke = new Pen(Color.Gainsboro, 2))
        {
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.Clear(Color.FromArgb(30,30,30));
            g.FillRectangle(Brushes.DimGray, 163, 0, image.Width-163, 40);
            g.FillRectangle(Brushes.SkyBlue, 0, 0, 163, 2);
            g.DrawString("report.py", titleFont, Brushes.WhiteSmoke, 13, 8, format);
            g.DrawLine(stroke, 135, 14, 146, 25);
            g.DrawLine(stroke, 146, 14, 135, 25);
            g.FillRectangle(Brushes.DarkSlateGray, 12, 45, 1, 207);
            g.FillRectangle(Brushes.DarkSlateGray, 14, 145, image.Width-14, 30);
            for (int i = 0; i < rows.Length; i++)
            {
                int y = 50 + i*32;
                if (left[i] > left[0]) g.FillRectangle(Brushes.DimGray, 26, y, 1, 29);
                g.DrawString(rows[i], font, i < 2 ? Brushes.LightBlue : Brushes.Gainsboro, left[i], y, format);
            }
        }
        TextRecognitionResult Read()
        {
            var native = new TextRecognitionResult { Available = true, Language = "en-US" };
            native.Lines.Add(new() { Text = "report.py", Bounds = new Rectangle(13,8,71,20) });
            native.Lines.Add(new() { Text = "x", Bounds = new Rectangle(135,14,12,12) });
            for (int i = 0; i < rows.Length; i++)
                native.Lines.Add(new()
                {
                    Text = rows[i].Replace("_", " ").Replace(">= ", "> ").Replace(".", ". "),
                    Bounds = new Rectangle(left[i]+4, 56 + i*32, 55, 12)
                });
            native.Text = native.RawText = string.Join(Environment.NewLine, native.Lines.Select(l => l.Text));
            return native;
        }
        var result = Read();
        Check(OcrFontProof.TryReadMonoRows(result, image, default) &&
            result.Lines.Select(l => l.Text).SequenceEqual(rows.Prepend("report.py")) &&
            result.Lines.Skip(1).Select((line,i) => Math.Abs(line.Bounds.Left-left[i]) <= 3).All(ok => ok) &&
            result.ProtectedGraphics.Any(r => r.Contains(140,19)) &&
            result.ProtectedGraphics.Any(r => r.Contains(26,155)),
            "A highlighted line, close control and short indentation guides must preserve real code symbols and spatial origins");
        var spanning = Read();
        spanning.Lines[1].Bounds = new Rectangle(81, 14, 66, 12);
        spanning.Lines[1].Text = "log ×";
        Check(!OcrFontProof.TryReadMonoRows(spanning, image, default) &&
            spanning.Lines[1].Text == "log ×" && spanning.ProtectedGraphics.Count == 0,
            "A tab label overlapping a close glyph is not disposable");
        image.SetPixel(123, 158, Color.Fuchsia);
        var changed = Read();
        Check(!OcrFontProof.TryReadMonoRows(changed, image, default) &&
            changed.Text == changed.RawText && changed.ProtectedGraphics.Count == 0,
            "Unverified pixels prevent committing an otherwise matching guided editor pane");
    }
}
