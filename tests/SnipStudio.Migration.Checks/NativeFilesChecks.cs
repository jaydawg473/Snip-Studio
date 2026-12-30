using System.Drawing;
using System.Windows.Forms;
using SnipStudio;

internal static partial class Program
{
    private static void CheckNativeFiles()
    {
        CheckFilesBesidePaths();
        var read = Sample();
        Check(read.Lines[0].Text == "Board.pdf" && read.Lines[1].Text == "PhotoCalc.zip" &&
            read.Lines[1].Words.Single().Text == "PhotoCalc.zip" && read.Lines[2].Text == "PhotoCaIc.zip" &&
            read.RawText == "original read" && read.RecoveryRawText == "no alternative" &&
            read.Text == string.Join(Environment.NewLine, read.Lines.Select(l => l.Text)),
            "Native file lists distinguish a lowercase stem, a genuine uppercase I and a case error beside icons");
        var size = read.Lines[^1];
        Check(size.Text == "63,215 KB" && size.Words.Select(w => w.Text).SequenceEqual(["63,215", "KB"]) &&
            size.Words[0].Bounds.Right < size.Words[1].Bounds.Left && size.Bounds.Left == size.Words[0].Bounds.Left &&
            read.Lines[^2].Text == "820 KB", "Restore the printed digits and separator even beyond the original amount box");
        Check(Sample(literal: true).Lines[^1].Text == "*215 KB",
            "A literal asterisk is not an instruction to manufacture an amount");
        var tinted = Sample((image, r) =>
        {
            var amount = r.Lines[^1].Bounds;
            int left = (int)amount.Left - 15;
            for (int y = (int)amount.Top; y < amount.Bottom; y++)
                image.SetPixel(left, y, Color.Magenta);
        });
        Check(tinted.Lines[^1].Text == "*215 KB",
            "Color-only ink in a wider size box prevents replacing the amount with its visible suffix");
        foreach (var kept in new[]
        {
            Sample((_, r) => { r.ProtectedGraphics.Add(r.Lines[1].Bounds); r.ProtectedGraphics.Add(r.Lines[^1].Bounds); }),
            Sample((_, r) => { r.Lines[1].RecognitionClipBounds = r.Lines[1].Bounds;
                               r.Lines[^1].RecognitionClipBounds = r.Lines[^1].Bounds; }),
            Sample((_, r) => r.IsCodeLayout = true),
            Sample((image, r) =>
            {
                foreach (var line in new[] { r.Lines[1], r.Lines[^1] })
                {
                    int x = (int)line.Bounds.Left + 6, y = (int)line.Bounds.Top + 3;
                    var p = image.GetPixel(x, y);
                    image.SetPixel(x, y, Color.FromArgb(p.R ^ 1, p.G, p.B));
                }
            })
        })
            Check(kept.Lines[1].Text == "PhotoCaIc.zip" && kept.Lines[^1].Text == "*215 KB",
                "Clipping, protected pixels, code or a single-channel mismatch prevent native cell replacement");

        static TextRecognitionResult Sample(Action<Bitmap, TextRecognitionResult>? change = null, bool literal = false)
        {
            using var page = new Bitmap(452, 148);
            using var font = new Font("Segoe UI", 12, GraphicsUnit.Pixel);
            const TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
            string[] names = ["Board.pdf", "PhotoCalc.zip", "PhotoCaIc.zip", "Sales.csv", "List.xls"];
            string[] sizes = ["16,328 KB", "639 KB", "14,034 KB", "820 KB", literal ? "*215 KB" : "63,215 KB"];
            var result = new TextRecognitionResult
            {
                Available = true, RawText = "original read", RecoveryRawText = "no alternative"
            };
            var files = new List<TextLineRegion>();
            var amounts = new List<TextLineRegion>();
            using (var g = Graphics.FromImage(page))
            {
                g.Clear(Color.White);
                for (int i = 0; i < names.Length; i++)
                {
                    int y = 10 + 26 * i;
                    g.FillRectangle(Brushes.SlateBlue, 7, y, 17, 16);
                    int Width(string text) => TextRenderer.MeasureText(g, text, font, Size.Empty, flags).Width;
                    TextRenderer.DrawText(g, names[i], font, new Point(26, y), Color.Black, Color.White, flags);
                    var name = new TextLineRegion { Text = i == 0 ? "board.pdf" : i == 1 ? names[2] : names[i],
                        Bounds = new Rectangle(26, y + 2, Width(names[i]), 13) };
                    name.Words.Add(new TextWordRegion { Text = name.Text, Bounds = name.Bounds });
                    files.Add(name);
                    int x = 435 - Width(sizes[i]);
                    TextRenderer.DrawText(g, sizes[i], font, new Point(x, y), Color.Black, Color.White, flags);
                    if (i == sizes.Length - 1 && !literal) x += 6;
                    var size = new TextLineRegion { Text = i == sizes.Length - 1 ? "*215 KB" : sizes[i],
                        Bounds = new Rectangle(x, y + 2, 435 - x, 13) };
                    int unit = 435 - Width("KB");
                    size.Words.Add(new TextWordRegion { Text = size.Text.Split(' ')[0],
                        Bounds = new Rectangle(x, y + 2, unit - x - 3, 13) });
                    size.Words.Add(new TextWordRegion { Text = "KB", Bounds = new Rectangle(unit, y + 2, 435 - unit, 11) });
                    amounts.Add(size);
                }
            }
            result.Lines.AddRange(files);
            result.Lines.AddRange(amounts);
            change?.Invoke(page, result);
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            OcrFontProof.ReviewNativeFiles(result, page, files.ToArray(), amounts.Take(4).ToArray(), default);
            return result;
        }
    }

    private static void CheckFilesBesidePaths()
    {
        using var page = new Bitmap(510, 246, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
        using var font = new Font("Segoe UI", 15, GraphicsUnit.Pixel);
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        string[] printed = ["Seal-A.q7", "Unit_2.arc", "Plan (1).data", "Plan (l).data", "Notes.log",
            "Brief arc", "Seal-Aq7", "Marked.arc", "Safe.arc"];
        string[] native = ["Seal-Aq7", "Unit_2 arc", "Plan (l).data", "Plan (l).data", "Notes.log",
            "Brief arc", "Seal-Aq7", "Markedarc", "Safearc"];
        var read = new TextRecognitionResult { Available = true };
        var names = new List<TextLineRegion>();
        var ink = Color.FromArgb(38, 43, 56);
        using (var g = Graphics.FromImage(page))
        {
            g.Clear(Color.White);
            int Width(string text) => TextRenderer.MeasureText(g, text, font, Size.Empty, flags).Width;
            for (int row = 0; row < printed.Length; row++)
            {
                int y = 5 + row * 26;
                TextLineRegion Draw(int x, string label, string text)
                {
                    TextRenderer.DrawText(g, label, font, new Point(x, y), ink, Color.White, flags);
                    var line = new TextLineRegion { Text = text, Bounds = new Rectangle(x, y + 1, Width(label), 18) };
                    int offset = 0;
                    foreach (string word in text.Split(' '))
                    {
                        line.Words.Add(new TextWordRegion { Text = word,
                            Bounds = new Rectangle(x + offset, y + 1, Width(word), 18) });
                        offset += Width(word) + Width(" ");
                    }
                    read.Lines.Add(line);
                    return line;
                }
                names.Add(Draw(12, printed[row], native[row]));
                string path = @"E:\Plans\Archive";
                Draw(205, path, path);
                string size = $"{120 + row} KB";
                Draw(495 - Width(size), size, size);
            }
        }
        // A single red-channel discrepancy must veto an otherwise exact correction.
        var marked = names[^2].Bounds;
        int px = (int)marked.Left + 3, py = (int)marked.Top + 4;
        var pixel = page.GetPixel(px, py);
        page.SetPixel(px, py, Color.FromArgb(pixel.R ^ 1, pixel.G, pixel.B));
        read.ProtectedGraphics.Add(names[^1].Bounds);
        string raw = read.Text = read.RawText = string.Join(Environment.NewLine, read.Lines.Select(l => l.Text));
        for (int pass = 0; pass < 2; pass++)
        {
            OcrFontProof.Recover(read, page, default);
            Check(names.Take(7).Select(l => l.Text).SequenceEqual(printed.Take(7)) &&
                names[1].Words.Single().Text == printed[1] && names[2].Words.Last().Text == "(1).data" &&
                read.RawText == raw && read.Text == string.Join(Environment.NewLine, read.Lines.Select(l => l.Text)),
                "A path column allows verified dots and digits while preserving literal spaces, suffixless names and lowercase l");
            Check(names[^2].Text == native[^2] && names[^1].Text == native[^1],
                "Nonmatching color or protected file pixels prevent a suffix repair");
        }
    }
}
