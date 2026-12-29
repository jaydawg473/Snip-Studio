using System.Drawing;
using System.Windows.Forms;
using SnipStudio;

internal static partial class Program
{
    private static void CheckNativeCode()
    {
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        const int left = 19, top = 11;
        using var image = new Bitmap(442, 152);
        using var face = new Font("Consolas", 15, GraphicsUnit.Pixel);
        Color paper = Color.FromArgb(32, 34, 38);
        string[] rows = ["var tag = read(\"Mix Valve\");", "if (tag[2] != '_') {", "    sum += n * 07;",
            "    send(tag, \"A-10\");", "}", "write(sum >= 250);"];
        Size cell = Size.Empty;
        TextRecognitionResult Render(bool columns = false)
        {
            var result = new TextRecognitionResult { Available = true, Language = "en-US" };
            using var g = Graphics.FromImage(image);
            g.Clear(paper);
            cell = TextRenderer.MeasureText(g, "M", face, Size.Empty, flags);
            TextLineRegion? tail = null;
            for (int i = 0; i < rows.Length; i++)
            {
                string value = columns ? $"item[{i}]     total={i + 1}" : rows[i];
                int y = top + i * cell.Height;
                int indent = value.Length - value.TrimStart().Length;
                int split = value.IndexOf(' ', indent) + 1;
                if (split == 0) split = value.Length;
                TextRenderer.DrawText(g, value[..split], face, new Point(left, y), Color.LightSkyBlue, paper, flags);
                if (split < value.Length)
                    TextRenderer.DrawText(g, value[split..], face, new Point(left + split * cell.Width, y),
                        Color.Wheat, paper, flags);
                if (value.Length == 1) continue;
                TextLineRegion Fragment(int start, int end, string guess)
                {
                    var box = new Rectangle(left + start * cell.Width + 1, y + 3,
                        (end - start) * cell.Width - 2, cell.Height - 6);
                    return InterruptedLine(guess, box, (guess, box));
                }
                if (!columns && i == 2)
                {
                    // Deliberately drop the operators and return the right
                    // fragment after the last line, as in a column split.
                    result.Lines.Add(Fragment(indent, indent + 3, "sum"));
                    tail = Fragment(value.Length - 3, value.Length, "07");
                }
                else result.Lines.Add(Fragment(indent, value.Length, value.TrimStart()
                    .Replace("!=", "=").Replace(">=", ">").Replace("\"", "").Replace("_", "")));
            }
            if (tail != null) result.Lines.Add(tail);
            result.Text = result.RawText = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            return result;
        }

        var read = Render();
        string raw = read.RawText;
        bool verified = OcrFontProof.TryReadMonoRows(read, image, default);
        Check(verified && read.RawText == raw && read.Lines.Select(l => l.Text).SequenceEqual(rows) &&
            read.Text == string.Join(Environment.NewLine, rows) && !read.IsCodeLayout,
            "Restore native borderless code in row order, including missing operators, quotes, indentation and braces");
        Check(verified && read.Lines.Select((l, i) => l.Bounds.Top >= top + i * cell.Height &&
            l.Bounds.Bottom <= top + (i + 1) * cell.Height && l.Words.All(w => l.Bounds.Contains(w.Bounds)) &&
            string.Join(" ", l.Words.Select(w => w.Text)) == rows[i].TrimStart()).All(ok => ok),
            "Every restored word belongs to its own line and can be selected without selecting the indentation");

        void Reject(TextRecognitionResult native, string reason)
        {
            var before = native.Lines.ToArray();
            Check(!OcrFontProof.TryReadMonoRows(native, image, default) && native.Text == native.RawText &&
                native.Lines.SequenceEqual(before), reason);
        }
        var protectedRead = Render();
        protectedRead.ProtectedGraphics.Add(protectedRead.Lines[1].Bounds);
        Reject(protectedRead, "A borderless code grid cannot overwrite protected artwork");
        // Change alpha only. All three cases retain the same RGB proof
        // as the fully visible editor above.
        var translucent = Render();
        Point ink = Point.Empty;
        for (int y = top; ink.IsEmpty && y < top + cell.Height; y++)
        for (int x = left; x < left + cell.Width; x++)
            if (image.GetPixel(x, y).G > paper.G + 50) { ink = new Point(x, y); break; }
        Check(!ink.IsEmpty, "The first native glyph contains a visible stroke");
        image.SetPixel(ink.X, ink.Y, Color.FromArgb(128, image.GetPixel(ink.X, ink.Y)));
        Reject(translucent, "Partially transparent ink cannot establish an opaque native glyph");
        var invisible = Render();
        for (int y = top + 2 * cell.Height; y < top + 3 * cell.Height; y++)
        for (int x = 0; x < image.Width; x++)
        {
            var pixel = image.GetPixel(x, y);
            if (pixel.ToArgb() != paper.ToArgb()) image.SetPixel(x, y, Color.FromArgb(0, pixel));
        }
        Reject(invisible, "The RGB of an invisible row cannot supply code or operators");
        var transparentPaper = Render();
        image.SetPixel(image.Width - 3, image.Height - 3, Color.FromArgb(0, paper));
        Reject(transparentPaper, "A transparent paper pixel outside the text must block native code recovery");
        var altered = Render();
        image.SetPixel(left + 3 * cell.Width + cell.Width / 2, top + cell.Height / 2, Color.White);
        Reject(altered, "Reject unexplained ink inside the space between two native tokens");
        Reject(Render(columns: true), "Do not convert wide table gutters into literal code spaces");
    }
}
